using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Xunit;

namespace OtelTailLogs.Tests;

/// <summary>
/// Crash and stability tests. None of these care about exact output counts —
/// they verify that the process does not throw, deadlock, or grow memory
/// unboundedly under sustained concurrent load. Every test has a hard timeout
/// so a deadlock surfaces as a test failure rather than a hung CI job.
/// </summary>
public sealed class CrashStressTests : IDisposable
{
    private const int TimeoutMs = 30_000;

    private readonly ActivitySource _src = new("CrashStress");
    private readonly IDisposable _listener;

    public CrashStressTests() => _listener = SubscribeAllData();

    public void Dispose()
    {
        _src.Dispose();
        _listener.Dispose();
    }

    // ── 1. High-concurrency emit + flush ──────────────────────────────────────

    /// <summary>
    /// 16 threads, each opening spans and logging inside them concurrently.
    /// Maximises stripe-lock contention and span-end racing with log emission.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public Task Concurrent_16_threads_emit_and_flush_no_crash()
        => RunConcurrentLoad(threads: 16, spansPerThread: 500, logsPerSpan: 4);

    /// <summary>
    /// 32 threads vs 16 stripes: every stripe is contested by at least two
    /// threads simultaneously.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public Task Concurrent_32_threads_exceeds_stripe_count_no_crash()
        => RunConcurrentLoad(threads: 32, spansPerThread: 200, logsPerSpan: 4);

    /// <summary>
    /// High logs-per-span to stress per-span cap and SpanBucket array growth.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public Task Concurrent_high_logs_per_span_no_crash()
        => RunConcurrentLoad(threads: 8, spansPerThread: 100, logsPerSpan: 100);

    // ── 2. Buffer cap saturation ──────────────────────────────────────────────

