using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RejoinPass.Models;

namespace RejoinPass.Services;

/// <summary>Follows VRChat's output_log files and reports worlds that were left through <see cref="WorldLeft"/>. Each file keeps its own position and state.</summary>
public sealed partial class VRChatLogWatcher : IDisposable
{
    private const int FirstRunFileCount = 3;

    // Files not written for this long are no longer followed
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(1);

    // A file idle this long while another log is active is treated as finished
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    // Length of "2026.10.21 18:04:25" at the start of a line
    private const int TimestampLength = 19;

    // Longer lines are skipped
    private const int MaxLineBytes = 64 * 1024;

    // Maximum world name length
    private const int MaxWorldNameLength = 200;

    [GeneratedRegex(@"^\d{4}\.\d{2}\.\d{2} \d{2}:\d{2}:\d{2} \w+\s+-\s+(?<message>.+)$")]
    private static partial Regex LineRegex();

    [GeneratedRegex(@"^Joining (?<world>wrld_[0-9A-Za-z-]+):(?<instance>\S+)$")]
    private static partial Regex JoiningRegex();

    private sealed class LogState
    {
        /// <summary>Logs written up to this moment have been read (UTC).</summary>
        public DateTime? ProcessedUntilUtc { get; set; }
    }

    /// <summary>Reading state of one log file (= one run of VRChat).</summary>
    private sealed class FileState(string path)
    {
        public string Path { get; } = path;
        public long Position { get; set; }
        public DateTime LastWriteUtc { get; set; } = DateTime.MinValue;
        public DateTime LastDataUtc { get; set; } = DateTime.MinValue;
        public string? PendingRoomName { get; set; }

        /// <summary>Time of the last line (used as the leaving time when VRChat was killed).</summary>
        public DateTimeOffset LastTimestamp { get; set; }
        public string? LastTimestampText { get; set; }

        /// <summary>The rest of an over-long line is being skipped.</summary>
        public bool SkippingLine { get; set; }
        public CurrentWorld? Current { get; set; }

        /// <summary>World left with OnLeftRoom, recorded at the next join or when VRChat ends.</summary>
        public (CurrentWorld World, DateTimeOffset LeftAt)? Leaving { get; set; }
    }

    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files removed by <see cref="ForgetOldFiles"/>: read position and modified time.</summary>
    private readonly Dictionary<string, (long Position, DateTime LastWriteUtc)> _forgotten = new(StringComparer.OrdinalIgnoreCase);

    private readonly DateTime _startedAtUtc = DateTime.UtcNow;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly MemoryStream _pending = new();
    private Task? _loop;
    private DateTime _stateSavedUtc;
    private bool _readSinceSave;

    // The read position is not saved until the start-up re-read is over
    private volatile bool _caughtUp;
    private bool _vrchatRunning;
    private DateTime _vrchatCheckedUtc = DateTime.MinValue;

    public event Action<WorldVisit>? WorldLeft;
    public event Action? CurrentWorldChanged;

    /// <summary>"Going to current users Home world" was read.</summary>
    public event Action? GoingHome;

    /// <summary>The start-up re-read of the logs has finished.</summary>
    public event Action? CatchUpCompleted;

    /// <summary>The logs are being re-read at start-up.</summary>
    public bool IsCatchingUp { get; private set; }

    /// <summary>The current world, from the most recently written log.</summary>
    public CurrentWorld? CurrentWorld
    {
        get
        {
            lock (_gate)
            {
                return _files.Values
                    .Where(f => f.Current != null)
                    .OrderByDescending(f => f.LastDataUtc)
                    .Select(f => f.Current)
                    .FirstOrDefault();
            }
        }
    }

