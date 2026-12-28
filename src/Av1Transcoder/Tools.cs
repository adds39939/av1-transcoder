using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Av1Transcoder;

/// <summary>The file itself can't be converted. It goes to _failed with this message.</summary>
sealed class FileFailedException(string message) : Exception(message.Length > 300 ? message[..300] + "…" : message);

/// <summary>There's no room to carry on. Nothing is wrong with the file, so it's retried later.</summary>
sealed class OutOfSpaceException() : Exception("the disk is full");

/// <summary>A program crashed, which can happen without anything being wrong with the file.</summary>
sealed class ToolCrashedException(string message) : Exception(message);

sealed record ToolResult(int ExitCode, string Output, IReadOnlyList<string> Messages)
{
    public string LastMessages => string.Join("; ", Messages.TakeLast(3)) is { Length: > 0 } text ? text : $"exit code {ExitCode}";
}

static partial class Tools
{
    // 128 plus the signal that ended it: illegal instruction, abort, bus error, arithmetic, killed and segmentation fault.
    private static readonly int[] CrashCodes = [132, 134, 135, 136, 137, 139];

    private const string NoSpace = "No space left on device";

    public static Task<ToolResult> PipeAsync(
        IReadOnlyList<string> producer, IReadOnlyList<string> consumer,
        CancellationToken ct, Action<string>? onMessage = null) =>
        RunScriptAsync($"{Quote(producer)} | {Quote(consumer)}", ct, onMessage);

    /// <summary>
    /// Runs commands joined together in bash, so the kernel moves the video between them instead of it going through
    /// this process. Fails if any part of a pipe does.
    /// </summary>
    public static Task<ToolResult> RunScriptAsync(string script, CancellationToken ct, Action<string>? onMessage = null) =>
        RunAsync(["bash", "-c", $"set -o pipefail; {script}"], ct, onMessage);

    /// <summary>Writes a command so bash takes every part of it literally.</summary>
    public static string Quote(IEnumerable<string> command) =>
        string.Join(' ', command.Select(x => $"'{x.Replace("'", @"'\''")}'"));

    /// <summary>
    /// Runs a command to completion. Standard error is passed to <paramref name="onMessage"/> line by line and
    /// its tail is kept for error reports. Standard output is collected, or passed to <paramref name="onOutput"/>.
    /// </summary>
    public static async Task<ToolResult> RunAsync(
        IReadOnlyList<string> command, CancellationToken ct,
        Action<string>? onMessage = null, Action<string>? onOutput = null)
    {
        var start = new ProcessStartInfo(command[0], command.Skip(1))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // Only errors, not the settings banner SVT-AV1 prints for every encode.
        start.Environment["SVT_LOG"] = "1";

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {command[0]}");
        process.StandardInput.Close();

        var output = new StringBuilder();
        var messages = new Queue<string>();
        var outOfSpace = false;

        var readOutput = ReadLinesAsync(process.StandardOutput, line =>
        {
            if (onOutput is null)
            {
                output.AppendLine(line);
            }
            else
            {
                onOutput(line);
            }
        });

        var readMessages = ReadLinesAsync(process.StandardError, text =>
        {
            // NVEncC colours its messages even when they don't go to a terminal.
            var line = text.Contains('\e') ? TerminalColor().Replace(text, "") : text;
            outOfSpace |= line.Contains(NoSpace, StringComparison.Ordinal);
            onMessage?.Invoke(line);

            // Skip ffmpeg's progress reports, which would push everything useful out of the tail.
            if (!IsProgress(line) && !string.IsNullOrWhiteSpace(line))
            {
                messages.Enqueue(line.Trim());
                if (messages.Count > 20)
                {
                    messages.Dequeue();
                }
            }
        });

        try
        {
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(readOutput, readMessages);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }

        if (process.ExitCode != 0 && (outOfSpace || output.ToString().Contains(NoSpace, StringComparison.Ordinal)))
        {
            throw new OutOfSpaceException();
        }

        var result = new ToolResult(process.ExitCode, output.ToString(), [.. messages]);
        return CrashCodes.Contains(result.ExitCode)
            ? throw new ToolCrashedException($"{(command[0] == "bash" ? "a program" : command[0])} crashed: {result.LastMessages}")
            : result;
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            onLine(line);
        }
    }

    [GeneratedRegex(@"\e\[[0-9;]*m")]
    private static partial Regex TerminalColor();

    // ffmpeg -progress prints bare key=value lines, such as frame=120 or speed=1.5x.
    public static bool IsProgress(string line)
    {
        var equals = line.IndexOf('=');
        return equals > 0 && line.AsSpan(0, equals).IndexOfAnyExcept(ProgressKeyChars) < 0;
    }

    private static readonly System.Buffers.SearchValues<char> ProgressKeyChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");
}
