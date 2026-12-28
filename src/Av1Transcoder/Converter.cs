using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <param name="Times">When each frame is shown.</param>
/// <param name="Start">The time in the original that became zero. The other times count from here.</param>
/// <param name="Damage">What's wrong with the original, if that was left in.</param>
sealed record Encoded(IReadOnlyList<double> Times, double Start, double Seconds, string? TrackHashes, string? Damage)
{
    public int Frames => Times.Count;
    public double FirstFrame => Times[0];
    public double LastFrame => Times[^1];
}

/// <summary>HDR metadata taken out of the original, for the encoder to put back. Null where there isn't any.</summary>
sealed record MetadataFiles(string? Hdr10Plus, string? DolbyVision, int DolbyVisionFrames);

/// <summary>Runs the encoders. Everything it writes goes in the work folder.</summary>
sealed partial class Converter(
    IOptions<Settings> options, EncoderChoice encoder, StatusWriter status, Pauser pauser, ILogger<Converter> logger)
{
    // SVT-AV1-HDR is tuned to keep far more grain than SVT-AV1, which makes files about four times larger at the
    // same CRF. These put its settings back to SVT-AV1's, so a CRF means the same thing whichever encoder runs.
    private static readonly string[] StandardTuning =
    [
        "--tune", "1", "--enable-variance-boost", "0", "--ac-bias", "0", "--sharpness", "0", "--tf-strength", "3",
        "--kf-tf-strength", "3", "--noise-norm-strength", "0", "--enable-qm", "0", "--keyint", "5s"
    ];

    // {ti} would be the time in seconds, but only to six digits, which is too coarse after a few minutes.
    private const string FrameTimeFormat = "{ptsi} {tbi}";

    private readonly Settings _settings = options.Value;

    // When the frames of a damaged file are shown, without the garbled ones.
    private List<double> _readable = [];

    private string Work(string name) => Path.Combine(_settings.WorkDir, name);
    public string OutputPath => Work("output.mkv");
    private string FrameTimes => Work("frames.txt");
    private string DamageFilter => Work("damage.filter");
    private string SourceHashes => Work("source.hashes");
    private string Mp4Subtitles => Work("subtitles.mkv");
    private string LayerMetadata => Work("layers.rpu");
    private string BareVideo => Work("video.ivf");

    /// <summary>The encoder writes bare video. Otherwise ffmpeg does the encoding and writes a Matroska file.</summary>
    private bool WritesBareVideo(MediaInfo media) => encoder.OnGpu || media.NeedsMetadataFiles;

    /// <summary>
    /// Encodes three short pieces and works out how big the whole file would be, as a fraction of its size now.
    /// Null if the file is too short to be worth sampling, or can't be sampled.
    /// </summary>
    public async Task<double?> EstimateSizeAsync(string source, MediaInfo media, int crf, CancellationToken ct)
    {
        if (media.Duration < 180)
        {
            return null;
        }

        status.Stage("Sampling");

        // A file without an index has to be read from the start to reach each piece, which can take minutes.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(20));

        long withAudio = 0, before = 0, after = 0;
        try
        {
            for (var i = 0; i < 3; i++)
            {
                status.Progress(i / 3.0);
                var at = Seconds(media.Duration * (0.2 + 0.3 * i));
                var (all, video, encoded) = (Work("sample-all.mkv"), Work("sample.mkv"), Work("sample-av1.ivf"));

                var cut = await Tools.RunAsync(
                    ["ffmpeg", "-nostdin", "-v", "error", "-y", "-ss", at, "-i", source,
                        "-map", "0:V:0", "-map", "0:a?", "-c", "copy", "-t", "10", all,
                        "-map", "0:V:0", "-c", "copy", "-t", "10", video], limit.Token);
                string[] decode = ["ffmpeg", "-nostdin", "-v", "error", "-y", "-i", video, "-map", "0:V:0", "-fps_mode", "passthrough"];
                var encode = cut.ExitCode != 0 ? cut
                    : encoder.OnGpu ? await Tools.PipeAsync([.. decode, .. RawOptions], Nvenc.Command(Nvenc.FromPipe, media, crf, encoded), limit.Token)
                    : await Tools.RunAsync([.. decode, .. SvtOptions(crf), encoded], limit.Token);

                if (encode.ExitCode != 0)
                {
                    logger.LogWarning("couldn't take a sample, so converting without one: {err}", encode.LastMessages);
                    return null;
                }

                withAudio += new FileInfo(all).Length;
                before += new FileInfo(video).Length;
                after += new FileInfo(encoded).Length;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("sampling took too long, so converting without it");
            return null;
        }

        var videoShare = Math.Min(1, (double)before / withAudio);
        return 1 - videoShare + videoShare * after / before;
    }

    /// <summary>
    /// Works out whether a profile 7 file has a full enhancement layer, which holds picture detail, or an empty one.
    /// Reads the whole file, because a disc can mix the two.
    /// </summary>
    public async Task<MediaInfo> ReadEnhancementLayerAsync(string source, MediaInfo media, CancellationToken ct)
    {
        status.Stage("Checking Dolby Vision");
        var (summary, _) = await ExtractDolbyVisionAsync(source, media, LayerMetadata, convert: false, ct);
        if (!summary.Contains("FEL", StringComparison.Ordinal))
        {
            return summary.Contains("MEL", StringComparison.Ordinal)
                ? media
                : throw new FileFailedException("couldn't tell which kind of Dolby Vision enhancement layer it has");
        }

        media = media with { HasFullEnhancementLayer = true };

        // The HDR10 values describe the base layer. Dolby Vision's describe the full picture, which can be brighter.
        if (media.Light is { } light && FullPictureLight().Match(summary) is { Success: true } full)
        {
            int Nits(int group) => (int)Math.Ceiling(double.Parse(full.Groups[group].Value, CultureInfo.InvariantCulture));
            media = media with { Light = new LightLevel(Math.Max(light.Max, Nits(1)), Math.Max(light.Average, Nits(2))) };
        }

        // The brightness of the screen it was made on only needs to change if the picture goes past it.
        if (media.Mastering is { } mastering && media.Light?.Max > mastering.MaxLuminance
            && FullPictureScreen().Match(summary) is { Success: true } screen
            && double.Parse(screen.Groups[1].Value, CultureInfo.InvariantCulture) is var peak && peak > mastering.MaxLuminance)
        {
            media = media with { Mastering = mastering with { MaxLuminance = peak } };
        }

        return media;
    }

    /// <summary>Converts the whole file to <see cref="OutputPath"/>.</summary>
    /// <param name="keepDamage">Leave out what can't be read, instead of giving up on the file.</param>
    public async Task<Encoded> ConvertAsync(string source, MediaInfo media, int crf, bool keepDamage, CancellationToken ct)
    {
        // Both are matched to frames by counting, which goes wrong when some are missing.
        if (keepDamage && (media.Hdr10Plus || media.HasFullEnhancementLayer))
        {
            throw new FileFailedException("can't be converted despite the damage, because its "
                + (media.Hdr10Plus ? "HDR10+ metadata" : "Dolby Vision enhancement layer") + " would no longer line up with the picture");
        }

        var started = pauser.Active;
        if (keepDamage)
        {
            await FindGarbledFramesAsync(source, media, ct);
        }

        var encoded = WritesBareVideo(media)
            ? await EncodeBareVideoAsync(source, media, crf, keepDamage, ct)
            : await EncodeAsync(source, media, crf, keepDamage, ct);
        encoded = encoded with { Seconds = (pauser.Active - started).TotalSeconds };

        status.Stage("Combining tracks");
        await MuxAsync(source, media, ct);
        return encoded;
    }

    private async Task<Encoded> EncodeAsync(string source, MediaInfo media, int crf, bool keepDamage, CancellationToken ct)
    {
        status.Stage("Converting");
        var reader = new FfmpegReader(status, media);
        var result = await Tools.RunAsync(
            ["ffmpeg", .. DecodeOptions(source, media, keepDamage), .. SvtOptions(crf),
                // Without this ffmpeg drops Dolby Vision without saying so.
                "-dolbyvision", media.DolbyVisionProfile is null ? "0" : "1",
                "-map_metadata", "-1", "-map_chapters", "-1", Work("video.mkv"),
                .. TrackOptions(media)],
            ct, reader.Read);

        return Finish(result, reader, media, keepDamage);
    }

    // ffmpeg can't write HDR10+ to AV1 with SVT-AV1, and adding an enhancement layer takes the metadata off the
    // picture. SVT-AV1-HDR can put both back, but only from metadata extracted up front.
    private async Task<MetadataFiles> ExtractMetadataAsync(string source, MediaInfo media, CancellationToken ct)
    {
        if (!media.Hdr10Plus && media.DolbyVisionProfile is null)
        {
            return new MetadataFiles(null, null, 0);
        }

        status.Stage(media.Hdr10Plus ? "Reading HDR10+" : "Reading Dolby Vision");
        var (json, rpu) = (Work("hdr10plus.json"), Work("dolbyvision.rpu"));

        var extractHdr = media.Hdr10Plus
            ? ExtractAsync(source, media, ["hdr10plus_tool", "extract", "-", "-o", json], ct)
            : null;
        var extractDolbyVision = media.DolbyVisionProfile is null
            ? Task.FromResult(("", 0))
            : ExtractDolbyVisionAsync(source, media, rpu, convert: media.DolbyVisionProfile == 7, ct);
        await Task.WhenAll(extractHdr ?? Task.CompletedTask, extractDolbyVision);

        if (extractHdr is not null && !File.Exists(json))
        {
            throw new FileFailedException($"couldn't read its HDR10+ metadata: {(await extractHdr).Result.LastMessages}");
        }

        var hdr10Plus = media.Hdr10Plus ? json : null;
        if (media.DolbyVisionProfile is null)
        {
            return new MetadataFiles(hdr10Plus, null, 0);
        }

        // Metadata that was added to a film later can lack a frame. An enhancement layer needs one for every frame, though.
        var (summary, videoFrames) = await extractDolbyVision;
        var frames = int.TryParse(DolbyVisionFrames().Match(summary).Groups[1].Value, out var found) ? found : 0;
        return frames != videoFrames && !media.HasFullEnhancementLayer
            ? await MatchMetadataAsync(source, media, null, ct) with { Hdr10Plus = hdr10Plus }
            : new MetadataFiles(hdr10Plus, rpu, frames);
    }

    // Has to be known before the encoder starts, so this decodes the file first: once with everything that can be read,
    // and once with only what ffmpeg shows normally.
    private async Task FindGarbledFramesAsync(string source, MediaInfo media, CancellationToken ct)
    {
        status.Stage("Looking for damage");
        var (all, trusted, keyframes) = (Work("frames-all.txt"), Work("frames-trusted.txt"), Work("frames-key.txt"));
        string[] List(string stream, string file) =>
            ["-map", stream, "-fps_mode", "passthrough", "-stats_enc_pre", file, "-stats_enc_pre_fmt", FrameTimeFormat, "-f", "null", "-"];

        var decode = await Tools.RunAsync(
            ["ffmpeg", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:2", "-stats_period", "2", "-y", "-copyts",
                .. InputOptions(source, media, keepDamage: true), .. InputOptions(source, media, keepDamage: false),
                "-filter_complex", $"[0:V:0]select='{GarbledFrames.InOrder}',split[all][both];[both]select=key[key]",
                .. List("[all]", all), .. List("1:V:0", trusted), .. List("[key]", keyframes)],
            ct, new FfmpegReader(status, media).Read);
        if (decode.ExitCode != 0)
        {
            throw new FileFailedException($"couldn't be read: {decode.LastMessages}");
        }

        var frames = ReadFrameTimes(all);
        var garbled = GarbledFrames.Find(frames, ReadFrameTimes(trusted), ReadFrameTimes(keyframes),
            media.SteadyFps ? 1.5 / media.Fps : double.PositiveInfinity);
        File.WriteAllText(DamageFilter, GarbledFrames.Filter(garbled));

        _readable = [.. frames.Where(x => !garbled.Any(y => x >= y.First && x <= y.Last))];
        logger.LogInformation("leaving out {garbled} garbled frames", frames.Count - _readable.Count);
    }

    /// <param name="readable">When the frames that will be encoded are shown. Null for all of them.</param>
    private async Task<MetadataFiles> MatchMetadataAsync(string source, MediaInfo media, List<double>? readable, CancellationToken ct)
    {
        if (media.DolbyVisionProfile is null)
        {
            return new MetadataFiles(null, null, 0);
        }

        status.Stage("Reading Dolby Vision");
        var (data, list, all) = (Work("packets.rpu"), Work("packets.txt"), Work("packets-all.txt"));
        var (matched, rpu) = (Work("matched.rpu"), Work("dolbyvision.rpu"));
        var extract = await Tools.RunAsync(Rpu.ExtractCommand(source, data, list, all), ct, new FfmpegReader(status, media).Read);
        if (extract.ExitCode != 0)
        {
            throw new FileFailedException($"couldn't read its Dolby Vision metadata: {extract.LastMessages}");
        }

        // Damage can take the metadata with it, sometimes for the rest of the file.
        var (settings, neutral) = (Work("neutral.json"), Work("neutral.rpu"));
        File.WriteAllText(settings, Rpu.NeutralSettings(media));
        var generate = await Tools.RunAsync(["dovi_tool", "generate", "-j", settings, "-o", neutral], ct);
        if (generate.ExitCode != 0 || !File.Exists(neutral))
        {
            throw new FileFailedException($"couldn't make Dolby Vision metadata for the damaged parts: {generate.LastMessages}");
        }

        readable ??= Rpu.ReadTimes(all);
        var (missing, replaced) = Rpu.WriteFor(readable, data, list, neutral, longest: (int)media.Fps, matched);
        if (missing > 0)
        {
            logger.LogInformation("frames without Dolby Vision metadata: {missing}, of which {held} got that of the frame before and {replaced} got neutral metadata",
                missing, missing - replaced, replaced);
        }

        // Mode 2 turns profile 7 into 8.1, and 0 leaves it as it is.
        var edit = Work("edit.json");
        File.WriteAllText(edit, media.DolbyVisionProfile == 7 ? "{\"mode\": 2}" : "{\"mode\": 0}");
        var convert = await Tools.RunAsync(["dovi_tool", "editor", "-i", matched, "-j", edit, "-o", rpu], ct);
        return convert.ExitCode == 0 && File.Exists(rpu)
            ? new MetadataFiles(null, rpu, readable.Count)
            : throw new FileFailedException($"couldn't convert its Dolby Vision metadata: {convert.LastMessages}");
    }

    private string[] SvtCommand(MediaInfo media, int crf, MetadataFiles files)
    {
        List<string> metadata = [];
        if (files.Hdr10Plus is not null)
        {
            metadata.AddRange(["--hdr10plus-json", files.Hdr10Plus]);
        }

        if (files.DolbyVision is not null)
        {
            metadata.AddRange(["--dolby-vision-rpu", files.DolbyVision]);
        }

        if (media.Mastering is { } m)
        {
            metadata.AddRange(["--mastering-display", string.Create(CultureInfo.InvariantCulture,
                $"G({m.GreenX:0.#####},{m.GreenY:0.#####})B({m.BlueX:0.#####},{m.BlueY:0.#####})R({m.RedX:0.#####},{m.RedY:0.#####})WP({m.WhiteX:0.#####},{m.WhiteY:0.#####})L({m.MaxLuminance:0.####},{m.MinLuminance:0.####})")]);
        }

        if (media.Light is { } light)
        {
            metadata.AddRange(["--content-light", $"{light.Max},{light.Average}"]);
        }

        return
        [
            "SvtAv1EncApp", "-i", "stdin", "-b", BareVideo, "--no-progress", "1",
            "--preset", $"{_settings.Preset}", "--crf", $"{crf}",
            // BT.2020 primaries and matrix with the PQ curve. HDR10+ and enhancement layers only come with these.
            "--color-primaries", "9", "--transfer-characteristics", "16", "--matrix-coefficients", "9",
            "--chroma-sample-position", media.ChromaLocation is "topleft" or "left" ? media.ChromaLocation : "unknown",
            .. StandardTuning, .. metadata
        ];
    }

    private string[] NvencCommand(string[] input, MediaInfo media, int quality, MetadataFiles files) =>
    [
        .. Nvenc.Command(input, media, quality, BareVideo),
        .. files.Hdr10Plus is null ? Array.Empty<string>() : ["--dhdr10-info", files.Hdr10Plus],
        .. files.DolbyVision is null ? Array.Empty<string>() : ["--dolby-vision-rpu", files.DolbyVision, "--dolby-vision-profile", "10.1"]
    ];

    private async Task<Encoded> EncodeBareVideoAsync(string source, MediaInfo media, int crf, bool keepDamage, CancellationToken ct)
    {
        var files = keepDamage ? await MatchMetadataAsync(source, media, _readable, ct) : await ExtractMetadataAsync(source, media, ct);
        // Only ffmpeg says which frames it couldn't read.
        var encoded = encoder.OnGpu && Nvenc.CanDecode(media) && !keepDamage ? await DecodeOnGpuAsync(source, media, crf, files, ct) : null;
        encoded ??= await EncodeFromPipeAsync(source, media, crf, files, keepDamage, ct);

        // The encoder matches metadata to frames by counting, so one missing frame would shift all that follow.
        if (files.Hdr10Plus is not null)
        {
            var hdrFrames = File.ReadLines(files.Hdr10Plus).Count(x => x.Contains("\"SequenceFrameIndex\"", StringComparison.Ordinal));
            if (hdrFrames != encoded.Frames)
            {
                throw new FileFailedException($"has HDR10+ metadata for {hdrFrames} frames, but {encoded.Frames} frames of video");
            }
        }

        if (files.DolbyVision is not null && files.DolbyVisionFrames != encoded.Frames)
        {
            throw new FileFailedException($"has Dolby Vision metadata for {files.DolbyVisionFrames} frames, but {encoded.Frames} frames of video");
        }

        return encoded;
    }

    // ffmpeg reads the file at the same time, for signs of damage, the time of every frame and the other tracks. Returns
    // null if the two don't agree on the number of frames, or if the graphics card couldn't do it.
    private async Task<Encoded?> DecodeOnGpuAsync(string source, MediaInfo media, int crf, MetadataFiles files, CancellationToken ct)
    {
        status.Stage("Converting");
        var reader = new FfmpegReader(status, media);
        var read = Tools.RunAsync(["ffmpeg", .. DecodeOptions(source, media, keepDamage: false), "-f", "null", "-", .. TrackOptions(media)], ct, reader.Read);
        var encode = EncodeOnGpuAsync();
        await Task.WhenAll(read, encode);

        var encoded = Finish(await read, reader, media, keepDamage: false);
        var result = await encode;
        var frames = result.ExitCode == 0 ? Ivf.SetLevel(BareVideo, media) : 0;
        if (frames == encoded.Frames)
        {
            return encoded;
        }

        logger.LogWarning("decoding on the CPU instead, as the graphics card {problem}",
            result.ExitCode == 0 ? $"found {frames} frames instead of {encoded.Frames}" : $"couldn't: {result.LastMessages}");
        return null;

        // Damaged files can crash it, and then ffmpeg still knows what's wrong with them.
        async Task<ToolResult> EncodeOnGpuAsync()
        {
            try
            {
                return await Tools.RunAsync(NvencCommand(Nvenc.FromFile(source), media, crf, files), ct);
            }
            catch (ToolCrashedException ex)
            {
                return new ToolResult(-1, "", [ex.Message]);
            }
        }
    }

    private async Task<Encoded> EncodeFromPipeAsync(
        string source, MediaInfo media, int crf, MetadataFiles files, bool keepDamage, CancellationToken ct)
    {
        status.Stage("Converting");
        var reader = new FfmpegReader(status, media);
        string[] decode = ["ffmpeg", .. DecodeOptions(source, media, keepDamage), .. RawOptions, .. TrackOptions(media)];
        var encode = encoder.OnGpu ? NvencCommand(Nvenc.FromPipe, media, crf, files) : SvtCommand(media, crf, files);
        var result = await (media.HasFullEnhancementLayer
            ? Tools.RunScriptAsync($"{Tools.Quote(decode)} | {AddEnhancementLayer(source)} | {Tools.Quote(encode)}", ct, reader.Read)
            : Tools.PipeAsync(decode, encode, ct, reader.Read));

        var encoded = Finish(result, reader, media, keepDamage);
        if (encoder.OnGpu)
        {
            Ivf.SetLevel(BareVideo, media);
        }

        return encoded;
    }

    private static readonly string[] RawOptions =
        ["-pix_fmt", "yuv420p10le", "-strict", "-1", "-f", "yuv4mpegpipe", "pipe:1"];

    // Takes the base layer on standard input. The enhancement layer is a second video inside the first, so it needs its
    // own decoder, which bash connects as file 3.
    private string AddEnhancementLayer(string source)
    {
        // Only for the first real video, because cover art counts as video too and the filter refuses it.
        string[] decode = ["ffmpeg", "-nostdin", "-v", "level+warning", "-bsf:V:0", "dovi_split=mode=el", "-i", source,
            "-map", "0:V:0", "-fps_mode", "passthrough", .. RawOptions];
        return $"{Tools.Quote([FfmpegReader.Baker, "/dev/stdin", "/dev/fd/3", LayerMetadata])} 3< <({Tools.Quote(decode)})";
    }

    // Returns dovi_tool's summary, and how many frames of video there are. Converting turns profile 7 metadata into 8.1, which drops the enhancement layer.
    private async Task<(string Summary, int Frames)> ExtractDolbyVisionAsync(
        string source, MediaInfo media, string rpu, bool convert, CancellationToken ct)
    {
        var (extract, frames) = await ExtractAsync(
            source, media, ["dovi_tool", .. convert ? ["-m", "2"] : Array.Empty<string>(), "extract-rpu", "-", "-o", rpu], ct);
        var info = File.Exists(rpu) ? await Tools.RunAsync(["dovi_tool", "info", "-s", rpu], ct) : extract;
        return info.ExitCode == 0 && File.Exists(rpu)
            ? (info.Output, frames)
            : throw new FileFailedException($"couldn't read its Dolby Vision metadata: {info.LastMessages}");
    }

    private const string ToRawVideo = "hevc_mp4toannexb";

    // Leaves out markers for the end of the video, and puts the video's settings before every keyframe like the one above.
    private const string ToRawVideoWithoutEnd = "filter_units=remove_types=36|37,dump_extra=freq=keyframe";

    // Passes the video through one of the metadata tools, and counts its frames.
    private async Task<(ToolResult Result, int Frames)> ExtractAsync(string source, MediaInfo media, string[] tool, CancellationToken ct)
    {
        var reader = new FfmpegReader(status, media);
        var result = await Tools.PipeAsync(ExtractOptions(source, ToRawVideo), tool, ct, reader.Read);
        if (reader.RefusedFrame)
        {
            // Some films end with a marker that was cut short, and then the last frame is refused along with it.
            logger.LogInformation("reading the metadata again, as ffmpeg refused a frame");
            reader = new FfmpegReader(status, media);
            result = await Tools.PipeAsync(ExtractOptions(source, ToRawVideoWithoutEnd), tool, ct, reader.Read);
        }

        return (result, reader.Frames);
    }

    private static string[] ExtractOptions(string source, string filter) =>
    [
        "ffmpeg", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:2", "-stats_period", "2", "-i", source,
        "-map", "0:V:0", "-c", "copy", "-bsf:v", filter, "-f", "hevc", "pipe:1"
    ];

    // Every decoded frame is encoded once, at the time it had in the original. ffmpeg would otherwise add or drop
    // frames to even out the timing, and the HDR metadata would no longer line up. The times go to a file for mkvmerge.
    private string[] DecodeOptions(string source, MediaInfo media, bool keepDamage) =>
    [
        "-nostdin", "-v", "level+verbose", "-nostats", "-progress", "pipe:2", "-stats_period", "2", "-y", "-copyts",
        .. InputOptions(source, media, keepDamage), "-map", "0:V:0", "-fps_mode", "passthrough",
        // From a file, because there can be more of them than fit in a command.
        .. keepDamage ? ["-/filter:v", DamageFilter] : Array.Empty<string>(),
        "-stats_enc_pre", FrameTimes, "-stats_enc_pre_fmt", FrameTimeFormat
    ];

    private static string[] InputOptions(string source, MediaInfo media, bool keepDamage) =>
    [
        // Older formats such as AVI don't store a time for every frame, so it has to be worked out.
        .. media.IsMatroska || media.IsMp4 ? Array.Empty<string>() : ["-fflags", "+genpts"],
        // After damage ffmpeg normally leaves out everything up to the next clean start, which can be seconds away.
        .. keepDamage ? ["-flags2", "+showall"] : Array.Empty<string>(),
        "-i", source
    ];

    private string[] SvtOptions(int crf) =>
        ["-c:v", "libsvtav1", "-preset", $"{_settings.Preset}", "-crf", $"{crf}", "-pix_fmt", "yuv420p10le"];

    // Fingerprints the audio and subtitles while the file is being read anyway, to compare with the result. MP4
    // subtitles are converted here as well, because mkvmerge would lose their italics.
    private string[] TrackOptions(MediaInfo media) =>
    [
        .. media.HasMp4Subtitles ? ["-map", "0:s", "-c:s", "srt", Mp4Subtitles] : Array.Empty<string>(),
        .. media.Tracks.Count > 0 ? [.. HashOptions(media), SourceHashes] : Array.Empty<string>()
    ];

    public static string[] HashOptions(MediaInfo original) =>
    [
        "-map", "0:a?", "-map", "0:s?", "-c:a", "copy", "-c:s", original.HasMp4Subtitles ? "srt" : "copy",
        "-f", "streamhash", "-hash", "md5"
    ];

    private Encoded Finish(ToolResult result, FfmpegReader reader, MediaInfo media, bool keepDamage)
    {
        // First, because when it stops everything around it fails too.
        if (reader.LayerProblem is { } layerProblem)
        {
            throw new FileFailedException($"couldn't have its Dolby Vision enhancement layer added: {layerProblem}");
        }

        var times = ReadFrameTimes(FrameTimes);
        if (reader.Problem is { } problem && !keepDamage)
        {
            throw Damaged(DescribeGaps(times, media) ?? problem);
        }

        if (result.ExitCode != 0)
        {
            throw new FileFailedException($"couldn't be converted: {reader.EncoderProblem ?? result.LastMessages}");
        }

        // mkvmerge starts other formats at zero, whatever time they begin at.
        var start = media.IsMatroska || media.IsMp4 ? 0 : media.Start;
        times = [.. times.Select(x => x - start)];
        if (times.Count == 0)
        {
            throw Damaged("none of its frames could be read");
        }

        File.WriteAllLines(Work("timestamps.txt"),
            ["# timestamp format v2", .. times.Select(x => Math.Max(0, x * 1000).ToString("0.######", CultureInfo.InvariantCulture))]);

        // Frames at the very start can depend on ones before the file begins, and no player shows those either. Any
        // others that are missing leave a gap. A single one is normal, just before the end of a video that was cut.
        var incomplete = reader.Packets != times.Count && FramesMissingInGaps(times) > 1
            ? $"only {times.Count} of its {reader.Packets} frames could be read"
            : null;
        if (incomplete is not null && !keepDamage)
        {
            throw Damaged(incomplete);
        }

        var damage = incomplete is null && reader.Problem is null ? null : DescribeGaps(times, media) ?? reader.Problem ?? incomplete;
        return new Encoded(times, start, 0, File.Exists(SourceHashes) ? File.ReadAllText(SourceHashes) : null, damage);
    }

    private static FileFailedException Damaged(string how) => new($"{HistoryEntry.DamagedReason}: {how}");

    private static List<double> ReadFrameTimes(string file) =>
        File.Exists(file) ? [.. File.ReadLines(file).Select(ParseFrameTime).OfType<double>()] : [];

    // Null if nothing is missing, or if frames are normally shown for different lengths of time.
    private static string? DescribeGaps(List<double> times, MediaInfo media)
    {
        if (!media.SteadyFps)
        {
            return null;
        }

        // Damaged frames can come out in the wrong order.
        var sorted = times.Order().ToList();
        var gaps = new List<(double At, double Missing)>();
        foreach (var (time, next) in sorted.Zip(sorted.Skip(1)))
        {
            // Nobody notices a single frame, and videos that were cut often lack one.
            var missing = next - time - 1 / media.Fps;
            if (missing < 1.5 / media.Fps)
            {
                continue;
            }

            // Those close together are the same problem to anyone watching.
            if (gaps.Count > 0 && time - gaps[^1].At < 15)
            {
                gaps[^1] = (gaps[^1].At, gaps[^1].Missing + missing);
            }
            else
            {
                gaps.Add((time, missing));
            }
        }

        const int Shown = 3;
        return gaps.Count == 0 ? null
            : "it can't be read at " + string.Join(", ", gaps.OrderByDescending(x => x.Missing).Take(Shown).OrderBy(x => x.At).Select(x =>
                string.Create(CultureInfo.InvariantCulture, $"{TimeSpan.FromSeconds(x.At):h\\:mm\\:ss} ({x.Missing:0.0} s missing)")))
                + (gaps.Count > Shown ? $" and {gaps.Count - Shown} more places" : "");
    }

    // A whole number and the fraction of a second it counts in, such as "11000042 1/1000". Null for a line that was cut off.
    private static double? ParseFrameTime(string line) =>
        line.Split(' ', '/') is [var time, var tick, var second]
            && long.TryParse(time, CultureInfo.InvariantCulture, out var count)
            && long.TryParse(tick, CultureInfo.InvariantCulture, out var numerator)
            && long.TryParse(second, CultureInfo.InvariantCulture, out var denominator) && denominator > 0
            ? (double)count * numerator / denominator
            : null;

    private static double FramesMissingInGaps(List<double> times)
    {
        var steps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
        var usual = steps.Order().ElementAtOrDefault(steps.Count / 2);
        return steps.Where(x => x > usual * 1.5).Sum(x => Math.Round(x / usual) - 1);
    }

    // Everything except the picture comes straight from the original, so tracks, fonts and artwork stay as they were.
    private async Task MuxAsync(string source, MediaInfo media, CancellationToken ct)
    {
        List<string> command =
        [
            "mkvmerge", "--quiet", "--output", OutputPath,
            "--timestamps", $"0:{Work("timestamps.txt")}",
            "--language", $"0:{media.VideoLanguage ?? "und"}",
            "--track-name", $"0:{media.VideoTitle}",
            "--default-track-flag", $"0:{(media.VideoDefault ? "yes" : "no")}",
            "--forced-display-flag", $"0:{(media.VideoForced ? "yes" : "no")}"
        ];

        // Bare video doesn't hold everything players look for, so it goes in the container.
        if (WritesBareVideo(media))
        {
            void Color(string option, string? name, Dictionary<string, int> codes)
            {
                if (name is not null && codes.TryGetValue(name, out var code))
                {
                    command.AddRange([option, $"0:{code}"]);
                }
            }

            Color("--color-primaries", media.Primaries, ColorCodes.Primaries);
            Color("--color-transfer-characteristics", media.Transfer, ColorCodes.Transfer);
            Color("--color-matrix-coefficients", media.Matrix, ColorCodes.Matrix);
            command.AddRange(["--color-range", media.Range == "pc" ? "0:2" : "0:1"]);
            if (Math.Abs(media.Shape - (double)media.Width / media.Height) > 0.001)
            {
                command.AddRange(["--aspect-ratio", string.Create(CultureInfo.InvariantCulture, $"0:{media.Shape}")]);
            }

            if (media.Mastering is { } m)
            {
                command.AddRange(
                [
                    "--chromaticity-coordinates", string.Create(CultureInfo.InvariantCulture, $"0:{m.RedX},{m.RedY},{m.GreenX},{m.GreenY},{m.BlueX},{m.BlueY}"),
                    "--white-color-coordinates", string.Create(CultureInfo.InvariantCulture, $"0:{m.WhiteX},{m.WhiteY}"),
                    "--max-luminance", string.Create(CultureInfo.InvariantCulture, $"0:{m.MaxLuminance}"),
                    "--min-luminance", string.Create(CultureInfo.InvariantCulture, $"0:{m.MinLuminance}")
                ]);
            }

            if (media.Light is { } light)
            {
                command.AddRange(["--max-content-light", $"0:{light.Max}", "--max-frame-light", $"0:{light.Average}"]);
            }
        }

        command.AddRange([WritesBareVideo(media) ? BareVideo : Work("video.mkv"), "--no-video"]);
        command.AddRange(media.HasMp4Subtitles
            ? ["--no-subtitles", source, "--no-chapters", "--no-global-tags", "--no-track-tags", Mp4Subtitles]
            : [source]);

        // mkvmerge exits with 1 for warnings and reports problems on standard output.
        var result = await Tools.RunAsync(command, ct);
        if (result.ExitCode > 1)
        {
            throw new FileFailedException($"couldn't be put back together: {result.Output.Trim().ReplaceLineEndings("; ")}");
        }

        if (result.ExitCode == 1)
        {
            logger.LogWarning("mkvmerge reported a warning: {output}", result.Output.Trim());
        }

        // mkvmerge leaves the frame rate out when it's given a time for each frame. Without it players guess one from
        // the times, which are rounded to the millisecond, and 23.976 turns into 23.81.
        if (media.SteadyFps)
        {
            var setRate = await Tools.RunAsync(
                ["mkvpropedit", "--quiet", OutputPath, "--edit", "track:v1", "--set", $"default-duration={Math.Round(1e9 / media.Fps)}"], ct);
            if (setRate.ExitCode != 0)
            {
                throw new FileFailedException($"couldn't be given a frame rate: {setRate.Output.Trim().ReplaceLineEndings("; ")}");
            }
        }
    }

    public static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"Frames: (\d+)")]
    private static partial Regex DolbyVisionFrames();

    [GeneratedRegex(@"MaxCLL: ([\d.]+) nits, MaxFALL: ([\d.]+) nits")]
    private static partial Regex FullPictureLight();

    [GeneratedRegex(@"RPU mastering display: [\d.]+/([\d.]+) nits")]
    private static partial Regex FullPictureScreen();
}

