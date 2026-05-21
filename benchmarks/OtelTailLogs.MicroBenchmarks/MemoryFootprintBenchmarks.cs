using System.Diagnostics;
using System.Threading;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Diagnosers;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace OtelTailLogs.MicroBenchmarks;

/// <summary>
/// Compares GC allocation pressure and working-set growth across three pipeline configurations
/// under a sustained log+span workload:
/// <list type="bullet">
///   <item><see cref="ScenarioKind.FullSampling"/> — 100 % sampling, no buffering. Every span is
///         recorded and every log exported immediately. This is the "pay nothing extra" baseline.</item>
///   <item><see cref="ScenarioKind.TailSampling50"/> — 50 % tail sampling via
///         <see cref="TailSamplingActivityProcessor"/> + <see cref="TailAlignedLogBufferProcessor"/>.
///         Both scenarios emit identical work (same spans, same log calls); the only difference is
///         that TailSampling50 holds logs in the buffer until the span ends, then discards ~50 %.
///         This isolates the pure cost of tail-aligned buffering vs pass-through.</item>
/// </list>
///
/// <b>Metrics collected:</b>
/// <list type="bullet">
///   <item><c>Allocated</c> bytes — BenchmarkDotNet [MemoryDiagnoser], GC-accurate per-op.</item>
///   <item><c>GcMemoryDeltaBytes</c> — <see cref="GC.GetTotalMemory(false)"/> before/after the
///         benchmark method body. Shows live-heap growth before a GC fires.</item>
///   <item><c>WorkingSetPeakBytes</c> — <c>Process.WorkingSet64</c> at end of each iteration.
///         Reveals OS-level RSS footprint differences between modes.</item>
/// </list>
///
/// <b>Running:</b>
/// <code>
/// dotnet run -c Release --project benchmarks/OtelTailLogs.MicroBenchmarks -- --filter *MemoryFootprint*
/// </code>
/// To run only one scenario:
/// <code>
/// dotnet run -c Release -- --filter *MemoryFootprint* --allCategories TailLogging50
/// </code>
/// </summary>
[MemoryDiagnoser]
[GcServer(false)]
[MinIterationCount(5), MaxIterationCount(20)]
public class MemoryFootprintBenchmarks
{
    // ── parameters ─────────────────────────────────────────────────────────────

    /// <summary>How many log+span rounds are fired inside a single benchmark invocation.</summary>
    [Params(100, 1_000)]
    public int OpsPerInvocation { get; set; }

    /// <summary>Which pipeline configuration to measure.</summary>
    [Params(ScenarioKind.FullSampling, ScenarioKind.TailSampling50)]
    public ScenarioKind Scenario { get; set; }

    // ── per-scenario state ──────────────────────────────────────────────────────

    private ILoggerFactory _loggerFactory = null!;
    private ILogger _logger = null!;
    private TracerProvider? _tracerProvider;
    private ActivitySource _activitySource = null!;
    private TraceLogCoordinationHub? _hub;
    private NoOpProcessor _noOpInner = null!;
    private TailAlignedLogBufferProcessor? _tailProcessor; // non-null only for TailSampling50

    // ── memory-snapshot state ──────────────────────────────────────────────────

    private long _gcBefore;

    /// <summary>GC-heap delta (bytes) measured over the benchmark method body. Custom extra column.</summary>
    public long GcMemoryDeltaBytes { get; private set; }

    /// <summary>Process working-set at iteration end. Custom extra column.</summary>
    public long WorkingSetPeakBytes { get; private set; }

    // ── setup / teardown ───────────────────────────────────────────────────────

    [GlobalSetup]
    public void GlobalSetup()
    {
        _activitySource = new ActivitySource("OtelTailLogs.MemoryFootprint");
        _noOpInner = new NoOpProcessor();
        _hub = new TraceLogCoordinationHub();

        switch (Scenario)
        {
            case ScenarioKind.FullSampling:
                SetupFullSampling();
                break;
            case ScenarioKind.TailSampling50:
                SetupTailSampling50();
                break;
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _loggerFactory?.Dispose();
        _tracerProvider?.Dispose();
        _activitySource?.Dispose();
    }

    // ── iteration hooks (snapshot GC memory) ───────────────────────────────────

    [IterationSetup]
    public void IterationSetup()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _gcBefore = GC.GetTotalMemory(forceFullCollection: false);
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        GcMemoryDeltaBytes = GC.GetTotalMemory(forceFullCollection: false) - _gcBefore;
        WorkingSetPeakBytes = Process.GetCurrentProcess().WorkingSet64;
    }

