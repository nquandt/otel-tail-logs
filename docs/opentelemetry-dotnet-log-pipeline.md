# OpenTelemetry .NET: composable log export pipeline (wish list)

This library today uses an **“instead of `AddOtlpExporter` for logs”** pattern: **`AddTailAlignedOtlpExporter`** builds the same OTLP exporter + batch (or simple) stack as the SDK, wrapped in **`TailAlignedLogBufferProcessor`**. That is the supported integration until upstream makes wrapping the OTLP log pipeline a first-class option.

Below is a concise description of **what would need to change in [opentelemetry-dotnet](https://github.com/open-telemetry/opentelemetry-dotnet)** so consumers could compose **outer processors** (e.g. tail-aligned buffering) **around** the stock OTLP registration without duplicating exporter construction.

## Current limitation

- **`OtlpLogExporterHelperExtensions.AddOtlpExporter`** (logs) wires **exporter + `LogRecordExportProcessorOptions`** into the logger provider internally.
- Callers do **not** receive a **`BaseProcessor<LogRecord>`** reference for the batch (or simple) processor that fronts the exporter.
- **`OpenTelemetryLoggerOptions.AddProcessor`** registers additional processors, but the **relative order** between user processors and the processor created by **`AddOtlpExporter`** is an implementation detail, not a documented extension contract.
- As a result, a library cannot reliably say: “install my processor **as the outermost** wrapper **only** around the OTLP batch processor” using only public API.

`OtelTailLogs` therefore ships **`AddTailAlignedOtlpExporter`**, which mirrors the configure surface of **`AddOtlpExporter`** but constructs **one** pipeline: buffer → OTLP batch → HTTP, avoiding double export and ordering gambles.

## Buffered logs and `LogRecord` allocation

The SDK rents `LogRecord` instances from a **thread-static** pool unless a **`BatchLogRecordExportProcessor`** is registered at the **logger provider root**. A nested batch (inside `TailAlignedLogBufferProcessor`) does not flip that switch, so the library **coerces** `LoggerProviderSdk` to use the **shared** pool when the inner processor is a batch exporter (reflection, once per provider).

With the shared pool, buffered traces retain the **live** pooled `LogRecord` after internal **`Buffer()`** + refcount (`AddReference`), and release with **`LogRecordSharedPool.Return`** after forwarding into the inner batch—**avoiding `LogRecord.Copy()`** for the hot path. **`SimpleLogRecordExportProcessor`** / thread-static rentals still use **`Copy()`** because those instances cannot be held past `OnEnd` safely.

## Desired capability (high level)

Expose a **documented, stable** way to either:

1. **Decorate** the processor that `AddOtlpExporter` creates (outer or inner), or  
2. **Register** “export” as a **named tail** of the log processor chain so user processors can be inserted **before** export with guaranteed ordering.

Either approach should preserve today’s defaults (batching, options binding, `IHttpClientFactory` integration if any) so wrappers do not reimplement OTLP setup.

## Possible upstream designs (non-exhaustive)

### A. Callback after OTLP export processor is created

Example shape (illustrative only):

```csharp
loggerProviderBuilder.AddOtlpExporter(
    configure: (e, p) => { ... },
    configurePipeline: (builder, exportProcessor) =>
    {
        // builder wraps or replaces exportProcessor
    });
```

The SDK would construct **`exportProcessor`** (batch or simple around **`OtlpLogExporter`**) once, then let the app register **`new TailAlignedLogBufferProcessor(exportProcessor, …)`** (or a generic decorator) **before** attaching it to the provider.

**Requirements:** stable type for `exportProcessor`, clear ownership/dispose rules, no double registration of the same exporter.

### B. Public “build export processor” factory

Provide something like:

```csharp
BaseProcessor<LogRecord> OtlpLogExporterProcessorFactory.Create(
    IServiceProvider services,
    Action<OtlpExporterOptions, LogRecordExportProcessorOptions>? configure);
```

matching what **`AddOtlpExporter`** does today, so libraries can wrap the returned processor without re-copying SDK internals. **`AddOtlpExporter`** would call the same factory.

**Trade-off:** surface area and version coupling; must stay aligned with `AddOtlpExporter` behavior across releases.

### C. Explicit processor chain builder for logs

Mirror patterns (conceptually) used elsewhere: register processors in order with a **single** terminal “sink” processor slot reserved for export. User code adds **prepend**/**append** operations with defined semantics.

**Requirements:** clear docs for “runs before export” vs “runs after batch” (today most use cases need **before** batch so copies are batched and exported once).

### D. Documented ordering for `AddProcessor` + `AddOtlpExporter`

The smallest change would be a **guarantee**: e.g. “processors added via `AddProcessor` run **before** the exporter pipeline registered by `AddOtlpExporter`,” with tests that lock the behavior.

**Risk:** today’s implementation might not match that story; confirming and freezing order may be breaking for someone relying on the opposite. Still worth evaluating if the team prefers minimal API churn.

## What we are **not** asking for

- A fork of **`OtlpLogExporter`**; composition should stay on **`BaseProcessor<LogRecord>`**.

## References in this repo

- **`AddTailAlignedOtlpExporter`**: [`src/OtelTailLogs/TailAlignedOtlpLoggerExtensions.cs`](../src/OtelTailLogs/TailAlignedOtlpLoggerExtensions.cs)  
- **Manual factory** (custom `Func<IServiceProvider, …>`): [`ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor`](../src/OtelTailLogs/ServiceCollectionExtensions.cs)

Until upstream adds one of the capabilities above (or equivalent), **continue to use `AddTailAlignedOtlpExporter` instead of log `AddOtlpExporter`** so there is exactly one OTLP log path and a known processor graph.