    public void Start()
    {
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        IsCatchingUp = true;
        try
        {
            CatchUp();
        }
        catch (Exception ex)
        {
            Log.Write($"[Log] Could not read the logs: {ex}");
        }
        finally
        {
            IsCatchingUp = false;
        }

        _caughtUp = true;
        SaveState(force: true);

        CatchUpCompleted?.Invoke();
        CurrentWorldChanged?.Invoke();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                Poll(saveState: true);
            }
            catch (Exception ex)
            {
                Log.Write($"[Log] Error while watching the logs: {ex.Message}");
            }
        }
    }

    private static List<FileInfo> GetLogFiles()
    {
        var directory = new DirectoryInfo(AppPaths.VRChatLogDir);
        if (!directory.Exists) return [];

        // Name order is start order
        return directory.GetFiles("output_log_*.txt").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Re-reads the logs written since reading last finished, plus the newest ones.</summary>
    private void CatchUp()
    {
        var state = JsonFile.Read<LogState>(AppPaths.LogStateFile);
        var files = GetLogFiles();
        if (files.Count == 0) return;

        // Always read the newest logs by file name
        foreach (var file in files) file.Refresh();
        var newest = files.TakeLast(FirstRunFileCount);
        IEnumerable<FileInfo> targets = state?.ProcessedUntilUtc is { } until
            ? files.Where(f => f.LastWriteTimeUtc >= until.AddMinutes(-1)).Union(newest)
            : newest;

        foreach (var file in targets.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            Track(file);
        }

        Poll(saveState: false);
    }

    private FileState Track(FileInfo file)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(file.FullName, out var state))
            {
                state = new FileState(file.FullName);
                _files[file.FullName] = state;
            }

            return state;
        }
    }

    private void Poll(bool saveState)
    {
        var now = DateTime.UtcNow;
        foreach (var file in GetLogFiles())
        {
            FileState? state;
            lock (_gate) _files.TryGetValue(file.FullName, out state);

            // New file
            if (state == null)
            {
                // Follow only files created or written after start-up
                if (file.CreationTimeUtc < _startedAtUtc.AddSeconds(-5) && file.LastWriteTimeUtc < _startedAtUtc) continue;

                // A forgotten file resumes from its saved position once written again
                (long Position, DateTime LastWriteUtc) forgotten;
                lock (_gate)
                {
                    if (_forgotten.TryGetValue(file.FullName, out forgotten) && file.LastWriteTimeUtc <= forgotten.LastWriteUtc) continue;
                    _forgotten.Remove(file.FullName);
                }

                state = Track(file);
                if (forgotten != default) state.Position = forgotten.Position;
            }

            // Open every followed file to check its real length
            bool read;
            try
            {
                file.Refresh();
                state.LastWriteUtc = file.LastWriteTimeUtc;
                read = ReadNewLines(state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"[Log] Could not read {file.Name}: {ex.Message}");
                continue;
            }

            if (read) _readSinceSave = true;

            // Last active time
            var active = read && saveState ? now : file.LastWriteTimeUtc;
            if (active > state.LastDataUtc) state.LastDataUtc = active;
        }

        EndStaleSessions();
        ForgetOldFiles(now);
        if (saveState) SaveState(force: false);
    }

    /// <returns>True when new lines were read.</returns>
    private bool ReadNewLines(FileState state)
    {
        using var stream = new FileStream(state.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < state.Position)
        {
            state.Position = 0;
            state.SkippingLine = false;
        }

        if (stream.Length == state.Position) return false;

        stream.Seek(state.Position, SeekOrigin.Begin);

        // Reused buffers
        var buffer = _buffer;
        var pending = _pending;
        pending.SetLength(0);
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n') continue;

                if (state.SkippingLine)
                {
                    state.Position += i - start + 1;
                    state.SkippingLine = false;
                    start = i + 1;
                    continue;
                }

                string line;
                if (pending.Length > 0)
                {
                    pending.Write(buffer, start, i - start);
                    line = Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length);
                    state.Position += pending.Length + 1;
                    pending.SetLength(0);
                }
                else
                {
                    line = Encoding.UTF8.GetString(buffer, start, i - start);
                    state.Position += i - start + 1;
                }

                start = i + 1;
                ProcessLine(state, line.TrimEnd('\r'));
            }

            if (start == read) continue;
            if (state.SkippingLine)
            {
                state.Position += read - start;
            }
            else if (pending.Length + read - start > MaxLineBytes)
            {
                state.Position += pending.Length + read - start;
                pending.SetLength(0);
                state.SkippingLine = true;
            }
            else
            {
                // A partly written last line is read next time
                pending.Write(buffer, start, read - start);
            }
        }

        pending.SetLength(0);
        return true;
    }

    private void ProcessLine(FileState state, string line)
    {
        if (line.Length <= TimestampLength || !char.IsAsciiDigit(line[0])) return;

        // Parse the timestamp when the second changes
        if (state.LastTimestampText == null || !line.AsSpan(0, TimestampLength).SequenceEqual(state.LastTimestampText))
        {
            if (!DateTime.TryParseExact(line.AsSpan(0, TimestampLength), "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var local))
            {
                return;
            }

            // A time ahead of now is taken as now
            var now = DateTime.Now;
            if (local > now) local = now;

            state.LastTimestampText = line[..TimestampLength];
            state.LastTimestamp = new DateTimeOffset(local);
        }

        var isBehaviour = line.Contains("[Behaviour] ", StringComparison.Ordinal);
        var isQuit = !isBehaviour && line.Contains("VRCApplication: HandleApplicationQuit", StringComparison.Ordinal);
        if (!isBehaviour && !isQuit) return;

        var match = LineRegex().Match(line);
        if (!match.Success) return;
        var message = match.Groups["message"].Value;
        var timestamp = state.LastTimestamp;

        if (isQuit)
        {
            if (message.StartsWith("VRCApplication: HandleApplicationQuit", StringComparison.Ordinal)) LeaveCurrent(state, timestamp);
            return;
        }

        if (!message.StartsWith("[Behaviour] ", StringComparison.Ordinal)) return;
        var body = message["[Behaviour] ".Length..];

        if (body.StartsWith("Entering Room: ", StringComparison.Ordinal))
        {
            state.PendingRoomName = CleanWorldName(body["Entering Room: ".Length..]);
            return;
        }

        if (body.StartsWith("Going to current users Home world", StringComparison.Ordinal))
        {
            if (!IsCatchingUp) GoingHome?.Invoke();
            return;
        }

        if (body.StartsWith("OnLeftRoom", StringComparison.Ordinal))
        {
            CurrentWorld? left;
            lock (_gate)
            {
                left = state.Current;
                state.Current = null;
            }

            if (left == null) return;
            try
            {
                FinishLeaving(state);
                state.Leaving = (left, timestamp);
            }
            finally
            {
                CurrentWorldChanged?.Invoke();
            }

            return;
        }

        var joining = JoiningRegex().Match(body);
        if (!joining.Success) return;

        var worldId = joining.Groups["world"].Value;
        var instanceId = joining.Groups["instance"].Value;
        if (!VRChatLocation.IsValid(worldId, instanceId))
        {
            // Ignore IDs not in VRChat's form
            Log.Write("[Log] Ignored a join whose location is not in VRChat's form");
            return;
        }

        var world = new CurrentWorld(worldId, instanceId, state.PendingRoomName ?? "", timestamp);
        state.PendingRoomName = null;

        // Set the new instance as current before recording the previous one
        CurrentWorld? previous;
        lock (_gate)
        {
            previous = state.Current;
            state.Current = world;
        }

        try
        {
            FinishLeaving(state);
            Record(previous, timestamp);
        }
        finally
        {
            CurrentWorldChanged?.Invoke();
        }
    }

    /// <summary>Removes control characters and caps the length.</summary>
    private static string CleanWorldName(string name)
    {
        var cleaned = string.Concat(name.Where(c => !char.IsControl(c))).Trim();
        return cleaned.Length > MaxWorldNameLength ? cleaned[..MaxWorldNameLength] : cleaned;
    }

    private void LeaveCurrent(FileState state, DateTimeOffset leftAt)
    {
        CurrentWorld? current;
        lock (_gate)
        {
            current = state.Current;
            state.Current = null;
        }

        if (current == null && state.Leaving == null) return;

        try
        {
            FinishLeaving(state);
            Record(current, leftAt);
        }
        finally
        {
            CurrentWorldChanged?.Invoke();
        }
    }

    private void FinishLeaving(FileState state)
    {
        if (state.Leaving is not { } leaving) return;
        state.Leaving = null;
        Record(leaving.World, leaving.LeftAt);
    }

    private void Record(CurrentWorld? left, DateTimeOffset leftAt)
    {
        if (left == null) return;

        WorldLeft?.Invoke(new WorldVisit
        {
            WorldId = left.WorldId,
            InstanceId = left.InstanceId,
            WorldName = left.WorldName,
            JoinedAt = left.JoinedAt,
            LeftAt = leftAt < left.JoinedAt ? left.JoinedAt : leftAt,
        });
    }

    /// <summary>Ends sessions that stopped without a quit line.</summary>
    private void EndStaleSessions()
    {
        List<FileState> withWorld;
        lock (_gate) withWorld = _files.Values.Where(f => f.Current != null || f.Leaving != null).ToList();
        if (withWorld.Count == 0) return;

        // Skip while every file is still growing
        var now = DateTime.UtcNow;
        if (withWorld.All(f => now - f.LastDataUtc <= TimeSpan.FromSeconds(10))) return;

        var running = IsVRChatRunning(now);
        DateTime newestData;
        lock (_gate) newestData = _files.Values.Max(f => f.LastDataUtc);

        foreach (var state in withWorld)
        {
            var idle = now - state.LastDataUtc;
            var ended = running
                ? idle > StaleAfter && newestData - state.LastDataUtc > StaleAfter
                : idle > TimeSpan.FromSeconds(10);
            if (!ended) continue;

            Log.Write($"[Log] VRChat session ended: {System.IO.Path.GetFileName(state.Path)}");
            LeaveCurrent(state, state.LastTimestamp);
        }
    }

    private void ForgetOldFiles(DateTime now)
    {
        lock (_gate)
        {
            foreach (var (key, state) in _files.Where(f => f.Value.Current == null && f.Value.Leaving == null && now - f.Value.LastWriteUtc > ForgetAfter).ToList())
            {
                _files.Remove(key);
                _forgotten[key] = (state.Position, state.LastWriteUtc);
            }
        }
    }

    private void SaveState(bool force)
    {
        if (!_caughtUp) return;
        var now = DateTime.UtcNow;

        // Save only after new lines were read, at most every 30 seconds
        if (!force && (!_readSinceSave || now - _stateSavedUtc < TimeSpan.FromSeconds(30))) return;
        _stateSavedUtc = now;
        _readSinceSave = false;
        JsonFile.Write(AppPaths.LogStateFile, new LogState { ProcessedUntilUtc = now });
    }

    /// <summary>Whether VRChat is running, checked at most every 5 seconds.</summary>
    private bool IsVRChatRunning(DateTime now)
    {
        if (now - _vrchatCheckedUtc < TimeSpan.FromSeconds(5)) return _vrchatRunning;
        _vrchatCheckedUtc = now;

        return _vrchatRunning = Processes.IsRunning("VRChat");
    }

    public void Dispose()
    {
        _cts.Cancel();
        var stopped = true;
        try { stopped = _loop?.Wait(2000) ?? true; } catch { }

        // Save only when the loop has stopped
        if (stopped) try { SaveState(force: true); } catch { }
        _cts.Dispose();
    }
}
