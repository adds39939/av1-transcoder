using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <summary>Compares a converted file with its original. Throws if anything was lost.</summary>
sealed partial class Checker(IOptions<Settings> options, StatusWriter status)
{
    private readonly Settings _settings = options.Value;

    public async Task CheckAsync(string output, string source, MediaInfo original, Encoded encoded, CancellationToken ct)
    {
        status.Stage("Checking");

        var converted = await MediaInfo.ReadAsync(output, ct);
        CheckLength(original, converted, encoded);
        CheckTracks(original, converted, encoded);
        CheckPicture(original, converted);

        await Task.WhenAll(
            PlayThroughAsync(output, original, encoded, ct),
            CheckTrackContentAsync(output, original, encoded, ct),
            ComparePictureAsync(output, source, original, encoded, ct));
    }

    private static void CheckLength(MediaInfo original, MediaInfo converted, Encoded encoded)
    {
        // If the end is missing, the header still gives the full length.
        var length = encoded.LastFrame - encoded.FirstFrame + (original.Fps > 0 ? 1 / original.Fps : 0);
        if (original.VideoDuration is { } expected)
        {
            Same("video length", expected, length, 1);
        }
        else if (length < original.Duration - Math.Max(30, original.Duration * 0.02))
        {
            Same("video length", original.Duration, length, 0);
        }

        // The last subtitle can be timed to end after everything else, and formats disagree on whether that counts.
        if (original.Tracks.All(x => x.Type == "audio"))
        {
            Same("length", original.Duration, converted.Duration, 1);
        }
    }

    private static void CheckTracks(MediaInfo original, MediaInfo converted, Encoded encoded)
    {
        Same("number of audio and subtitle tracks", original.Tracks.Count, converted.Tracks.Count);
        Same("number of fonts and pictures", original.Attachments, converted.Attachments);
        Same("number of chapters", original.Chapters, converted.Chapters);

        // In order within each type, which is all that players go by. Subtitles from an MP4 end up after the audio.
        foreach (var (index, (before, after)) in original.Tracks.OrderBy(x => x.Type).Zip(converted.Tracks.OrderBy(x => x.Type)).Index())
        {
            var name = $"{before.Type} track {(before.Type == "audio" ? index : index - original.Tracks.Count(x => x.Type == "audio")) + 1}";
            Same($"{name} type", before.Type, after.Type);
            Same($"{name} language", before.Language ?? "und", after.Language ?? "und");
            Same($"{name} title", before.Title ?? "", after.Title ?? "");
            // The others don't have these flags.
            if (original.IsMatroska)
            {
                Same($"{name} default flag", before.Default, after.Default);
                Same($"{name} forced flag", before.Forced, after.Forced);
            }

            Same($"{name} channels", before.Channels, after.Channels);

            Same($"{name} format", before.Codec == "mov_text" ? "subrip" : before.Codec, after.Codec);

            if (before.Type == "audio" && before.Start is { } start && after.Start is { } newStart)
            {
                // The picture's times are checked while playing it through.
                Same($"{name} start", start - encoded.Start, newStart, 0.05);
            }
        }
    }

