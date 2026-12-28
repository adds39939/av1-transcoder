using System.Globalization;

namespace Av1Transcoder;

/// <summary>
/// Matches Dolby Vision metadata to frames by their times. Normally counting is enough, but if a frame has no metadata, or can't
/// be decoded because of damage, everything after it would get the wrong metadata.
/// </summary>
static class Rpu
{
    /// <summary>
    /// Takes every packet's metadata out of a file. The first output has the metadata of all packets in a row, and the second
    /// lists the time and size of each. The third lists all frames, including those without metadata.
    /// </summary>
    public static string[] ExtractCommand(string source, string data, string list, string frames)
    {
        // The decoding times made up for damaged parts can go backwards. ffmpeg would fix that by changing the real times.
        const string Times = "setts=pts=PTS:dts=N-1000000000";
        string[] all = ["-map", "0:V:0", "-c", "copy", "-copyinkf", "-bsf:v"];
        string[] copy = [.. all, $"{Times},filter_units=pass_types=62"];
        return ["ffmpeg", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:2", "-stats_period", "2", "-y", "-copyts",
            "-i", source, .. copy, "-f", "data", data, .. copy, "-f", "framecrc", list, .. all, Times, "-f", "framecrc", frames];
    }

    /// <summary>When each frame in a list from <see cref="ExtractCommand"/> is shown, in the order they're shown.</summary>
    public static List<double> ReadTimes(string list) => [.. ReadPackets(list).Select(x => x.Time).Order()];

    /// <summary>Writes the metadata for a list of frames, in the format that dovi_tool uses for files with only that.</summary>
    /// <param name="frames">When each frame is shown.</param>
    /// <param name="neutral">Metadata made with <see cref="NeutralSettings"/>, for long stretches that have none.</param>
    /// <param name="longest">How many frames in a row can use the metadata of the one before them.</param>
    /// <returns>How many frames had none of their own, and how many of those got neutral metadata.</returns>
    public static (int Missing, int Neutral) WriteFor(IReadOnlyList<double> frames, string data, string list, string neutral, int longest, string output)
    {
        var all = Read(data, list);
        if (all.Count == 0)
        {
            throw new FileFailedException("has no Dolby Vision metadata that can be read");
        }

        var own = frames.Select(x => all.TryGetValue(Key(x), out var found) && found.TryDequeue(out var metadata) ? metadata : (ReadOnlyMemory<byte>?)null).ToList();
        // The first is for the start of a scene, and the second for the rest of it.
        var (start, rest) = ReadNeutral(neutral);
        var replaced = 0;
        using var file = File.Create(output);
        for (var i = 0; i < own.Count;)
        {
            if (own[i] is { } metadata)
            {
                Write(metadata);
                i++;
                continue;
            }

            var end = own.FindIndex(i, x => x is not null) is >= 0 and var next ? next : own.Count;
            var hold = end - i <= longest && i > 0 ? own[i - 1] : null;
            replaced += hold is null ? end - i : 0;
            for (var first = i; i < end; i++)
            {
                Write(hold ?? (i == first ? start : rest));
            }
        }

        return (own.Count(x => x is null), replaced);

        void Write(ReadOnlyMemory<byte> metadata)
        {
            file.Write(Separator);
            file.Write(metadata.Span);
        }
    }

    /// <summary>
    /// Settings for dovi_tool to make metadata that suits any scene. It says the picture can get as bright as the screen it was
    /// made on, which is what players assume for HDR10 as well.
    /// </summary>
    public static string NeutralSettings(MediaInfo media)
    {
        var (darkest, brightest) = (media.Mastering?.MinLuminance ?? 0.0001, media.Mastering?.MaxLuminance ?? 1000);
        // Brightness on the scale that HDR uses, from 0 to 4095 for 10,000 nits.
        var power = Math.Pow(Math.Min(brightest, 10_000) / 10_000, 0.1593017578125);
        var max = (int)Math.Round(Math.Pow((0.8359375 + 18.8515625 * power) / (1 + 18.6875 * power), 78.84375) * 4095);
        // About 10 nits, the lowest that Dolby's own tools write. Most scenes have it.
        const int Average = 1229;
        return $$"""
            {
              "cm_version": "V29", "profile": "8.1", "length": 2,
              "level6": {
                "max_display_mastering_luminance": {{Math.Round(brightest)}}, "min_display_mastering_luminance": {{Math.Round(darkest * 10_000)}},
                "max_content_light_level": {{media.Light?.Max ?? 0}}, "max_frame_average_light_level": {{media.Light?.Average ?? 0}}
              },
              "default_metadata_blocks": [ { "Level1": { "min_pq": 0, "max_pq": {{max}}, "avg_pq": {{Average}} } } ]
            }
            """;
    }

