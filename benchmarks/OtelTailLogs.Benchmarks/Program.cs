using System.Diagnostics;
using System.Globalization;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using OtelTailLogs;

namespace OtelTailLogs.Benchmarks;

/// <summary>
/// Stress harness: <c>tail</c> (tail-aligned buffer + coordination + <see cref="LogRecordCopyHelper"/> per correlated log)
/// vs <c>baseline</c> / <c>baseline-50</c>. Use <c>--export noop</c> to measure processor + allocation cost without network,
/// or <c>--export otlp</c> with an endpoint (or <c>--sink hyperdx</c>) for a full <see cref="OtlpLogExporter"/> + batch pipeline.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="InMemoryExporter{T}"/> / no-op <see cref="BaseExporter{LogRecord}"/> and OTLP all plug into the same
/// <see cref="BatchLogRecordExportProcessor"/>. For this stack the SDK uses the shared <c>LogRecord</c> pool, so tail-buffered
/// correlated logs retain live pooled records (<c>Buffer()</c> + refcount) instead of <c>LogRecord.Copy()</c> after the first rental;
/// OTLP adds serialization, HTTP, and back-pressure on top of processor cost.
/// </para>
/// <para>
/// Optional <c>--minimal-logger-options</c>: omit <see cref="OpenTelemetryLoggerOptions.IncludeFormattedMessage"/> and
/// <see cref="OpenTelemetryLoggerOptions.ParseStateValues"/> so macro numbers isolate processor cost (default retains rich formatter settings for pessimistic totals).
/// </para>
/// </remarks>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        var scenario = ParseArg(args, "--scenario", "tail");
        var threads = ParseIntArg(args, "--threads", 4);
        var totalLogs = ParseIntArg(args, "--total-logs", 100_000);
        var headSamplingPercent = ParseDoubleArg(args, "--head-sample-percent", 50.0);
        var simulateSpanDelayMs = Math.Clamp(ParseIntArg(args, "--simulate-span-delay-ms", 0), 0, 120_000);
        var forceGcStart = args.Contains("--gc-start");
        var forceActivityListenerAllData = args.Contains("--activity-listener-all-data");
        var minimalLoggerOptions = args.Contains("--minimal-logger-options");

        var sinkMode = ParseArg(args, "--sink", "none");
        var export = ParseArg(args, "--export", "noop");
        if (args.Contains("--real-otlp"))
        {
            Console.Error.WriteLine("Deprecated: use --export otlp (and --otlp-base or OTEL_EXPORTER_OTLP_ENDPOINT).");
            export = "otlp";
        }

        IContainer? sink = null;
        string? otlpBase = null;
        if (sinkMode.Equals("hyperdx", StringComparison.OrdinalIgnoreCase))
        {
            export = "otlp";
            Console.Error.WriteLine("Starting HyperDX local container (first pull can take several minutes)…");
            sink = HyperDxOtlSinkContainer.Create();
            await sink.StartAsync().ConfigureAwait(false);
            otlpBase = HyperDxOtlSinkContainer.GetOtlpBaseUrl(sink);
            Console.Error.WriteLine($"HyperDX OTLP HTTP listening at {otlpBase} (mapped to container :4318).");
        }
        else if (sinkMode.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            // ok
        }
        else
        {
            Console.Error.WriteLine($"Unknown --sink {sinkMode} (use none|hyperdx).");
            return 2;
        }

        if (export.Equals("otlp", StringComparison.OrdinalIgnoreCase))
        {
            otlpBase ??= NormalizeOtlpBase(ParseArg(args, "--otlp-base", string.Empty));
            if (string.IsNullOrWhiteSpace(otlpBase))
            {
                otlpBase = NormalizeOtlpBase(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));
            }

            if (string.IsNullOrWhiteSpace(otlpBase))
            {
                Console.Error.WriteLine(
                    "--export otlp requires a base URL: pass --otlp-base, set OTEL_EXPORTER_OTLP_ENDPOINT, or use --sink hyperdx.");
                return 2;
            }
        }
        else if (!export.Equals("noop", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Unknown --export {export} (use noop|otlp).");
            return 2;
        }
        else
        {
            otlpBase = null;
        }

        using var activitySamplingLease = SubscribeForcedActivitySamplingAllData(forceActivityListenerAllData);

        if (forceGcStart)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        try
        {
            var gen0 = GC.CollectionCount(0);
            var gen1 = GC.CollectionCount(1);
            var gen2 = GC.CollectionCount(2);
            var allocatedStart = GC.GetTotalAllocatedBytes(true);

            var sw = Stopwatch.StartNew();
            Run(
                scenario,
                threads,
                totalLogs,
                export,
                otlpBase,
                headSamplingPercent,
                simulateSpanDelayMs,
                minimalLoggerOptions);
            sw.Stop();

            var allocatedEnd = GC.GetTotalAllocatedBytes(true);
            var gen0After = GC.CollectionCount(0);
            var gen1After = GC.CollectionCount(1);
            var gen2After = GC.CollectionCount(2);

            var elapsedSec = Math.Max(sw.Elapsed.TotalSeconds, 1e-9);
            var logsPerSec = totalLogs / elapsedSec;
            var bytesPerLog = (allocatedEnd - allocatedStart) / (double)Math.Max(totalLogs, 1);

            var exportLabel = export.Equals("otlp", StringComparison.OrdinalIgnoreCase)
                ? $"otlp base={otlpBase}"
                : "noop-batch";
            Console.WriteLine(
                $"scenario={scenario} threads={threads} totalLogs={totalLogs} export={exportLabel} " +
                $"headSamplePercent={headSamplingPercent.ToString("G", CultureInfo.InvariantCulture)} simulateSpanDelayMs={simulateSpanDelayMs} " +
                $"forceActivityListenerAllData={forceActivityListenerAllData} minimalLoggerOptions={minimalLoggerOptions}");
            Console.WriteLine($"elapsedMs={sw.ElapsedMilliseconds} logsPerSec={logsPerSec:F0}");
            Console.WriteLine(
                $"allocatedBytesTotal≈{allocatedEnd - allocatedStart:N0} bytesPerLog≈{bytesPerLog:F1} (process-wide, precise counter)");
            Console.WriteLine(
                $"gcCollections gen0={gen0After - gen0} gen1={gen1After - gen1} gen2={gen2After - gen2}");
            Console.WriteLine(
                "Use --gc-start for a full compacting GC before measuring; see benchmarks/OtelTailLogs.MicroBenchmarks for BDN.");
            return 0;
        }
        finally
        {
            if (sink is not null)
            {
                await sink.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string? NormalizeOtlpBase(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().TrimEnd('/');
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            "OtelTailLogs.Benchmarks — stress harness\n" +
            "  --scenario tail|baseline|baseline-50\n" +
            "  --threads N  --total-logs N\n" +
            "  --export noop|otlp  (default: noop — processors/alloc only, no network)\n" +
            "  --otlp-base URL     (e.g. http://localhost:4318; also OTEL_EXPORTER_OTLP_ENDPOINT)\n" +
            "  --sink none|hyperdx  (starts HyperDX local via Testcontainers; implies --export otlp)\n" +
            "  --gc-start\n" +
            "  --head-sample-percent N   (tail + baseline tracer root ratio 0–100; default 50)\n" +
            "  --simulate-span-delay-ms N   (sleep after emit, before Activity dispose; stresses buffer residency / GC)\n" +
            "                                (clamped 0–120000; wall-clock explodes — use small total-logs)\n" +
            "  --minimal-logger-options   (disables IncludeFormattedMessage + ParseStateValues — isolate buffer CPU vs logger shape)\n" +
            "  --activity-listener-all-data   (forces every Activity sampled as AllData; skews ratios — default off)\n" +
            "Deprecated: --real-otlp → --export otlp\n" +
            "Env: BENCHMARK_HYPERDX_IMAGE (optional), BENCHMARK_DOCKER_HOST (default localhost)\n" +
            "Micro-benchmarks: dotnet run -c Release --project ../OtelTailLogs.MicroBenchmarks");
    }

    private static void Run(
        string scenario,
        int threads,
        int totalLogs,
        string export,
        string? otlpBase,
        double headSamplingPercent,
        int simulateSpanDelayMs,
        bool minimalLoggerOptions)
    {
        var perThread = Math.Max(1, totalLogs / Math.Max(1, threads));
        var hub = new TraceLogCoordinationHub();
        var samplingOptions = new SamplingOptions
        {
            EnableTailSampling = scenario.Equals("tail", StringComparison.OrdinalIgnoreCase),
            SamplingPercent = headSamplingPercent,
        };

        BaseProcessor<LogRecord> logRoot;

        if (scenario.Equals("baseline-50", StringComparison.OrdinalIgnoreCase))
        {
            var inner = BuildExportPipeline(export, otlpBase);
            logRoot = new HeadSamplingLogProcessor(0.5, inner);
        }
        else if (scenario.Equals("tail", StringComparison.OrdinalIgnoreCase))
        {
            var inner = BuildExportPipeline(export, otlpBase);
            var bufferOpts = new TailAlignedLogBufferOptions
            {
                MaxBufferedRecords = 8192,
                MaxBufferedLogsPerTrace = 64,
                MaxDistinctPendingTraces = 4096,
                MaxRecordAge = TimeSpan.FromSeconds(30),
            };
            logRoot = new TailAlignedLogBufferProcessor(inner, hub, bufferOpts);
        }
        else if (scenario.Equals("baseline", StringComparison.OrdinalIgnoreCase))
        {
            logRoot = BuildExportPipeline(export, otlpBase);
        }
        else
        {
            throw new ArgumentException($"Unknown scenario: {scenario}", nameof(scenario));
        }

        using var loggerFactory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            var fmt = !minimalLoggerOptions;
            o.IncludeFormattedMessage = fmt;
            o.ParseStateValues = fmt;
            o.AddProcessor(logRoot);
        }));

        using var tracerProvider = CreateTracerProvider(scenario, hub, samplingOptions);

        var activitySource = new ActivitySource("Bench");

        Parallel.For(
            0,
            threads,
            i =>
            {
                var log = loggerFactory.CreateLogger("bench");
                for (var n = 0; n < perThread; n++)
                {
                    using var act = activitySource.StartActivity("work");
                    log.LogInformation("msg {T} {N}", i, n);
                    // Consumers control real span length; approximate worst-case buffering after emit.
                    if (simulateSpanDelayMs > 0)
                    {
                        Thread.Sleep(simulateSpanDelayMs);
                    }
                }
            });
    }

    private static TracerProvider CreateTracerProvider(string scenario, TraceLogCoordinationHub hub, SamplingOptions samplingOptions)
    {
        if (scenario.Equals("tail", StringComparison.OrdinalIgnoreCase))
        {
            return Sdk.CreateTracerProviderBuilder()
                .AddTailSampling(samplingOptions, hub)
                .AddSource("Bench")
                .Build();
        }

        return Sdk.CreateTracerProviderBuilder()
            .AddSource("Bench")
            .SetSampler(CreateHarnessHeadParentSampler(samplingOptions.SamplingPercent))
            .Build();
    }

    private static Sampler CreateHarnessHeadParentSampler(double samplingPercent0To100)
    {
        var ratio = Math.Clamp(samplingPercent0To100 / 100.0, 0.0, 1.0);
        var rootSampler = new TraceIdRatioBasedSampler(ratio);

        return new ParentBasedSampler(
            rootSampler,
            HarnessAlwaysOn,
            HarnessRecordOnly,
            HarnessAlwaysOn,
            HarnessRecordOnly);
    }

    private static readonly Sampler HarnessAlwaysOn = new AlwaysOnSampler();

    private static readonly Sampler HarnessRecordOnly = new HarnessRecordOnlySampler();

    private sealed class HarnessRecordOnlySampler : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
            => new(SamplingDecision.RecordOnly);
    }

    private static IDisposable SubscribeForcedActivitySamplingAllData(bool enable)
    {
        if (!enable)
        {
            return NullDisposable.Instance;
        }

        var l = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };

        ActivitySource.AddActivityListener(l);
        return l;
    }

    private sealed class NullDisposable : IDisposable
    {
        internal static readonly NullDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private static BaseProcessor<LogRecord> BuildExportPipeline(string export, string? otlpBase)
    {
        BaseExporter<LogRecord> exporter;
        if (export.Equals("otlp", StringComparison.OrdinalIgnoreCase))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(otlpBase);
            var endpoint = $"{otlpBase}/v1/logs";
            exporter = new OtlpLogExporter(new OtlpExporterOptions
            {
                Endpoint = new Uri(endpoint),
                Protocol = OtlpExportProtocol.HttpProtobuf,
            });
        }
        else
        {
            exporter = new NoOpLogExporter();
        }

        return new BatchLogRecordExportProcessor(
            exporter,
            maxQueueSize: 2048,
            scheduledDelayMilliseconds: 1000,
            exporterTimeoutMilliseconds: 30_000,
            maxExportBatchSize: 512);
    }

    private static string ParseArg(string[] args, string name, string def)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return def;
    }

    private static int ParseIntArg(string[] args, string name, int def)
    {
        var s = ParseArg(args, name, def.ToString());
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
    }

    private static double ParseDoubleArg(string[] args, string name, double def)
    {
        var s = ParseArg(args, name, def.ToString(CultureInfo.InvariantCulture));
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
    }
}

internal sealed class NoOpLogExporter : BaseExporter<LogRecord>
{
    public override ExportResult Export(in Batch<LogRecord> logRecordBatch)
        => ExportResult.Success;
}

/// <summary>Random ~50% drop of logs before inner (volume baseline only; not semantic tail sampling).</summary>
internal sealed class HeadSamplingLogProcessor : BaseProcessor<LogRecord>
{
    private readonly double _probability;
    private readonly BaseProcessor<LogRecord> _inner;

    public HeadSamplingLogProcessor(double probability, BaseProcessor<LogRecord> inner)
    {
        _probability = Math.Clamp(probability, 0, 1);
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public override void OnEnd(LogRecord data)
    {
        if (Random.Shared.NextDouble() < _probability)
        {
            return;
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
