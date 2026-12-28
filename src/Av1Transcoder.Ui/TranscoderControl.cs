namespace Av1Transcoder.Ui;

/// <summary>
/// Asks the transcoder to pause or carry on, or to convert a damaged file anyway. These are the only things the page can
/// change.
/// </summary>
public sealed class TranscoderControl(IConfiguration configuration, ILogger<TranscoderControl> logger)
{
    private readonly string _folder = configuration["CONTROL_DIR"] ?? "/control";

    /// <summary>What was last asked for. The transcoder follows within a second.</summary>
    public PauseMode Pause
    {
        get
        {
            try
            {
                return PauseFile.Read(_folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return PauseMode.None;
            }
        }
    }

    /// <summary>Returns false if it couldn't be done, like the others here.</summary>
    public bool AskToPause(PauseMode mode) => Try(() => PauseFile.Write(_folder, mode));

    /// <summary>Whether this file is going to be converted despite the damage.</summary>
    public bool KeepsDamage(HistoryEntry entry) => DamagedRequest.Exists(_folder, entry.Path);

    public bool AskToKeepDamage(HistoryEntry entry, bool keep) => Try(() =>
    {
        if (keep)
        {
            new DamagedRequest(entry.Path, entry.FromLibrary).Write(_folder);
        }
        else
        {
            DamagedRequest.Delete(_folder, entry.Path);
        }
    });

    private bool Try(Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError("couldn't write to the transcoder's control folder: {err}", ex.Message);
            return false;
        }
    }
}