    private static ReadOnlySpan<byte> Separator => [0, 0, 0, 1];

    private static (ReadOnlyMemory<byte> First, ReadOnlyMemory<byte> Second) ReadNeutral(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var second = bytes.AsSpan(Separator.Length).IndexOf(Separator) + Separator.Length;
        return (bytes.AsMemory(Separator.Length, second - Separator.Length), bytes.AsMemory(second + Separator.Length));
    }

    // By time. Damaged files can have several packets with the same one.
    private static Dictionary<long, Queue<ReadOnlyMemory<byte>>> Read(string data, string list)
    {
        var bytes = File.ReadAllBytes(data);
        var all = new Dictionary<long, Queue<ReadOnlyMemory<byte>>>();
        var start = 0;
        foreach (var (time, size) in ReadPackets(list))
        {
            if (FindLast(bytes.AsMemory(start, size)) is { } metadata)
            {
                var key = Key(time);
                (all.TryGetValue(key, out var queue) ? queue : all[key] = []).Enqueue(metadata);
            }

            start += size;
        }

        return all;
    }

    private static IEnumerable<(double Time, int Size)> ReadPackets(string list)
    {
        var tick = 0.0;
        foreach (var line in File.ReadLines(list))
        {
            // "#tb 0: 1/1000", and then "0, dts, pts, duration, size, checksum" for each packet.
            if (line.StartsWith("#tb 0:", StringComparison.Ordinal))
            {
                var parts = line["#tb 0:".Length..].Split('/');
                tick = double.Parse(parts[0], CultureInfo.InvariantCulture) / double.Parse(parts[1], CultureInfo.InvariantCulture);
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            var fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (!long.TryParse(fields[2], CultureInfo.InvariantCulture, out var time))
            {
                throw new FileFailedException("doesn't say when each frame is shown, so its Dolby Vision metadata can't be matched to them");
            }

            yield return (time * tick, int.Parse(fields[4], CultureInfo.InvariantCulture));
        }
    }

    private static long Key(double seconds) => (long)Math.Round(seconds * 10_000);

    // Two frames can end up stuck together, and decoders go by the last one.
    private static ReadOnlyMemory<byte>? FindLast(ReadOnlyMemory<byte> packet)
    {
        ReadOnlySpan<byte> separator = [0, 0, 1];
        for (var end = packet.Length; packet.Span[..end].LastIndexOf(separator) is >= 0 and var at; end = at)
        {
            var unit = packet[(at + separator.Length)..end];
            unit = unit[..unit.Span.TrimEnd((byte)0).Length];
            // Without its two byte header, which dovi_tool leaves out as well.
            if (unit.Length > 2 && IsIntact(unit.Span[2..]))
            {
                return unit[2..];
            }
        }

        return null;
    }

    // It starts with 25, and ends with a checksum and 128.
    private static bool IsIntact(ReadOnlySpan<byte> escaped)
    {
        // Two zeros in a row are followed by a 3, so that they don't look like the start of something else.
        Span<byte> rpu = new byte[escaped.Length];
        var (length, zeros) = (0, 0);
        foreach (var value in escaped)
        {
            if (zeros >= 2 && value == 3)
            {
                zeros = 0;
                continue;
            }

            zeros = value == 0 ? zeros + 1 : 0;
            rpu[length++] = value;
        }

        rpu = rpu[..length];
        if (length < 7 || rpu[0] != 25 || rpu[^1] != 128)
        {
            return false;
        }

        var crc = uint.MaxValue;
        foreach (var value in rpu[1..^5])
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }

        return crc == System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(rpu[^5..^1]);
    }
}
