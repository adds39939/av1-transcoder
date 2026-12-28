using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <param name="FullPath">Where the file is now.</param>
/// <param name="Relative">Where it belongs, relative to the library.</param>
/// <param name="KeepDamage">Convert it even if parts of it can't be read.</param>
sealed record WorkItem(string FullPath, string Relative, bool FromLibrary, long Bytes, bool KeepDamage = false);

/// <summary>What became of a library file, so a restart doesn't go through thousands of them again.</summary>
sealed record LibraryRecord(string Path, long Bytes, DateTime Modified, string Result);

/// <summary>Finds work: dropped files first, then what other programs asked for, then what's listed in library.txt.</summary>
sealed class WorkQueue(IOptions<Settings> options, StatusWriter status, Files files, ILogger<WorkQueue> logger) : BackgroundService
{
    private static readonly EnumerationOptions Everything = new()
    {
        RecurseSubdirectories = true,
        // Hidden files are system clutter, or copies that rsync hasn't finished.
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    private static readonly string[] UnfinishedExtensions = [".part", ".partial", ".tmp", ".crdownload", ".!qb", ".filepart"];

    private readonly Settings _settings = options.Value;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Snapshot Seen, DateTimeOffset Since)> _dropped = [];
    private readonly Dictionary<string, DateTimeOffset> _postponed = [];
    private readonly Dictionary<string, LibraryRecord> _records = [];
    private readonly Dictionary<string, WorkItem> _requests = [];
    private List<WorkItem> _library = [];
    private List<string> _warnings = [];
    private List<string> _blocked = [];
    private DateTime _listModified;
    private DateTimeOffset _libraryRead;
    private string? _current;

