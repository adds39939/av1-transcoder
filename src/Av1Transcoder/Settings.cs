namespace Av1Transcoder;

/// <summary>What does the encoding.</summary>
enum Encoder
{
    Cpu,
    /// <summary>An Nvidia graphics card with AV1 encoders, which are in the 40 series and up.</summary>
    Gpu
}

/// <summary>Set by environment variables. The limits are in Program.cs.</summary>
sealed class Settings
{
    [ConfigurationKeyName("TRANSCODE_DIR")]
    public string TranscodeDir { get; set; } = "/transcode";

    [ConfigurationKeyName("MEDIA_DIR")]
    public string MediaDir { get; set; } = "/media";

    [ConfigurationKeyName("STATUS_DIR")]
    public string StatusDir { get; set; } = "/status";

    [ConfigurationKeyName("ENCODER")]
    public Encoder Encoder { get; set; } = Encoder.Cpu;

    /// <summary>
    /// Quality for 4K, HDR and remuxes. Lower is better and bigger. The defaults depend on the encoder, see <see cref="EncoderChoice"/>.
    /// </summary>
    [ConfigurationKeyName("CRF_HIGH")]
    public int? CrfHigh { get; set; }

    /// <summary>Quality for everything else.</summary>
    [ConfigurationKeyName("CRF_STANDARD")]
    public int? CrfStandard { get; set; }

    /// <summary>Speed of the CPU encoder. Lower is slower and slightly smaller.</summary>
    [ConfigurationKeyName("PRESET")]
    public int Preset { get; set; } = 8;

    [ConfigurationKeyName("MIN_SAVING_PERCENT")]
    public double MinSavingPercent { get; set; } = 10;

    /// <summary>How long a file has to stay the same before it counts as finished copying.</summary>
    [ConfigurationKeyName("SETTLE_SECONDS")]
    public double SettleSeconds { get; set; } = 60;

    [ConfigurationKeyName("KEEP_ORIGINALS_GB")]
    public double KeepOriginalsGb { get; set; } = 150;

    /// <summary>Stop once there are that many originals, until someone clears them, instead of deleting the oldest.</summary>
    [ConfigurationKeyName("PAUSE_WHEN_FULL")]
    public bool PauseWhenFull { get; set; }

    [ConfigurationKeyName("MIN_FREE_GB")]
    public double MinFreeGb { get; set; } = 20;

    public TimeSpan Settle => TimeSpan.FromSeconds(SettleSeconds);
    public long KeepOriginalsBytes => (long)(KeepOriginalsGb * 1e9);
    public long MinFreeBytes => (long)(MinFreeGb * 1e9);

    // Everything in the drop folder that isn't something to process starts with an underscore.
    public string WorkDir => Path.Combine(TranscodeDir, "_work");
    public string DoneDir => Path.Combine(TranscodeDir, "_done");
    public string FailedDir => Path.Combine(TranscodeDir, "_failed");
    public string ControlDir => Path.Combine(StatusDir, StatusFiles.ControlFolder);
    public string LibraryList => Path.Combine(TranscodeDir, "library.txt");
}
