# otel-tail-logs

OpenTelemetry-focused workspace: **`src/OtelTailLogs`** (tail-aligned log buffering + trace coordination), **`examples/SimpleExample`**, **`tests`**, and a **stress harness** under **`benchmarks/`**.

## Tail-aligned log buffering

**Library:** [`src/OtelTailLogs`](src/OtelTailLogs)

Span-correlated **`ILogger`** records are **buffered** until the matching **activity ends** and [`TailSamplingActivityProcessor`](src/OtelTailLogs/TailSamplingActivityProcessor.cs) notifies [`TraceLogCoordinationHub`](src/OtelTailLogs/TraceLogCoordinationHub.cs). With a **batch** inner processor, the SDK **shared `LogRecord` pool** is enabled and buffered logs typically retain **live** pooled records (`Buffer()` + refcount) instead of a full **`LogRecord.Copy()`**; **thread-static** pools or edge cases still use reflected **`Copy()`** (see implementation). Flushed records get **`TraceFlags`** updated from the completed activity so exports line up with **hybrid tail sampling**. Logs **without** trace context (`TraceId == default`) pass through immediately.

**Registration:**

1. `builder.Services.AddTailAlignedLogBuffering()` — registers [`TraceLogCoordinationHub`](src/OtelTailLogs/TraceLogCoordinationHub.cs) and `IOptions<TailAlignedLogBufferOptions>` (needed for **logs and tracing**: the hub receives span completions from [`AddTailSampling`](src/OtelTailLogs/TailSamplingTracerProviderBuilderExtensions.cs)).
2. **`WithLogging` — use the first delegate (`logging =>`)** for `AddTailAlignedOtlpExporter`; the second delegate is only `OpenTelemetryLoggerOptions` (formatting, scopes). Do **not** add log `AddOtlpExporter`. Use **`AddTailAlignedOtlpExporter`** (same configure shape as `AddOtlpExporter`) or `CreateTailAlignedOtlpLogProcessor` for a custom `Func<IServiceProvider, …>`:

   ```csharp
   logging.AddTailAlignedOtlpExporter((e, p) => { /* OtlpExporterOptions + LogRecordExportProcessorOptions */ });
   ```

3. Register **`AddHttpClient(`[`OtelTailLogsHttpClients.OtlpLogExporter`](src/OtelTailLogs/OtelTailLogsHttpClients.cs)`)`** (or the same string literal); the factory helper binds it for HttpProtobuf when available.

4. Tracing: call **`AddTailSampling(samplingOptions)`** on the tracer builder. If **`SamplingOptions.EnableTailSampling`** is **false**, `AddTailSampling` does not register [`TailSamplingActivityProcessor`](src/OtelTailLogs/TailSamplingActivityProcessor.cs) — buffered logs will not flush on span end unless you call **`TraceLogCoordinationHub.NotifyActivityEnded`** yourself or avoid tail-aligned log export. Advanced: use **`ApplyTailSamplingSampler`** only if you supply your own activity processor that still calls **`NotifyActivityEnded`**.

See [`examples/SimpleExample/Program.cs`](examples/SimpleExample/Program.cs).

### Memory, GC, and safety

[`TailAlignedLogBufferOptions`](src/OtelTailLogs/TailAlignedLogBufferOptions.cs) defines **hard caps** (`MaxBufferedRecords`, `MaxBufferedLogsPerTrace`, `MaxDistinctPendingTraces`, `MaxRecordAge`, TTL sweep interval). When `MaxBufferedRecords` would be exceeded, **oldest buffered entries are flushed first** (FIFO) so new records can still be buffered. **Fail-open:** if `Copy()` fails, the **live** record is forwarded without buffering (no throw from `OnEnd`). Tune caps for your log volume so the buffer stays small and predictable.

[`TraceLogCoordinationHub.SpanEnded`](src/OtelTailLogs/TraceLogCoordinationHub.cs) is the preferred **zero-allocation** observer for matched span completions; the older `ActivityEnded` `EventHandler<ActivitySpanEndedEventArgs>?` stays for callers that need the CLR event shape.

### Flush trigger

[`TailAlignedFlushTrigger`](src/OtelTailLogs/TailAlignedLogBufferOptions.cs): **`OnEmitSpanEnd`** (default) releases logs whose emit-time span matches the ended span; **`OnParentSpanEnd`** releases logs whose captured parent span id matches the ended span.

### Timestamps (event time vs flush time)

The OpenTelemetry .NET `LogRecord.Copy()` implementation copies **`LogRecordData`** (a struct) from the live record, which **includes the log’s event timestamp** set at emit time. Tail-aligned buffering therefore keeps **when the log was emitted**, not when the span ended or when the batch exported. [**`LogRecordTimestampTests`**](tests/OtelTailLogs.Tests/LogRecordTimestampTests.cs) cover reflection **`Copy`** and a **delayed flush** through **`TailAlignedLogBufferProcessor`**. The **`OtlpLogExporter`** maps **`LogRecord.Timestamp`** to OTLP’s primary log **`time`** field (nanoseconds), i.e. it does not substitute “export wall clock” for event time on that field.

