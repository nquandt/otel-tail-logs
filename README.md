# OtelTailLogs

A .NET library that buffers span-correlated `ILogger` records until the parent `Activity`
ends, stamps the final `TraceFlags`, then forwards to `BatchLogRecordExportProcessor`.

---

## The problem

The OpenTelemetry .NET SDK recycles `LogRecord` objects immediately after the logging call
returns — before the tail-sampling decision for the parent span is known. A 50% tail sampler
would still export 100% of logs: half with no matching trace in the backend, and none with
correct `TraceFlags`.

**This library holds correlated log records in a bounded buffer until the parent span ends.**
At flush time it stamps the final `TraceFlags`, then forwards to the normal export pipeline.
Logs with no `TraceId` bypass the buffer entirely.

---

## Quick start

### 1. Register the hub and buffer options

```csharp
builder.Services.AddTailAlignedLogBuffering(options =>
{
    options.MaxBufferedRecords = 4096;   // default 2048
});
```

### 2. Wire the log exporter

Use `AddTailAlignedOtlpExporter` **instead of** `AddOtlpExporter` for logs. Also register
the named `HttpClient` it needs for HTTP/Protobuf transport.

```csharp
builder.Services.AddHttpClient(OtelTailLogsHttpClients.OtlpLogExporter);

builder.Services.AddOpenTelemetry()
    .WithLogging(
        logging =>
        {
            logging.AddTailAlignedOtlpExporter((exporter, processor) =>
            {
                exporter.Endpoint = new Uri("http://localhost:4318/v1/logs");
                exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                // processor.BatchExportProcessorOptions, processor.ExportProcessorType, etc.
            });
        },
        loggerOptions =>
        {
            loggerOptions.IncludeFormattedMessage = true;
            loggerOptions.ParseStateValues = true;
        });
```

### 3. Add tail sampling to tracing

`AddTailSampling` registers `TailSamplingActivityProcessor`, which promotes error spans to
`Recorded` and notifies `TraceLogCoordinationHub` on every span-end so buffered logs can be
flushed with the final `TraceFlags`.

```csharp
var samplingOptions = new SamplingOptions
{
    EnableTailSampling = true,
    SamplingPercent = 50.0,   // head-sample 50%; tail promotes errors to Recorded
};

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing.AddTailSampling(samplingOptions);
        // ... AddSource, AddOtlpExporter, etc.
    });
```

See [`examples/SimpleExample/Program.cs`](examples/SimpleExample/Program.cs) for a complete
working registration.

---

## How it works

```
ILogger.Log()
  → TailAlignedLogBufferProcessor.OnEnd(record)
      if no TraceId → inner.OnEnd(record)              // untraced: instant pass-through
      else:
        retain live pooled record (Buffer+AddRef) or Copy()
        lock: buffer[traceId].append(entry) + global FIFO
              if over MaxBufferedRecords → evict oldest, deliver immediately (fail-open)

Activity.Dispose()
  → TailSamplingActivityProcessor.OnEnd(activity)
      if error and not Recorded → activity.TraceFlags |= Recorded
      hub.NotifyActivityEnded(activity)
  → TailAlignedLogBufferProcessor.OnSpanEnded(span)
      lock: splice all matching entries out of buffer
      unlock: for each entry:
        entry.record.TraceFlags = span.TraceFlags
        inner.OnEnd(entry.record)
        pool.Return(entry)
```

**Key properties:**

| Property | How it is achieved |
|---|---|
| Zero steady-state allocation | `BufferedEntry` shells cycle through a thread-local pool after warm-up |
| One lock | All buffer state (`_byTrace` dict, FIFO, count) under a single `object _lock`; pool uses per-thread stacks; delivery is outside the lock |
| Bounded memory | Hard cap on `MaxBufferedRecords`; oldest entry evicted (fail-open) before cap is exceeded |
| Correct `TraceFlags` | Stamped at flush time, after `TailSamplingActivityProcessor` has applied tail-sampling logic |
| Fail-open | Reflection failure, copy failure, or any error → live record forwarded immediately, never dropped |
| No deadlock | Inner processor is never called while holding `_lock` |

---

## Configuration

See [`docs/consumer-playbook.md`](docs/consumer-playbook.md) for detailed tuning guidance.

| Option | Default | Notes |
|---|---|---|
| `MaxBufferedRecords` | `2048` | Hard global cap. Oldest entry evicted (fail-open) when exceeded. Primary memory knob. |
| `MaxBufferedLogsPerTrace` | `256` | Hard per-trace cap. Oldest entry for that trace evicted when exceeded. |
| `MaxDistinctPendingTraces` | `1024` | Pre-sizes the internal trace dictionary. **Not** a hard limit — use `MaxBufferedRecords` to bound memory. |
| `MaxRecordAge` | `30s` | TTL: entry flushed if its span never ends. Set `TimeSpan.Zero` to disable. |
| `TtlSweepInterval` | `1s` | How often the TTL timer fires. |
| `FlushTrigger` | `OnEmitSpanEnd` | `OnEmitSpanEnd`: flush when the log's own emit span ends. `OnParentSpanEnd`: flush when the captured parent span ends. |
| `OnSignal` | `null` | Zero-allocation callback for observability signals (cap evictions, TTL flushes, copy failures). |

---

## Advanced

### Custom inner processor

`CreateTailAlignedOtlpLogProcessor` returns a `BaseProcessor<LogRecord>` for cases where you
need a custom `Func<IServiceProvider, BaseProcessor<LogRecord>>` registration:

```csharp
loggerOptions.AddProcessor(sp =>
    ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor(sp, (exporter, processor) =>
    {
        exporter.Endpoint = new Uri("http://localhost:4318/v1/logs");
        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
    }));
```