    private static void CheckPicture(MediaInfo original, MediaInfo converted)
    {
        Same("video format", "av1", converted.Codec);
        Same("width", original.Width, converted.Width);
        Same("height", original.Height, converted.Height);
        // Containers store it in whole pixels, so it can be a fraction out.
        Same("shape", original.Shape, converted.Shape, original.Shape * 0.003);
        if (original.SteadyFps)
        {
            Same("frame rate", original.Fps, converted.Fps, original.Fps * 0.001);
        }

        if (!original.IsHdr && original.DolbyVisionProfile is null)
        {
            return;
        }

        Same("colour primaries", original.Primaries, converted.Primaries);
        Same("brightness curve", original.Transfer, converted.Transfer);
        Same("colour matrix", original.Matrix, converted.Matrix);
        Same("HDR10+", original.Hdr10Plus, converted.Hdr10Plus);

        if (original.Light is not null)
        {
            Same("HDR10 light levels", original.Light, converted.Light);
        }

        if (original.Mastering is { } a)
        {
            var b = converted.Mastering ?? throw new FileFailedException("lost its HDR10 mastering data");
            Same("HDR10 peak brightness", a.MaxLuminance, b.MaxLuminance, a.MaxLuminance * 0.01);
            Same("HDR10 black level", a.MinLuminance, b.MinLuminance, 0.001);
            double[] before = [a.RedX, a.RedY, a.GreenX, a.GreenY, a.BlueX, a.BlueY, a.WhiteX, a.WhiteY];
            double[] after = [b.RedX, b.RedY, b.GreenX, b.GreenY, b.BlueX, b.BlueY, b.WhiteX, b.WhiteY];
            foreach (var (x, y) in before.Zip(after))
            {
                Same("HDR10 colour range", x, y, 0.001);
            }
        }

        if (original.DolbyVisionProfile is not null)
        {
            Same("Dolby Vision profile", "10.1", $"{converted.DolbyVisionProfile}.{converted.DolbyVisionCompatibility}");
        }
    }

