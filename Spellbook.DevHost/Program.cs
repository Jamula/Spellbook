using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

const string telemetryName = "Spellbook.DevHost";
var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var root = Environment.GetEnvironmentVariable("SPELLBOOK_STATIC_ROOT");
if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
{
    throw new InvalidOperationException("Set SPELLBOOK_STATIC_ROOT to the published wwwroot directory.");
}

var endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
if (!string.IsNullOrWhiteSpace(endpoint))
{
    if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
        !uri.IsLoopback ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
    {
        throw new InvalidOperationException("The OTLP endpoint must be a loopback HTTP(S) URL.");
    }

    builder.Services.AddOpenTelemetry()
        .WithTracing(tracing => tracing.SetSampler(new AlwaysOnSampler()).AddSource(telemetryName).AddOtlpExporter(options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri(uri, "/v1/traces");
        }))
        .WithMetrics(metrics => metrics.AddMeter(telemetryName).AddOtlpExporter(options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri(uri, "/v1/metrics");
        }));
}

using var activitySource = new ActivitySource(telemetryName);
using var meter = new Meter(telemetryName);
var requests = meter.CreateCounter<long>("spellbook.devhost.requests");
var app = builder.Build();
app.Use(async (context, next) =>
{
    // Do not propagate client-provided trace identifiers, state, or baggage.
    var requestActivity = Activity.Current;
    Activity.Current = null;
    try
    {
        using var activity = activitySource.StartActivity("static request", ActivityKind.Internal);
        requests.Add(1);
        await next(context);
    }
    finally
    {
        Activity.Current = requestActivity;
    }
});
using var files = new PhysicalFileProvider(Path.GetFullPath(root));
var contentTypes = new FileExtensionContentTypeProvider();
contentTypes.Mappings[".dat"] = "application/octet-stream";
contentTypes.Mappings[".blat"] = "application/octet-stream";
var staticFiles = new StaticFileOptions { FileProvider = files, ContentTypeProvider = contentTypes };
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
app.UseStaticFiles(staticFiles);
app.MapFallbackToFile("index.html", staticFiles);
app.Run();