    // ── benchmark bodies ───────────────────────────────────────────────────────

    /// <summary>
    /// Fires <see cref="OpsPerInvocation"/> sequential log+span rounds.
    /// BDN drives the outer invocation loop; we emit the actual work here.
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("MemoryFootprint")]
    public void LogAndSpan()
    {
        for (var i = 0; i < OpsPerInvocation; i++)
        {
            using var activity = _activitySource.StartActivity("request");
            _logger.LogInformation("handling request {Index} with payload {Payload}", i, "data");
            _logger.LogDebug("debug detail {Index}", i);
        }
    }

    /// <summary>
    /// Concurrent variant: 4 parallel tasks each firing <see cref="OpsPerInvocation"/> / 4 rounds.
    /// Stresses the buffer's thread-local pool and overflow-pool paths.
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("MemoryFootprintConcurrent")]
    public void LogAndSpanConcurrent()
    {
        var perThread = Math.Max(1, OpsPerInvocation / 4);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < perThread; i++)
            {
                using var activity = _activitySource.StartActivity("concurrent-request");
                _logger.LogInformation("concurrent request {Index}", i);
            }
        })).ToArray();
        Task.WaitAll(tasks);
    }

    // ── scenario wiring ────────────────────────────────────────────────────────

    private void SetupFullSampling()
    {
        // 100 % sampling, no tail buffer — every span recorded, every log exported immediately.
        // AlwaysOnSampler ensures every Activity gets ActivitySamplingResult.AllData,
        // matching the data-collection work done in TailSampling50.
        _tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(_activitySource.Name)
            .SetSampler(new AlwaysOnSampler())
            .Build();

        _loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(_noOpInner);
        }));

        _logger = _loggerFactory.CreateLogger<MemoryFootprintBenchmarks>();
    }

    private void SetupTailSampling50()
    {
        // Tail sampling: hub wires span-end notifications into the log buffer.
        // TailSamplingActivityProcessor applies 50 % TraceIdRatio tail decision.
        var tailOptions = new TailAlignedLogBufferOptions
        {
            MaxBufferedRecords = 2_000,
            MaxBufferedLogsPerTrace = 50,
        };

        var tailProcessor = new TailAlignedLogBufferProcessor(_noOpInner, _hub!, tailOptions);
        _tailProcessor = tailProcessor;

        var samplingOptions = new SamplingOptions
        {
            EnableTailSampling = true,
            SamplingPercent = 50.0,
        };

        // AlwaysOnSampler at the head so every span is created with AllData —
        // identical data-collection cost to FullSampling. The tail decision
        // (keep/drop) happens at span-end inside TailSamplingActivityProcessor.
        _tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource(_activitySource.Name)
            .SetSampler(new AlwaysOnSampler())   // 100 % head — tail decides keep/drop
            .AddProcessor(new TailSamplingActivityProcessor(_hub!))
            .Build();

        _loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(tailProcessor);
        }));

        _logger = _loggerFactory.CreateLogger<MemoryFootprintBenchmarks>();
    }

    // ── scenario enum ──────────────────────────────────────────────────────────

    public enum ScenarioKind
    {
        /// <summary>100 % sampling, no tail buffer — every log exported immediately at emit time.</summary>
        FullSampling,

        /// <summary>
        /// 100 % head sampling (every span created with AllData) + tail-aligned buffer.
        /// Logs are held until span-end; <see cref="TailSamplingActivityProcessor"/> then
        /// keeps ~50 % and drops ~50 %. Both scenarios do identical data-collection work.
        /// </summary>
        TailSampling50,
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Absorbs exported <see cref="LogRecord"/> instances without any I/O.
    /// Keeps benchmark results uncontaminated by exporter latency/allocations.
    /// </summary>
    private sealed class NoOpProcessor : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data) { /* intentionally empty */ }
    }
}
