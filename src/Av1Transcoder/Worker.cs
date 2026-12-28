using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <summary>Takes one file at a time through to the library.</summary>
sealed class Worker(
    IOptions<Settings> options, StatusWriter status, Pauser pauser, WorkQueue queue, Files files, EncoderChoice encoder, Converter converter,
    Checker checker, ILogger<Worker> logger) : BackgroundService
{
    private readonly Settings _settings = options.Value;
    private readonly HashSet<string> _crashed = [];
    private bool _full;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Docker quietly mounts an empty folder in place of a network share that isn't connected yet.
        if (!Directory.EnumerateFileSystemEntries(_settings.MediaDir).Any())
        {
            throw new InvalidOperationException($"the library at {_settings.MediaDir} is empty, so it probably isn't mounted. A new library needs at least one folder in it, such as Movies");
        }

        await files.RecoverAsync(cancellationToken);
        files.ClearWork();
        files.PruneOriginals();
        await encoder.ChooseAsync(cancellationToken);

        logger.LogInformation("av1-transcoder starting, encoder: {encoder}, CRF: {high} high, {standard} standard, preset: {preset}, keeping {limit} GB of originals",
            encoder.OnGpu ? "GPU" : "CPU", encoder.CrfHigh, encoder.CrfStandard, _settings.Preset, _settings.KeepOriginalsGb);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            if (pauser.Mode != PauseMode.None || queue.Take() is not { } item)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                continue;
            }

            if (_settings.PauseWhenFull && Files.IsVideo(item.FullPath) && !files.HasRoomToKeep(item.Bytes))
            {
                queue.Postpone(item, TimeSpan.Zero);
                Stop();
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                continue;
            }

            CarryOn();
            try
            {
                await ProcessAsync(item, stoppingToken);
                queue.Done(item);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OutOfSpaceException)
            {
                logger.LogWarning("not enough free space for {file}, will try again in 5 minutes", item.Relative);
                status.End();
                status.Waiting("There isn't enough free space to convert the next file.");
                queue.Postpone(item, TimeSpan.Zero);
                files.ClearWork();
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                status.Waiting(null);
            }
            catch (ToolCrashedException ex)
            {
                logger.LogWarning("starting {file} again, because {err}", item.Relative, ex.Message);
                queue.Postpone(item, TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(item.FullPath))
            {
                logger.LogInformation("{file} was taken away before it was finished", item.Relative);
                queue.Done(item);
            }
            catch (Exception ex)
            {
                // Not the file's fault as far as anyone can tell, so leave it where it is.
                logger.LogError(ex, "something went wrong with {file}, will try it again in 10 minutes", item.Relative);
                queue.Postpone(item, TimeSpan.FromMinutes(10));
            }
            finally
            {
                status.End();
                if (!stoppingToken.IsCancellationRequested)
                {
                    await TidyUpAsync(stoppingToken);
                }
            }
        }
    }

    // Between batches, when the originals have reached their limit.
    private void Stop()
    {
        if (!_full)
        {
            _full = true;
            status.Waiting("This batch is done. Watch some of the converted files, then delete the originals in _done to start the next.");
            logger.LogInformation("finished a batch, as there are {limit} GB of originals to check", _settings.KeepOriginalsGb);
        }
    }

    private void CarryOn()
    {
        if (_full)
        {
            _full = false;
            status.Waiting(null);
            logger.LogInformation("starting the next batch");
        }
    }

    // A swap that lost its connection halfway has to be settled before clearing the work folder, which can hold the only
    // copy of the original.
    private async Task TidyUpAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await files.RecoverAsync(ct);
                files.ClearWork();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("couldn't finish up after the last file, will try again in a minute: {err}", ex.Message);
                status.Waiting($"The last file can't be finished yet: {ex.Message}");
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                status.Waiting(null);
            }
        }
    }

    private async Task ProcessAsync(WorkItem item, CancellationToken ct)
    {
        status.Begin(item.Relative, item.FromLibrary, item.Bytes);
        var started = pauser.Active;
        var seen = Snapshot.Of(item.FullPath);
        MediaInfo? media = null;
        int? crf = null;

        HistoryEntry Entry(string result, string? reason = null) => new()
        {
            Path = item.Relative,
            FromLibrary = item.FromLibrary,
            Result = result,
            Reason = reason,
            Format = media?.Format,
            Crf = result == Results.Converted ? crf : null,
            SourceBytes = seen.Bytes,
            FinishedAt = DateTimeOffset.UtcNow,
            Seconds = (pauser.Active - started).TotalSeconds
        };

        try
        {
            if (!Files.IsVideo(item.FullPath))
            {
                await files.MoveInAsync(item.FullPath, item.Relative, null, ct);
                logger.LogInformation("moved {file}", item.Relative);
                return;
            }

            if (!item.FromLibrary)
            {
                files.RequireLibraryFolder(item.Relative);
            }
            else
            {
                files.RequireWritableFolder(item.Relative);
            }

            status.Stage("Reading");
            media = await MediaInfo.ReadAsync(item.FullPath, ct);
            crf = Rules.Crf(media, item.Relative, encoder);
            status.Describe(media.Format, crf.Value);
            logger.LogInformation("started {file}: {format}, {size} MB", item.Relative, media.Format, Megabytes(seen.Bytes));

            var keep = Rules.ReasonToKeep(media);
            if (keep is null)
            {
                keep = await converter.EstimateSizeAsync(item.FullPath, media, crf.Value, ct) is { } size
                    ? TooLittleSaved(size, "would only shrink by about")
                    : null;
            }

            if (keep is null)
            {
                // Room for the new file twice, as it's copied into place, and for what's copied out of the library.
                if (!files.HasRoomFor(seen.Bytes * 2 + (item.FromLibrary ? 0 : files.BytesToReplace(item.Relative))))
                {
                    throw new OutOfSpaceException();
                }

                var source = item.FromLibrary ? await files.CopyOutAsync(item.Relative, ct) : item.FullPath;
                if (media.HasEnhancementLayer)
                {
                    media = await converter.ReadEnhancementLayerAsync(source, media, ct);
                }

                var encoded = await converter.ConvertAsync(source, media, crf.Value, item.KeepDamage, ct);
                var bytes = new FileInfo(converter.OutputPath).Length;

                keep = TooLittleSaved((double)bytes / seen.Bytes, "only shrank by");
                if (keep is null)
                {
                    await checker.CheckAsync(converter.OutputPath, source, media, encoded, ct);
                    ThrowIfChanged(item, seen);

                    var entry = Entry(Results.Converted, encoded.Damage is { } damage ? $"the original is damaged: {damage}" : null) with { OutputBytes = bytes, Fps = Math.Round(encoded.Frames / encoded.Seconds, 1) };
                    await files.SwapInAsync(converter.OutputPath, source, item.Relative, item.FromLibrary ? seen : null, entry, ct);
                    if (item.FromLibrary)
                    {
                        queue.Record(Path.ChangeExtension(item.Relative, ".mkv"), Results.Converted);
                    }

                    if (item.KeepDamage)
                    {
                        files.RemoveFailureNote(item.Relative);
                    }

                    logger.LogInformation("converted {file}: {before} MB to {after} MB ({saved}% smaller), CRF {crf}, {fps} fps, {minutes} min",
                        item.Relative, Megabytes(seen.Bytes), Megabytes(bytes), Math.Round(100 - 100.0 * bytes / seen.Bytes),
                        crf, entry.Fps, Math.Round(entry.Seconds / 60, 1));
                    return;
                }
            }

            // Someone is waiting to hear about this one.
            if (item is { FromLibrary: true, KeepDamage: true })
            {
                throw new FileFailedException(keep);
            }

            if (item.FromLibrary)
            {
                queue.Record(item.Relative, Results.Moved);
                logger.LogInformation("left {file} as it is: {reason}", item.Relative, keep);
                return;
            }

            ThrowIfChanged(item, seen);
            await files.MoveInAsync(item.FullPath, item.Relative, Entry(Results.Moved, keep), ct);
            if (item.KeepDamage)
            {
                files.RemoveFailureNote(item.Relative);
            }

            logger.LogInformation("moved {file} without converting: {reason}", item.Relative, keep);
        }
        catch (ToolCrashedException) when (_crashed.Add(item.FullPath))
        {
            throw;
        }
        catch (Exception ex) when (ex is FileFailedException or ToolCrashedException) // The second crash is down to the file.
        {
            ThrowIfChanged(item, seen);
            if (item.FromLibrary)
            {
                files.FailInLibrary(item.Relative, ex.Message);
                queue.Record(item.Relative, Results.Failed);
            }
            else
            {
                files.Fail(item.FullPath, item.Relative, ex.Message);
            }

            status.Finish(Entry(Results.Failed, ex.Message));
            logger.LogError("failed {file}: {reason}", item.Relative, ex.Message);
        }
    }

    private string? TooLittleSaved(double size, string wording)
    {
        var saved = 100 * (1 - size);
        return saved >= _settings.MinSavingPercent ? null
            : saved <= 0 ? "wouldn't get any smaller"
            : $"{wording} {saved:0}%";
    }

    private static double Megabytes(long bytes) => Math.Round(bytes / 1e6);

    // Still being written after all, or replaced while it was being worked on. Either way, start again.
    private static void ThrowIfChanged(WorkItem item, Snapshot seen)
    {
        if (!seen.Matches(item.FullPath))
        {
            throw new IOException("the file changed while it was being worked on");
        }
    }
}
