using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Xunit;

namespace OtelTailLogs.Tests;

/// <summary>
/// Validates production-shaped pipeline: <see cref="TailAlignedLogBufferProcessor"/> wrapping
/// <see cref="BatchLogRecordExportProcessor"/> so the logger uses the shared <see cref="LogRecord"/> pool
/// and tail-buffered correlated logs stay as pooled instances (no <c>Copy()</c>) after the first rental.
/// </summary>
public sealed class TailAlignedBatchInnerSharedPoolTests
{
    private const int FromSharedPool = 2;

    [Fact]
    public void Buffered_correlated_log_exported_through_batch_is_FromSharedPool()
    {
        using var listen = CreateListener();
        var hub = new TraceLogCoordinationHub();
        var capture = new CapturingExporter();
        using var inner = new BatchLogRecordExportProcessor(
            capture,
            maxQueueSize: 2048,
            scheduledDelayMilliseconds: 1000,
            exporterTimeoutMilliseconds: 30_000,
            maxExportBatchSize: 512);
        using var buffer = new TailAlignedLogBufferProcessor(
            inner,
            hub,
            new TailAlignedLogBufferOptions());

        using var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(buffer);
        }));

        var log = factory.CreateLogger("c");

        // First rental may be thread-static; coercion runs at start of OnEnd. Second log uses shared pool.
        log.LogInformation("prime-a");
        log.LogInformation("prime-b");

        var src = new ActivitySource("TailAlignedBatchPoolTests");
        using (var act = src.StartActivity("op"))
        {
            Assert.NotNull(act);
            log.LogInformation("in trace");
            Assert.DoesNotContain(capture.Snapshots, s => s.Body == "in trace");
            hub.NotifyActivityEnded(act);
        }

        Assert.True(buffer.ForceFlush(30_000), "tail buffer + batch should flush");

        var traced = capture.Snapshots.Where(s => s.Body == "in trace").ToArray();
        Assert.Single(traced);
        Assert.Equal(FromSharedPool, traced[0].SourceKind);
    }

    private static IDisposable CreateListener()
    {
        var l = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "TailAlignedBatchPoolTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(l);
        return new DelegateDisposable(() => l.Dispose());
    }

    private sealed class DelegateDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    /// <summary>Reads <see cref="LogRecord"/> source kind during export before batch enumeration advances.</summary>
    private sealed class CapturingExporter : BaseExporter<LogRecord>
    {
        private static readonly FieldInfo? SourceField =
            typeof(LogRecord).GetField("Source", BindingFlags.Instance | BindingFlags.NonPublic);

        public List<(string? Body, int SourceKind)> Snapshots { get; } = new();

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var r in batch)
            {
                var kind = ReadSourceKind(r);
                Snapshots.Add((r.Body, kind));
            }

            return ExportResult.Success;
        }

        private static int ReadSourceKind(LogRecord r)
        {
            var raw = SourceField?.GetValue(r) ?? throw new InvalidOperationException("LogRecord.Source missing.");
            return Convert.ToInt32(raw);
        }
    }
}
