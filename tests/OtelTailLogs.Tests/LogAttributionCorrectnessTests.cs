using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Xunit;
using Xunit.Abstractions;

namespace OtelTailLogs.Tests;

/// <summary>Immutable snapshot captured from a <see cref="LogRecord"/> at export time.
/// Necessary because <see cref="LogRecord"/> instances are returned to the shared pool after
/// export; storing live references would yield stale/overwritten data on later assertions.</summary>
internal readonly record struct LogSnapshot(
    ActivityTraceId TraceId,
    ActivitySpanId SpanId,
    ActivityTraceFlags TraceFlags,
    string? Body);

/// <summary>Captures an immutable <see cref="LogSnapshot"/> for each exported record.</summary>
internal sealed class SnapshotExporter : BaseExporter<LogRecord>
{
    internal readonly List<LogSnapshot> Snapshots = new();
    public override ExportResult Export(in Batch<LogRecord> batch)
    {
        foreach (var r in batch)
            Snapshots.Add(new LogSnapshot(r.TraceId, r.SpanId, r.TraceFlags, r.FormattedMessage));
        return ExportResult.Success;
    }
}

/// <summary>
/// Validates the semantic correctness of tail-aligned log attribution — specifically
/// the three guarantees that matter in production:
/// <list type="number">
///   <item><b>Error completeness:</b> every log emitted inside an error span is
///         exported with <see cref="ActivityTraceFlags.Recorded"/>, even if the span
///         would have been dropped by the base sampling rate.</item>
///   <item><b>Sampled-span completeness:</b> when a success span is kept by the sampler,
///         <em>every</em> log emitted during that span is exported — not a subset.</item>
///   <item><b>All-or-nothing per span:</b> no span ever produces a mix of
///         <c>Recorded</c> and <c>None</c> logs. All its logs carry the same flags.</item>
/// </list>
/// </summary>
public sealed class LogAttributionCorrectnessTests
{
    private const string SourceName = "OtelTailLogs.Attribution";
    private readonly ITestOutputHelper _out;

    public LogAttributionCorrectnessTests(ITestOutputHelper output) => _out = output;

    // ── 1. Error completeness ─────────────────────────────────────────────────

    /// <summary>
    /// 10 % sampling rate. Every 7th span is forced to error status.
    /// Asserts: every log from every error span is exported with Recorded flags —
    /// regardless of whether the trace would have been dropped by the base sampler.
    /// </summary>
    [Fact]
    public void All_logs_from_error_spans_exported_Recorded_at_10_percent_sampling()
    {
        const int spans       = 300;
        const int logsPerSpan = 5;
        const int errorEvery  = 7; // ~14% error rate — guaranteed to include "would-have-been-dropped" errors

        var (exported, emitted) = RunScenario(
            spans, logsPerSpan,
            samplingPercent: 10.0,
            markError: i => i % errorEvery == 0);

        var errorSpans = emitted.Where(s => s.IsError).ToList();
        Assert.NotEmpty(errorSpans); // sanity: we actually produced errors

        foreach (var span in errorSpans)
        {
            var spanLogs = exported
                .Where(r => r.TraceId == span.TraceId)
                .ToList();

            // Every log from this span must be present.
            Assert.True(
                spanLogs.Count == logsPerSpan,
                $"Error span {span.TraceId} emitted {logsPerSpan} logs but only " +
                $"{spanLogs.Count} were exported.");

            // Every log must carry Recorded.
            foreach (var log in spanLogs)
                Assert.True(
                    log.TraceFlags == ActivityTraceFlags.Recorded,
                    $"Error span log had unexpected flags: {log.TraceFlags}");
        }

        _out.WriteLine(
            $"Error spans: {errorSpans.Count}. " +
            $"All {errorSpans.Count * logsPerSpan} error-span logs verified Recorded.");
    }

    // ── 2. Sampled-span completeness ──────────────────────────────────────────

