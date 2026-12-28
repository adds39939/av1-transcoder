namespace Av1Transcoder;

/// <summary>Command lines for NVEncC, which encodes on an Nvidia graphics card.</summary>
static class Nvenc
{
    /// <summary>Takes raw video on standard input.</summary>
    public static readonly string[] FromPipe = ["--y4m", "-i", "-"];

    /// <summary>Has the graphics card decode the file too, which is about twice as fast.</summary>
    public static string[] FromFile(string source) => ["--avhw", "-i", source, "--avsync", "vfr"];

    /// <summary>
    /// Whether the graphics card can be trusted to decode this one. The formats that make up nearly all of a library are
    /// exactly defined, so every decoder gives the same picture.
    /// </summary>
    public static bool CanDecode(MediaInfo media) =>
        (media.IsMatroska || media.IsMp4) && !media.HasFullEnhancementLayer
        && (media.Codec == "hevc" || (media.Codec == "h264" && media.PixelFormat == "yuv420p"));

    /// <param name="quality">Works like a CRF, but on a scale of its own.</param>
    public static string[] Command(string[] input, MediaInfo media, int quality, string output) =>
    [
        "nvencc", .. input, "--codec", "av1", "--output-depth", "10", "--preset", "P5", "--tune", "hq",
        "--qvbr", $"{quality}",
        // Left alone, it holds 4K to 20 Mbit/s, which isn't enough for heavy grain.
        "--max-bitrate", "100000",
        "--gop-len", $"{(media.Fps > 0 ? (int)Math.Round(media.Fps * 5) : 120)}",
        // Has several of the card's encoders share each frame. It costs about 2% in size.
        "--split-enc", media.IsUhd ? "forced_3" : media.Height >= 700 ? "forced_2" : "disable",
        .. ColorOptions(media),
        "--log-level", "warn", "--output", output
    ];

    private static List<string> ColorOptions(MediaInfo media)
    {
        List<string> options = [];
        void Add(string option, string? name, Dictionary<string, int> codes)
        {
            if (name is not null && codes.ContainsKey(name))
            {
                options.AddRange([option, name]);
            }
        }

        Add("--colorprim", media.Primaries, ColorCodes.Primaries);
        Add("--transfer", media.Transfer, ColorCodes.Transfer);
        Add("--colormatrix", media.Matrix, ColorCodes.Matrix);
        options.AddRange(["--colorrange", media.Range == "pc" ? "full" : "limited"]);
        if (media.ChromaLocation == "topleft")
        {
            options.AddRange(["--chromaloc", "2"]);
        }

        if (media.Mastering is { } m)
        {
            static int Units(double value, int perUnit) => (int)Math.Round(value * perUnit);
            static string Point(double x, double y) => $"({Units(x, 50000)},{Units(y, 50000)})";
            options.AddRange(["--master-display", $"G{Point(m.GreenX, m.GreenY)}B{Point(m.BlueX, m.BlueY)}R{Point(m.RedX, m.RedY)}"
                + $"WP{Point(m.WhiteX, m.WhiteY)}L({Units(m.MaxLuminance, 10000)},{Units(m.MinLuminance, 10000)})"]);
        }

        if (media.Light is { } light)
        {
            options.AddRange(["--max-cll", $"{light.Max},{light.Average}"]);
        }

        return options;
    }
}

/// <summary>The standard number behind each of ffmpeg's colour names, for the ones NVEncC knows by the same name.</summary>
static class ColorCodes
{
    public static readonly Dictionary<string, int> Primaries = new()
    {
        ["bt709"] = 1, ["bt470m"] = 4, ["bt470bg"] = 5, ["smpte170m"] = 6, ["smpte240m"] = 7, ["film"] = 8, ["bt2020"] = 9
    };

    public static readonly Dictionary<string, int> Transfer = new()
    {
        ["bt709"] = 1, ["bt470m"] = 4, ["bt470bg"] = 5, ["smpte170m"] = 6, ["smpte240m"] = 7, ["linear"] = 8, ["log100"] = 9,
        ["log316"] = 10, ["iec61966-2-4"] = 11, ["bt1361e"] = 12, ["iec61966-2-1"] = 13, ["bt2020-10"] = 14, ["bt2020-12"] = 15,
        ["smpte2084"] = 16, ["arib-std-b67"] = 18
    };

    public static readonly Dictionary<string, int> Matrix = new()
    {
        ["bt709"] = 1, ["fcc"] = 4, ["bt470bg"] = 5, ["smpte170m"] = 6, ["smpte240m"] = 7, ["bt2020nc"] = 9, ["bt2020c"] = 10
    };
}