### Observability signals

```csharp
builder.Services.AddTailAlignedLogBuffering(options =>
{
    options.OnSignal = signal =>
    {
        // signal is a readonly struct — zero allocation
        _meter.GetCounter<int>("tail_buffer.signals")
              .Add(1, new TagList { { "kind", signal.Kind.ToString() } });
    };
});
```

| Signal | Meaning |
|---|---|
| `EarlyFlushForCapacity` | Global cap hit; oldest entry flushed before span-end |
| `EarlyFlushForPerTraceCap` | Per-trace cap hit |
| `EarlyFlushForTtl` | Entry age exceeded `MaxRecordAge` |
| `BypassCopyFailed` | `LogRecord.Copy()` failed; live record forwarded directly |
| `HeavyBufferFlush` | Force-flush or shutdown; `Depth` = number of entries drained |

### Custom span-end observer

`TraceLogCoordinationHub` exposes two events. Prefer `SpanEnded` (zero-allocation struct
by value) for hot-path observers:

```csharp
// Zero-allocation: ActivitySpanEnded is a readonly record struct
hub.SpanEnded += (ActivitySpanEnded span) => { /* TraceId, SpanId, ParentSpanId, TraceFlags */ };

// CLR EventHandler shape for compatibility
hub.ActivityEnded += (sender, e) => { var span = e.Detail; };
```

### Bypassing the built-in activity processor

If you supply your own `Activity` processor or don't need the error-promotion logic, use
`ApplyTailSamplingSampler` for just the head sampler and call `hub.NotifyActivityEnded`
yourself:

```csharp
tracing.ApplyTailSamplingSampler(samplingOptions);
// your own BaseProcessor<Activity>:
//   activity.ActivityTraceFlags |= ...  // your tail logic
//   hub.NotifyActivityEnded(activity);
```

---

## Development

### Run the example

```bash
cd examples/SimpleExample
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318 dotnet run
```

Set `SIMPLE_EXAMPLE_RUN_SECONDS` to stop after N seconds (used in Docker Compose).

### Docker Compose (HyperDX local)

```bash
# Start HyperDX local + example container
docker compose up --build

# UI:  http://localhost:8080
# OTLP: http://localhost:4318 (from host) / http://hyperdx-local:4318 (from containers)
```

### Tests

```bash
dotnet test -c Release
```

### Benchmarks

`scripts/verify-change.sh` is the gate for every performance-affecting change: runs tests,
then a paired tail vs baseline macro snapshot.

```bash
cd otel-tail-logs
./scripts/verify-change.sh                        # 8M logs, 8 threads (full run ~2 min)
VERIFY_QUICK=1 ./scripts/verify-change.sh         # 500K logs (fast sanity check)
VERIFY_APPEND_LOG=docs/benchmark-results/my-change.log ./scripts/verify-change.sh
```

Run scenarios directly:

```bash
cd benchmarks/OtelTailLogs.Benchmarks

# Processor + allocation cost, no network
dotnet run -c Release -- --scenario tail --threads 8 --total-logs 8000000 --export noop --gc-start

# Baseline (no tail buffer) for direct comparison
dotnet run -c Release -- --scenario baseline --threads 8 --total-logs 8000000 --export noop --gc-start

# Full OTLP against a running sink
dotnet run -c Release -- --scenario tail --threads 8 --total-logs 500000 --export otlp \
  --otlp-base http://localhost:4318

# Spin up an ephemeral HyperDX container as the sink
dotnet run -c Release -- --scenario tail --threads 4 --total-logs 200000 --sink hyperdx

# BenchmarkDotNet micro-benchmarks
cd ../OtelTailLogs.MicroBenchmarks
dotnet run -c Release
```

**Current baseline (8M logs, 8 threads, noop export):**

| | `bytesPerLog` | gen0 | gen1 | gen2 |
|---|---|---|---|---|
| Tail | ~609 | ~658 | ~354 | ~67 |
| Baseline | ~613 | ~594 | ~1 | ~0 |

Tail-specific overhead ≈ **−4 B/log** (within noise — zero allocation above baseline).

See [`docs/architecture.md`](docs/architecture.md) for full benchmark history and design rationale.

### Layout

```
src/OtelTailLogs/            Library source
  TailAlignedLogBufferProcessor.cs    Core buffer processor
  TraceLogCoordinationHub.cs          Span-end event bus
  TailSamplingActivityProcessor.cs    Tail-sampling activity processor
  TailAlignedLogBufferOptions.cs      Configuration + signal types
  TailAlignedOtlpLoggerExtensions.cs  AddTailAlignedOtlpExporter
  ServiceCollectionExtensions.cs      AddTailAlignedLogBuffering / CreateTailAlignedOtlpLogProcessor
  TailSamplingTracerProviderBuilderExtensions.cs  AddTailSampling / ApplyTailSamplingSampler
  ActivitySpanEnded.cs                Span-end value type
  LogRecordCopyHelper.cs              LogRecord.Copy() reflected delegate
  Internal/
    LogRecordSharedPoolReflectionHelper.cs   SDK pool retain/release
    ProcessorParentProvider.cs               Parent-provider forwarding helper
tests/OtelTailLogs.Tests/    Unit + integration tests
benchmarks/
  OtelTailLogs.Benchmarks/   Macro stress harness
  OtelTailLogs.MicroBenchmarks/  BenchmarkDotNet micro-benchmarks
examples/SimpleExample/      Full OTLP + tail sampling example
docs/
  architecture.md            Design rationale, invariants, benchmark history
  consumer-playbook.md       Tuning guide
scripts/verify-change.sh     Test + paired benchmark gate
```
