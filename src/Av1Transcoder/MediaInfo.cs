using System.Globalization;
using System.Text.Json;

namespace Av1Transcoder;

sealed record Track(string Type, string Codec, string? Language, string? Title, bool Default, bool Forced, int? Channels, double? Start);

sealed record MasteringDisplay(
    double RedX, double RedY, double GreenX, double GreenY, double BlueX, double BlueY,
    double WhiteX, double WhiteY, double MinLuminance, double MaxLuminance);

sealed record LightLevel(int Max, int Average);

sealed record MediaInfo
{
    public required string Container { get; init; }
    public required double Duration { get; init; }
    public required double Start { get; init; }
    public required long Bytes { get; init; }
    public required int VideoTracks { get; init; }
    public required string Codec { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string PixelFormat { get; init; }
    public required string FieldOrder { get; init; }
    public required string Aspect { get; init; }
    public required double Fps { get; init; }
    /// <summary>False if the time between frames varies.</summary>
    public required bool SteadyFps { get; init; }
    /// <summary>Null if the container doesn't say. <see cref="Duration"/> also covers sound and subtitles.</summary>
    public double? VideoDuration { get; init; }

    public string? Primaries { get; init; }
    public string? Transfer { get; init; }
    public string? Matrix { get; init; }
    public string? Range { get; init; }
    public string? ChromaLocation { get; init; }

    public int? DolbyVisionProfile { get; init; }
    public int? DolbyVisionCompatibility { get; init; }
    public bool HasEnhancementLayer { get; init; }
    /// <summary>The enhancement layer holds picture detail, rather than being empty. Only known once it's been read.</summary>
    public bool HasFullEnhancementLayer { get; init; }
    /// <summary>The picture has Dolby Vision data, but the container doesn't say so.</summary>
    public bool UndeclaredDolbyVision { get; init; }
    public bool Hdr10Plus { get; init; }
    public MasteringDisplay? Mastering { get; init; }
    public LightLevel? Light { get; init; }

    public string? VideoLanguage { get; init; }
    public string? VideoTitle { get; init; }
    public bool VideoDefault { get; init; }
    public bool VideoForced { get; init; }

    /// <summary>Audio and subtitles, in file order.</summary>
    public required IReadOnlyList<Track> Tracks { get; init; }
    /// <summary>Fonts and artwork.</summary>
    public required int Attachments { get; init; }
    public required int Chapters { get; init; }

    public bool IsMatroska => Container.Contains("matroska", StringComparison.Ordinal);
    public bool IsMp4 => Container.Contains("mp4", StringComparison.Ordinal);
    /// <summary>MP4's own kind of subtitles, which have to become SRT as Matroska has no equivalent.</summary>
    public bool HasMp4Subtitles => Tracks.Any(x => x.Codec == "mov_text");
    public bool IsHdr => Transfer is "smpte2084" or "arib-std-b67";
    /// <summary>The metadata has to go to the encoder in files, because ffmpeg can't pass it on.</summary>
    public bool NeedsMetadataFiles => Hdr10Plus || HasFullEnhancementLayer;
    /// <summary>Width over height as shown on screen. DVDs, for one, store a narrower picture and stretch it.</summary>
    public double Shape => Ratio(Aspect.Replace(':', '/')) is > 0 and var shape ? shape : (double)Width / Height;
    public bool IsUhd => Width > 2000 || Height > 1200;

    public string Format
    {
        get
        {
            var size = IsUhd ? "4K" : Width > 1300 || Height > 740 ? "1080p" : Width > 1000 || Height > 580 ? "720p" : "SD";
            List<string> parts = [size, Codec.ToUpperInvariant()];
            if (DolbyVisionProfile is { } profile)
            {
                parts.Add($"Dolby Vision {profile}{(DolbyVisionCompatibility is > 0 and var c ? $".{c}" : "")}");
            }

            parts.Add(Hdr10Plus ? "HDR10+" : Transfer switch { "smpte2084" => "HDR10", "arib-std-b67" => "HLG", _ => "SDR" });
            return string.Join(' ', parts);
        }
    }

    public static async Task<MediaInfo> ReadAsync(string path, CancellationToken ct)
    {
        var headers = Tools.RunAsync(
            ["ffprobe", "-v", "error", "-show_format", "-show_streams", "-show_chapters", "-of", "json", path], ct);
        // HDR metadata usually lives in the video itself, so it only shows up on decoded frames.
        var frames = Tools.RunAsync(
            ["ffprobe", "-v", "error", "-select_streams", "V:0", "-read_intervals", "%+#24", "-show_frames", "-of", "json", path], ct);

        var headerResult = await headers;
        var frameResult = await frames;
        if (headerResult.ExitCode != 0)
        {
            throw new FileFailedException($"can't be read as a video: {headerResult.LastMessages}");
        }

        using var headerJson = JsonDocument.Parse(headerResult.Output);
        using var frameJson = frameResult.ExitCode == 0 ? JsonDocument.Parse(frameResult.Output) : null;
        var media = Parse(path, headerJson.RootElement, frameJson?.RootElement);
        return media.IsMatroska || media.IsMp4 ? media : media with { Start = await FindStartAsync(path, media.Start, ct) };
    }

    // Recordings can open with frames that need earlier ones to decode. The header's start time skips those, but
    // mkvmerge counts from them.
    private static async Task<double> FindStartAsync(string path, double start, CancellationToken ct)
    {
        await Tools.RunAsync(
            ["ffprobe", "-v", "error", "-read_intervals", "%+5", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path], ct,
            onOutput: line =>
            {
                if (double.TryParse(line.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var time))
                {
                    start = Math.Min(start, time);
                }
            });
        return start;
    }

    private static MediaInfo Parse(string path, JsonElement root, JsonElement? frameRoot)
    {
        var streams = root.TryGetProperty("streams", out var s) ? s.EnumerateArray().ToList() : [];
        var videos = streams.Where(x => Text(x, "codec_type") == "video" && !Flag(x, "attached_pic")).ToList();
        if (videos.Count == 0)
        {
            throw new FileFailedException("has no video track");
        }

        var video = videos[0];
        var format = root.GetProperty("format");
        var frames = frameRoot is { } f && f.TryGetProperty("frames", out var list) ? list.EnumerateArray().ToList() : [];
        var sideData = SideData(video).Concat(frames.SelectMany(SideData)).ToList();

        var dolbyVision = SideData(video).FirstOrDefault(x => x.TryGetProperty("dv_profile", out _));
        var hasDolbyVision = dolbyVision.ValueKind == JsonValueKind.Object;

        var averageFps = Ratio(Text(video, "avg_frame_rate"));
        var baseFps = Ratio(Text(video, "r_frame_rate"));

        // The average is thrown off by frames that are never shown, so it only counts if the two really differ.
        var steady = averageFps is { } average && baseFps is { } rate && Math.Abs(average - rate) < rate * 0.001;

        // A file without a duration in its header is either damaged or was never finished.
        if (Decimal(format, "duration") is not { } duration || duration <= 0)
        {
            throw new FileFailedException("doesn't say how long it is, so it's probably incomplete");
        }

        return new MediaInfo
        {
            Container = Text(format, "format_name") ?? "",
            Duration = duration,
            Start = Decimal(format, "start_time") ?? 0,
            Bytes = new FileInfo(path).Length,
            VideoTracks = videos.Count,
            Codec = Text(video, "codec_name") ?? "unknown",
            Width = Integer(video, "width") ?? 0,
            Height = Integer(video, "height") ?? 0,
            PixelFormat = Text(video, "pix_fmt") ?? "unknown",
            FieldOrder = Text(video, "field_order") ?? "unknown",
            Aspect = Text(video, "display_aspect_ratio") ?? "",
            Fps = (steady ? baseFps : averageFps ?? baseFps) ?? 0,
            SteadyFps = steady,
            // Matroska keeps this in a tag, such as "00:41:12.345000000".
            VideoDuration = Decimal(video, "duration")
                ?? (TimeSpan.TryParse(Tag(video, "DURATION")?.Split('.')[0], CultureInfo.InvariantCulture, out var length) ? length.TotalSeconds : null),
            Primaries = Text(video, "color_primaries"),
            Transfer = Text(video, "color_transfer"),
            Matrix = Text(video, "color_space"),
            Range = Text(video, "color_range"),
            ChromaLocation = Text(video, "chroma_location"),
            DolbyVisionProfile = hasDolbyVision ? Integer(dolbyVision, "dv_profile") : null,
            DolbyVisionCompatibility = hasDolbyVision ? Integer(dolbyVision, "dv_bl_signal_compatibility_id") : null,
            UndeclaredDolbyVision = !hasDolbyVision
                && sideData.Any(x => Text(x, "side_data_type")?.StartsWith("Dolby Vision", StringComparison.Ordinal) == true),
            HasEnhancementLayer = hasDolbyVision && Integer(dolbyVision, "el_present_flag") == 1,
            Hdr10Plus = sideData.Any(x => Text(x, "side_data_type")?.Contains("HDR10+", StringComparison.Ordinal) == true),
            Mastering = sideData.Select(ParseMastering).FirstOrDefault(x => x is not null),
            Light = sideData.Select(ParseLight).FirstOrDefault(x => x is not null),
            VideoLanguage = Tag(video, "language"),
            VideoTitle = Tag(video, "title"),
            VideoDefault = Flag(video, "default"),
            VideoForced = Flag(video, "forced"),
            Tracks = [.. streams.Where(x => Text(x, "codec_type") is "audio" or "subtitle").Select(ParseTrack)],
            Attachments = streams.Count(x => Text(x, "codec_type") == "attachment" || Flag(x, "attached_pic")),
            Chapters = root.TryGetProperty("chapters", out var chapters) ? chapters.GetArrayLength() : 0
        };
    }

    private static Track ParseTrack(JsonElement x) => new(
        Text(x, "codec_type")!, Text(x, "codec_name") ?? "unknown", Tag(x, "language"), Tag(x, "title"),
        Flag(x, "default"), Flag(x, "forced"), Integer(x, "channels"), Decimal(x, "start_time"));

    private static MasteringDisplay? ParseMastering(JsonElement x)
    {
        if (Ratio(Text(x, "max_luminance")) is not { } max || Ratio(Text(x, "red_x")) is not { } redX)
        {
            return null;
        }

        double Get(string name) => Ratio(Text(x, name)) ?? 0;
        return new MasteringDisplay(redX, Get("red_y"), Get("green_x"), Get("green_y"), Get("blue_x"), Get("blue_y"),
            Get("white_point_x"), Get("white_point_y"), Get("min_luminance"), max);
    }

    // Encoders write 0/0 when the levels were never measured, which means the same as leaving them out.
    private static LightLevel? ParseLight(JsonElement x) =>
        Integer(x, "max_content") is { } max && Integer(x, "max_average") is { } average && (max > 0 || average > 0)
            ? new LightLevel(max, average)
            : null;

    private static IEnumerable<JsonElement> SideData(JsonElement x) =>
        x.TryGetProperty("side_data_list", out var list) ? list.EnumerateArray() : [];

    private static string? Text(JsonElement x, string name) =>
        x.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;

    private static string? Tag(JsonElement x, string name) => x.TryGetProperty("tags", out var tags) ? Text(tags, name) : null;

    private static bool Flag(JsonElement x, string name) =>
        x.TryGetProperty("disposition", out var flags) && Integer(flags, name) == 1;

    private static int? Integer(JsonElement x, string name) =>
        int.TryParse(Text(x, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? Decimal(JsonElement x, string name) =>
        double.TryParse(Text(x, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    // ffprobe prints these as "24000/1001".
    private static double? Ratio(string? text)
    {
        var parts = text?.Split('/');
        if (parts is null || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var top))
        {
            return null;
        }

        var bottom = 1.0;
        if (parts.Length > 1 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out bottom))
        {
            return null;
        }

        return bottom == 0 ? null : top / bottom;
    }
}
