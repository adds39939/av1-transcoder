using System.Runtime.Versioning;
using Av1Transcoder;

[assembly: SupportedOSPlatform("linux")]

var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });

builder.Configuration.AddEnvironmentVariables();

builder.Logging
    .AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "yyyy/MM/dd HH:mm:ss ";
    })
    .AddFilter("Microsoft", LogLevel.Warning);

// A typo could change quality or delete originals early, so refuse to start instead of quietly using a default.
builder.Services.AddOptions<Settings>()
    .Bind(builder.Configuration)
    .Validate(x => Enum.IsDefined(x.Encoder), "ENCODER should be cpu or gpu")
    .Validate(x => x.CrfHigh is null or (>= 1 and <= 63), "CRF_HIGH should be from 1 to 63")
    .Validate(x => x.CrfStandard is null or (>= 1 and <= 63), "CRF_STANDARD should be from 1 to 63")
    .Validate(x => x.Preset is >= 0 and <= 10, "PRESET should be from 0 to 10")
    .Validate(x => x.MinSavingPercent is >= 0 and < 100, "MIN_SAVING_PERCENT should be from 0 to 99")
    .Validate(x => x.SettleSeconds is >= 1 and <= 86400, "SETTLE_SECONDS should be from 1 to 86400")
    .Validate(x => x.KeepOriginalsGb is >= 0 and <= 1_000_000, "KEEP_ORIGINALS_GB should be from 0 to 1000000")
    .Validate(x => x.MinFreeGb is >= 0 and <= 1_000_000, "MIN_FREE_GB should be from 0 to 1000000")
    .ValidateOnStart();

builder.Services
    .AddSingleton<Pauser>()
    .AddSingleton<StatusWriter>()
    .AddSingleton<EncoderChoice>()
    .AddSingleton<Files>()
    .AddSingleton<WorkQueue>()
    .AddSingleton<Converter>()
    .AddSingleton<Checker>()
    // Started in this order. The worker first deals with whatever a restart interrupted, before the queue looks for files.
    .AddHostedService(x => x.GetRequiredService<Pauser>())
    .AddHostedService(x => x.GetRequiredService<StatusWriter>())
    .AddHostedService<Worker>()
    .AddHostedService(x => x.GetRequiredService<WorkQueue>());

await builder.Build().RunAsync();
