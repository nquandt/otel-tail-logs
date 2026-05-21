using System.Diagnostics;
using System.Linq;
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
    // ── shared source name ────────────────────────────────────────────────────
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

    // ── TraceFlags stamping — deterministic (hub called directly, no sampler) ────

    /// <summary>
    /// The buffer stamps <see cref="ActivityTraceFlags"/> from the span-end event, not from the
    /// <see cref="LogRecord"/> as it looked at emit time.  Here the flag is set to <c>Recorded</c>
    /// AFTER the log is emitted, so the only way the exported record carries <c>Recorded</c> is if
    /// the buffer overwrites it correctly at flush.
    /// </summary>
    [Fact]
    public void Buffer_stamps_Recorded_flag_from_span_end_not_from_emit_time()
    {
        var hub = new TraceLogCoordinationHub();
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var buffer = new TailAlignedLogBufferProcessor(inner, hub, new TailAlignedLogBufferOptions());

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(buffer);
        }));
        var src = new ActivitySource(SourceName);
        var log = loggerFactory.CreateLogger("flags");

        using var act = src.StartActivity("op");
        Assert.NotNull(act);
        Assert.Equal(ActivityTraceFlags.None, act.ActivityTraceFlags); // not recorded at emit time

        log.LogInformation("sampled-log");    // LogRecord.TraceFlags = None here
        Assert.Empty(exporter.Items);         // buffered

        act.ActivityTraceFlags |= ActivityTraceFlags.Recorded; // flag set AFTER emit
        hub.NotifyActivityEnded(act);         // buffer stamps final Recorded at flush

        Assert.Single(exporter.Items);
        Assert.Equal(ActivityTraceFlags.Recorded, exporter.Items[0].TraceFlags);
        Assert.Equal(act.SpanId, exporter.Items[0].SpanId);
    }

    /// <summary>
    /// Logs for dropped (non-recorded) spans are still exported — fail-open — but carry
    /// <see cref="ActivityTraceFlags.None"/> so backends can correlate or discard them.
    /// </summary>
    [Fact]
    public void Dropped_span_log_is_exported_with_None_TraceFlags()
    {
        var hub = new TraceLogCoordinationHub();
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var buffer = new TailAlignedLogBufferProcessor(inner, hub, new TailAlignedLogBufferOptions());

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(buffer);
        }));
        var src = new ActivitySource(SourceName);
        var log = loggerFactory.CreateLogger("flags");

        using var act = src.StartActivity("op");
        Assert.NotNull(act);
        // ActivityTraceFlags.None — span is head-sampled out, never set to Recorded

        log.LogInformation("dropped-log");
        Assert.Empty(exporter.Items); // buffered (TraceId is set, so bypass does not apply)

        hub.NotifyActivityEnded(act); // flushes with None flags

        Assert.Single(exporter.Items);
        Assert.Equal(ActivityTraceFlags.None, exporter.Items[0].TraceFlags);
    }

    // ── TailSamplingActivityProcessor error-promotion paths ───────────────────

    /// <summary>
    /// When a span that was not head-sampled sets <see cref="ActivityStatusCode.Error"/>,
    /// <see cref="TailSamplingActivityProcessor"/> promotes it to <c>Recorded</c> before notifying
    /// the hub — so the buffered log arrives at the exporter with <c>Recorded</c> flags even though
    /// it was emitted before the error was known.
    /// </summary>
    [Fact]
    public void TailSamplingProcessor_promotes_ActivityStatusCode_Error_span_and_log_gets_Recorded_flags()
    {
        var hub = new TraceLogCoordinationHub();
        var processor = new TailSamplingActivityProcessor(hub);
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var buffer = new TailAlignedLogBufferProcessor(inner, hub, new TailAlignedLogBufferOptions());

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(buffer);
        }));
        var src = new ActivitySource(SourceName);
        var log = loggerFactory.CreateLogger("flags");

        using var act = src.StartActivity("op");
        Assert.NotNull(act);
        Assert.Equal(ActivityTraceFlags.None, act.ActivityTraceFlags); // not recorded initially
        act.SetStatus(ActivityStatusCode.Error, "failure");

        log.LogInformation("error-log");    // buffered with None flags at this moment
        Assert.Empty(exporter.Items);

        // TailSamplingActivityProcessor: detects error → promotes to Recorded → notifies hub
        processor.OnEnd(act);

        Assert.Single(exporter.Items);
        Assert.Equal(ActivityTraceFlags.Recorded, exporter.Items[0].TraceFlags);
    }

    /// <summary>
    /// <see cref="TailSamplingActivityProcessor"/> also recognises errors via the
    /// <c>otel.status_code = "ERROR"</c> string tag, not only via <see cref="ActivityStatusCode.Error"/>.
    /// Verifies the tag-based branch of the error-detection logic end-to-end.
    /// </summary>
    [Fact]
    public void TailSamplingProcessor_promotes_otel_status_code_ERROR_tag_span_and_log_gets_Recorded_flags()
    {
        var hub = new TraceLogCoordinationHub();
        var processor = new TailSamplingActivityProcessor(hub);
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var buffer = new TailAlignedLogBufferProcessor(inner, hub, new TailAlignedLogBufferOptions());

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(buffer);
        }));
        var src = new ActivitySource(SourceName);
        var log = loggerFactory.CreateLogger("flags");

        using var act = src.StartActivity("op");
        Assert.NotNull(act);
        Assert.Equal(ActivityTraceFlags.None, act.ActivityTraceFlags);
        act.SetTag("otel.status_code", "ERROR"); // tag-based error — no ActivityStatusCode.Error
        Assert.Equal(ActivityStatusCode.Unset, act.Status); // confirm: not set via SetStatus

        log.LogInformation("tag-error-log");
        Assert.Empty(exporter.Items);

        processor.OnEnd(act);

        Assert.Single(exporter.Items);
        Assert.Equal(ActivityTraceFlags.Recorded, exporter.Items[0].TraceFlags);
    }

    // ── Comprehensive: every log's TraceFlags must match its span's decision ──

    /// <summary>
    /// Runs 500 root spans through the full sampling pipeline (50% head + tail error promotion).
    /// For every exported log, asserts <see cref="ActivityTraceFlags.Recorded"/> if and only if
    /// the log's <c>TraceId</c> appears in the exported activity list — i.e. the buffer stamped
    /// the correct final flags on every single record.
    /// </summary>
    [Fact]
    public void Every_exported_log_TraceFlags_exactly_matches_its_span_sampling_decision()
    {
        const int iterations = 500;
        const int errorEvery = 10;
        const int errorPhase = 3;

        var hub = new TraceLogCoordinationHub();
        var samplingOptions = new SamplingOptions { EnableTailSampling = true, SamplingPercent = 50.0 };

        var exportedActivities = new List<Activity>();
        var exportedLogSnapshots = new List<(ActivityTraceId TraceId, ActivityTraceFlags TraceFlags)>();

        var traceExporter = new InMemoryExporter<Activity>(exportedActivities);
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddTailSampling(samplingOptions, hub)
            .AddSource(SourceName)
            .AddProcessor(new SimpleActivityExportProcessor(traceExporter))
            .Build();

        // Use a snapshot exporter: LogRecord objects are pooled and reused after export,
        // so storing live references yields stale data once the pool recycles them.
        var logInner = new SimpleLogRecordExportProcessor(new DelegateExporter(r =>
            exportedLogSnapshots.Add((r.TraceId, r.TraceFlags))));
        var logBuffer = new TailAlignedLogBufferProcessor(
            logInner, hub,
            new TailAlignedLogBufferOptions { MaxBufferedRecords = 2048 });

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(logBuffer);
        }));
        var src = new ActivitySource(SourceName);
        var log = loggerFactory.CreateLogger("flags");

        for (var i = 0; i < iterations; i++)
        {
            using var act = src.StartActivity("tick");
            Assert.NotNull(act);
            if (i % errorEvery == errorPhase)
                act.SetStatus(ActivityStatusCode.Error, "forced");
            log.LogInformation("tick {I}", i);
        }

        loggerFactory.Dispose();
        Assert.True(tracerProvider.ForceFlush(10_000));

        Assert.Equal(iterations, exportedLogSnapshots.Count);

        var sampledTraceIds = exportedActivities.Select(a => a.TraceId).ToHashSet();

        foreach (var (traceId, traceFlags) in exportedLogSnapshots)
        {
            var expected = sampledTraceIds.Contains(traceId)
                ? ActivityTraceFlags.Recorded
                : ActivityTraceFlags.None;
            Assert.Equal(expected, traceFlags);
        }
    }

    // ── OnParentSpanEnd flush trigger ─────────────────────────────────────────

    /// <summary>
    /// With <see cref="TailAlignedFlushTrigger.OnParentSpanEnd"/>, a log emitted inside a child
    /// span is keyed to the parent's <see cref="ActivitySpanId"/>.  Ending the child must NOT
    /// release it; ending the parent must release it and stamp the parent's
    /// <see cref="ActivityTraceFlags"/>.
    /// </summary>
    [Fact]
    public void OnParentSpanEnd_trigger_holds_child_log_until_parent_ends_with_parent_TraceFlags()
    {
        var hub = new TraceLogCoordinationHub();
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var buffer = new TailAlignedLogBufferProcessor(
            inner, hub,
            new TailAlignedLogBufferOptions { FlushTrigger = TailAlignedFlushTrigger.OnParentSpanEnd });

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(buffer);
        }));
        var src = new ActivitySource(SourceName);
        var log = loggerFactory.CreateLogger("flags");

        using var parent = src.StartActivity("parent");
        Assert.NotNull(parent);
        parent.ActivityTraceFlags |= ActivityTraceFlags.Recorded;

        using (var child = src.StartActivity("child")) // Activity.Current = child; ParentSpanId = parent.SpanId
        {
            Assert.NotNull(child);
            log.LogInformation("child-log"); // buffer captures parentSpanId = parent.SpanId
            Assert.Empty(exporter.Items);   // buffered

            hub.NotifyActivityEnded(child); // child ends — log must NOT flush yet
            Assert.Empty(exporter.Items);   // still held: waiting for parent.SpanId
        }

        hub.NotifyActivityEnded(parent); // parent ends — releases log with parent's TraceFlags

        Assert.Single(exporter.Items);
        Assert.Equal(ActivityTraceFlags.Recorded, exporter.Items[0].TraceFlags);
        Assert.Equal(parent.TraceId, exporter.Items[0].TraceId);
    }
}

/// <summary>
/// Minimal exporter that invokes a callback per record instead of storing live references.
/// Necessary when <see cref="LogRecord"/> instances are returned to the shared pool after
/// export — stored references would yield stale/overwritten data on later assertions.
/// </summary>
internal sealed class DelegateExporter : BaseExporter<LogRecord>
{
    private readonly Action<LogRecord> _onExport;
    internal DelegateExporter(Action<LogRecord> onExport) => _onExport = onExport;
    public override ExportResult Export(in Batch<LogRecord> batch)
    {
        foreach (var r in batch) _onExport(r);
        return ExportResult.Success;
    }
}
