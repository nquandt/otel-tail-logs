# AGENTS.md — `otel-tail-logs`

Guidance for humans and coding agents working in this repository.

## Purpose (why this library exists)

**`OtelTailLogs`** bridges **OpenTelemetry .NET logging** and **tail-based / hybrid trace sampling**:

- **Span-correlated `ILogger` records** are **buffered** until the related **`Activity` ends**, then forwarded to the normal log export pipeline (typically **`BatchLogRecordExportProcessor` → OTLP**).
- **`TailSamplingActivityProcessor`** maintains **hybrid tail sampling** (e.g. promote **`Recorded`** on errors) and calls **`TraceLogCoordinationHub.NotifyActivityEnded`** so logs flush with **up-to-date `TraceFlags`** aligned to exported traces.
- Logs **without** trace context pass through **immediately** (no buffer).

**Non-goals:** replacing the SDK’s OTLP stack, or promising zero allocation — the feature **intentionally extends `LogRecord` lifetime** until span end when correlating.

## Safety & consumer impact

- **Bounded buffers:** caps + FIFO eviction + optional TTL — see **`TailAlignedLogBufferOptions`**. Under pressure the library **fails open** (e.g. **`Copy()`** failure bypasses buffering).
- **Reflection:** shared-pool / `LogRecord` coordination uses **internal OTel APIs** — version CI matrix matters.
- **GC:** tail alignment can increase **mid-lived retention** vs straight batch (e.g. **`Gen1`**) because buffered **`LogRecord` graphs** wait for **consumer-defined span duration**. We optimize **lock hold time** and **allocation churn** where we control it; we **cannot** control how long host apps keep spans open.

## Layout (quick map)

| Area | Role |
|------|------|
| `src/OtelTailLogs/` | Library: buffer, hub, tail activity processor, DI / OTLP helpers |
| `tests/OtelTailLogs.Tests/` | Unit + integration tests |
| `benchmarks/OtelTailLogs.Benchmarks/` | Macro harness (`--scenario tail|baseline|…`, GC flags, `--simulate-span-delay-ms`) |
| `benchmarks/OtelTailLogs.MicroBenchmarks/` | BenchmarkDotNet (e.g. `LogRecordCopy`) |
| `docs/` | Profiling playbooks, optimization log, benchmark text exports |
| `examples/SimpleExample/` | Host demo |

## Build & test

```bash
dotnet build -c Release
dotnet test -c Release
```

Macro stress (from `benchmarks/OtelTailLogs.Benchmarks`):

```bash
dotnet run -c Release -- --scenario tail --threads 8 --total-logs 8000000 --export noop --gc-start
```

See **`README.md`** and **`docs/gc-consumer-impact-profiling.md`**.

## Git checkpoints (tags)

We use **annotated or lightweight tags** as **“we are here; things were working”** markers before risky refactors (Tier B concurrency, pooling, etc.). Examples that already existed in repo history include tags like **`working-tail-logs`** / **`basic-trace-tail-sampling`** — compare with **`git log`**, **`git show <tag>`**, **`git diff <tag>..HEAD`**.

**Suggested practice:** Before large changes, **`git tag checkpoint/<short-description>`** (or project naming convention). This repo added **`checkpoint/pre-tier-b-optimizations`** ahead of buffering / GC follow-ups.

When asked to rollback or bisect:

```bash
git checkout checkpoint/pre-tier-b-optimizations
# or
git diff checkpoint/pre-tier-b-optimizations..HEAD -- src/OtelTailLogs/
```

## Conventions for agents

- Prefer **minimal, reviewable diffs**; match existing style (nullable, naming, processor patterns).
- **Do not** widen public API surface without README / XML doc updates when behavior is consumer-visible.
- **Tier B** optimizations (striped locks / queue redesign): require **stress + `dotnet test` + harness** deltas; beware **deadlocks** mixing global FIFO with per-trace structures.
- **Tier B warmup (started):** `TailAlignedLogBufferProcessor` pooled **`BufferedEntry`** shells (`B2a`); **`B1a`** splits **`_initializationLock`** vs **`_bufferLock`**. Full striping (**`B1b`**) deferred (global FIFO + eviction invariants).
- **Commits:** Only when the user asks (this file documents tags; tagging may accompany an explicit checkpoint commit).