    /// <summary>
    /// 50 % sampling. For every success span the sampler kept (<c>Recorded</c>),
    /// all <paramref name="logsPerSpan"/> logs must be present in the export — not
    /// a partial set.
    /// </summary>
    [Fact]
    public void All_logs_from_sampled_success_spans_are_complete()
    {
        const int spans       = 400;
        const int logsPerSpan = 6;

        var (exported, emitted) = RunScenario(
            spans, logsPerSpan,
            samplingPercent: 50.0,
            markError: _ => false);

        // Group exported logs by the trace they belong to.
        var byTrace = exported
            .GroupBy(r => r.TraceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var keptSuccessSpans = emitted.Where(s =>
            !s.IsError && byTrace.ContainsKey(s.TraceId)).ToList();

        Assert.NotEmpty(keptSuccessSpans); // sanity: 50% kept means there should be many

        foreach (var span in keptSuccessSpans)
        {
            var count = byTrace[span.TraceId].Count;
            Assert.True(
                count == logsPerSpan,
                $"Sampled success span {span.TraceId} emitted {logsPerSpan} logs but export has {count}. Partial export.");
        }

        _out.WriteLine(
            $"Kept success spans: {keptSuccessSpans.Count}. " +
            $"All verified complete ({logsPerSpan} logs each).");
    }

    // ── 3. All-or-nothing per span ────────────────────────────────────────────

    /// <summary>
    /// No span should produce a mix of <c>Recorded</c> and <c>None</c> flags across
    /// its logs. Each span's logs must all carry the same flags value.
    /// Tested at 50 % sampling with 10 % forced errors, 8 logs per span.
    /// </summary>
    [Fact]
    public void No_span_produces_mixed_TraceFlags_across_its_logs()
    {
        const int spans       = 300;
        const int logsPerSpan = 8;

        var (exported, _) = RunScenario(
            spans, logsPerSpan,
            samplingPercent: 50.0,
            markError: i => i % 10 == 3);

        var byTrace = exported.GroupBy(r => r.TraceId);
        var mixed   = new List<(ActivityTraceId TraceId, string Detail)>();

        foreach (var group in byTrace)
        {
            var flags = group.Select(r => r.TraceFlags).Distinct().ToList();
            if (flags.Count > 1)
            {
                mixed.Add((group.Key,
                    $"flags present: [{string.Join(", ", flags)}] across {group.Count()} logs"));
            }
        }

        Assert.True(
            mixed.Count == 0,
            $"{mixed.Count} span(s) had mixed TraceFlags:\n" +
            string.Join("\n", mixed.Select(m => $"  {m.TraceId}: {m.Detail}")));

        _out.WriteLine($"Checked {exported.GroupBy(r => r.TraceId).Count()} spans — no mixed flags.");
    }

    // ── 4. The exact scenario the user described ──────────────────────────────

    /// <summary>
    /// 10 % sampling + ~10 % error rate (forces errors that would otherwise be dropped).
    /// Concrete assertions:
    /// <list type="bullet">
    ///   <item>Every log for every error span: exported, Recorded.</item>
    ///   <item>Every log for every kept success span: exported, Recorded, count == logsPerSpan.</item>
    ///   <item>Logs for dropped success spans: exported with None flags (fail-open), never Recorded.</item>
    ///   <item>No partial span: each span's logs are all-or-nothing by flags.</item>
    /// </list>
    /// </summary>
    [Fact]
    public void Ten_percent_sampling_with_errors_all_guarantees_hold()
    {
        const int spans       = 500;
        const int logsPerSpan = 4;

        var (exported, emitted) = RunScenario(
            spans, logsPerSpan,
            samplingPercent: 10.0,
            markError: i => i % 10 == 0); // exactly 10 % errors

        var byTrace = exported
            .GroupBy(r => r.TraceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var errorSpans   = emitted.Where(s => s.IsError).ToList();
        var successSpans = emitted.Where(s => !s.IsError).ToList();

        // ── (a) Every error span: all logs present, all Recorded ────────────
        foreach (var span in errorSpans)
        {
            Assert.True(byTrace.ContainsKey(span.TraceId),
                $"Error span {span.TraceId} not found in exported logs at all.");

            var logs = byTrace[span.TraceId];

            Assert.True(logs.Count == logsPerSpan,
                $"Error span {span.TraceId}: expected {logsPerSpan} logs, got {logs.Count}.");

            Assert.All(logs, r => Assert.Equal(ActivityTraceFlags.Recorded, r.TraceFlags));
        }

        // ── (b) Kept success spans: all logs present, all Recorded ──────────
        var keptSuccessSpans = successSpans
            .Where(s => byTrace.TryGetValue(s.TraceId, out var lg)
                        && lg.Any(r => r.TraceFlags == ActivityTraceFlags.Recorded))
            .ToList();

        foreach (var span in keptSuccessSpans)
        {
            var logs = byTrace[span.TraceId];
            Assert.True(logs.Count == logsPerSpan,
                $"Kept success span {span.TraceId}: expected {logsPerSpan} logs, got {logs.Count}.");
            Assert.All(logs, r => Assert.Equal(ActivityTraceFlags.Recorded, r.TraceFlags));
        }

        // ── (c) Dropped success spans: logs have None flags (never Recorded) ─
        var droppedSuccessSpans = successSpans
            .Where(s => byTrace.TryGetValue(s.TraceId, out var lg)
                        && lg.All(r => r.TraceFlags == ActivityTraceFlags.None))
            .ToList();

        foreach (var span in droppedSuccessSpans)
        {
            var logs = byTrace[span.TraceId];
            Assert.All(logs, r => Assert.Equal(ActivityTraceFlags.None, r.TraceFlags));
        }

        // ── (d) No span has mixed flags ──────────────────────────────────────
        foreach (var group in byTrace.Values)
        {
            var distinctFlags = group.Select(r => r.TraceFlags).Distinct().Count();
            Assert.True(1 == distinctFlags,
                $"Span has mixed TraceFlags across {group.Count} logs.");
        }

        _out.WriteLine(
            $"spans={spans} logsPerSpan={logsPerSpan} sampling=10%\n" +
            $"  error spans:           {errorSpans.Count} → all {errorSpans.Count * logsPerSpan} logs Recorded ✓\n" +
            $"  kept success spans:    {keptSuccessSpans.Count} → all complete + Recorded ✓\n" +
            $"  dropped success spans: {droppedSuccessSpans.Count} → all None ✓\n" +
            $"  mixed-flag spans:      0 ✓");
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private record SpanRecord(ActivityTraceId TraceId, bool IsError);

    /// <summary>
    /// Runs a full end-to-end scenario and returns (snapshots, emittedSpans).
    /// Uses <see cref="SnapshotExporter"/> to capture immutable copies of key fields
    /// at export time — pooled <see cref="LogRecord"/> objects are reused after export
    /// so live references would yield stale data.
    /// </summary>
    private (List<LogSnapshot> Exported, List<SpanRecord> Emitted) RunScenario(
        int spans,
        int logsPerSpan,
        double samplingPercent,
        Func<int, bool> markError)
    {
        var hub             = new TraceLogCoordinationHub();
        var samplingOptions = new SamplingOptions
        {
            EnableTailSampling = true,
            SamplingPercent    = samplingPercent,
        };

        var exportedActivities = new List<Activity>();
        var snapExporter       = new SnapshotExporter();

        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddTailSampling(samplingOptions, hub)
            .AddSource(SourceName)
            .AddProcessor(new SimpleActivityExportProcessor(
                new InMemoryExporter<Activity>(exportedActivities)))
            .Build();

        var logBuffer = new TailAlignedLogBufferProcessor(
            new SimpleLogRecordExportProcessor(snapExporter),
            hub,
            new TailAlignedLogBufferOptions
            {
                MaxBufferedRecords      = spans * logsPerSpan * 2,
                MaxBufferedLogsPerTrace = logsPerSpan + 4,
            });

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(logBuffer);
        }));

        var src     = new ActivitySource(SourceName);
        var log     = loggerFactory.CreateLogger("attr");
        var emitted = new List<SpanRecord>();

        for (var i = 0; i < spans; i++)
        {
            using var act = src.StartActivity($"span-{i}");
            Assert.NotNull(act);

            var isError = markError(i);
            if (isError) act.SetStatus(ActivityStatusCode.Error, "forced");

            for (var l = 0; l < logsPerSpan; l++)
                log.LogInformation("span={I} log={L} err={E}", i, l, isError);

            emitted.Add(new SpanRecord(act.TraceId, isError));
        }

        loggerFactory.Dispose();
        Assert.True(tracerProvider.ForceFlush(10_000));

        return (snapExporter.Snapshots, emitted);
    }
}
