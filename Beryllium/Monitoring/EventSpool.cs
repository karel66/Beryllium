using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beryllium.Ldap;

namespace Beryllium.Monitoring;

/// <summary>
/// An event queued for one filter: what the worker needs to check the filter and build the change.
/// Kept on disk by <see cref="EventSpool"/> until the handler is done with it. The raw value bytes are not kept.
/// </summary>
/// <param name="ReceivedAt">When the event reader received the event (reported as DetectedAt).</param>
internal sealed record PendingEvent(
    int EventType,
    EdirTimestamp? Timestamp,
    string? Perpetrator,
    string? ClassId,
    string? Syntax,
    ClassifiedEvent Change,
    DateTimeOffset ReceivedAt)
{
    /// <summary>
    /// Identifies this event for this filter, made when the event is queued and saved with it, so a replay after a
    /// restart or reconnect carries the same id. Unlike the eDirectory timestamp it is never shared by two events
    /// (DeleteValue, RenameEntry and MoveSourceEntry carry the timestamp of the value or entry, not of the change).
    /// A file saved before ids existed gets one derived from its name and contents, so it too keeps its id on every load.
    /// </summary>
    public Guid DeliveryId { get; init; }

    /// <summary>
    /// The filter check passed: the event only waits for delivery. False for an event saved before it was checked (the
    /// service stopped first, or a file written by a version that saved events on arrival); it is checked when read back.
    /// </summary>
    public bool Checked { get; init; }

    /// <summary>Position in the filter's spool (its file name); 0 when the event is not on disk.</summary>
    [JsonIgnore]
    public long Sequence { get; init; }

    /// <summary>Read back from disk: queued in an earlier session or run of the service.</summary>
    [JsonIgnore]
    public bool Replayed { get; init; }

    [JsonIgnore]
    public string TypeName => Enum.IsDefined(typeof(EdirEventType), EventType)
        ? ((EdirEventType)EventType).ToString()
        : $"Event{EventType}";

    public static PendingEvent From(EdirEvent e, ClassifiedEvent change, DateTimeOffset receivedAt) =>
        new(e.EventType, e.Timestamp, e.Perpetrator, e.ClassId, e.Syntax, change, receivedAt) { DeliveryId = Guid.NewGuid() };
}

/// <summary>
/// One filter's events that its handler has not finished yet, one JSON file per event, named by sequence
/// number so they are read back in event order. A file is written (and flushed to disk) before the event is
/// queued and deleted after the handler returns, so events queued when the service stops, crashes or loses its
/// connection are handled when the filter's next worker starts.
///
/// Delivery is at least once: an event whose handler was running when the service stopped is handled again.
///
/// The folder is locked while the spool is open, so a second Beryllium process (a console run next to the service)
/// cannot replay or delete this one's events.
/// </summary>
internal sealed class EventSpool : IDisposable
{
    private const string Extension = ".json";
    private const string TempExtension = ".tmp";
    private const string BadExtension = ".bad";
    private const string LockFile = ".lock";

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly ILogger _logger;
    private long _last;
    private readonly ConcurrentDictionary<long, int> _failures = new();
    private readonly FileStream _lock;