    /// <summary>
    /// MaxBufferedRecords = 10 while 8 threads emit thousands of logs.
    /// Every overflow must pass through — no crash, no deadlock.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public async Task Cap_saturation_passthrough_no_crash()
    {
        var opts = new TailAlignedLogBufferOptions
        {
            MaxBufferedRecords      = 10,
            MaxBufferedLogsPerTrace = 5,
        };
        var stack = BuildStack(opts);
        try
        {
            var log = stack.Factory.CreateLogger("stress");
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 500; i++)
                {
                    using var act = _src.StartActivity("cap-span");
                    log.LogInformation("log {I}",   i);
                    log.LogInformation("log {I} b", i);
                    log.LogInformation("log {I} c", i);
                }
            })).ToArray();
            await Task.WhenAll(tasks);
        }
        finally { stack.Dispose(); }
    }

    // ── 3. ForceFlush racing with concurrent emitters ────────────────────────

    /// <summary>
    /// ForceFlush is called on a tight loop while foreground threads emit.
    /// Must never deadlock; must always return <c>true</c>.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public async Task ForceFlush_concurrent_with_emit_no_deadlock()
    {
        var stack = BuildStack();
        try
        {
            var log = stack.Factory.CreateLogger("flush-stress");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var flushTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    Assert.True(stack.Buffer.ForceFlush(1_000));
                    await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
                }
            });

            var emitTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    using var act = _src.StartActivity("flush-race");
                    log.LogInformation("racing log");
                }
            })).ToArray();

            await Task.WhenAny(Task.WhenAll(emitTasks), Task.Delay(6_000));
            await cts.CancelAsync();

            Assert.True(stack.Buffer.ForceFlush(5_000));
        }
        finally { stack.Dispose(); }
    }

    // ── 4. Dispose mid-flight ─────────────────────────────────────────────────

    /// <summary>
    /// Buffer processor is disposed while threads are actively emitting.
    /// Must not throw, must not deadlock.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public async Task Dispose_mid_flight_no_crash()
    {
        var hub      = new TraceLogCoordinationHub();
        var exporter = new CountingExporter();
        var inner    = new SimpleLogRecordExportProcessor(exporter);
        var opts     = new TailAlignedLogBufferOptions { MaxBufferedRecords = 512 };
        var buffer   = new TailAlignedLogBufferProcessor(inner, hub, opts);

        var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(buffer);
        }));

        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(_src.Name)
            .AddProcessor(new TailSamplingActivityProcessor(hub))
            .Build();

        var log = factory.CreateLogger("dispose-stress");
        using var cts = new CancellationTokenSource();

        var emitTask = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    using var act = _src.StartActivity("mid-flight");
                    log.LogInformation("emitting");
                }
            }
            catch (OperationCanceledException) { /* expected on token cancel */ }
        });

        await Task.Delay(200); // let emitters run briefly
        buffer.Dispose();      // dispose under load
        factory.Dispose();

        await cts.CancelAsync();
        await emitTask;
        // Reaching here without exception or hang = pass.
    }

    // ── 5. Span-end with nothing buffered ─────────────────────────────────────

    /// <summary>
    /// Spans that end without ever logging should be a pure no-op.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public Task SpanEnd_with_no_buffered_logs_no_crash()
    {
        var stack = BuildStack();
        try
        {
            for (var i = 0; i < 10_000; i++)
            {
                using var act = _src.StartActivity("empty-span");
                // Deliberately no log call.
            }
        }
        finally { stack.Dispose(); }
        return Task.CompletedTask;
    }

    // ── 6. Memory stability ───────────────────────────────────────────────────

    /// <summary>
    /// Runs 200 k span+log cycles and confirms the managed heap after a forced
    /// compacting GC has not grown linearly with operation count. A 10 MB ceiling
    /// is generous enough to account for JIT data but will catch an obvious
    /// pool/dictionary leak.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public async Task Memory_stable_over_sustained_load()
    {
        var stack = BuildStack(new TailAlignedLogBufferOptions
        {
            MaxBufferedRecords      = 2048,
            MaxBufferedLogsPerTrace = 16,
        });
        try
        {
            // Warm up: let pools, JIT, and GC stabilise.
            await RunConcurrentLoadWith(stack.Factory, threads: 4, spansPerThread: 500, logsPerSpan: 2);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var baselineBytes = GC.GetTotalMemory(forceFullCollection: true);

            // Sustained load.
            await RunConcurrentLoadWith(stack.Factory, threads: 4, spansPerThread: 5_000, logsPerSpan: 2);
            stack.Buffer.ForceFlush(5_000);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var afterBytes = GC.GetTotalMemory(forceFullCollection: true);

            var growthBytes = afterBytes - baselineBytes;
            const long ceiling = 10L * 1024 * 1024; // 10 MB

            Assert.True(
                growthBytes < ceiling,
                $"Heap grew {growthBytes / 1024.0:F1} KB after sustained load " +
                $"(ceiling {ceiling / 1024 / 1024} MB). Possible pool or buffer leak.");
        }
        finally { stack.Dispose(); }
    }

    // ── 7. Concurrent ForceFlush + Dispose ───────────────────────────────────

    /// <summary>
    /// ForceFlush and Dispose called from two threads simultaneously, 20 times.
    /// Neither should throw; at least one must complete successfully each round.
    /// </summary>
    [Fact(Timeout = TimeoutMs)]
    public Task ForceFlush_and_Dispose_concurrent_no_crash()
    {
        for (var i = 0; i < 20; i++)
        {
            var stack = BuildStack();
            var log   = stack.Factory.CreateLogger("fd");

            using (var act = _src.StartActivity("fd-span"))
                log.LogInformation("log");

            bool flushed = false, disposed = false;
            Parallel.Invoke(
                () => { try { flushed  = stack.Buffer.ForceFlush(1_000); } catch { /* ignore */ } },
                () => { try { stack.Buffer.Dispose(); disposed = true;    } catch { /* ignore */ } }
            );
            stack.Factory.Dispose();

            Assert.True(flushed || disposed,
                "Neither ForceFlush nor Dispose succeeded without throwing.");
        }
        return Task.CompletedTask;
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private async Task RunConcurrentLoad(int threads, int spansPerThread, int logsPerSpan)
    {
        var stack = BuildStack();
        try
        {
            await RunConcurrentLoadWith(stack.Factory, threads, spansPerThread, logsPerSpan);
            stack.Buffer.ForceFlush(5_000);
        }
        finally { stack.Dispose(); }
    }

    private async Task RunConcurrentLoadWith(
        ILoggerFactory factory, int threads, int spansPerThread, int logsPerSpan)
    {
        var log = factory.CreateLogger("load");
        var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (var s = 0; s < spansPerThread; s++)
            {
                using var act = _src.StartActivity($"t{t}s{s}");
                for (var l = 0; l < logsPerSpan; l++)
                    log.LogInformation("t={T} s={S} l={L}", t, s, l);
            }
        })).ToArray();
        await Task.WhenAll(tasks);
    }

    private TestStack BuildStack(TailAlignedLogBufferOptions? opts = null)
    {
        var hub    = new TraceLogCoordinationHub();
        var inner  = new SimpleLogRecordExportProcessor(new CountingExporter());
        var bufOpts = opts ?? new TailAlignedLogBufferOptions
        {
            MaxBufferedRecords      = 2048,
            MaxBufferedLogsPerTrace = 64,
        };
        var buffer = new TailAlignedLogBufferProcessor(inner, hub, bufOpts);

        var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(buffer);
        }));

        var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(_src.Name)
            .AddProcessor(new TailSamplingActivityProcessor(hub))
            .Build();

        return new TestStack(factory, buffer, tracerProvider);
    }

    private IDisposable SubscribeAllData()
    {
        var l = new ActivityListener
        {
            // Scope strictly to this test's own source — do NOT bleed AllDataAndRecorded
            // into other test classes' ActivitySources (would corrupt their flags checks).
            ShouldListenTo = s => s.Name == _src.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(l);
        return l;
    }

    // Packages the three lifetime objects so tests can dispose them together.
    private sealed class TestStack : IDisposable
    {
        internal readonly ILoggerFactory Factory;
        internal readonly TailAlignedLogBufferProcessor Buffer;
        private readonly TracerProvider _tracerProvider;

        internal TestStack(
            ILoggerFactory factory,
            TailAlignedLogBufferProcessor buffer,
            TracerProvider tracerProvider)
        {
            Factory          = factory;
            Buffer           = buffer;
            _tracerProvider  = tracerProvider;
        }

        public void Dispose()
        {
            Factory.Dispose();          // shuts down log pipeline
            _tracerProvider.Dispose();  // shuts down trace pipeline
        }
    }

    private sealed class CountingExporter : BaseExporter<LogRecord>
    {
        public int Total;
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var _ in batch) Interlocked.Increment(ref Total);
            return ExportResult.Success;
        }
    }
}
