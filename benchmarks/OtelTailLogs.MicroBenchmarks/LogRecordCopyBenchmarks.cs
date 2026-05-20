using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using OtelTailLogs;

namespace OtelTailLogs.MicroBenchmarks;

/// <summary>
/// Measures per-call allocations for <see cref="LogRecordCopyHelper.Copy"/> (the main extra GC cost in tail-aligned buffering).
/// </summary>
[MemoryDiagnoser]
public class LogRecordCopyBenchmarks
{
    private LogRecord _template = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        var capture = new TemplateCaptureProcessor();
        using var listener = Listen("OtelTailLogs.MicroBenchmarks");
        using var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.ParseStateValues = true;
            o.AddProcessor(capture);
        }));

        var src = new ActivitySource("OtelTailLogs.MicroBenchmarks");
        using var act = src.StartActivity("setup");
        factory.CreateLogger("bench").LogInformation("template {Id} {Payload}", 42, "payload");
        _template = capture.Template ?? throw new InvalidOperationException("Failed to capture LogRecord template.");
    }

    /// <summary>Baseline: one Copy per correlated log in the tail buffer.</summary>
    [Benchmark(Baseline = true)]
    public LogRecord CopyLogRecord() => LogRecordCopyHelper.Copy(_template);

    private static ActivityListener Listen(string name)
    {
        var l = new ActivityListener
        {
            ShouldListenTo = s => s.Name == name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(l);
        return l;
    }

    private sealed class TemplateCaptureProcessor : BaseProcessor<LogRecord>
    {
        public LogRecord? Template { get; private set; }

        public override void OnEnd(LogRecord data)
        {
            Template ??= LogRecordCopyHelper.Copy(data);
        }
    }
}
