using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Xunit;

namespace OtelTailLogs.Tests;

/// <summary>
/// End-to-end validation using <see cref="InMemoryExporter{T}"/> capture (no dry-run/mocks):
/// hybrid tail sampling at 50% head + all forced errors exported, tail-aligned logs flushed on span end.
/// </summary>
public sealed class TailSamplingTailAlignedLogsIntegrationTests
{
    private const string SourceName = "OtelTailLogs.Integration";

    /// <summary>
    /// Over 1000 root ticks: ~50% head-recorded successes (~10% of ticks forced error → tail-recorded).
    /// Asserts (1) exported trace count near binomial expectation, (2) every error trace id appears in exports,
    /// (3) every log line exported after buffering (count = iterations).
    /// </summary>
    [Fact]
    public void Hybrid_tail_at_50_percent_records_errors_and_approximate_head_share_over_1000_ticks()
    {
        const int iterations = 1000;
        const int errorEvery = 10;
        const int errorPhase = 3;
        var expectedErrorTicks = iterations / errorEvery;

        var hub = new TraceLogCoordinationHub();
        var samplingOptions = new SamplingOptions { EnableTailSampling = true, SamplingPercent = 50.0 };

        var exportedActivities = new List<Activity>();
        var exportedLogs = new List<LogRecord>();

        var traceExporter = new InMemoryExporter<Activity>(exportedActivities);
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddTailSampling(samplingOptions, hub)
            .AddSource(SourceName)
            .AddProcessor(new SimpleActivityExportProcessor(traceExporter))
            .Build();

        var logExporter = new InMemoryExporter<LogRecord>(exportedLogs);
        var logInner = new SimpleLogRecordExportProcessor(logExporter);
        var bufferOptions = new TailAlignedLogBufferOptions
        {
            MaxBufferedRecords = 8192,
            MaxBufferedLogsPerTrace = 256,
            MaxDistinctPendingTraces = 2048,
            MaxRecordAge = TimeSpan.FromSeconds(60),
        };
        var logBuffer = new TailAlignedLogBufferProcessor(logInner, hub, bufferOptions);

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(logBuffer);
        }));

        var activitySource = new ActivitySource(SourceName);
        var logger = loggerFactory.CreateLogger("integration");

        var errorTraceIds = new HashSet<ActivityTraceId>();

        for (var i = 0; i < iterations; i++)
        {
            using var act = activitySource.StartActivity("tick", ActivityKind.Internal);
            Assert.NotNull(act);
            act.SetTag("tick", i);

            if (i % errorEvery == errorPhase)
            {
                act.SetStatus(ActivityStatusCode.Error, "forced tail-sampled failure");
                errorTraceIds.Add(act.TraceId);
            }

            logger.LogInformation("Processing tick {Tick}", i);
        }

        loggerFactory.Dispose();
        Assert.True(tracerProvider.ForceFlush(10_000));

        Assert.Equal(iterations, exportedLogs.Count);

        foreach (var traceId in errorTraceIds)
        {
            Assert.True(
                exportedActivities.Exists(a => a.TraceId == traceId),
                $"Expected error trace {traceId} to be exported (tail sampling).");
        }

        Assert.Equal(expectedErrorTicks, errorTraceIds.Count);

        var successTicks = iterations - expectedErrorTicks;
        var expectedMeanRecorded = expectedErrorTicks + successTicks * 0.5;
        var margin = 4.5 * Math.Sqrt(successTicks * 0.25);
        var low = Math.Max(expectedErrorTicks, (int)Math.Floor(expectedMeanRecorded - margin));
        var high = Math.Min(iterations, (int)Math.Ceiling(expectedMeanRecorded + margin));

        Assert.InRange(
            exportedActivities.Count,
            Math.Max(1, low - 35),
            Math.Min(iterations, high + 35));
    }
}
