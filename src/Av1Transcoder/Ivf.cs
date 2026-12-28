using System.Buffers.Binary;

namespace Av1Transcoder;

/// <summary>Bare AV1 video, as NVEncC writes it.</summary>
static class Ivf
{
    private const int TemporalDelimiter = 2, SequenceHeader = 1;

    /// <summary>
    /// Says in the file which level of player it needs, and returns the number of frames. A level limits both the size of
    /// the picture and the bitrate. NVENC enforces the bitrate, which would blur grain in 4K, or else marks the video as
    /// beyond every level, which a player could refuse. This goes by the size alone, as SVT-AV1 does.
    /// </summary>
    public static int SetLevel(string path, MediaInfo media)
    {
        var level = Level(media);
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);

        // A 32 byte header, then for each frame its size, its time and the frame itself.
        Span<byte> start = stackalloc byte[12 + 64];
        var count = 0;
        for (long at = 32; at < file.Length; count++)
        {
            file.Position = at;
            var read = file.ReadAtLeast(start, 12, throwOnEndOfStream: true);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(start);
            if (SetLevel(start[12..(int)Math.Min(read, 12 + size)], level) is { } changed)
            {
                file.Position = at + 12 + changed;
                file.WriteByte(start[12 + changed]);
            }

            at += 12 + size;
        }

        return count;
    }

    // The sequence header comes first in every frame that has one. Returns where the changed byte is.
    private static int? SetLevel(Span<byte> frame, int level)
    {
        for (var at = 0; at + 2 < frame.Length;)
        {
            var type = frame[at] >> 3 & 15;
            at += (frame[at] & 4) != 0 ? 2 : 1;
            int length = 0, shift = 0;
            do
            {
                length |= (frame[at] & 127) << shift;
                shift += 7;
            }
            while ((frame[at++] & 128) != 0);

            if (type == TemporalDelimiter)
            {
                at += length;
                continue;
            }

            if (type != SequenceHeader)
            {
                return null;
            }

            // Bits 0 to 23: profile (3), still picture (1), short header (1), timing (1), display delay (1), number of
            // operating points (5) and what the first one covers (12). Its level (5) and tier (1) come next.
            if ((frame[at] & 0b0001_1110) != 0)
            {
                throw new InvalidDataException("the encoder wrote a sequence header with parts that weren't expected");
            }

            // Below level 4.0 there's no tier, so a higher one wouldn't fit. Those are rare, and right as they are.
            if (frame[at + 3] >> 3 <= 7)
            {
                return null;
            }

            frame[at + 3] = (byte)(level << 3 | frame[at + 3] & 0b011);
            return at + 3;
        }

        return null;
    }

    // The numbers AV1 gives to levels 4.0, 4.1, 5.0, 5.1, 5.2 and 6.0, with the largest picture and most pixels a second.
    // Every AV1 player can do 4.0, so there's no need to go lower for small pictures.
    private static int Level(MediaInfo media)
    {
        long pixels = (long)media.Width * media.Height;
        var rate = pixels * media.Fps;
        ReadOnlySpan<(int Level, long Pixels, long Rate)> levels =
        [
            (8, 2_359_296, 70_778_880), (9, 2_359_296, 141_557_760),
            (12, 8_912_896, 267_386_880), (13, 8_912_896, 534_773_760), (14, 8_912_896, 1_069_547_520)
        ];
        foreach (var (level, maxPixels, maxRate) in levels)
        {
            if (pixels <= maxPixels && rate <= maxRate)
            {
                return level;
            }
        }

        return 16;
    }
}