/// <summary>Picks progress, frame counts and signs of damage out of ffmpeg's messages.</summary>
sealed partial class FfmpegReader(StatusWriter status, MediaInfo media)
{
    public const string Baker = "fel-bake";

    private bool _cutOff;

    /// <summary>How many frames have come out so far.</summary>
    public int Frames { get; private set; }

    public int Packets { get; private set; }

    /// <summary>Whether a filter couldn't make sense of a frame, and left it out.</summary>
    public bool RefusedFrame { get; private set; }

    /// <summary>The first sign that the file is damaged, if there is one.</summary>
    public string? Problem { get; private set; }

    /// <summary>What went wrong in the program that ffmpeg passes the video to, if there is one.</summary>
    public string? EncoderProblem { get; private set; }

    /// <summary>Why the enhancement layer couldn't be added, if it couldn't.</summary>
    public string? LayerProblem { get; private set; }

    public void Read(string line)
    {
        if (line.StartsWith($"{Baker}: ", StringComparison.Ordinal))
        {
            LayerProblem ??= line[(Baker.Length + 2)..];
            return;
        }

        // ffmpeg doesn't end this line, so anything can come after it.
        RefusedFrame |= line.Contains("Error applying bitstream filters", StringComparison.Ordinal);

        if (Tools.IsProgress(line))
        {
            var value = line.AsSpan(line.IndexOf('=') + 1).Trim();
            if (line.StartsWith("frame=", StringComparison.Ordinal))
            {
                Frames = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames) ? frames : 0;
            }
            else if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var time) && time > 0)
            {
                status.Progress((time / 1e6 - media.Start) / media.Duration, Frames);
            }

            return;
        }

        // The next program stopped, and everything ffmpeg says after that is about not being able to pass anything on.
        _cutOff |= line.Contains("Broken pipe", StringComparison.Ordinal);
        if (_cutOff || !Prefix().IsMatch(line))
        {
            if (!Prefix().IsMatch(line) && line.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                EncoderProblem ??= line.Trim();
            }

            return;
        }

        if (VideoSummary().Match(line) is { Success: true } summary)
        {
            Packets = int.Parse(summary.Groups[1].Value, CultureInfo.InvariantCulture);
            if (summary.Groups[2].Value != "0")
            {
                Problem ??= $"{summary.Groups[2].Value} frames couldn't be decoded";
            }
        }
        else if (line.Contains("[error]", StringComparison.Ordinal) || line.Contains("[fatal]", StringComparison.Ordinal)
            || line.Contains("corrupt decoded frame", StringComparison.Ordinal)
            || line.Contains("invalid undecodable NALU", StringComparison.Ordinal))
        {
            Problem ??= Prefix().Replace(line, "");
        }
    }

    [GeneratedRegex(@"Input stream #\d+:\d+ \(video\): (\d+) packets read .*; (\d+) decode errors")]
    private static partial Regex VideoSummary();

    // "[hevc @ 0x55e7] [error] message"
    [GeneratedRegex(@"^(\[[^\]]*\] ?)+")]
    private static partial Regex Prefix();
}
