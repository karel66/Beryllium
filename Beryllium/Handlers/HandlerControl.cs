using System.Runtime.CompilerServices;

using Beryllium.Diagnostics;
using Beryllium.Options;

using Microsoft.Extensions.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Pauses and resumes the handlers of all filters, so that their files can be replaced while the service runs
    /// (<c>--pause</c>, <c>--resume</c>). The monitor gets its handlers from here, each in a <see cref="PausableHandler"/>.
    /// A pause disposes the handlers and unloads their assemblies; a resume reads the settings again and creates the handlers
    /// they name now. Of the changed settings it applies the handlers' only: the filters, the queues and the connections go on
    /// as they were started.
    /// </summary>
    /// <param name="started">The settings the service started with.</param>
    /// <param name="source">Reads them again.</param>
    internal sealed class HandlerControl(FilterHandlerFactory factory, HandlerAssemblyLoader loader, BerylliumOptions options, IConfiguration started,
        SettingsSource source, IServiceProviderIsService services, ILogger<HandlerControl> logger, BerylliumMetrics? metrics = null,
        TimeProvider? time = null) : IFilterHandlerFactory
    {
        private readonly TimeProvider _time = time ?? TimeProvider.System;
        private readonly List<(FilterOptions Filter, PausableHandler Handler)> _filters = [];
        private readonly SemaphoreSlim _oneAtATime = new(1, 1);
        private List<UnloadingAssembly> _unloading = []; // of this pause, and any older one that is still loaded
        private bool _paused;

        /// <summary>How long the calls under way have to end, as at a service stop (tests).</summary>
        internal TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>How long the constructors of the new handlers may take, all together (tests).</summary>
        internal TimeSpan CreateTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>How long the new handlers may take to be disposed again after a failed resume (tests).</summary>
        internal TimeSpan DisposeTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>How long to wait for .NET to unload the assemblies (tests).</summary>
        internal TimeSpan UnloadTimeout { get; set; } = TimeSpan.FromSeconds(5);

        public IFilterHandler Create(FilterOptions filter)
        {
            PausableHandler handler = new(filter.Name, factory.Create(filter), logger, this._time);
            lock (this._filters)
            {
                this._filters.Add((filter, handler));
            }
            return handler;
        }

        /// <summary>Every filter's, or null while the monitor is still creating them.</summary>
        private List<(FilterOptions Filter, PausableHandler Handler)>? Filters()
        {
            lock (this._filters)
            {
                return this._filters.Count < options.Filters.Count ? null : [.. this._filters];
            }
        }

        /// <summary>
        /// Takes every handler away and unloads the assemblies. During a pause it only looks again whether they are
        /// unloaded by now.
        /// </summary>
        public async Task<ControlResult> PauseAsync()
        {
            await this._oneAtATime.WaitAsync();
            try
            {
                if (Filters() is not { } filters)
                {
                    return Refuse("The service is still starting; try again in a moment.");
                }
                if (!this._paused)
                {
                    this._paused = true;
                    metrics?.HandlersPaused(true);
                    logger.LogWarning("Pausing the handlers");
                }

                bool[] ended = await Task.WhenAll(filters.Select(f => f.Handler.PauseAsync(this.CallTimeout)));
                await UnloadAsync();

                List<string> lines = ["The handlers are paused. Changes are queued until Beryllium.exe --resume."];
                lines.AddRange(filters.Where((_, i) => !ended[i]).Select(f =>
                    $"Filter \"{f.Filter.Name}\": a call of {f.Handler.Name}, or its disposal, goes on, although it was cancelled."));
                List<(string Line, bool IsLoaded)> files = Files();
                lines.AddRange(files.Select(static f => f.Line));
                bool done = !files.Exists(static f => f.IsLoaded) && ended.All(static e => e);
                Log(done ? LogLevel.Information : LogLevel.Warning, lines);
                return new ControlResult(done ? ControlResult.Done : ControlResult.StillLoaded, lines);
            }
            finally
            {
                _ = this._oneAtATime.Release();
            }
        }

        /// <summary>
        /// Gives every filter the handler the settings name now. When anything is wrong none gets one: the handlers stay
        /// paused and what was loaded is unloaded again, so that the files and the settings can be corrected.
        /// </summary>
        public async Task<ControlResult> ResumeAsync()
        {
            await this._oneAtATime.WaitAsync();
            try
            {
                if (Filters() is not { } filters || !this._paused)
                {
                    return Refuse("The handlers are not paused.");
                }

                (bool resumed, List<string> lines) = await TryResumeAsync(filters);
                if (!resumed)
                {
                    await UnloadAsync();
                    lines.Insert(0, "Not resumed; the handlers are still paused. Correct this and run --resume again:");
                    lines.AddRange(Files().Where(static f => f.IsLoaded).Select(static f => f.Line));
                    Log(LogLevel.Error, lines);
                    return new ControlResult(ControlResult.Refused, lines);
                }

                this._paused = false;
                metrics?.HandlersPaused(false);
                _ = this._unloading.RemoveAll(static a => !a.IsLoaded);
                Log(LogLevel.Information, lines);
                return new ControlResult(ControlResult.Done, lines);
            }
            finally
            {
                _ = this._oneAtATime.Release();
            }
        }

        private ControlResult Refuse(string why)
        {
            Log(LogLevel.Warning, [why]);
            return new ControlResult(ControlResult.Refused, [why]);
        }

        private void Log(LogLevel level, IEnumerable<string> lines)
        {
            foreach (string line in lines)
            {
                logger.Log(level, "{Line}", line);
            }
        }

        /// <summary>A line for every assembly file that was unloaded, or should have been.</summary>
        private List<(string Line, bool IsLoaded)> Files() =>
        [
            .. this._unloading.GroupBy(static a => a.Path, StringComparer.OrdinalIgnoreCase).Select(static file => FileLine(file.Key, [.. file])),
        ];

        private static (string Line, bool IsLoaded) FileLine(string path, IReadOnlyList<UnloadingAssembly> copies)
        {
            if (copies.FirstOrDefault(static a => a.MixedLibrary is not null) is { } mixed)
            {
                return ($"{path}: stays loaded until the service is restarted, since {mixed.MixedLibrary} beside it is a mixed (C++/CLI) library, which .NET cannot unload. " +
                    "Put the new version in another folder and set HandlerAssembly to it.", true);
            }
            return copies.Any(static a => a.IsLoaded)
                ? ($"{path}: still loaded, so its files are locked. A call, timer, thread or static event of a handler is left, or .NET keeps a type of it " +
                    "in a cache (see the README). Run --pause again to look again, or put the new version in another folder and set HandlerAssembly to it.", true)
                : ($"{path}: unloaded, its files can be replaced.", false);
        }

        private async Task UnloadAsync()
        {
            // The loader names those that never unload every time.
            this._unloading = [.. this._unloading.Where(static a => a.MixedLibrary is null), .. loader.Unload()];
            await UnloadingAssembly.WaitAsync(this._unloading, this.UnloadTimeout);
        }

        /// <summary>
        /// Resumes every filter, or none, and says what is wrong. A method of its own: its locals hold the new handlers,
        /// which could not be unloaded while the caller still had them.
        /// </summary>
        private async Task<(bool Resumed, List<string> Lines)> TryResumeAsync(List<(FilterOptions Filter, PausableHandler Handler)> filters)
        {
            IConfigurationRoot now;
            BerylliumOptions next;
            try
            {
                now = source.Read();
                next = SettingsSource.Bind(now);
            }
            catch (InvalidOperationException ex) // a file that cannot be read, or a value of the wrong type
            {
                return (false, [ex.Message]);
            }

            List<string> problems = Problems(filters, now, next);
            List<(FilterOptions Filter, IFilterHandler Handler)> created = [];
            if (problems.Count == 0)
            {
                long startedAt = this._time.GetTimestamp();
                foreach ((FilterOptions filter, _) in filters)
                {
                    // On another thread: a constructor that hangs must not hold up every later command with this one.
                    FilterOptions replacement = Replacement(filter, next);
                    Task<IFilterHandler> creating = Task.Run(() => factory.Create(replacement, now));
                    TimeSpan left = this.CreateTimeout - this._time.GetElapsedTime(startedAt);
                    try
                    {
                        created.Add((filter, await creating.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, this._time)));
                    }
                    catch (InvalidOperationException ex)
                    {
                        problems.Add(ex.Message);
                    }
                    catch (TimeoutException) // not the constructor's own, which the factory wraps
                    {
                        problems.Add($"Filter \"{filter.Name}\": the constructor of {replacement.HandlerClass} did not finish within the " +
                            $"{this.CreateTimeout.TotalSeconds:0.#} s all handlers have together.");
                        _ = DisposeWhenCreatedAsync(creating);
                        break; // no time is left for the others
                    }
                }
            }
            if (problems.Count > 0)
            {
                Task[] disposing = [.. created.Select(c => Task.Run(() => DisposeAsync(c.Handler)))];
                try
                {
                    await Task.WhenAll(disposing).WaitAsync(this.DisposeTimeout, this._time);
                }
                catch (TimeoutException)
                {
                    problems.AddRange(created.Where((_, i) => !disposing[i].IsCompleted).Select(static c =>
                        $"Filter \"{c.Filter.Name}\": the handler created for this attempt is still being disposed."));
                }
                return (false, problems);
            }

            List<string> lines = ["The handlers are resumed."];
            for (int i = 0; i < filters.Count; i++)
            {
                await filters[i].Handler.ResumeAsync(created[i].Handler);
                lines.Add($"Filter \"{filters[i].Filter.Name}\": handled by {created[i].Handler.Name}");
            }
            if (SettingsDifference.NeedingRestart(started, now) is { Count: > 0 } waiting)
            {
                lines.Add($"These settings changed too, but only a restart of the service applies them: {string.Join(", ", waiting)}");
            }
            return (true, lines);
        }

        private static FilterOptions? Now(FilterOptions filter, BerylliumOptions next) => next.Filters.Find(f => f.Name == filter.Name);

        private static FilterOptions Replacement(FilterOptions filter, BerylliumOptions next)
        {
            FilterOptions now = Now(filter, next)!;
            return filter.WithHandler(now.HandlerAssembly, now.HandlerClass);
        }

        /// <summary>
        /// Everything wrong with the settings, as at startup, and what the running service cannot do with them: it keeps its
        /// filters and its WriterAccount until a restart.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)] // the checks look at the handler classes
        private List<string> Problems(List<(FilterOptions Filter, PausableHandler Handler)> filters, IConfigurationRoot now, BerylliumOptions next)
        {
            List<string> problems =
            [
                .. filters.Where(f => Now(f.Filter, next) is null).Select(static f =>
                    $"Filter \"{f.Filter.Name}\" is not in the settings any more; removing or renaming a filter needs a restart of the service."),
            ];
            ValidateOptionsResult result = new SettingsValidator(loader, services, now).Validate(null, next);
            problems.AddRange(result.Failures ?? []);
            if (problems.Count > 0)
            {
                return problems;
            }

            foreach ((FilterOptions filter, _) in filters)
            {
                problems.AddRange(Replacement(filter, next)
                    .Problems(next.Filters.IndexOf(Now(filter, next)!), loader, services, options.CanWriteBack, options.CanIssueIds)
                    .Select(static p => $"{p} The settings have it, but only a restart of the service applies it."));
            }
            return problems;
        }

        /// <summary>A handler whose constructor took too long is not used any more, whenever it is done.</summary>
        private async Task DisposeWhenCreatedAsync(Task<IFilterHandler> creating)
        {
            try
            {
                await DisposeAsync(await creating);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning("A handler that was given up on failed later: {Failure}", ex.Message);
            }
        }

        private async Task DisposeAsync(IFilterHandler handler)
        {
            try
            {
                if (handler is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync();
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Handler} failed while it was disposed", handler.Name);
            }
        }
    }
}