    /// <exception cref="InvalidOperationException">The folder cannot be written, or another process has it open.</exception>
    public EventSpool(string directory, ILogger logger)
    {
        Path = directory;
        _logger = logger;
        try
        {
            Directory.CreateDirectory(directory);
            _lock = new FileStream(System.IO.Path.Combine(directory, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw NotWritable(directory, System.IO.Path.GetDirectoryName(directory)!, ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Pending-events folder '{directory}' is in use by another Beryllium process (or can't be written). " +
                $"Stop the other one, or give this one its own Beryllium:PendingEventsDirectory. {ex.Message}", ex);
        }

        try
        {
            // A .tmp file is a write that never completed: its event was never queued.
            foreach (var tmp in Directory.EnumerateFiles(directory, "*" + TempExtension))
            {
                try { File.Delete(tmp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Held open (antivirus, backup): harmless, it is never read. Its number is skipped below.
                    _logger.LogWarning(ex, "Cannot delete unfinished write {File}; it is ignored", tmp);
                }
            }

            // Count set-aside .bad and .tmp files too, so a new event never reuses (and later overwrites) their number.
            _last = Directory.EnumerateFiles(directory)
                .Select(f => long.TryParse(System.IO.Path.GetFileName(f).Split('.')[0], out long n) ? n : 0)
                .DefaultIfEmpty(0).Max();
        }
        catch
        {
            _lock.Dispose(); // releases the folder for the next attempt
            throw;
        }
    }

    private static InvalidOperationException NotWritable(string directory, string grantOn, Exception ex) => new(
        $"Pending-events folder '{directory}' can't be written by this account. Give it modify rights, e.g. " +
        $"icacls.exe \"{grantOn}\" /grant \"NT SERVICE\\Beryllium:(OI)(CI)M\", " +
        $"or set Beryllium:PendingEventsDirectory. {ex.Message}", ex);

    public void Dispose() => _lock.Dispose();

    public string Path { get; }

    /// <summary>Events on disk.</summary>
    public int Count => Files().Count();

    /// <summary>Saves an event; returns it with its sequence number. Throws on an I/O error.</summary>
    public PendingEvent Add(PendingEvent e)
    {
        long sequence = Interlocked.Increment(ref _last);
        string file = FileOf(sequence);
        string tmp = file + TempExtension;
        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, e, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, file);
        return e with { Sequence = sequence };
    }

    /// <summary>Rewrites an event already on disk (keeping its place in the order). Throws on an I/O error.</summary>
    public PendingEvent Update(PendingEvent e)
    {
        string file = FileOf(e.Sequence);
        string tmp = file + TempExtension;
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, e, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, file, overwrite: true);
        return e;
    }

    /// <summary>Forgets an event the handler is done with. An error is logged: the event would be handled again.</summary>
    public void Remove(PendingEvent e)
    {
        if (e.Sequence <= 0)
            return;
        _failures.TryRemove(e.Sequence, out _);
        try
        {
            File.Delete(FileOf(e.Sequence));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Cannot delete handled event {File}; it will be handled again when the filter's next session starts", FileOf(e.Sequence));
        }
    }

    /// <summary>Counts a session that an event ended (kept in memory only); returns the count so far.</summary>
    public int RecordFailure(PendingEvent e) => _failures.AddOrUpdate(e.Sequence, 1, (_, n) => n + 1);

    /// <summary>
    /// The events on disk, oldest first. A file that cannot be read is renamed to .bad, with an error logged,
    /// so it is not retried on every start.
    /// </summary>
    public List<PendingEvent> Load()
    {
        var events = new List<PendingEvent>();
        foreach (var (file, sequence) in Files().OrderBy(f => f.Sequence))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                var e = JsonSerializer.Deserialize<PendingEvent>(bytes, Json)
                        ?? throw new JsonException("The file holds null.");
                if (e.Change is null)
                    throw new JsonException("The file holds no change.");
                if (e.DeliveryId == Guid.Empty)
                    e = e with { DeliveryId = StableId(System.IO.Path.GetFileName(file), bytes) };
                events.Add(e with { Sequence = sequence, Replayed = true });
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                _logger.LogError(ex, "Pending event {File} cannot be read; renamed to {Extension} and skipped", file, BadExtension);
                try { File.Move(file, file + BadExtension); }
                catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(moveEx, "Cannot rename {File}; it will be tried again next session", file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked (antivirus, backup) or no rights: try again next session rather than fail this one.
                _logger.LogWarning(ex, "Pending event {File} cannot be opened now; it is skipped this session", file);
            }
        }
        return events;
    }

    /// <summary>
    /// Id for a file saved before delivery ids existed: the same for the same file on every load, so a receiver can
    /// still recognise a repeat, and different for files with different names or contents.
    /// </summary>
    private static Guid StableId(string fileName, byte[] contents)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        sha.AppendData(System.Text.Encoding.UTF8.GetBytes(fileName));
        sha.AppendData(contents);
        return new Guid(sha.GetHashAndReset().AsSpan(0, 16));
    }

    /// <summary>
    /// Creates the root folder readable only by SYSTEM, Administrators and the service account, since the files hold
    /// attribute values. A folder that already exists keeps its permissions.
    /// </summary>
    public static void CreateRoot(string root)
    {
        if (Directory.Exists(root))
            return;
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
            return;
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[]
                 {
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     WindowsIdentity.GetCurrent().User!,
                 }.Distinct())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                PropagationFlags.None, AccessControlType.Allow));
        }
        string parent = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(root))!;
        try
        {
            Directory.CreateDirectory(parent);
            new DirectoryInfo(root).Create(security);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw NotWritable(root, parent, ex);
        }
    }

    /// <summary>
    /// Folder name for a filter: its name, with characters a file name cannot hold replaced. Names that differ only in
    /// those characters would share a folder; filter names containing them are rejected at startup.
    /// </summary>
    public static string FolderName(string filterName)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        return new string(filterName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private string FileOf(long sequence) => System.IO.Path.Combine(Path, sequence.ToString("D19") + Extension);

    private IEnumerable<(string File, long Sequence)> Files() =>
        Directory.EnumerateFiles(Path, "*" + Extension)
            .Select(f => (File: f, Ok: long.TryParse(System.IO.Path.GetFileNameWithoutExtension(f), out long s), Sequence: s))
            .Where(f => f.Ok && f.Sequence > 0)
            .Select(f => (f.File, f.Sequence));
}