    // One small file per request, each holding a path relative to the library.
    private string RequestsDir => Path.Combine(_settings.TranscodeDir, "_requests");
    private string RecordsFile => Path.Combine(_settings.StatusDir, "library.jsonl");

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        LoadRecords();
        return base.StartAsync(cancellationToken);
    }

    private void LoadRecords()
    {
        if (!File.Exists(RecordsFile))
        {
            return;
        }

        foreach (var line in File.ReadLines(RecordsFile))
        {
            try
            {
                var record = JsonSerializer.Deserialize(line, StateJson.Default.LibraryRecord)!;
                _records[record.Path] = record;
            }
            catch (JsonException)
            {
                logger.LogWarning("skipped an unreadable library record: {line}", line);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                Refresh();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("couldn't look for new files: {err}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    /// <summary>The next file to work on. It stays off the queue until <see cref="Done"/>.</summary>
    public WorkItem? Take()
    {
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            var next = _dropped
                .Where(x => IsSettled(x.Value.Since) && !(_postponed.TryGetValue(x.Key, out var until) && until > now))
                .Select(x => Item(x.Key, x.Value.Seen))
                // Subtitles and artwork take no time, so they shouldn't wait behind a film.
                .OrderBy(x => Files.IsVideo(x.Relative)).ThenBy(x => x.Relative, StringComparer.Ordinal)
                .ToList().Find(IsFinished)
                ?? _requests.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value).Concat(_library)
                    .FirstOrDefault(x => !(_postponed.TryGetValue(x.FullPath, out var until) && until > now));
            _current = next?.FullPath;
            return next;
        }
    }

    public void Done(WorkItem item)
    {
        lock (_lock)
        {
            _current = null;
            _dropped.Remove(item.FullPath);
            _library.RemoveAll(x => x.FullPath == item.FullPath);
            foreach (var request in _requests.Where(x => x.Value.FullPath == item.FullPath).Select(x => x.Key).ToList())
            {
                File.Delete(request);
                _requests.Remove(request);
            }
        }
    }

    /// <summary>Leaves a file for a while, after a problem that isn't about the file.</summary>
    public void Postpone(WorkItem item, TimeSpan time)
    {
        lock (_lock)
        {
            _current = null;
            _postponed[item.FullPath] = DateTimeOffset.UtcNow + time;
        }
    }

    public void Record(string relative, string result)
    {
        var seen = Snapshot.Of(files.InLibrary(relative));
        var record = new LibraryRecord(relative, seen.Bytes, seen.Modified, result);
        lock (_lock)
        {
            _records[relative] = record;
            File.AppendAllText(RecordsFile, JsonSerializer.Serialize(record, StateJson.Default.LibraryRecord) + "\n");
        }
    }

    private void Refresh()
    {
        var found = new Dictionary<string, Snapshot>();
        var blocked = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_settings.TranscodeDir, "*", Everything))
        {
            var relative = Path.GetRelativePath(_settings.TranscodeDir, file);
            if (relative.StartsWith('_') || file == _settings.LibraryList
                || UnfinishedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.Exists(file) && !Files.CanMove(file))
            {
                blocked.Add($"{relative} belongs to a different user, so it can't be moved. "
                    + $"Running \"{Files.TakeOwnership} {relative.Split('/')[0]}\" in the transcode folder fixes that.");
                continue;
            }

            try
            {
                found[file] = Snapshot.Of(file);
            }
            catch (FileNotFoundException)
            {
                // Finished with, or taken back out, since the folder was listed.
            }
        }

        RefreshRequests(blocked);
        RefreshDamagedRequests();
        foreach (var warning in blocked.Except(_blocked))
        {
            logger.LogWarning("{warning}", warning);
        }

        _blocked = blocked;
        RefreshLibrary();

        lock (_lock)
        {
            foreach (var gone in _dropped.Keys.Except(found.Keys).ToList())
            {
                _dropped.Remove(gone);
                _postponed.Remove(gone);
            }

            foreach (var (file, seen) in found)
            {
                if (!_dropped.TryGetValue(file, out var before) || before.Seen != seen)
                {
                    _dropped[file] = (seen, DateTimeOffset.UtcNow);
                }
            }

            var dropped = _dropped.Where(x => x.Key != _current && Files.IsVideo(x.Key))
                .Select(x => (Item: Item(x.Key, x.Value.Seen), Ready: IsSettled(x.Value.Since)))
                .OrderBy(x => x.Item.Relative, StringComparer.Ordinal);
            var library = _requests.Values.Concat(_library).DistinctBy(x => x.FullPath).Where(x => x.FullPath != _current).Select(x => (Item: x, Ready: true));
            status.Queue([.. dropped.Concat(library).Select(x => new QueueItem
            {
                Path = x.Item.Relative, Bytes = x.Item.Bytes, FromLibrary = x.Item.FromLibrary, Ready = x.Ready
            })], [.. _warnings, .. _blocked]);
        }
    }

    private void RefreshRequests(List<string> blocked)
    {
        var found = Directory.Exists(RequestsDir) ? Directory.GetFiles(RequestsDir, "*", Everything) : [];
        lock (_lock)
        {
            foreach (var gone in _requests.Where(x => !x.Value.KeepDamage).Select(x => x.Key).Except(found).ToList())
            {
                _requests.Remove(gone);
            }

            foreach (var request in found.Where(x => !_requests.ContainsKey(x)))
            {
                if (!Files.CanMove(request))
                {
                    blocked.Add("A request belongs to a different user, so it can't be read. "
                        + $"Running \"{Files.TakeOwnership} _requests\" in the transcode folder fixes that.");
                    continue;
                }

                var root = Path.GetFullPath(_settings.MediaDir) + "/";
                var path = Path.GetFullPath(Path.Combine(root, File.ReadAllText(request).Trim()));
                if (path.StartsWith(root, StringComparison.Ordinal) && Files.IsVideo(path) && File.Exists(path)
                    && new WorkItem(path, Path.GetRelativePath(root, path), true, new FileInfo(path).Length) is var item && IsNew(item))
                {
                    logger.LogInformation("asked to convert {file}", item.Relative);
                    _requests[request] = item;
                }
                else
                {
                    logger.LogInformation("ignored a request for {file}, as it isn't a library video or is already done", path);
                    File.Delete(request);
                }
            }
        }
    }

    // Damaged files that someone wants converted anyway. Those from the library are still there, and dropped ones are in
    // the _failed folder.
    private void RefreshDamagedRequests()
    {
        var found = DamagedRequest.List(_settings.ControlDir);
        lock (_lock)
        {
            foreach (var gone in _requests.Where(x => x.Value.KeepDamage).Select(x => x.Key).Except(found).ToList())
            {
                _requests.Remove(gone);
            }

            foreach (var file in found.Where(x => !_requests.ContainsKey(x)))
            {
                if (DamagedRequest.Read(file) is { } request && FindDamaged(request) is { } item)
                {
                    logger.LogInformation("asked to convert {file} despite the damage", item.Relative);
                    _requests[file] = item;
                }
                else
                {
                    logger.LogInformation("ignored a request to convert a damaged file, as it has changed or gone");
                    File.Delete(file);
                }
            }
        }
    }

    private WorkItem? FindDamaged(DamagedRequest request)
    {
        var root = Path.GetFullPath(request.FromLibrary ? _settings.MediaDir : _settings.FailedDir) + "/";
        var path = Path.GetFullPath(Path.Combine(root, request.Path));
        if (!path.StartsWith(root, StringComparison.Ordinal) || !Files.IsVideo(path) || !File.Exists(path))
        {
            return null;
        }

        // A library file could have been replaced since, and nobody has agreed to damage in the new one.
        var item = new WorkItem(path, Path.GetRelativePath(root, path), request.FromLibrary, new FileInfo(path).Length, KeepDamage: true);
        return !request.FromLibrary
            || (_records.TryGetValue(item.Relative, out var record) && record.Result == Results.Failed
                && new Snapshot(record.Bytes, record.Modified).Matches(path)) ? item : null;
    }

    // Listing thousands of files takes a while, and can wake sleeping disks, so only do it when the list changes, and now and then after that.
    private void RefreshLibrary()
    {
        var modified = File.Exists(_settings.LibraryList) ? File.GetLastWriteTimeUtc(_settings.LibraryList) : default;
        if (modified == _listModified && (modified == default || DateTimeOffset.UtcNow - _libraryRead < TimeSpan.FromHours(1)))
        {
            return;
        }

        var items = new List<WorkItem>();
        var warnings = new List<string>();
        var root = Path.GetFullPath(_settings.MediaDir) + "/";
        if (!Directory.Exists(root))
        {
            throw new IOException("the library can't be reached");
        }

        foreach (var line in modified == default ? [] : File.ReadAllLines(_settings.LibraryList))
        {
            var entry = line.Trim().Trim('/');
            if (entry.Length == 0 || entry.StartsWith('#'))
            {
                continue;
            }

            var path = Path.GetFullPath(Path.Combine(root, entry));
            if (!Path.Exists(path))
            {
                // Paths copied from Windows have backslashes.
                path = Path.GetFullPath(Path.Combine(root, entry.Replace('\\', '/').Trim('/')));
            }

            var inLibrary = path.StartsWith(root, StringComparison.Ordinal);
            if (inLibrary && Directory.Exists(path))
            {
                items.AddRange(Directory.EnumerateFiles(path, "*", Everything)
                    .Where(Files.IsVideo)
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .Select(FromLibrary));
            }
            else if (inLibrary && File.Exists(path))
            {
                if (Files.IsVideo(path))
                {
                    items.Add(FromLibrary(path));
                }
                else
                {
                    warnings.Add($"library.txt: {entry} isn't a video");
                }
            }
            else if (!inLibrary || !WasConverted(Path.GetRelativePath(root, path)))
            {
                warnings.Add($"library.txt: there's no file or folder called {entry}");
            }
        }

        WorkItem FromLibrary(string file) => new(file, Path.GetRelativePath(root, file), true, new FileInfo(file).Length);

        lock (_lock)
        {
            _library = [.. items.DistinctBy(x => x.FullPath).Where(IsNew)];
            _warnings = warnings;
            _listModified = modified;
            _libraryRead = DateTimeOffset.UtcNow;
        }

        foreach (var warning in warnings)
        {
            logger.LogWarning("{warning}", warning);
        }

        if (modified != default)
        {
            logger.LogInformation("read library.txt: {count} files to check, {checked} already checked", _library.Count, items.Count - _library.Count);
        }
    }

    // A listed file such as an MP4 is gone once it's been converted, because the result is always an MKV.
    private bool WasConverted(string relative)
    {
        lock (_lock)
        {
            return Files.IsVideo(relative)
                && _records.TryGetValue(Path.ChangeExtension(relative, ".mkv"), out var record) && record.Result == Results.Converted;
        }
    }

    private bool IsNew(WorkItem item) =>
        !_records.TryGetValue(item.Relative, out var record)
        || !new Snapshot(record.Bytes, record.Modified).Matches(item.FullPath)
        || (record.Result == Results.Failed && !files.HasFailureNote(item.Relative));

    private WorkItem Item(string file, Snapshot seen) =>
        new(file, Path.GetRelativePath(_settings.TranscodeDir, file), false, seen.Bytes);

    // Windows gives a file its full size and an unchanging date before it has copied anything, but doesn't let anyone read it
    // until it's done.
    private bool IsFinished(WorkItem item)
    {
        if (!File.Exists(item.FullPath) || Files.CanRead(item.FullPath))
        {
            return true;
        }

        _dropped[item.FullPath] = (_dropped[item.FullPath].Seen, DateTimeOffset.UtcNow);
        return false;
    }

    private bool IsSettled(DateTimeOffset since) => DateTimeOffset.UtcNow - since >= _settings.Settle;
}
