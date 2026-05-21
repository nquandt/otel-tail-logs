using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Xunit;

namespace OtelTailLogs.Tests;

public sealed class TailAlignedLogBufferProcessorTests
{
    [Fact]
    public void No_trace_context_forwards_immediately()
    {
        using var factory = CreateFactory(out var exporter, out _);
        var log = factory.CreateLogger("c");
        log.LogInformation("hello");
        Assert.Single(exporter.Items);
        Assert.Equal("hello", exporter.Items[0].Body);
    }

    [Fact]
    public void With_trace_buffers_until_activity_notified()
    {
        using var factory = CreateFactory(out var exporter, out var hub);
        using var listen = CreateListener();

        var src = new ActivitySource("TailAlignedTests");
        var log = factory.CreateLogger("c");

        using (var act = src.StartActivity("op"))
        {
            Assert.NotNull(act);
            log.LogInformation("in trace");
            Assert.Empty(exporter.Items);
            hub.NotifyActivityEnded(act);
        }

        Assert.Single(exporter.Items);
        Assert.Equal("in trace", exporter.Items[0].Body);
    }

    [Fact]
    public void HeavyBufferFlush_signal_includes_drained_record_count_after_force_flush()
    {
        var hub = new TraceLogCoordinationHub();
        var exporter = new ListExporter();
        TailAlignedBufferSignal? seen = null;
        var opts = new TailAlignedLogBufferOptions
        {
            OnSignal = s =>
            {
                if (s.Kind == TailAlignedBufferSignalKind.HeavyBufferFlush)
                {
                    seen = s;
                }
            },
        };

        using var inner = new SimpleLogRecordExportProcessor(exporter);
        using var buffer = new TailAlignedLogBufferProcessor(inner, hub, opts);
        using var listen = CreateListener();

        using var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(buffer);
        }));

        var src = new ActivitySource("TailAlignedTests");
        var log = factory.CreateLogger("c");

        Activity? act;
        using (act = src.StartActivity("hold"))
        {
            log.LogInformation("pending flush");
            Assert.Empty(exporter.Items);
        }

        Assert.Empty(exporter.Items);
        Assert.True(buffer.ForceFlush(int.MaxValue), "buffer force-flush succeeds");
        Assert.Single(exporter.Items);
        Assert.Equal("pending flush", exporter.Items[0].Body);

        Assert.NotNull(seen);
        Assert.Equal(TailAlignedBufferSignalKind.HeavyBufferFlush, seen.Value.Kind);
        Assert.Equal(1, seen.Value.Depth);
    }

    [Fact]
    public void Global_capacity_passthrough_on_overflow()
    {
        // With MaxBufferedRecords = 2, the first two logs fill the buffer.
        // The third log overflows and is passed through to the inner processor immediately
        // rather than evicting an older entry — we never lose data, downstream sorts by timestamp.
        var options = new TailAlignedLogBufferOptions
        {
            MaxBufferedRecords = 2,
            MaxBufferedLogsPerTrace = 100,
            MaxDistinctPendingTraces = 100,
        };

        using var factory = CreateFactory(out var exporter, out var hub, options);
        using var listen = CreateListener();
        var src = new ActivitySource("TailAlignedTests");
        var log = factory.CreateLogger("c");

        // Fill the buffer with two in-flight spans (no hub.NotifyActivityEnded yet).
        Activity? act1;
        using (act1 = src.StartActivity("x")) log.LogInformation("first");

        Activity? act2;
        using (act2 = src.StartActivity("y")) log.LogInformation("second");

        Assert.Empty(exporter.Items); // both are buffered, nothing exported yet

        // Third log: buffer is full → passed through immediately.
        Activity? act3;
        using (act3 = src.StartActivity("z")) log.LogInformation("third");

        Assert.Single(exporter.Items);                           // "third" passed through
        Assert.Equal("third", exporter.Items[0].Body);

        // Flushing the buffered spans delivers the held logs.
        hub.NotifyActivityEnded(act1!);
        hub.NotifyActivityEnded(act2!);
        Assert.Equal(3, exporter.Items.Count);
        Assert.Contains(exporter.Items, x => x.Body == "first");
        Assert.Contains(exporter.Items, x => x.Body == "second");
    }

    private static IDisposable CreateListener()
    {
        var l = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "TailAlignedTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(l);
        return new DelegateDisposable(() => l.Dispose());
    }

    private static ILoggerFactory CreateFactory(
        out ListExporter exporter,
        out TraceLogCoordinationHub hub,
        TailAlignedLogBufferOptions? bufferOptions = null)
    {
        exporter = new ListExporter();
        hub = new TraceLogCoordinationHub();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var buffer = new TailAlignedLogBufferProcessor(
            inner,
            hub,
            bufferOptions ?? new TailAlignedLogBufferOptions());
        return LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(buffer);
        }));
    }

    private sealed class DelegateDisposable : IDisposable
    {
        private readonly Action _dispose;
        public DelegateDisposable(Action dispose) => _dispose = dispose;
        public void Dispose() => _dispose();
    }
}

internal sealed class ListExporter : BaseExporter<LogRecord>
{
    public List<LogRecord> Items { get; } = new();

    public override ExportResult Export(in Batch<LogRecord> batch)
    {
        foreach (var r in batch)
        {
            Items.Add(r);
        }

        return ExportResult.Success;
    }
}