## HyperDX Local

[`hyperdx-local`](https://github.com/hyperdxio/hyperdx/blob/main/LOCAL.md) is the single-container dev image (not all-in-one / full OSS stack).

From this directory:

```bash
docker compose up -d
```

- **UI:** http://localhost:8080  
- **API:** http://localhost:8000  
- **OTLP:** http://localhost:4318 (HTTP + Protobuf; gRPC on 4317)

### Run the example in Docker (~30s test loop)

Rebuild and run the sample against HyperDX on each change:

```bash
docker compose up --build
```

This builds **`examples/SimpleExample/Dockerfile`** with repo root as context (full `dotnet publish`), starts **`hyperdx-local`**, runs **`simple-example`** for **`SIMPLE_EXAMPLE_RUN_SECONDS` (30)** via in-app graceful shutdown (`RunDurationShutdownService` — not `sleep`/`kill`), with **`OTEL_EXPORTER_OTLP_ENDPOINT=http://hyperdx-local:4318`** (Docker DNS name for the other Compose service), then exits cleanly.

**Networking:** From *inside* the sample container, **`http://localhost:4318` is wrong** — nothing listens there, you get **connection refused**. The HyperDX service is reachable as **`http://hyperdx-local:4318`**. From your **host** (`dotnet run` while Compose runs HyperDX), use **`http://localhost:4318`**.

## Example: console app

```bash
cd examples/SimpleExample
dotnet run
```

The apps hosts a background loop (1–10 with a **2 second** pause between ticks), emitting **traces**, **metrics**, and **logs** to the OTLP endpoint. Set **`OTEL_EXPORTER_OTLP_ENDPOINT`** to the **collector base URL** only (e.g. `http://localhost:4318`); the app appends **`/v1/traces`**, **`/v1/metrics`**, and **`/v1/logs`** for HttpProtobuf (setting only the base on `OtlpExporterOptions.Endpoint` without a path makes the SDK POST to `/` and return **404**).

Optional **`SIMPLE_EXAMPLE_RUN_SECONDS`**: stop the host after N seconds (used in Compose for a fixed-length run).

**Logs in HyperDX:** use **`WithLogging`** and **`AddTailAlignedOtlpExporter`** (or `CreateTailAlignedOtlpLogProcessor`) so logging participates in the OpenTelemetry host lifecycle.

### Tail-based sampling (hybrid)

Tracing follows [Tail-based sampling](https://opentelemetry.io/docs/languages/dotnet/traces/tail-based-sampling). Use **`AddTailSampling(samplingOptions)`** so the library registers both the **`ParentBasedSampler`** chain (record-only fallbacks) and **`TailSamplingActivityProcessor`**, which keeps hybrid tail behavior and drives **`TraceLogCoordinationHub`** for log alignment.

- **`TailSamplingActivityProcessor`** — shipped with this library; promotes **`Recorded`** on tail errors for **`RecordOnly`** spans and notifies the hub on every span end (pair with **`AddTailSampling`**, not a separate ad hoc processor).
- **Head probability** — default **50%** via **`SamplingOptions.SamplingPercent`**; the sample reads `SIMPLE_EXAMPLE_HEAD_SAMPLE_RATIO` as **0–1** and converts to percent.

Each loop iteration starts one root span **`ProcessMessage`**. **`ILogger`** during that tick is aligned to that trace. Iteration **3** sets **`Error`** on the span.

## Stress / comparison harness

**Processors vs exporter:** Integration tests use **`InMemoryExporter<T>`**; production uses OTLP. All are **`BaseExporter`** implementations in front of the same **`BatchLogRecordExportProcessor`**. **Tail-aligned buffering** adds GC because each correlated log calls **`LogRecord.Copy()`** while waiting for span end. **OTLP** then adds Protobuf serialization, HTTP, and sink behavior on top of that.

### Macro: `OtelTailLogs.Benchmarks`

Process-wide **`GC.GetTotalAllocatedBytes(true)`**, **`bytesPerLog`**, throughput, and GC collection deltas.

**Default (`--export noop`):** inner exporter is a no-op — measures processor + allocation overhead without network (good for comparing tail vs baseline in isolation).

**Full OTLP (`--export otlp`):** uses **`OtlpLogExporter`** (HTTP/protobuf) to **`{base}/v1/logs`**, same batch settings as the noop path. Set the collector base URL with **`--otlp-base`** or **`OTEL_EXPORTER_OTLP_ENDPOINT`** (path is appended automatically; use the **base** only, e.g. `http://localhost:4318`).

**HyperDX via Testcontainers (`--sink hyperdx`):** starts the same **`docker.hyperdx.io/hyperdx/hyperdx-local`** image as Compose, waits for OTLP **HTTP 4318**, and sets the OTLP base URL to the mapped host port. Requires Docker. First pull can be slow; override image with **`BENCHMARK_HYPERDX_IMAGE`**. If the daemon uses a non-local host, set **`BENCHMARK_DOCKER_HOST`** (defaults to **`localhost`**).

```bash
cd benchmarks/OtelTailLogs.Benchmarks

# Processors only (no network)
dotnet run -c Release -- --scenario tail --threads 4 --total-logs 100000 --export noop

# Full OTLP against an already-running sink (e.g. docker compose up hyperdx-local)
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318
dotnet run -c Release -- --scenario tail --threads 4 --total-logs 100000 --export otlp

# Full OTLP + ephemeral HyperDX (Docker)
dotnet run -c Release -- --scenario tail --threads 4 --total-logs 100000 --sink hyperdx

# Baselines
dotnet run -c Release -- --scenario baseline --export noop --threads 4 --total-logs 100000
dotnet run -c Release -- --scenario baseline-50 --export noop --threads 4 --total-logs 100000
# Optional: compacting GC before measuring
dotnet run -c Release -- --scenario tail --export noop --gc-start --total-logs 100000

# Tail vs baseline tracer head ratio (`TraceIdRatioBasedSampler` root % — default **50%), same correlated log workload:
dotnet run -c Release -- --scenario tail --threads 8 --total-logs 8000000 --export noop --gc-start --head-sample-percent 10
dotnet run -c Release -- --scenario baseline --threads 8 --total-logs 8000000 --export noop --gc-start --head-sample-percent 10

# Stress slow-consumer spans (~50ms open after emit) — GC / buffering residency profiling (keep total-logs small):
dotnet run -c Release -- --scenario tail --threads 8 --total-logs 8000 \
  --export noop --gc-start --simulate-span-delay-ms 50

**`baseline-50`** drops ~50% of logs **before** the batch processor — rough volume comparison only, not semantic tail alignment.

### Micro: `OtelTailLogs.MicroBenchmarks` (BenchmarkDotNet)

Isolates **`LogRecordCopyHelper.Copy`** with **`MemoryDiagnoser`** (e.g. bytes per copy). Use **Release** and a real job when tuning:

```bash
cd benchmarks/OtelTailLogs.MicroBenchmarks
dotnet run -c Release -- --filter "*LogRecordCopyBenchmarks*"
# Quick sanity (1 iteration):
dotnet run -c Release -- --job dry --filter "*LogRecordCopyBenchmarks*"
```

## Layout

| Path | Purpose |
|------|---------|
| `src/OtelTailLogs` | Library: buffer, hub, tail activity processor, DI helpers |
| `src/OtelTailLogs/OtelTailLogsHttpClients.cs` | `OtelTailLogsHttpClients.OtlpLogExporter` for `IHttpClientFactory` |
| `tests/OtelTailLogs.Tests` | Unit tests + integration test (in-memory exporters, 50% + errors over 1000 ticks) |
| `benchmarks/OtelTailLogs.Benchmarks` | Macro stress (noop vs full OTLP, optional HyperDX Testcontainer) |
| `benchmarks/OtelTailLogs.MicroBenchmarks` | BenchmarkDotNet: `LogRecordCopy` allocations/latency |
| `examples/SimpleExample` | Generic-host demo with OTel |
| `docs/opentelemetry-dotnet-log-pipeline.md` | Upstream wish list: composable OTLP log pipeline |
| `docs/allocation-profiling.md` | Heavy runs, `dotnet-gcdump` heap stats, byte prioritization |
| `docs/gc-consumer-impact-profiling.md` | **`dotnet-trace`** / **`Gen1`** / promotion playbook (slow vs fast spans) |
| `docs/optimization-plan-and-results.md` | **GC/perf optimizations** + roadmap |
| `docs/benchmark-results/` | Versioned harness outputs (plaintext logs alongside each change batch) |

Solution file: `OtelTailLogs.slnx`.

### Integration test (sampling + tail-aligned logs)

[`TailSamplingTailAlignedLogsIntegrationTests`](tests/OtelTailLogs.Tests/TailSamplingTailAlignedLogsIntegrationTests.cs) runs **`AddTailSampling`** plus **`TailAlignedLogBufferProcessor`** and captures telemetry with **`InMemoryExporter<T>`** — no dry-run sampler: behavior is validated from **actual** exported spans and logs. Assertions:

- **Traces:** `SimpleActivityExportProcessor` only exports **`Activity.Recorded`**; total count sits in a binomial band around **100 forced errors + ~½ of 900 success ticks**.
- **Errors:** every forced-failure **`ActivityTraceId`** appears among exported activities (tail promotion).
- **Logs:** **1000** records (one per tick after span-end flush).
