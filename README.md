# otel-tail-logs

OpenTelemetry-focused workspace: shared code under `src/`, runnable samples under `examples/`.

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

The sample hosts a background loop (1–10 with a  **2 second** pause between ticks), emitting **traces**, **metrics**, and **logs** to the OTLP endpoint. Set **`OTEL_EXPORTER_OTLP_ENDPOINT`** to the **collector base URL** only (e.g. `http://localhost:4318`); the app appends **`/v1/traces`**, **`/v1/metrics`**, and **`/v1/logs`** for HttpProtobuf (setting only the base on `OtlpExporterOptions.Endpoint` without a path makes the SDK POST to `/` and return **404**).

Optional **`SIMPLE_EXAMPLE_RUN_SECONDS`**: stop the host after N seconds (used in Compose for a fixed-length run).

**Logs in HyperDX:** register OTLP log export with **`Services.AddOpenTelemetry().WithLogging(...).AddOtlpExporter(...)`**. Relying only on **`LoggingBuilder.AddOpenTelemetry`** (without **`WithLogging`**) often disconnects log export from the OpenTelemetry hosting lifecycle, so you can see traces/metrics but not **`ILogger`** output in the backend.

### Tail-based sampling (hybrid)

Tracing follows the pattern in [Tail-based sampling](https://opentelemetry.io/docs/languages/dotnet/traces/tail-based-sampling):

- **`ParentBasedSampler`** (from OpenTelemetry) with **`RecordOnlySampler`** for remote/local unsampled parents so spans stay `RecordOnly` until the tail step—see `TailSamplingExtensions.ApplyTailSamplingSampler`.
- **`AddTailSampling`** registers that sampler chain plus **`TailSamplingProcessor`** (or call **`ApplyTailSamplingSampler`** alone if you supply your own `OnEnd` processor).
- **`TailSamplingProcessor`** — **errors are always exported** for spans that end as **`RecordOnly`** (non-recorded parent path). Root spans here use normal head sampling; see the [tail sampling doc](https://opentelemetry.io/docs/languages/dotnet/traces/tail-based-sampling) if you add unsampled parents again.
- **Head probability** — default **50%** via **`SamplingOptions.SamplingPercent`**; the sample reads `SIMPLE_EXAMPLE_HEAD_SAMPLE_RATIO` as **0–1** and converts to percent.

Each loop iteration starts **one** root span **`ProcessMessage`** (`ActivityKind.Consumer`, no parent), similar to a message consumer or one-shot request handler: **`ILogger`** calls during that tick attach to **that** trace. The counter still tags **`iteration`**. Iteration **3** sets **`Error`** on the span (subject to head/tail sampling). There is no long-lived outer span and no nested child spans under each tick.

## Layout

| Path | Purpose |
|------|--------|
| `src/OtelTailLogs` | Shared library (extend here) |
| `examples/SimpleExample` | Minimal generic-host console demo with OTel |

Solution file: `OtelTailLogs.slnx`.
