# otel-tail-logs

Hybrid tail-sampling for .NET OpenTelemetry logs. Buffers span-correlated log records until the owning span ends, stamps the final `ActivityTraceFlags`, then forwards to your OTLP exporter — so error traces get their full log context even when the base sampling rate would have dropped them.

## Why

Standard head sampling makes the keep/drop decision at span creation time, before you know whether the trace will error. With tail sampling you make the decision at span-end — after error promotion — which means:

- **Error spans always keep their logs**, even if the base rate is 10 %.
- **Sampled success spans keep all their logs** — all-or-nothing per span, never a partial set.
- **Dropped spans pass through immediately** — logs are never lost, they just carry `ActivityTraceFlags.None` so backends can filter or correlate them.

## Performance (5 M logs, 16 threads, noop-batch export)

| | Baseline | Tail sampling (50 %) |
|---|---:|---:|
| Throughput | 2.67 M logs/s | 2.25 M logs/s (−16 %) |
| Bytes / log | 618.5 B | 619.5 B (+0.16 %) |
| GC gen0 collections | 376 | 376 |
| GC gen1 / gen2 | 1 / 0 | 1 / 0 |

Memory overhead at scale is essentially zero. The 16 % throughput cost is the irreducible price of deferring the sampling decision to span-end.

## Quick start

### 1. Register the hub and buffer (DI)

```csharp
// In Program.cs / Startup.cs — before AddOpenTelemetry()
builder.Services.AddTailAlignedLogBuffering(opts =>
{
    opts.MaxBufferedRecords      = 4096;   // global cap — overflow passes through
    opts.MaxBufferedLogsPerTrace = 64;     // per-span cap
    opts.MaxRecordAge            = TimeSpan.FromSeconds(30); // TTL safety valve
});
```

### 2. Wire up logs

```csharp
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("my-service"))
    .WithLogging(logging =>
    {
        // Drop-in replacement for AddOtlpExporter on the log pipeline.
        logging.AddTailAlignedOtlpExporter(e =>
        {
            e.Endpoint = new Uri("http://localhost:4318/v1/logs");
            e.Protocol = OtlpExportProtocol.HttpProtobuf;
        });
    })
    .WithTracing(tracing =>
    {
        tracing
            .AddSource("MyApp")
            .AddTailSampling(new SamplingOptions
            {
                EnableTailSampling = true,
                SamplingPercent    = 50.0,   // 50 % base rate; errors always promoted
            })
            .AddOtlpExporter();
    });
```

> **Note:** `AddTailAlignedOtlpExporter` replaces — not supplements — `AddOtlpExporter` on the log pipeline. Using both creates a duplicate export path.

### 3. Optional: HttpClientFactory (recommended for production)

```csharp
builder.Services.AddHttpClient(OtelTailLogsHttpClients.OtlpLogExporter);
```

The buffer processor will pick this client up automatically for the OTLP HTTP/protobuf exporter, enabling connection pooling, resilience policies, etc.

## Guarantees (verified by tests)

| Guarantee | Test |
|---|---|
| Every log from an error span exported with `Recorded` flags | `All_logs_from_error_spans_exported_Recorded_at_10_percent_sampling` |
| Every log from a sampled success span is present — no partial sets | `All_logs_from_sampled_success_spans_are_complete` |
| No span produces mixed `Recorded` / `None` flags | `No_span_produces_mixed_TraceFlags_across_its_logs` |
| All three at once: 10 % sampling + error rate | `Ten_percent_sampling_with_errors_all_guarantees_hold` |
| No crash / deadlock under 32 concurrent threads | `CrashStressTests` (9 scenarios, 30 s timeout each) |
| Memory stable over 200 k ops | `Memory_stable_over_sustained_load` |

## How it works

```
log emit  ──▶  TailAlignedLogBufferProcessor.OnEnd
                   │  looks up (TraceId, SpanId) bucket in
                   │  one of 16 stripe dictionaries
                   └─ appends to SpanBucket (lock-free after stripe lock)

span end  ──▶  TailSamplingActivityProcessor.OnEnd
                   │  promotes error spans → Recorded
                   │  notifies TraceLogCoordinationHub
                   │
               TailAlignedLogBufferProcessor.OnSpanEnded
                   │  TryRemove from stripe dict (atomic)
                   └─ SpanBucket.FlushTo(inner, traceFlags)
                         stamps final flags, forwards all logs
```

**Buffer design:**
- 16 independent stripes keyed by `(TraceId, SpanId)` hash — different traces never contend on the same lock
- `SpanBucket` is a pooled, lock-free small array — pre-allocated to 8 slots, no heap allocation at steady state
- Global cap: overflow passes through immediately (never evicts buffered entries, never drops data)
- Per-span cap: oldest log in the span is evicted to make room (keeps most-recent context)
- TTL safety valve: spans open beyond `MaxRecordAge` are flushed without waiting for span-end

## Configuration reference

| Option | Default | Description |
|---|---|---|
| `MaxBufferedRecords` | 2048 | Global buffer cap. Overflow passes through immediately. |
| `MaxBufferedLogsPerTrace` | 256 | Per-span cap. Oldest log dropped when exceeded. |
| `MaxDistinctPendingTraces` | 1024 | Dictionary pre-sizing hint — not a hard cap. |
| `MaxRecordAge` | 30 s | TTL: flush span after this wall-clock age regardless of span state. |
| `TtlSweepInterval` | 1 s | How often the TTL timer fires. |
| `FlushTrigger` | `OnEmitSpanEnd` | `OnParentSpanEnd`: hold child-span logs until the parent ends. |
| `OnSignal` | `null` | Callback for capacity / TTL / flush signals (metrics, debugging). |

## Sampling options

| Option | Default | Description |
|---|---|---|
| `EnableTailSampling` | `false` | Enable tail sampling. When `false`, `AddTailSampling` is a no-op. |
| `SamplingPercent` | 50.0 | Base sampling rate (0–100). Errors are always promoted to `Recorded`. |

## Repository layout

```
src/OtelTailLogs/                 Library
  TailAlignedLogBufferProcessor   Core buffer — stripes, SpanBucket pool, flush
  TailSamplingActivityProcessor   Error promotion + hub notification
  TraceLogCoordinationHub         Span-end coordination between trace + log pipelines
  TailAlignedOtlpLoggerExtensions AddTailAlignedOtlpExporter extension methods
  ServiceCollectionExtensions     AddTailAlignedLogBuffering DI registration

tests/OtelTailLogs.Tests/         Unit, integration, attribution-correctness, crash-stress
benchmarks/
  OtelTailLogs.Benchmarks/        Macro stress harness (threads × total-logs × scenario)
  OtelTailLogs.MicroBenchmarks/   BenchmarkDotNet micro-benchmarks (alloc, latency)
examples/SimpleExample/           Minimal .NET host wired end-to-end with OTLP
```

## Running tests and benchmarks

```bash
# Tests
dotnet test -c Release

# Macro stress (tail vs baseline, noop export, 5 M logs, 16 threads)
dotnet run -c Release --project benchmarks/OtelTailLogs.Benchmarks -- \
  --scenario tail --threads 16 --total-logs 5000000 --export noop --gc-start

# Micro-benchmarks (allocation + latency, BenchmarkDotNet)
dotnet run -c Release --project benchmarks/OtelTailLogs.MicroBenchmarks -- \
  --filter "*MemoryFootprint*" --job short
```

## Requirements

- .NET 10
- `OpenTelemetry` ≥ 1.15
- `OpenTelemetry.Exporter.OpenTelemetryProtocol` (for `AddTailAlignedOtlpExporter`)