    // Decodes every frame, which catches damage and shows whether each one kept its HDR metadata.
    private async Task PlayThroughAsync(string output, MediaInfo original, Encoded encoded, CancellationToken ct)
    {
        int frames = 0, dolbyVision = 0, hdr10Plus = 0;
        double first = 0, last = 0;

        var result = await Tools.RunAsync(
            ["ffprobe", "-v", "error", "-threads", "0", "-select_streams", "V:0",
                "-show_entries", "frame=pts_time:frame_side_data=side_data_type", "-of", "compact", output],
            ct, onOutput: line =>
            {
                if (!line.StartsWith("frame|pts_time=", StringComparison.Ordinal))
                {
                    return;
                }

                var time = line.AsSpan("frame|pts_time=".Length);
                var end = time.IndexOf('|');
                double.TryParse(end < 0 ? time : time[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out last);
                first = frames == 0 ? last : first;
                dolbyVision += line.Contains("Dolby Vision", StringComparison.Ordinal) ? 1 : 0;
                hdr10Plus += line.Contains("HDR10+", StringComparison.Ordinal) ? 1 : 0;
                if (++frames % 500 == 0)
                {
                    status.Progress((double)frames / encoded.Frames);
                }
            });

        if (result.ExitCode != 0 || result.Messages.Count > 0)
        {
            throw new FileFailedException($"didn't play through cleanly after converting: {result.LastMessages}");
        }

        Same("number of frames", encoded.Frames, frames);
        Same("time of the first frame", encoded.FirstFrame, first, 0.002);
        Same("time of the last frame", encoded.LastFrame, last, 0.002);
        if (original.DolbyVisionProfile is not null)
        {
            Same("frames with Dolby Vision", frames, dolbyVision);
        }

        if (original.Hdr10Plus)
        {
            Same("frames with HDR10+", frames, hdr10Plus);
        }
    }

    // Compares a second of video in five places. Decoding and encoding can both go wrong without an error, and then this
    // is the only thing between a ruined picture and the original being deleted.
    private static async Task ComparePictureAsync(
        string output, string source, MediaInfo original, Encoded encoded, CancellationToken ct)
    {
        // The others can't be relied on to find the same frame.
        if (!(original.IsMatroska || original.IsMp4))
        {
            return;
        }

        const int Places = 5;
        var tries = 0;
        var fromEarlier = false;
        for (var i = 0; i < Places && encoded.Frames > Places; i++)
        {
            // Halfway between two frames, because the stored times are rounded and could fall on either side.
            var frame = (int)(encoded.Frames * (i + 0.5 + 0.1 * tries) / Places);
            var at = (encoded.Times[frame - 1] + encoded.Times[frame]) / 2;

            // Some files list frames as keyframes that aren't, and starting from one of those gives a garbled picture. Playing
            // the minute before passes a real one.
            var runUp = fromEarlier ? Math.Min(at, 60) : 0;

            double? likeness = null;
            const string Prepare = "format=yuv420p10le,settb=1/1000,setpts=N";
            var result = await Tools.RunAsync(
                ["ffmpeg", "-nostdin", "-v", "info", "-nostats",
                    "-seek_timestamp", "1", "-ss", Converter.Seconds(at - runUp + encoded.Start), "-i", source,
                    "-seek_timestamp", "1", "-ss", Converter.Seconds(at), "-i", output,
                    "-lavfi", $"[0:V:0]trim=start={Converter.Seconds(runUp)},{Prepare}[a];[1:V:0]{Prepare}[b];[a][b]psnr", "-frames:v", "24", "-an", "-f", "null", "-"],
                ct, line =>
                {
                    if (Likeness().Match(line) is { Success: true } match)
                    {
                        likeness = match.Groups[1].Value == "inf"
                            ? double.PositiveInfinity
                            : double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    }
                });

            if (result.ExitCode != 0 || likeness is null)
            {
                throw new FileFailedException($"couldn't be compared with the original: {result.LastMessages}");
            }

            if (likeness >= MinLikeness)
            {
                tries = 0;
                fromEarlier = false;
            }
            else if (!fromEarlier)
            {
                fromEarlier = true;
                i--;
            }
            else if (encoded.Damage is not null && tries < 3)
            {
                // Probably where the damage is. Starting in the middle of that decodes it differently, so look further on.
                tries++;
                fromEarlier = false;
                i--;
            }
            else
            {
                throw new FileFailedException(string.Create(CultureInfo.InvariantCulture,
                    $"doesn't look like the original at {TimeSpan.FromSeconds(at):h\\:mm\\:ss} (PSNR {likeness:0.0} dB)"));
            }
        }
    }

    // In decibels. Good conversions come out at 35 or more, different pictures at under 25, and ones that are a frame out
    // mostly below 30 unless little is moving.
    private const double MinLikeness = 30;

    [GeneratedRegex(@"PSNR y:([\d.]+|inf)")]
    private static partial Regex Likeness();

    // Matroska and MP4 hold tracks in the same form, so a copied track should match byte for byte. Older formats
    // wrap them differently, and there the checks above have to do.
    private async Task CheckTrackContentAsync(string output, MediaInfo original, Encoded encoded, CancellationToken ct)
    {
        if (encoded.TrackHashes is null || !(original.IsMatroska || original.IsMp4))
        {
            return;
        }

        var hashes = Path.Combine(_settings.WorkDir, "output.hashes");
        var result = await Tools.RunAsync(
            ["ffmpeg", "-nostdin", "-v", "error", "-y", "-i", output, .. Converter.HashOptions(original), hashes], ct);
        if (result.ExitCode != 0)
        {
            throw new FileFailedException($"couldn't read back its audio and subtitles: {result.LastMessages}");
        }

        var before = ParseHashes(encoded.TrackHashes);
        var after = ParseHashes(await File.ReadAllTextAsync(hashes, ct));
        Same("number of audio and subtitle tracks", before.Count, after.Count);
        for (var i = 0; i < before.Count; i++)
        {
            Same($"content of audio or subtitle track {i + 1}", before[i], after[i]);
        }
    }

    // One line per track, audio first and then subtitles: its number, size and hash. MP4 adds more hashes for details
    // that Matroska stores elsewhere.
    private static List<string> ParseHashes(string text) =>
    [
        .. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(x => !x.StartsWith('#'))
            .Select(x => string.Join(' ', x.Split(',', StringSplitOptions.TrimEntries).Take(3)))
    ];

    private static void Same<T>(string what, T before, T after)
    {
        if (!EqualityComparer<T>.Default.Equals(before, after))
        {
            throw new FileFailedException($"changed when converted: {what} was {before}, now {after?.ToString() ?? "missing"}");
        }
    }

    private static void Same(string what, double before, double after, double tolerance)
    {
        if (Math.Abs(before - after) > tolerance)
        {
            throw new FileFailedException(string.Create(CultureInfo.InvariantCulture,
                $"changed when converted: {what} was {before:0.###}, now {after:0.###}"));
        }
    }
}
