using System.Globalization;

namespace Av1Transcoder;

/// <summary>
/// Finds the frames that damage has garbled, so they can be left out. ffmpeg fills in what it doesn't have with grey, which
/// flashes on the screen. Without those frames players keep showing the last good picture until the next one.
/// </summary>
static class GarbledFrames
{
    /// <param name="all">When each frame is shown, for everything that can be decoded.</param>
    /// <param name="trusted">The same, for the ones ffmpeg shows normally. After damage it can leave out seconds of good ones.</param>
    /// <param name="keyframes">The same, for the ones that don't depend on others. Whatever is shown after one is good again.</param>
    /// <param name="longest">The most time there can be between two frames without any missing.</param>
    /// <returns>The first and last of each group of garbled frames.</returns>
    public static List<(double First, double Last)> Find(
        IReadOnlyList<double> all, IEnumerable<double> trusted, IEnumerable<double> keyframes, double longest)
    {
        var (trust, keys) = (trusted.Select(Key).ToHashSet(), keyframes.Select(Key).ToHashSet());
        bool IsKeyframe(int i) => keys.Contains(Key(all[i]));
        bool IsTrusted(int i) => trust.Contains(Key(all[i]));
        bool IsAfterGap(int i) => i > 0 && all[i] - all[i - 1] > longest;

        // The last frame before missing ones can be cut short, even if it's a keyframe, and ffmpeg doesn't notice. A video that
        // was edited can lack a single frame here and there without being damaged.
        bool IsCutShort(int i) => i + 1 < all.Count && IsAfterGap(i + 1)
            && (IsKeyframe(i + 1) || !IsTrusted(i + 1) || all[i + 1] - all[i] > longest * 2);

        var found = new List<(double First, double Last)>();
        // The first frames of a file can depend on some from before it begins.
        var state = State.Garbled;
        for (var i = 0; i < all.Count; i++)
        {
            var previous = state;
            state = IsCutShort(i) ? State.Garbled
                : IsKeyframe(i) ? state == State.Good && !IsAfterGap(i) ? State.Good : State.Recovered
                : IsTrusted(i) ? State.Good
                : state == State.Recovered && !IsAfterGap(i) ? State.Recovered
                : State.Garbled;

            if (state != State.Garbled)
            {
                continue;
            }

            if (previous == State.Garbled && found.Count > 0)
            {
                found[^1] = (found[^1].First, all[i]);
            }
            else
            {
                found.Add((all[i], all[i]));
            }
        }

        return found;
    }

    /// <summary>An ffmpeg filter that leaves them out.</summary>
    public static string Filter(IReadOnlyList<(double First, double Last)> garbled)
    {
        // Halfway to the next millisecond, as times are stored in those.
        var ranges = garbled.Select(x => string.Create(CultureInfo.InvariantCulture, $"between(t,{x.First - 0.0005:0.0000},{x.Last + 0.0005:0.0000})"));
        return garbled.Count == 0 ? $"select='{InOrder}'" : $"select='({InOrder})*not({string.Join('+', ranges)})'";
    }

    /// <summary>
    /// Some garbled frames come out after ones that belong later. By then it's too late to show them.
    /// </summary>
    public const string InOrder = "isnan(prev_selected_pts)+gt(pts,prev_selected_pts)";

    private static long Key(double seconds) => (long)Math.Round(seconds * 10_000);

    private enum State
    {
        Good,
        Garbled,

        /// <summary>Good again since a keyframe, though ffmpeg still leaves the frames out.</summary>
        Recovered
    }
}
