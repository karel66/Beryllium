# Handler Pause and Resume Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `Beryllium.exe --pause` unloads the handler assemblies of the running service so their files can be replaced, and `--resume` loads them again from the settings as they are then, with no directory change lost in between.

**Architecture:** Each filter's worker talks to a `PausableHandler`, which holds the real handler and can let go of it; a worker with an event waits inside it during a pause, so queues and workers do not change. `HandlerControl` pauses and resumes all of them and is the `IFilterHandlerFactory` the monitor gets. A named pipe carries the two commands to it.

**Tech Stack:** .NET 10, collectible `AssemblyLoadContext`, `System.IO.Pipes`, xUnit v3. No new packages.

**Spec:** [docs/superpowers/specs/2026-12-25-handler-pause-resume-design.md](../specs/2026-12-25-handler-pause-resume-design.md)

## Global Constraints

- Follow `CLAUDE.md`: explicit types, `this.`, braces always, block-scoped namespaces, sealed classes, one public type per file, CRLF without a final newline, XML comments that say why.
- Never run `dotnet format`; the user does. Do not commit: leave each task in the working tree until the user asks.
- No live-directory run without the user's approval for that run.
- Never log or print a setting's value; name its key only.
- Timeouts: 10 s for calls to end, 5 s for assemblies to unload, 3 s to connect to the pipe, 60 s for the answer.
- Exit codes: 0 done, 1 paused but something is still loaded, 2 refused, not running or no access.

Build and unit tests (Git Bash; `$ART` is a folder outside the repo):

```
dotnet build Beryllium.slnx -nologo -v q --artifacts-path "$ART"
IntegrationTest__Enabled=false IntegrationTest__CleanupLeftovers=false "$ART/bin/Beryllium.Tests/debug/Beryllium.Tests.exe"
```

Add `-class Beryllium.Tests.<Class>` to run one class. In every task: write the tests, see them fail for the reason given, implement, see them pass, then run all unit tests (0 failed, 0 build warnings).

## Review Focus

1. **A handler answers the cancellation with an exception of its own** instead of `OperationCanceledException`. Expect the event again after the resume, not a dropped event (Task 3).
2. **The pause comes during a write-back.** Expect the rest of the records written once after the resume, without a second handler call (Task 3).
3. **A resume fails halfway**, when the second filter's constructor throws. Expect the first new handler disposed, every file unlocked, still paused, and a later resume that works (Task 4).
4. **The service is stopped while paused.** Expect a prompt stop, and the waiting events still in `pending.db` (Task 3).
5. **Filters were reordered in the file.** Expect each filter to get the settings under its own name, not its old number (Task 4).

---

### Task 1: Assemblies that can be unloaded

**Files:**
- Modify: `Beryllium/Handlers/HandlerLoadContext.cs`, `Beryllium/Handlers/HandlerAssemblyLoader.cs`, `Beryllium/Handlers/HandlerConstructor.cs`, `Beryllium/Handlers/FilterHandlerFactory.cs`
- Create: `Beryllium/Handlers/UnloadingAssembly.cs`
- Test: `Beryllium.Tests/HandlerUnloadTests.cs`; adjust callers in `HandlerConstructorTests.cs`

**Interfaces:**
- Produces:
  - `HandlerAssemblyLoader.Unload() : IReadOnlyList<UnloadingAssembly>`: forgets every loaded assembly and starts unloading; a later `Resolve` loads the file anew.
  - `internal sealed record UnloadingAssembly(string Path, WeakReference Context)` with `bool IsLoaded` and `static Task WaitAsync(IReadOnlyList<UnloadingAssembly> assemblies, TimeSpan timeout)`.
  - `HandlerConstructor.Create(Type type, IServiceProvider services, IConfiguration configuration, IConfigurationSection section)`.
  - `FilterHandlerFactory.Create(FilterOptions filter, IConfiguration configuration) : IFilterHandler`; `Create(filter)` calls it with the service's configuration.

