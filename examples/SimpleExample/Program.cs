using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using SimpleExample;

var builder = Host.CreateApplicationBuilder(args);

const string serviceName = "SimpleExample";
// Base URL only (no path). HttpProtobuf requires /v1/{traces,metrics,logs}; assigning only the base
// via OtlpExporterOptions.Endpoint disables path appending and results in POST / → 404.
var otlpBase = (Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") ?? "http://localhost:4318").TrimEnd('/');

var samplingOptions = new SamplingOptions
{
    EnableTailSampling = true,
    SamplingPercent = GetHeadSamplePercent(),
};

builder.Services.AddLogging(o => {
    o.ClearProviders();
    o.AddConsole();
});

// OTLP HttpProtobuf uses IHttpClientFactory when these named clients are registered (see OpenTelemetry.Exporter.OpenTelemetryProtocol README).
// Note: OtlpLogExporter does not use IHttpClientFactory in OpenTelemetry .NET 1.15, so there is no OtlpLogExporter HttpClient name.
builder.Services.AddHttpClient("OtlpTraceExporter");
builder.Services.AddHttpClient("OtlpMetricExporter");

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(serviceName))
    .WithLogging(logging =>
    {
        logging.AddOtlpExporter(o =>
        {
            o.Endpoint = new Uri($"{otlpBase}/v1/logs");
            o.Protocol = OtlpExportProtocol.HttpProtobuf;
        });
    },
    loggerOptions =>
    {
        loggerOptions.IncludeFormattedMessage = true;
        loggerOptions.IncludeScopes = true;
        loggerOptions.ParseStateValues = true;
    })
    .WithTracing(tracing =>
    {
        tracing
            .AddTailSampling(samplingOptions)
            .AddSource(TelemetryLoopService.ActivitySourceName)
            .AddOtlpExporter(o =>
            {
                o.Endpoint = new Uri($"{otlpBase}/v1/traces");
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
            });
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter(TelemetryLoopService.MeterName)
            .AddRuntimeInstrumentation()
            .AddOtlpExporter(o =>
            {
                o.Endpoint = new Uri($"{otlpBase}/v1/metrics");
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
            });
    });

builder.Services.AddHostedService<RunDurationShutdownService>();
builder.Services.AddHostedService<TelemetryLoopService>();

await builder.Build().RunAsync();

const double DefaultHeadSamplePercent = 50.0;

static double GetHeadSamplePercent()
{
    var raw = Environment.GetEnvironmentVariable("SIMPLE_EXAMPLE_HEAD_SAMPLE_RATIO");
    if (string.IsNullOrWhiteSpace(raw))
    {
        return DefaultHeadSamplePercent;
    }

    if (float.TryParse(raw, out var ratio))
    {
        return Math.Clamp(ratio * 100.0, 0.0, 100.0);
    }

    return DefaultHeadSamplePercent;
}
