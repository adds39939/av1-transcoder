using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace Av1Transcoder;

/// <summary>A file's size and modified time, to tell whether it changed while something slow was going on.</summary>
readonly record struct Snapshot(long Bytes, DateTime Modified)
{
    public static Snapshot Of(string path)
    {
        var file = new FileInfo(path);
        return new Snapshot(file.Length, file.LastWriteTimeUtc);
    }

    public bool Matches(string path) => File.Exists(path) && Of(path) == this;
}

/// <summary>
/// A swap that's about to happen, saved first so a restart halfway through can finish it. Otherwise the original left
/// behind would be converted all over again.
/// </summary>
sealed record PendingSwap
{
    public required string Partial { get; init; }
    public required string Destination { get; init; }
    public required string Hash { get; init; }

    /// <summary>Where the new file came from, still in the drop folder or work folder.</summary>
    public required string Original { get; init; }
    public required bool KeepOriginal { get; init; }
    public required string RelativePath { get; init; }
    public required List<ReplacedFile> Replaced { get; init; }

    /// <summary>What to add to the history. Subtitles and the like aren't listed there.</summary>
    public required HistoryEntry? Entry { get; init; }
}

/// <summary>A library file that a new one takes the place of.</summary>
/// <param name="Copy">A copy to keep. Null when it's the same file as the original, which is kept anyway.</param>
sealed record ReplacedFile(string Path, Snapshot Seen, string? Copy);

