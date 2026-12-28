using System.Text.Json;

namespace Av1Transcoder.Ui;

/// <param name="Status">Null until the transcoder has written its first update.</param>
/// <param name="History">Newest first.</param>
public sealed record Snapshot(TranscoderStatus? Status, IReadOnlyList<HistoryEntry> History)
{
    // The transcoder writes every 2 seconds whether or not it's busy.
    public bool IsRunning => Status is not null && DateTimeOffset.UtcNow - Status.UpdatedAt < TimeSpan.FromSeconds(30);
}

/// <summary>Follows the transcoder's status folder, once for everyone who has the page open.</summary>
public sealed class StatusReader(IConfiguration configuration, ILogger<StatusReader> logger) : BackgroundService
{
    private readonly string _folder = configuration["STATUS_DIR"] ?? "/status";
    private long _historyBytes = -1;

    public Snapshot Current { get; private set; } = new(null, []);

    public event Action? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                Current = new Snapshot(ReadStatus() ?? Current.Status, ReadHistory() ?? Current.History);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning("couldn't read the transcoder's status: {err}", ex.Message);
            }

            // Even without news, the page has to notice when updates stop coming.
            Changed?.Invoke();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private TranscoderStatus? ReadStatus()
    {
        var path = Path.Combine(_folder, StatusFiles.Status);
        return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), StatusJson.Default.TranscoderStatus) : null;
    }

    // Null if nothing has been added since last time.
    private List<HistoryEntry>? ReadHistory()
    {
        var file = new FileInfo(Path.Combine(_folder, StatusFiles.History));
        if (!file.Exists || file.Length == _historyBytes)
        {
            return null;
        }

        var entries = new List<HistoryEntry>();
        foreach (var line in File.ReadLines(file.FullName))
        {
            try
            {
                entries.Add(JsonSerializer.Deserialize(line, StatusJson.Default.HistoryEntry)!);
            }
            catch (JsonException)
            {
                // Half a line, either still being written or left by a crash.
            }
        }

        _historyBytes = file.Length;
        entries.Reverse();
        return entries;
    }
}
