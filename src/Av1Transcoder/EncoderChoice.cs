using System.ComponentModel;
using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <summary>
/// Which encoder is in use. A graphics card is tried out first, because many can't encode AV1, and a container can't always
/// reach the ones that can. Then the CPU does the work instead.
/// </summary>
sealed class EncoderChoice(IOptions<Settings> options, StatusWriter status, ILogger<EncoderChoice> logger)
{
    private readonly Settings _settings = options.Value;

    public bool OnGpu { get; private set; }

    // The two encoders use different scales. These give about the same quality on both.
    public int CrfHigh => Quality(_settings.CrfHigh, gpu: 30, cpu: 20);
    public int CrfStandard => Quality(_settings.CrfStandard, gpu: 34, cpu: 26);

    // A setting is on the scale of the encoder that was asked for, so it means nothing to the other one.
    private int Quality(int? setting, int gpu, int cpu) =>
        OnGpu == (_settings.Encoder == Encoder.Gpu) && setting is { } value ? value : OnGpu ? gpu : cpu;

    /// <summary>Has to run before the first file. Needs the work folder.</summary>
    public async Task ChooseAsync(CancellationToken ct)
    {
        if (_settings.Encoder != Encoder.Gpu)
        {
            return;
        }

        var problem = await TryGpuAsync(ct);
        OnGpu = problem is null;
        if (problem is not null)
        {
            logger.LogWarning("using the CPU instead, as the graphics card can't be used: {problem}", problem);
            status.Notice("The graphics card can't be used, so files are converted on the CPU, which is much slower. "
                + $"AV1 needs an Nvidia RTX 40 series or newer. What went wrong: {problem}");
        }
    }

    // Decodes and encodes a second of video, which needs all the same parts of the driver as a real file.
    private async Task<string?> TryGpuAsync(CancellationToken ct)
    {
        var (sample, encoded) = (Path.Combine(_settings.WorkDir, "test.mkv"), Path.Combine(_settings.WorkDir, "test.ivf"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var made = await Tools.RunAsync(
                ["ffmpeg", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=24:duration=1",
                    "-pix_fmt", "yuv420p10le", "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error", sample], limit.Token);
            var result = made.ExitCode != 0 ? made : await Tools.RunAsync(
                ["nvencc", .. Nvenc.FromFile(sample), "--codec", "av1", "--output-depth", "10", "--log-level", "warn", "--output", encoded], limit.Token);
            return result.ExitCode != 0 ? result.LastMessages
                : new FileInfo(encoded) is { Exists: true, Length: > 0 } ? null
                : "it didn't produce any video";
        }
        catch (Win32Exception)
        {
            return "this image was built without the encoder for it";
        }
        catch (ToolCrashedException ex)
        {
            return ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "it didn't respond";
        }
    }
}