- [ ] **Step 1: Write the failing tests.** Each copies `TestPlugin.Folder` to a temporary folder and does the loading in a `[MethodImpl(NoInlining)]` helper, so that no local keeps the assembly.
  - `An_unloaded_handler_that_logged_and_was_called_leaves_its_file_replaceable`: create `EchoHandler` through `FilterHandlerFactory` with a container that has `AddLogging()`, call it once, `Unload()`, `WaitAsync(5 s)`; `Assert.False(assembly.IsLoaded)` and `File.Delete(dll)` succeeds.
  - `After_an_unload_the_same_path_is_loaded_anew`: the types from `Resolve` before and after differ (compare `Module.ModuleVersionId` and the context's hash code, not the kept type).
  - `An_assembly_still_referenced_is_reported_as_loaded`: keep the handler; `IsLoaded` is true after `WaitAsync(200 ms)`.
  - `A_handlers_logger_has_the_class_as_its_category`: the category is `Beryllium.Tests.Plugin.EchoHandler`, as before.
  - `The_configuration_a_handler_gets_is_the_one_given`: a handler taking `IConfiguration` gets the instance passed to `Create`.
- [ ] **Step 2: Run them.** Expected: they do not compile (`Unload` missing); with stubs, the first fails because the file is locked.
- [ ] **Step 3: Implement.**
  - `HandlerLoadContext` passes `isCollectible: true`.
  - The loader keeps the context with each assembly, also of a failed load, so that `Unload` covers it.
  - `HandlerConstructor` makes an `ILogger<T>` parameter with `new Logger<T>(ILoggerFactory)` by reflection, never through the container. The comment says why: the container keeps the logger, and with it the assembly.
  - `WaitAsync` repeats `GC.Collect()`, `GC.WaitForPendingFinalizers()` and a 50 ms delay until nothing is loaded or the time is up.
  - `FilterHandlerFactory` finds the filter's section by its `Name` in the configuration given, not by position.
- [ ] **Step 4: Run them, then all unit tests.** Expected: pass.

---

### Task 2: Settings that can be read again

**Files:**
- Create: `Beryllium/Options/SettingsSource.cs`, `Beryllium/Options/SettingsDifference.cs`
- Modify: `Beryllium/Program.cs` (`CreateHostBuilder`), `Beryllium/Options/FilterOptions.cs`
- Test: `Beryllium.Tests/SettingsSourceTests.cs`

**Interfaces:**
- Produces:
  - `SettingsSource(IList<IConfigurationSource> sources)` with `IConfigurationRoot Read()`: new providers from the same sources. Throws `InvalidOperationException` naming the file when one cannot be read. Registered as a singleton by `CreateHostBuilder`.
  - `internal static class SettingsDifference` with `IReadOnlyList<string> NeedingRestart(IConfiguration started, IConfiguration now)`: sorted key paths.
  - `FilterOptions.WithHandler(string? assembly, string? handlerClass) : FilterOptions`: a copy.

- [ ] **Step 1: Write the failing tests.** Those of `SettingsSource` build a host with `Program.CreateHostBuilder` over a temporary content root.
  - `Settings_read_again_have_the_files_new_values_and_the_same_command_line`: change the server file; `Read()` has the new value, `--Beryllium:Host=x` still wins, and the host's own `IConfiguration` keeps the old value.
  - `A_settings_file_that_is_not_JSON_is_named`: the exception's message has the file's path.
  - `No_settings_file_is_watched`: no `FileConfigurationSource` in the builder has `ReloadOnChange`.
  - `Handler_settings_need_no_restart`: changes to `HandlerAssembly`, `HandlerClass`, `Target` and `Target:Url` of a filter, and to a top-level section of the handler's own, give an empty list.
  - `Other_changed_settings_are_named_without_their_values`: theory over `Beryllium:Host`, `Beryllium:WriterAccount:Password`, `Beryllium:Handlers:MaxRetryDelaySeconds`, `FileLogging:Directory`, `Beryllium:Filters:0:BaseDn`, `Beryllium:Filters:0:ObjectClass:0`; the list is exactly that key.
  - `Reordered_filters_are_no_difference` and `An_added_filter_is_named`.
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.**
  - `CreateHostBuilder` sets `ReloadOnChange = false` on every file source and registers `SettingsSource` with the builder's own list, read when `Read` is called, so sources added later count. Do not dispose what `Read` returns: its chained provider shares the host's configuration.
  - `NeedingRestart` compares the sections `Beryllium` and `FileLogging`. Filters are compared by `Name`; inside one, only the properties of `FilterOptions` other than `HandlerAssembly` and `HandlerClass` count.
- [ ] **Step 4: Run them, then all unit tests.** Expected: pass.

---

### Task 3: A handler that can be let go of

**Files:**
- Create: `Beryllium/Handlers/PausableHandler.cs`
- Modify: `Beryllium/Monitoring/FilterWorker.cs` (`SpoolCheckpoint`), `Beryllium/Handlers/PluginFilterHandler.cs` (exceptions after a cancellation, log text), `Beryllium/Handlers/IWriteBackCheckpoint.cs`, `Beryllium.API/DirectoryChangeEvent.cs` (comment of `Replayed`)
- Test: `Beryllium.Tests/PausableHandlerTests.cs`, `Beryllium.Tests/PluginFilterHandlerTests.cs`, `Beryllium.Tests/WriteBackCheckpointTests.cs`

**Interfaces:**
- Produces: `internal sealed class PausableHandler(string filterName, IFilterHandler handler, ILogger logger, TimeProvider? time = null) : IFilterHandler, IAsyncDisposable`
  - `Task<bool> PauseAsync(TimeSpan timeout)`: true when every call has ended and the handler is disposed; false when a call goes on.
  - `void Resume(IFilterHandler handler)`.
  - `string Name`: the last handler's, kept as text.

- [ ] **Step 1: Write the failing tests**, with the doubles in `Doubles/`.
  - `A_call_during_a_pause_waits_for_the_new_handler`.
  - `A_call_cut_off_by_a_pause_is_made_again_with_the_new_handler`: same `DeliveryId`, `Replayed` true; the old handler is disposed.
  - `An_exception_of_the_handlers_own_after_the_cancellation_does_not_drop_the_event`: around a real `PluginFilterHandler`, not a double.
  - In `PluginFilterHandlerTests`: `An_exception_after_the_cancellation_counts_as_interrupted`: `OperationCanceledException` comes out, and no event is counted as dropped.
  - `A_call_that_ends_well_in_spite_of_the_pause_is_not_made_again`.
  - `A_handler_that_ignores_the_pause_is_reported_and_disposed_when_it_returns`: `PauseAsync` is false; after a resume the same event is not with both handlers at once.
  - `A_stop_during_a_pause_ends_the_wait_and_keeps_the_event`: a `FilterWorker` with a spool stops at once, and the spool still counts the event.
  - `Events_queued_during_a_pause_are_delivered_in_order_after_the_interrupted_one`.
  - `Resuming_after_disposal_disposes_the_new_handler`.
  - In `WriteBackCheckpointTests`: `A_pause_during_the_write_back_finishes_it_without_calling_the_new_handler`: three records, paused during the second; afterwards record 1 was sent once, 2 and 3 are applied, and the new handler had no call.
- [ ] **Step 2: Run them.** Expected: they do not compile; the write-back test, once it does, fails with a second handler call.
- [ ] **Step 3: Implement.**
  - One private object per handler in use holds the handler, its cancellation source and the number of its calls. `PauseAsync` takes it out under a lock, cancels it and waits; whoever brings the count to zero after that disposes the handler, once. A handler that fails to dispose is logged and counts as ended.
  - `HandleAsync` loops: wait for a handler in use, enter it, call it with a token linked to both the worker's and the pause's. Any exception while the pause's token is cancelled and the worker's is not means "again".
  - `PluginFilterHandler` today logs such an exception, drops the event and returns, so the wrapper would not see it. Once its token is cancelled, any exception of the handler other than a transient one abandons the gate's pass and leaves as `OperationCanceledException`, without the handler's exception inside. This changes a service stop too: the event is kept for the next start instead of dropped.
  - Do not keep the exception, the handler or its type in a field: each would keep the assembly loaded.
  - `SpoolCheckpoint` shows the saved records and the count after `SaveAsync` and `RecordProgress`, so a second call goes on from there. The log line in `PluginFilterHandler` says "before the interruption" instead of "before the restart".
- [ ] **Step 4: Run them, then all unit tests.** Expected: pass.

---

### Task 4: Pause and resume of all filters

**Files:**
- Create: `Beryllium/Handlers/HandlerControl.cs`, `Beryllium/Handlers/ControlResult.cs`
- Modify: `Beryllium/Startup.cs`, `Beryllium/Diagnostics/BerylliumMetrics.cs`
- Test: `Beryllium.Tests/HandlerControlTests.cs`, `Beryllium.Tests/MetricsTests.cs`

**Interfaces:**
- Consumes: Task 1 `Unload`, `WaitAsync`, `Create(filter, configuration)`; Task 2 `Read`, `NeedingRestart`, `WithHandler`; Task 3 `PausableHandler`.
- Produces:
  - `HandlerControl : IFilterHandlerFactory`, with `Task<ControlResult> PauseAsync()` and `Task<ControlResult> ResumeAsync()`; one runs at a time.
  - `internal sealed record ControlResult(int ExitCode, IReadOnlyList<string> Lines)`.
  - `BerylliumMetrics.HandlersPaused(bool paused)`: gauge `beryllium.handlers.paused`.

- [ ] **Step 1: Write the failing tests**, with copies of the test plugin's folder and a settings file on disk.
  - `A_pause_unloads_every_assembly_and_names_it`: exit code 0, one line per file, and the files can be deleted.
  - `A_pause_with_a_handler_that_stays_loaded_says_what_to_do`: exit code 1; the line names the file and suggests another folder and `HandlerAssembly`.
  - `A_second_pause_reports_the_same_and_changes_nothing`.
  - `A_resume_uses_the_replaced_file_and_the_changed_settings`: change `Reply`; the next change gets the new text.
  - `A_resume_with_wrong_settings_lists_every_problem_and_stays_paused`: exit code 2, two mistakes give two lines, the files can be deleted; with the file corrected, the next resume gives 0.
  - `A_resume_whose_second_handler_cannot_be_created_disposes_the_first`.
  - `Reordered_filters_keep_their_own_settings`.
  - `A_filter_gone_from_the_settings_refuses_the_resume`: the line names the filter and says to restart.
  - `A_writer_password_added_since_the_start_does_not_count_for_IDirectoryReader`: refused, and says to restart.
  - `Another_changed_setting_is_named_and_does_not_refuse_the_resume`.
  - `A_resume_without_a_pause_is_refused` and `A_command_before_every_handler_exists_is_refused`: exit code 2.
  - `The_pause_shows_in_the_metrics`: 0, then 1, then 0.
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.**
  - `Create(filter)` wraps the `FilterHandlerFactory`'s handler in a `PausableHandler` and remembers it. `Startup` registers `FilterHandlerFactory` as itself and `HandlerControl` as itself and as `IFilterHandlerFactory`.
  - `PauseAsync` pauses all filters at the same time (10 s in all), then `Unload` and `WaitAsync`. Handler references stay in methods marked `NoInlining`, since a local of an async method would keep the assembly loaded.
  - `ResumeAsync`: `Read`; bind `BerylliumOptions`; a new `SettingsValidator` with the same loader and the new configuration; then `Problems` of each running filter's `WithHandler` copy with the running options' `CanWriteBack` and `CanIssueIds`; create all handlers; only then `Resume` each. On any failure dispose those created and `Unload`.
  - Log a warning at a pause, information at a resume, and every line of a result.
- [ ] **Step 4: Run them, then all unit tests.** Expected: pass.

---

### Task 5: The commands

**Files:**
- Create: `Beryllium/Commands/ControlPipe.cs` (name, access rules), `Beryllium/Commands/ControlPipeServer.cs` (hosted service), `Beryllium/Commands/ControlCommand.cs` (the client)
- Modify: `Beryllium/Program.cs` (`RunCommand`), `Beryllium/Startup.cs`
- Test: `Beryllium.Tests/ControlCommandTests.cs`, `Beryllium.Tests/ProgramTests.cs`

**Interfaces:**
- Consumes: Task 4 `HandlerControl`, `ControlResult`.
- Produces:
  - `ControlPipe.NameFor(string pendingEventsDirectory) : string`: `Beryllium-` and the first 16 hex digits of the SHA-256 of the full path in upper case, without a trailing separator.
  - `ControlCommand.PauseName = "--pause"`, `ResumeName = "--resume"`, `Run(string name, string[] args, TextWriter output, TextWriter error, IConfiguration? configuration = null) : int`.

- [ ] **Step 1: Write the failing tests**, each with a pipe name of its own temporary folder.
  - `The_command_prints_the_services_answer_and_returns_its_exit_code`: theory over 0, 1 and 2; code 2 goes to the error output.
  - `Without_a_running_service_the_command_says_so`: exit code 2, and the text names the pending-events folder it looked for.
  - `An_argument_is_refused_with_the_usage`.
  - `The_same_folder_written_differently_has_the_same_pipe`: case, trailing `\`, `%TEMP%`.
  - `Only_administrators_the_system_and_the_services_account_may_open_the_pipe`: read the access rules back.
  - `An_unknown_request_or_a_client_that_sends_nothing_does_not_block_the_next_command`.
  - `A_client_that_leaves_early_does_not_stop_the_pause`.
  - `A_pipe_name_already_taken_is_logged_and_the_service_runs_on`.
  - In `ProgramTests`: `--pause x` and `--resume x` are commands and do not start the service.
- [ ] **Step 2: Run them.** Expected: they do not compile.
- [ ] **Step 3: Implement.**
  - The request is one UTF-8 line, `pause` or `resume`, at most 64 bytes, read within 5 s. The answer is the exit code on the first line and then the text lines; the server closes the pipe after it.
  - The server creates the pipe with `NamedPipeServerStreamAcl.Create`, `FirstPipeInstance` and `Asynchronous`, and serves one client at a time. It ends promptly when the service stops.
  - Sessions over the network are not refused: PowerShell remoting has the network mark too, and an administrator can control the service remotely anyway.
  - `UnauthorizedAccessException` in the client prints "run it from an elevated prompt".
- [ ] **Step 4: Run them, then all unit tests.** Expected: pass.

---

### Task 6: The whole path, and the documentation

**Files:**
- Test: `Beryllium.Tests/PauseResumeTests.cs`
- Modify: `Beryllium/README.md`, `CLAUDE.md`, `docs/specs.md`, the class comments of `EventMonitor`, `FilterHandlerFactory` and `HandlerAssemblyLoader`

- [ ] **Step 1: Write the test** `Changes_made_while_the_handlers_are_replaced_are_delivered_after_the_resume`: the services of `Program.CreateHostBuilder`, a monitor with a fake `StartStream`, and a copy of the test plugin. Deliver one event; `ControlCommand.Run("--pause")` gives 0; delete and replace the `.dll`; send three events and see that `pending.db` counts 3; change `Reply`; `--resume` gives 0; all three arrive in order with the new text, and `pending.db` is empty. The stream was opened once.
- [ ] **Step 2: Run it.** Expected: pass. If it fails, the fault is in Tasks 1 to 5: fix it there, with a test there.
- [ ] **Step 3: Mutation check.** Each change below must make at least one test fail; undo each: the logger taken from the container; `isCollectible: false`; the interrupted event not handed over again; `SpoolCheckpoint` without the saved records; no `Unload` after a failed resume; filters matched by position; `ReloadOnChange` left on.
- [ ] **Step 4: Documentation.**
  - README: a section *Updating handlers without a restart* after *Handler assemblies*, with the commands in order, what is and is not applied, the exit codes, what to do when an assembly stays loaded, and what a handler must do to be unloadable (dispose timers, threads and static event subscriptions). Correct "until it stops", "after a restart", *Loading*, *Disposal*, *Pending events* and *Retries* where a pause now matters too; add the gauge to the metrics table and a paused service to the alerts.
  - `CLAUDE.md`: the new classes in the layout, and an invariant: nothing outside a handler may keep a reference to its types, or its file stays locked.
  - `docs/specs.md`: a statement in section 7 for the pause and one for the resume, and one in section 9 for the commands.
- [ ] **Step 5: Run all unit tests.** Expected: 0 failed, 11 skipped, 0 warnings.
- [ ] **Step 6: Ask the user** whether to run the live tests, and whether to try the commands against a console run of the service.
