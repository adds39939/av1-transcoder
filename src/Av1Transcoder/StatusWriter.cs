using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <summary>Keeps the status folder up to date. The web UI and its metrics come from here.</summary>
sealed class StatusWriter(IOptions<Settings> options, Pauser pauser, ILogger<StatusWriter> logger) : BackgroundService
{
    private readonly Settings _settings = options.Value;
    private readonly Lock _lock = new();
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private TranscoderStatus _status = new()
    {
        KeepOriginalsLimitBytes = options.Value.KeepOriginalsBytes, StopsAtLimit = options.Value.PauseWhenFull
    };
    private TimeSpan _stageStarted;
    private string? _notice;

    private string HistoryFile => Path.Combine(_settings.StatusDir, StatusFiles.History);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        LoadTotals();
        return base.StartAsync(cancellationToken);
    }

    private void LoadTotals()
    {
        if (!File.Exists(HistoryFile))
        {
            return;
        }

        var totals = new Totals();
        foreach (var line in File.ReadLines(HistoryFile))
        {
            // A crash can leave half a line at the end.
            try
            {
                totals = totals.Add(JsonSerializer.Deserialize(line, StatusJson.Default.HistoryEntry)!);
            }
            catch (JsonException)
            {
                logger.LogWarning("skipped an unreadable line in the history: {line}", line);
            }
        }

        Update(x => x with { Totals = totals });
    }

    public void Begin(string path, bool fromLibrary, long bytes) => Update(x =>
    {
        _stageStarted = pauser.Active;
        return x with
        {
            Current = new CurrentJob
            {
                Path = path, FromLibrary = fromLibrary, SourceBytes = bytes, StartedAt = DateTimeOffset.UtcNow, Stage = "Reading"
            }
        };
    });

    public void Describe(string format, int crf) => UpdateCurrent(x => x with { Format = format, Crf = crf });

    public void Stage(string stage) => UpdateCurrent(x =>
    {
        _stageStarted = pauser.Active;
        return x with { Stage = stage, Progress = null, Fps = null, SecondsLeft = null };
    });

    public void Progress(double progress, int? frames = null) => UpdateCurrent(x =>
    {
        progress = Math.Clamp(progress, 0, 1);
        var elapsed = (pauser.Active - _stageStarted).TotalSeconds;
        return x with
        {
            Progress = progress,
            Fps = frames > 0 && elapsed > 1 ? Math.Round(frames.Value / elapsed, 1) : null,
            SecondsLeft = progress > 0.005 && elapsed > 5 ? elapsed / progress * (1 - progress) : null
        };
    });

    public void End() => Update(x => x with { Current = null });

    public void Waiting(string? reason) => Update(x => x with { Waiting = reason });

    /// <summary>A problem that lasts until the next start. Shown above the queue's own warnings.</summary>
    public void Notice(string text) => Update(x =>
    {
        _notice = text;
        return x with { Warnings = [text, .. x.Warnings] };
    });

    public void KeptOriginals(long bytes) => Update(x => x with { KeptOriginalsBytes = bytes });

    public void Queue(IReadOnlyList<QueueItem> items, IReadOnlyList<string> warnings) => Update(x => x with
    {
        Queue = [.. items.Take(100)],
        QueueCount = items.Count,
        QueueBytes = items.Sum(i => i.Bytes),
        Warnings = _notice is null ? warnings : [_notice, .. warnings]
    });

    public void Finish(HistoryEntry entry)
    {
        lock (_lock)
        {
            File.AppendAllText(HistoryFile, JsonSerializer.Serialize(entry, StatusJson.Default.HistoryEntry) + "\n");
            _status = _status with { Totals = _status.Totals.Add(entry) };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            TranscoderStatus status;
            lock (_lock)
            {
                status = _status with { UpdatedAt = DateTimeOffset.UtcNow, StartedAt = _started, Pause = pauser.Mode };
            }

            try
            {
                var path = Path.Combine(_settings.StatusDir, StatusFiles.Status);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(status, StatusJson.Default.TranscoderStatus));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (IOException ex)
            {
                logger.LogWarning("couldn't write the status file: {err}", ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void UpdateCurrent(Func<CurrentJob, CurrentJob> change) =>
        Update(x => x.Current is { } current ? x with { Current = change(current) } : x);

    private void Update(Func<TranscoderStatus, TranscoderStatus> change)
    {
        lock (_lock)
        {
            _status = change(_status);
        }
    }
}
