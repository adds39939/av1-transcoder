namespace Av1Transcoder.Ui;

/// <summary>Turns raw values into what the page shows.</summary>
public static class Format
{
    // Decimal units, the same as KEEP_ORIGINALS_GB and what file managers show.
    public static string Bytes(long bytes) => Math.Abs(bytes) switch
    {
        >= 1_000_000_000_000 => $"{bytes / 1e12:0.00} TB",
        >= 10_000_000_000 => $"{bytes / 1e9:0} GB",
        >= 1_000_000_000 => $"{bytes / 1e9:0.0} GB",
        >= 1_000_000 => $"{bytes / 1e6:0} MB",
        0 => "0 GB",
        _ => $"{bytes / 1e3:0} KB"
    };

    public static string Duration(double seconds) => TimeSpan.FromSeconds(seconds) switch
    {
        { TotalDays: >= 1 } x => $"{(int)x.TotalDays} d {x.Hours} h",
        { TotalHours: >= 1 } x => $"{(int)x.TotalHours} h {x.Minutes} min",
        { TotalMinutes: >= 1 } x => $"{Math.Round(x.TotalMinutes)} min",
        var x => $"{(int)x.TotalSeconds} s"
    };

    public static string Ago(DateTimeOffset time)
    {
        var elapsed = DateTimeOffset.UtcNow - time;
        return elapsed.TotalSeconds < 60 ? "just now" : $"{Duration(elapsed.TotalSeconds)} ago";
    }

    public static string Time(DateTimeOffset time) => time.ToLocalTime().ToString("d MMM HH:mm");

    public static string Name(string path) => Path.GetFileName(path);

    public static string Folder(string path) => Path.GetDirectoryName(path) ?? "";

    public static string Result(HistoryEntry entry) => entry switch
    {
        { Result: Results.Converted, OutputBytes: { } after, SourceBytes: > 0 } => $"Converted, {100 - 100.0 * after / entry.SourceBytes:0}% smaller",
        { Result: Results.Converted } => "Converted",
        { Result: Results.Moved } => "Moved unconverted",
        _ => "Failed"
    };

    public static string Sentence(string? text) => string.IsNullOrEmpty(text) ? "" : char.ToUpperInvariant(text[0]) + text[1..];
}
