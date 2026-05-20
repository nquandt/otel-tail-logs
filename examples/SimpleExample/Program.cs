using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OtelTailLogs;
using SimpleExample;

// -----------------------------------------------------------------------------
// SimpleExample — full OTLP/HTTP protobuf + hybrid tail sampling + tail-aligned logs
//
// Traces: AddTailSampling(samplingOptions) registers the parent-based head sampler and
// TailSamplingActivityProcessor (tail errors → Recorded, span-end → TraceLogCoordinationHub).
// Metrics / traces use AddOtlpExporter to /v1/metrics and /v1/traces.
//
// Logs: CreateTailAlignedOtlpLogProcessor wraps OtlpLogExporter — do NOT add a second
// AddOtlpExporter for logging. Buffered logs flush on span end with TraceFlags aligned
// to the same tail decisions as traces.
// -----------------------------------------------------------------------------

var builder = Host.CreateApplicationBuilder(args);

const string serviceName = "SimpleExample";
var otlpBase = (Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") ?? "http://localhost:4318").TrimEnd('/');

var samplingOptions = new SamplingOptions
{
    EnableTailSampling = true,
    SamplingPercent = GetHeadSamplePercent(),
};

builder.Services.AddTailAlignedLogBuffering(o =>
{
    // Optional: tune TailAlignedLogBufferOptions (e.g. MaxBufferedRecords) for heavier log volume.
    _ = o;
});

builder.Services.AddLogging(o =>
{
    o.ClearProviders();
    o.AddConsole();
});

builder.Services.AddHttpClient("OtlpTraceExporter");
builder.Services.AddHttpClient("OtlpMetricExporter");
builder.Services.AddHttpClient("OtlpLogExporter");

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(serviceName))
    .WithLogging(logging =>
        {
            logging.AddProcessor(sp => ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor(
                sp,
                (e, p) =>
                {
                    e.Endpoint = new Uri($"{otlpBase}/v1/logs");
                    e.Protocol = OtlpExportProtocol.HttpProtobuf;
                    // Optional: p.BatchExportProcessorOptions, p.ExportProcessorType — same as standalone AddOtlpExporter.
                }));
        },
        loggerOptions =>
        {
            loggerOptions.IncludeFormattedMessage = true;
            loggerOptions.IncludeScopes = true;
            loggerOptions.ParseStateValues = true;
        })
    .WithTracing(tracing =>
    {
        // Hybrid tail sampling + hub (pairs with tail-aligned log buffer above).
        tracing.AddTailSampling(samplingOptions);
        tracing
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