[JsonSerializable(typeof(PendingSwap))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
[JsonSerializable(typeof(LibraryRecord))]
partial class StateJson : JsonSerializerContext;

/// <summary>Every change to the media library and to finished originals goes through here.</summary>
sealed partial class Files(IOptions<Settings> options, StatusWriter status, Pauser pauser, ILogger<Files> logger)
{
    private const string PartialSuffix = ".av1-partial";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".mpg", ".mpeg", ".ts", ".m2ts", ".vob", ".webm", ".wmv", ".flv"
    };

    private readonly Settings _settings = options.Value;

    private string SwapFile => Path.Combine(_settings.StatusDir, "swap.json");
    private string KeptFile => Path.Combine(_settings.StatusDir, "originals.json");

    public static bool IsVideo(string path) => VideoExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Whether a dropped file can be read, and moved out of its folder. Files copied in as root often can't, and it's better to
    /// find that out before spending hours on one.
    /// </summary>
    public static bool CanMove(string path) => Access(path, ReadAccess) == 0 && Access(Path.GetDirectoryName(path)!, WriteAccess) == 0;

    /// <summary>Whether a file can really be opened, whatever its permissions say.</summary>
    public static bool CanRead(string path)
    {
        try
        {
            using var file = OpenRead(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The command that hands files over to the user this runs as.</summary>
    public static string TakeOwnership { get; } = $"sudo chown -R {UserId()}:{GroupId()}";

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint UserId();

    [LibraryImport("libc", EntryPoint = "getgid")]
    private static partial uint GroupId();

    private const int ReadAccess = 4, WriteAccess = 2;

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);

    public string InLibrary(string relative) => Path.Combine(_settings.MediaDir, relative);

    /// <summary>
    /// What a dropped file takes the place of. For a video that's every video with the same name, whatever its extension.
    /// </summary>
    private List<string> LibraryVersions(string relative)
    {
        var path = InLibrary(relative);
        var folder = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(folder))
        {
            return [];
        }

        if (!IsVideo(relative))
        {
            return File.Exists(path) ? [path] : [];
        }

        var name = Path.GetFileNameWithoutExtension(relative);
        return [.. Directory.EnumerateFiles(folder)
            .Where(x => IsVideo(x) && Path.GetFileNameWithoutExtension(x).Equals(name, StringComparison.OrdinalIgnoreCase))];
    }

    public long BytesToReplace(string relative) => LibraryVersions(relative).Sum(x => new FileInfo(x).Length);

    /// <summary>Stops a typo such as "Tv/Show" from quietly starting a second library.</summary>
    public void RequireLibraryFolder(string relative)
    {
        var separator = relative.IndexOf('/');
        if (separator < 0)
        {
            throw new FileFailedException("needs to be inside a folder that's also in the library, such as TV or Movies");
        }

        var top = relative[..separator];
        if (!Directory.EnumerateDirectories(_settings.MediaDir).Any(x => Path.GetFileName(x) == top))
        {
            throw new FileFailedException($"the library has no folder called {top}");
        }
    }

    /// <summary>
    /// Finds out whether a library file can be replaced before spending time on it. The only sure way over a network is to
    /// write something next to it.
    /// </summary>
    public void RequireWritableFolder(string relative)
    {
        var path = PartialPath(InLibrary(relative));
        try
        {
            File.WriteAllBytes(path, []);
            File.Delete(path);
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileFailedException("is in a library folder that can't be written to");
        }
    }

    /// <summary>Puts a converted file in the library and keeps the original.</summary>
    /// <param name="inPlace">How the library's file looked when it was read, if that's where the original came from.</param>
    public async Task SwapInAsync(
        string output, string original, string relative, Snapshot? inPlace, HistoryEntry entry, CancellationToken ct)
    {
        List<ReplacedFile> replaced = inPlace is { } seen
            ? [new ReplacedFile(InLibrary(relative), seen, null)]
            : await CopyReplacedAsync(original, relative, ct);
        var destination = Path.ChangeExtension(InLibrary(relative), ".mkv");
        var (partial, hash) = await CopyInAsync(output, destination, ct);
        await PlaceAsync(new PendingSwap
        {
            Partial = partial, Destination = destination, Hash = hash, Original = original, KeepOriginal = true,
            RelativePath = relative, Replaced = replaced, Entry = entry
        }, ct);
    }

    /// <summary>Moves a dropped file to the library as it is.</summary>
    public async Task MoveInAsync(string dropped, string relative, HistoryEntry? entry, CancellationToken ct)
    {
        RequireLibraryFolder(relative);
        var seen = Snapshot.Of(dropped);
        var replaced = await CopyReplacedAsync(dropped, relative, ct);
        var destination = InLibrary(relative);
        var (partial, hash) = await CopyInAsync(dropped, destination, ct);
        if (!seen.Matches(dropped))
        {
            File.Delete(partial);
            throw new IOException("the file changed while it was being moved");
        }

        SetModified(partial, seen.Modified);
        await PlaceAsync(new PendingSwap
        {
            Partial = partial, Destination = destination, Hash = hash, Original = dropped, KeepOriginal = false,
            RelativePath = relative, Replaced = replaced, Entry = entry
        }, ct);
    }

    // The library's old versions are on another mount, so copy them before the swap rather than halfway through it.
    private async Task<List<ReplacedFile>> CopyReplacedAsync(string dropped, string relative, CancellationToken ct)
    {
        var replaced = new List<ReplacedFile>();
        foreach (var path in LibraryVersions(relative))
        {
            var seen = Snapshot.Of(path);

            // Two videos don't have the same size to the byte by chance, so there's no need to keep it twice.
            if (IsVideo(path) && seen.Bytes == new FileInfo(dropped).Length)
            {
                replaced.Add(new ReplacedFile(path, seen, null));
                continue;
            }

            status.Stage("Keeping the library's old version");
            var copy = Path.Combine(_settings.WorkDir, $"replaced-{replaced.Count}{Path.GetExtension(path)}");
            await CopyCheckedAsync(path, copy, "The transcode folder is full. This file will carry on once there's space.", ct);
            replaced.Add(new ReplacedFile(path, seen, copy));
        }

        return replaced;
    }

    private async Task PlaceAsync(PendingSwap swap, CancellationToken ct)
    {
        // Getting here took a while, so make sure the library is still as it was.
        if (swap.Replaced.Any(x => !x.Seen.Matches(x.Path)))
        {
            File.Delete(swap.Partial);
            throw new FileFailedException("the library's version changed while this was being worked on");
        }

        if (IsListed(swap.Destination) && swap.Replaced.All(x => x.Path != swap.Destination))
        {
            File.Delete(swap.Partial);
            throw new FileFailedException($"the library has another {Path.GetFileName(swap.Destination)}, which appeared while this was being worked on");
        }

        WriteAtomically(SwapFile, JsonSerializer.Serialize(swap, StateJson.Default.PendingSwap));
        await MoveWhenFreeAsync(swap, ct);

        // From here on it has to run to the end, so a shutdown request doesn't interrupt it.
        FinishSwap(swap);
    }

    // Windows doesn't let anyone replace a file that's being played. Hours of work may have gone into the new one, so wait for
    // the film to end.
    private async Task MoveWhenFreeAsync(PendingSwap swap, CancellationToken ct)
    {
        for (var minute = 0; ; minute++)
        {
            try
            {
                File.Move(swap.Partial, swap.Destination, overwrite: true);
                status.Waiting(null);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                && minute < 240 && File.Exists(swap.Partial) && File.Exists(swap.Destination))
            {
                if (minute == 0)
                {
                    logger.LogWarning("couldn't replace the library's {file}, so it's waiting: {err}", swap.RelativePath, ex.Message);
                    status.Waiting("The library's version of this file is in use. It will be replaced once it's closed.");
                }

                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                if (swap.Replaced.Any(x => !x.Seen.Matches(x.Path)))
                {
                    throw new IOException("the library's version changed while waiting to replace it");
                }
            }
            catch
            {
                status.Waiting(null);
                throw;
            }
        }
    }

    /// <summary>Completes or undoes a swap that was interrupted, by a restart or by losing the connection to the library.</summary>
    public async Task RecoverAsync(CancellationToken ct)
    {
        if (!File.Exists(SwapFile))
        {
            return;
        }

        var swap = JsonSerializer.Deserialize(await File.ReadAllTextAsync(SwapFile, ct), StateJson.Default.PendingSwap)!;
        if (!Directory.Exists(Path.GetDirectoryName(swap.Destination)))
        {
            throw new IOException("the library can't be reached, so there's no telling how far the last swap got");
        }

        if (!File.Exists(swap.Partial) && File.Exists(swap.Destination) && await HashAsync(swap.Destination, ct) == swap.Hash)
        {
            logger.LogInformation("finishing the swap of {file}, which was interrupted", swap.RelativePath);
            FinishSwap(swap);
        }
        else
        {
            logger.LogInformation("{file} was interrupted before its swap, so it will start again", swap.RelativePath);
            File.Delete(swap.Partial);
            File.Delete(SwapFile);
        }
    }

    private void FinishSwap(PendingSwap swap)
    {
        foreach (var old in swap.Replaced.Where(x => File.Exists(x.Copy ?? swap.Original)))
        {
            // One with the same name is already gone, as the new file was moved over it. On a Windows drive, film.MKV and
            // film.mkv are the same name too, and deleting one deletes the other.
            if (old.Path != swap.Destination && IsListed(old.Path) && IsListed(swap.Destination) && old.Seen.Matches(old.Path))
            {
                File.Delete(old.Path);
            }

            if (old.Copy is { } copy)
            {
                var relative = Path.GetRelativePath(_settings.MediaDir, old.Path);
                KeepOriginal(copy, Path.ChangeExtension(relative, null) + " (replaced)" + Path.GetExtension(relative));
                logger.LogInformation("replaced the library's {file}, and kept the old one", relative);
            }
        }

        if (File.Exists(swap.Original))
        {
            if (swap.KeepOriginal)
            {
                KeepOriginal(swap.Original, swap.RelativePath);
            }
            else
            {
                File.Delete(swap.Original);
                RemoveEmptyFolders(swap.Original);
            }
        }

        if (swap.Entry is { } entry)
        {
            status.Finish(entry);
        }

        File.Delete(SwapFile);
    }

    /// <summary>Sets a dropped file aside with a note saying why.</summary>
    public void Fail(string dropped, string relative, string reason)
    {
        if (IsSetAside(dropped))
        {
            WriteReason(dropped, reason);
            return;
        }

        var target = Unused(Path.Combine(_settings.FailedDir, relative));
        CreateFolder(Path.GetDirectoryName(target)!);
        File.Move(dropped, target);
        WriteReason(target, reason);
        RemoveEmptyFolders(dropped);
    }

    /// <summary>Leaves a note about a library file, which itself stays where it is.</summary>
    public void FailInLibrary(string relative, string reason) => WriteReason(SetAside(relative), reason);

    /// <summary>Whether the note is still there. Deleting it is how to ask for another try.</summary>
    public bool HasFailureNote(string relative) => File.Exists(ReasonFile(SetAside(relative)));

    /// <summary>Where a dropped file is after it failed.</summary>
    public string SetAside(string relative) => Path.Combine(_settings.FailedDir, relative);

    private bool IsSetAside(string path) => path.StartsWith(_settings.FailedDir + "/", StringComparison.Ordinal);

    /// <summary>Takes the note away once the file has been dealt with after all.</summary>
    public void RemoveFailureNote(string relative)
    {
        var note = ReasonFile(SetAside(relative));
        if (File.Exists(note))
        {
            File.Delete(note);
            RemoveEmptyFolders(note);
        }
    }

    private static string ReasonFile(string path) => path + ".reason.txt";

    private static void WriteReason(string path, string reason)
    {
        CreateFolder(Path.GetDirectoryName(path)!);
        File.WriteAllText(ReasonFile(path), reason + "\n");
        OpenUp(ReasonFile(path));
    }

    /// <summary>Copies a library file into the work folder, so the swap has an original to keep.</summary>
    public async Task<string> CopyOutAsync(string relative, CancellationToken ct)
    {
        status.Stage("Copying from the library");
        var target = Path.Combine(_settings.WorkDir, "original" + Path.GetExtension(relative));
        await CopyAsync(InLibrary(relative), target, ct);
        SetModified(target, File.GetLastWriteTimeUtc(InLibrary(relative)));
        return target;
    }

    // The drop folder and the library are separate mounts, so this can't be a simple rename. Copying next to the
    // destination first means the library only ever sees a complete file. Media scanners skip names starting with a dot.
    private async Task<(string Partial, string Hash)> CopyInAsync(string source, string destination, CancellationToken ct)
    {
        status.Stage("Moving to the library");
        var folder = Path.GetDirectoryName(destination)!;
        CreateFolder(folder);
        var partial = PartialPath(destination);
        var hash = await CopyCheckedAsync(source, partial, "The library is full. This file will be moved once there's space.", ct);
        OpenUp(partial);
        return (partial, hash);
    }

    private static string PartialPath(string destination) =>
        Path.Combine(Path.GetDirectoryName(destination)!, $".{Path.GetFileName(destination)}{PartialSuffix}");

    private async Task<string> CopyCheckedAsync(string source, string destination, string whenFull, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var hash = await CopyAsync(source, destination, ct);
                if (await HashAsync(destination, ct) != hash)
                {
                    throw new IOException($"{Path.GetFileName(source)} didn't copy correctly");
                }

                return hash;
            }
            catch (IOException ex) when (IsOutOfSpace(ex))
            {
                // Hours of work may have gone into this file, so hold on to it until there's room.
                File.Delete(destination);
                status.Waiting(whenFull);
                logger.LogWarning("no space to copy {file}, so it's waiting", source);
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                status.Waiting(null);
            }
            catch
            {
                File.Delete(destination);
                throw;
            }
        }
    }

    private async Task<string> CopyAsync(string source, string destination, CancellationToken ct)
    {
        await using var input = OpenRead(source);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read, 0, useAsync: false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await ReadAllAsync(input, async block =>
        {
            hash.AppendData(block.Span);
            await output.WriteAsync(block, ct);
        }, ct);
        output.Flush(flushToDisk: true);

        // Otherwise reading it back to check would only read this computer's memory, not what the disk or server has.
        _ = Advise(output.SafeFileHandle, 0, 0, ForgetCached);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private const int ForgetCached = 4; // POSIX_FADV_DONTNEED

    [LibraryImport("libc", EntryPoint = "posix_fadvise")]
    private static partial int Advise(SafeFileHandle file, long offset, long length, int advice);

    private async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var input = OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await ReadAllAsync(input, block => { hash.AppendData(block.Span); return Task.CompletedTask; }, ct);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private async Task ReadAllAsync(FileStream input, Func<ReadOnlyMemory<byte>, Task> onBlock, CancellationToken ct)
    {
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await pauser.WaitAsync(ct);
            await onBlock(buffer.AsMemory(0, read));
            done += read;
            status.Progress((double)done / Math.Max(1, input.Length));
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.SequentialScan);

    private static bool IsOutOfSpace(IOException ex) => (ex.HResult & 0xFFFF) == 28; // ENOSPC

    private void KeepOriginal(string original, string relative)
    {
        var target = Unused(Path.Combine(_settings.DoneDir, relative));
        CreateFolder(Path.GetDirectoryName(target)!);
        File.Move(original, target);
        RemoveEmptyFolders(original);

        var kept = ReadKept();
        kept[Path.GetRelativePath(_settings.DoneDir, target)] = DateTimeOffset.UtcNow;
        PruneOriginals(kept);
    }

    /// <summary>Deletes the oldest originals until the rest fit the limit. Returns how much is left.</summary>
    public long PruneOriginals() => PruneOriginals(ReadKept());

    /// <summary>Whether another original fits without deleting any. One that's over the limit by itself always does.</summary>
    public bool HasRoomToKeep(long bytes) => PruneOriginals() is var kept && (kept == 0 || kept + bytes <= _settings.KeepOriginalsBytes);

    private long PruneOriginals(Dictionary<string, DateTimeOffset> kept)
    {
        var files = Directory.Exists(_settings.DoneDir)
            ? Directory.EnumerateFiles(_settings.DoneDir, "*", SearchOption.AllDirectories).ToList()
            : [];
        var names = files.Select(x => Path.GetRelativePath(_settings.DoneDir, x)).ToHashSet();

        foreach (var gone in kept.Keys.Except(names).ToList())
        {
            kept.Remove(gone);
        }

        // Anything put there by hand counts from when it was first seen.
        foreach (var name in names)
        {
            kept.TryAdd(name, DateTimeOffset.UtcNow);
        }

        var total = files.Sum(x => new FileInfo(x).Length);
        foreach (var (name, _) in kept.OrderBy(x => x.Value).ToList())
        {
            if (_settings.PauseWhenFull || total <= _settings.KeepOriginalsBytes)
            {
                break;
            }

            var path = Path.Combine(_settings.DoneDir, name);
            total -= new FileInfo(path).Length;
            File.Delete(path);
            RemoveEmptyFolders(path);
            kept.Remove(name);
            logger.LogInformation("deleted the original of {file} to stay under the limit", name);
        }

        WriteAtomically(KeptFile, JsonSerializer.Serialize(kept, StateJson.Default.DictionaryStringDateTimeOffset));
        status.KeptOriginals(total);
        return total;
    }

    private Dictionary<string, DateTimeOffset> ReadKept() => File.Exists(KeptFile)
        ? JsonSerializer.Deserialize(File.ReadAllText(KeptFile), StateJson.Default.DictionaryStringDateTimeOffset) ?? []
        : [];

    public void ClearWork()
    {
        if (Directory.Exists(_settings.WorkDir))
        {
            Directory.Delete(_settings.WorkDir, recursive: true);
        }

        CreateFolder(_settings.WorkDir);
    }

    public bool HasRoomFor(long bytes) =>
        new DriveInfo(_settings.TranscodeDir).AvailableFreeSpace > bytes + _settings.MinFreeBytes
        && new DriveInfo(_settings.MediaDir).AvailableFreeSpace > bytes + _settings.MinFreeBytes;

    // Removes folders left empty, but not the first level, so TV and Movies stay put for the next drop.
    private void RemoveEmptyFolders(string file)
    {
        var folder = Path.GetDirectoryName(file)!;
        while (Path.GetRelativePath(_settings.TranscodeDir, folder) is var relative && relative.Contains('/')
            && !relative.StartsWith("..", StringComparison.Ordinal)
            && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
            folder = Path.GetDirectoryName(folder)!;
        }
    }

    private static string Unused(string path)
    {
        var candidate = path;
        for (var i = 2; File.Exists(candidate); i++)
        {
            candidate = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
        }

        return candidate;
    }

    // Writable by all, so whoever put a file in can also manage what comes out.
    public static void CreateFolder(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        CreateFolder(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(path);
        TryTo(() => File.SetUnixFileMode(path, (UnixFileMode)0b111_111_111));
    }

    private static void OpenUp(string path) => TryTo(() => File.SetUnixFileMode(path, (UnixFileMode)0b110_110_110));

    private static void SetModified(string path, DateTime time) => TryTo(() => File.SetLastWriteTimeUtc(path, time));

    // Windows drives and some network shares refuse to change permissions and dates. Neither is worth failing a file for.
    private static void TryTo(Action change)
    {
        try
        {
            change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Whether the folder has a file with exactly this name. <see cref="File.Exists"/> also finds film.MKV for film.mkv if the
    /// drive ignores case.
    /// </summary>
    private static bool IsListed(string path) => Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Contains(path);

    public static void WriteAtomically(string path, string text)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
