namespace Av1Transcoder;

/// <summary>Decides what to do with a file from its headers alone.</summary>
static class Rules
{
    // Above this, 1080p is a disc copy whatever its name says.
    private const double RemuxBitsPerSecond = 20e6;

    /// <summary>Why the file should move across as it is, or null if it's worth trying to convert.</summary>
    public static string? ReasonToKeep(MediaInfo media)
    {
        if (media.Codec == "av1")
        {
            return "already AV1";
        }

        if (media.VideoTracks > 1)
        {
            return "has more than one video track";
        }

        // AV1 has no interlaced mode, and converting would mean deinterlacing for good.
        if (media.FieldOrder is "tt" or "bb" or "tb" or "bt")
        {
            return "interlaced";
        }

        if (media.PixelFormat is not ("yuv420p" or "yuv420p10le"))
        {
            return $"uses the {media.PixelFormat} pixel format, which wouldn't survive conversion";
        }

        if (media.UndeclaredDolbyVision)
        {
            return "has Dolby Vision data that its container doesn't mention, so it would be lost";
        }

        // Only the kinds with an HDR10 base picture can become 10.1 with an HDR10 fallback.
        if (media.DolbyVisionProfile is { } profile && !(profile == 7 || (profile == 8 && media.DolbyVisionCompatibility is 1 or 6)))
        {
            return $"Dolby Vision {profile}.{media.DolbyVisionCompatibility} has no HDR10 fallback to keep";
        }

        if (media.Hdr10Plus && (media.Codec != "hevc" || media.Transfer != "smpte2084"))
        {
            return $"HDR10+ in {media.Codec} isn't supported";
        }

        return null;
    }

    public static int Crf(MediaInfo media, string name, EncoderChoice encoder)
    {
        var remux = name.Contains("remux", StringComparison.OrdinalIgnoreCase)
            || media.Bytes * 8 / media.Duration >= RemuxBitsPerSecond;
        return media.IsUhd || media.IsHdr || media.DolbyVisionProfile is not null || remux ? encoder.CrfHigh : encoder.CrfStandard;
    }
}
