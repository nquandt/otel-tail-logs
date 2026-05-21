using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Xunit;

namespace OtelTailLogs.Tests;

/// <summary>
/// Validates that <see cref="LogRecordCopyHelper.Copy"/> and <see cref="TailAlignedLogBufferProcessor"/>
/// keep the SDK log <see cref="LogRecord.Timestamp"/> (event time), not buffer/flush wall clock.
/// </summary>
/// <remarks>
/// OpenTelemetry .NET <c>LogRecord.Copy()</c> assigns <c>Data</c> by value (see upstream implementation), which
/// includes the timestamp backing field. <see cref="OtlpLogExporter"/> maps that to OTLP <c>time_unix_nano</c>;
/// it does not replace event time with export time for the primary log timestamp.
/// </remarks>
public sealed class LogRecordTimestampTests
{
    [Fact]
    public void LogRecordCopy_reflects_SDK_Copy_preserving_timestamp()
    {
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        using var verifier = new CopyTimestampVerifierProcessor(inner);

        using var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(verifier);
        }));

        using var listen = CreateListener("TsCopyTests");
        var src = new ActivitySource("TsCopyTests");
        var log = factory.CreateLogger("c");

        using (src.StartActivity("op"))
        {
            log.LogInformation("one");
        }

        Assert.Null(verifier.Failure);
        Assert.Single(exporter.Items);
    }

    [Fact]
    public void Tail_aligned_flush_after_delay_keeps_emit_timestamp_not_flush_time()
    {
        var exporter = new ListExporter();
        var inner = new SimpleLogRecordExportProcessor(exporter);
        var hub = new TraceLogCoordinationHub();
        var buffer = new TailAlignedLogBufferProcessor(
            inner,
            hub,
            new TailAlignedLogBufferOptions());
        using var tap = new EmitTimestampTapProcessor(buffer);

        using var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(tap);
        }));

        using var listen = CreateListener("TsBufferTests");
        var src = new ActivitySource("TsBufferTests");
        var log = factory.CreateLogger("c");

        Activity? act;
        using (act = src.StartActivity("op"))
        {
            Assert.NotNull(act);
            log.LogInformation("buffered");
            var emitUtc = tap.LastEmitTimestampUtc!.Value;
            Assert.NotEqual(default, emitUtc);

            Thread.Sleep(250);

            Assert.Empty(exporter.Items);
            hub.NotifyActivityEnded(act);
            Assert.Single(exporter.Items);

            var exportedUtc = ToUtc(exporter.Items[0].Timestamp);
            Assert.Equal(emitUtc, exportedUtc);
        }
    }

    private static IDisposable CreateListener(string sourceName)
    {
        var l = new ActivityListener
        {
            ShouldListenTo = s => s.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(l);
        return new DelegateDisposable(() => l.Dispose());
    }

    private static DateTime ToUtc(DateTime ts)
        => ts.Kind switch
        {
            DateTimeKind.Utc => ts,
            DateTimeKind.Local => ts.ToUniversalTime(),
            _ => DateTime.SpecifyKind(ts, DateTimeKind.Utc),
        };

    private sealed class DelegateDisposable : IDisposable
    {
        private readonly Action _onDispose;
        public DelegateDisposable(Action onDispose) => _onDispose = onDispose;
        public void Dispose() => _onDispose();
    }

    /// <summary>Verifies <see cref="LogRecordCopyHelper.Copy"/> matches live <see cref="LogRecord.Timestamp"/> at <c>OnEnd</c>, then forwards the live record.</summary>
    private sealed class CopyTimestampVerifierProcessor : BaseProcessor<LogRecord>
    {
        private readonly BaseProcessor<LogRecord> _inner;

        public CopyTimestampVerifierProcessor(BaseProcessor<LogRecord> inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public Exception? Failure { get; private set; }

        public override void OnEnd(LogRecord data)
        {
            if (Failure is not null)
            {
                _inner.OnEnd(data);
                return;
            }

            try
            {
                var liveUtc = ToUtc(data.Timestamp);
                var copy = LogRecordCopyHelper.Copy(data);
                var copyUtc = ToUtc(copy.Timestamp);
                Assert.Equal(liveUtc, copyUtc);
            }
            catch (Exception ex)
            {
                Failure = ex;
            }

            _inner.OnEnd(data);
        }

        protected override bool OnForceFlush(int timeoutMilliseconds)
            => _inner.ForceFlush(timeoutMilliseconds);

        protected override bool OnShutdown(int timeoutMilliseconds)
            => _inner.Shutdown(timeoutMilliseconds);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class EmitTimestampTapProcessor : BaseProcessor<LogRecord>
    {
        private readonly BaseProcessor<LogRecord> _next;

        public EmitTimestampTapProcessor(BaseProcessor<LogRecord> next)
        {
            _next = next ?? throw new ArgumentNullException(nameof(next));
        }

        /// <summary>UTC-normalized timestamp observed on the live record at emit (<c>OnEnd</c>).</summary>
        public DateTime? LastEmitTimestampUtc { get; private set; }

        public override void OnEnd(LogRecord data)
        {
            LastEmitTimestampUtc = ToUtc(data.Timestamp);
            _next.OnEnd(data);
        }

        protected override bool OnForceFlush(int timeoutMilliseconds)
            => _next.ForceFlush(timeoutMilliseconds);

        protected override bool OnShutdown(int timeoutMilliseconds)
            => _next.Shutdown(timeoutMilliseconds);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _next.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
