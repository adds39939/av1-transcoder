using System.Globalization;
using System.Text;

namespace Av1Transcoder.Ui;

/// <summary>Writes the figures for Prometheus in its text format.</summary>
public static class Metrics
{
    public static string Write(Snapshot snapshot)
    {
        var text = new StringBuilder();
        Add(text, "transcoder_up", "gauge", "Whether the transcoder is running.", snapshot.IsRunning ? 1 : 0);

        // Leave the rest out when it's down, so graphs show a gap and not the last thing it was doing.
        if (!snapshot.IsRunning || snapshot.Status is not { } status)
        {
            return text.ToString();
        }

        var current = status.Current;
        Add(text, "transcoder_busy", "gauge", "Whether a file is being worked on.", current is null ? 0 : 1);
        Add(text, "transcoder_progress_ratio", "gauge", "Progress through the current stage, 0 to 1.", current?.Progress ?? 0);
        Add(text, "transcoder_encode_fps", "gauge", "Frames converted per second.", status.IsPaused ? 0 : current?.Fps ?? 0);
        Add(text, "transcoder_stage_seconds_left", "gauge", "Estimated time left in the current stage.", current?.SecondsLeft ?? 0);
        Add(text, "transcoder_paused", "gauge", "Whether someone has paused it.", status.IsPaused ? 1 : 0);
        Add(text, "transcoder_waiting", "gauge", "Whether it's stopped until there's more free space.", status.Waiting is null ? 0 : 1);
        Add(text, "transcoder_queue_files", "gauge", "Files waiting, not counting the current one.", status.QueueCount);
        Add(text, "transcoder_queue_bytes", "gauge", "Size of the files waiting.", status.QueueBytes);
        Add(text, "transcoder_kept_originals_bytes", "gauge", "Size of the originals kept after converting.", status.KeptOriginalsBytes);
        Add(text, "transcoder_kept_originals_limit_bytes", "gauge", "Size at which the oldest originals are deleted, or it stops.", status.KeepOriginalsLimitBytes);
        Add(text, "transcoder_source_bytes_total", "counter", "Size of converted files before converting.", status.Totals.SourceBytes);
        Add(text, "transcoder_output_bytes_total", "counter", "Size of converted files after converting.", status.Totals.OutputBytes);

        text.Append("# HELP transcoder_files_total Files finished, by result.\n# TYPE transcoder_files_total counter\n");
        (string Result, int Count)[] results =
            [(Results.Converted, status.Totals.Converted), (Results.Moved, status.Totals.Moved), (Results.Failed, status.Totals.Failed)];
        foreach (var (result, count) in results)
        {
            text.Append(CultureInfo.InvariantCulture, $"transcoder_files_total{{result=\"{result}\"}} {count}\n");
        }

        return text.ToString();
    }

    private static void Add(StringBuilder text, string name, string type, string help, double value) =>
        text.Append(CultureInfo.InvariantCulture, $"# HELP {name} {help}\n# TYPE {name} {type}\n{name} {value}\n");
}
