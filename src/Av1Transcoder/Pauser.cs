using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;

namespace Av1Transcoder;

/// <summary>
/// Pauses when the web UI asks for it. The UI leaves a file saying how, which is still there after a restart. The programs
/// working on the current file are frozen where they are, so nothing they've done is lost.
/// </summary>
sealed partial class Pauser(IOptions<Settings> options, ILogger<Pauser> logger) : BackgroundService
{
    private const int Freeze = 19, Thaw = 18; // SIGSTOP and SIGCONT

    private readonly string _folder = options.Value.ControlDir;
    private readonly Stopwatch _active = Stopwatch.StartNew();
    private volatile PauseMode _mode;

    public PauseMode Mode => _mode;

    /// <summary>Time that passed without counting pauses, for working out speeds.</summary>
    public TimeSpan Active => _active.Elapsed;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Files.CreateFolder(_folder);
        Update();
        return base.StartAsync(cancellationToken);
    }

    /// <summary>Holds up work that this process does itself, such as copying.</summary>
    public async ValueTask WaitAsync(CancellationToken ct)
    {
        while (_mode == PauseMode.Now)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            Update();
        }
    }

    private void Update()
    {
        var before = _mode;
        try
        {
            _mode = PauseFile.Read(_folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("couldn't find out whether to pause: {err}", ex.Message);
        }

        if (_mode == PauseMode.Now)
        {
            // Every time, because a program may have been starting just as the others were frozen.
            _active.Stop();
            SignalPrograms(Freeze);
        }
        else if (before == PauseMode.Now)
        {
            SignalPrograms(Thaw);
            _active.Start();
        }

        if (_mode != before)
        {
            logger.LogInformation("{change}", _mode switch
            {
                PauseMode.Now => "paused",
                PauseMode.AfterFile => "pausing after the current file",
                _ => "resumed"
            });
        }
    }

    // Everything this process started, and everything those started in turn.
    private static void SignalPrograms(int signal)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(folder), out var id) && ReadParent(folder) is { } parent)
            {
                (children.TryGetValue(parent, out var list) ? list : children[parent] = []).Add(id);
            }
        }

        var next = new Queue<int>([Environment.ProcessId]);
        while (next.TryDequeue(out var parent))
        {
            foreach (var id in children.GetValueOrDefault(parent) ?? [])
            {
                _ = Kill(id, signal);
                next.Enqueue(id);
            }
        }
    }

    // "123 (name) S 45 ...", where 45 is the parent. The name can contain anything, brackets included.
    private static int? ReadParent(string folder)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(folder, "stat"));
            return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // It finished in the meantime.
        }
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int process, int signal);
}
