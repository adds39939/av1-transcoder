using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Av1Transcoder;

// How the transcoder and its web UI talk to each other. Both compile this file. The transcoder writes the status folder,
// and the UI only reads it, apart from the control folder inside, which is for asking the transcoder to do something.

public static class StatusFiles
{
    public const string Status = "status.json";
    public const string History = "history.jsonl";
    public const string ControlFolder = "control";
}

public enum PauseMode
{
    None,
    /// <summary>Finish the current file, then stop.</summary>
    AfterFile,
    /// <summary>Stop at once, in the middle of a file if need be.</summary>
    Now
}

/// <summary>The file that asks for a pause. Without it, the transcoder runs.</summary>
public static class PauseFile
{
    private const string Name = "pause";

    public static PauseMode Read(string folder)
    {
        var path = Path.Combine(folder, Name);
        return !File.Exists(path) ? PauseMode.None
            : Enum.TryParse<PauseMode>(File.ReadAllText(path), out var mode) ? mode
            : PauseMode.Now;
    }

    public static void Write(string folder, PauseMode mode)
    {
        var path = Path.Combine(folder, Name);
        if (mode == PauseMode.None)
        {
            File.Delete(path);
            return;
        }

        File.WriteAllText(path + ".tmp", mode.ToString());
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>
/// Files that each ask for one damaged video to be converted anyway. They stay until the transcoder is done with it, so a
/// restart doesn't forget them.
/// </summary>
/// <param name="Path">As it is in the history.</param>
public sealed record DamagedRequest(string Path, bool FromLibrary)
{
    private const string Prefix = "damaged-";

    public static bool Exists(string folder, string path) => File.Exists(FileFor(folder, path));

    public static string[] List(string folder) =>
        Directory.Exists(folder) ? [.. Directory.GetFiles(folder, Prefix + "*").Where(x => !x.EndsWith(".tmp", StringComparison.Ordinal))] : [];

    /// <summary>Null if it isn't a proper request.</summary>
    public static DamagedRequest? Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(file), StatusJson.Default.DamagedRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Write(string folder)
    {
        var file = FileFor(folder, Path);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(this, StatusJson.Default.DamagedRequest));
        File.Move(file + ".tmp", file, overwrite: true);
    }

    public static void Delete(string folder, string path) => File.Delete(FileFor(folder, path));

    // Paths can be longer than a file name is allowed to be.
    private static string FileFor(string folder, string path) =>
        System.IO.Path.Combine(folder, Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32]);
}

public static class Results
{
    public const string Converted = "converted";
    public const string Moved = "moved";
    public const string Failed = "failed";
}

public sealed record TranscoderStatus
{
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    public PauseMode Pause { get; init; }

    /// <summary>Stopped by a pause, rather than still finishing the file it was on.</summary>
    [JsonIgnore]
    public bool IsPaused => Pause == PauseMode.Now || (Pause == PauseMode.AfterFile && Current is null);

    /// <summary>Why nothing is moving, when that isn't simply an empty queue or a pause.</summary>
    public string? Waiting { get; init; }

    /// <summary>Problems that need a person, such as a bad line in library.txt.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public CurrentJob? Current { get; init; }

    /// <summary>The next files up. Can be shorter than <see cref="QueueCount"/>.</summary>
    public IReadOnlyList<QueueItem> Queue { get; init; } = [];
    public int QueueCount { get; init; }
    public long QueueBytes { get; init; }

    public Totals Totals { get; init; } = new();
    public long KeptOriginalsBytes { get; init; }
    public long KeepOriginalsLimitBytes { get; init; }

    /// <summary>At the limit it stops until someone clears the originals, instead of deleting the oldest.</summary>
    public bool StopsAtLimit { get; init; }
}

public sealed record CurrentJob
{
    public required string Path { get; init; }
    public bool FromLibrary { get; init; }
    public required string Stage { get; init; }
    public string? Format { get; init; }
    public int? Crf { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public long SourceBytes { get; init; }

    /// <summary>Progress through the current stage, 0 to 1.</summary>
    public double? Progress { get; init; }
    public double? Fps { get; init; }
    public double? SecondsLeft { get; init; }
}

public sealed record QueueItem
{
    public required string Path { get; init; }
    public long Bytes { get; init; }
    public bool FromLibrary { get; init; }

    /// <summary>False while the file is still being copied in.</summary>
    public bool Ready { get; init; }
}

public sealed record Totals
{
    public int Converted { get; init; }
    public int Moved { get; init; }
    public int Failed { get; init; }

    /// <summary>Sizes before and after, of converted files only.</summary>
    public long SourceBytes { get; init; }
    public long OutputBytes { get; init; }

    public Totals Add(HistoryEntry entry) => entry.Result switch
    {
        Results.Converted => this with
        {
            Converted = Converted + 1,
            SourceBytes = SourceBytes + entry.SourceBytes,
            OutputBytes = OutputBytes + (entry.OutputBytes ?? 0)
        },
        Results.Moved => this with { Moved = Moved + 1 },
        _ => this with { Failed = Failed + 1 }
    };
}

public sealed record HistoryEntry
{
    public DateTimeOffset FinishedAt { get; init; }
    public required string Path { get; init; }
    public bool FromLibrary { get; init; }
    public required string Result { get; init; }
    public string? Reason { get; init; }
    public string? Format { get; init; }
    public int? Crf { get; init; }
    public long SourceBytes { get; init; }
    public long? OutputBytes { get; init; }
    public double Seconds { get; init; }
    public double? Fps { get; init; }

    /// <summary>What the reason starts with when parts of the original can't be read.</summary>
    public const string DamagedReason = "is damaged";

    /// <summary>Failed because of damage, so it can still be converted by leaving that in.</summary>
    [JsonIgnore]
    public bool IsDamaged => Result == Results.Failed && Reason?.StartsWith(DamagedReason, StringComparison.Ordinal) == true;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TranscoderStatus))]
[JsonSerializable(typeof(HistoryEntry))]
[JsonSerializable(typeof(DamagedRequest))]
public partial class StatusJson : JsonSerializerContext;
