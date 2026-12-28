using Microsoft.AspNetCore.DataProtection;
using Av1Transcoder.Ui;
using Av1Transcoder.Ui.Components;

var builder = WebApplication.CreateBuilder(args);
builder.Logging
    .ClearProviders()
    .AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "yyyy/MM/dd HH:mm:ss ";
    })
    .AddFilter("Microsoft", LogLevel.Warning)
    // These complain about the unsaved keys below, on every start and for every browser that still has an old one.
    .AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error)
    .AddFilter("Microsoft.AspNetCore.Antiforgery", LogLevel.Critical);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// The page has no forms or logins, so there's nothing worth saving keys for.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddSingleton<StatusReader>();
builder.Services.AddSingleton<TranscoderControl>();
builder.Services.AddHostedService(x => x.GetRequiredService<StatusReader>());

var app = builder.Build();

app.UseAntiforgery();
app.MapStaticAssets();
app.MapGet("/health", () => Results.Ok());
app.MapGet("/metrics", (StatusReader reader) => Results.Text(Metrics.Write(reader.Current), "text/plain; version=0.0.4"));
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
