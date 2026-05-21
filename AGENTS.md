# AGENTS.md — `otel-tail-logs`

Guidance for humans and coding agents working in this repository.

---

## Purpose

**`OtelTailLogs`** bridges **OpenTelemetry .NET logging** and **tail-based / hybrid trace
sampling**:

- Span-correlated `ILogger` records are **buffered** until the related `Activity` ends, then
  forwarded to the normal log export pipeline (typically `BatchLogRecordExportProcessor → OTLP`).
- `TailSamplingActivityProcessor` maintains hybrid tail sampling (promotes `Recorded` on errors)
  and calls `TraceLogCoordinationHub.NotifyActivityEnded` so logs flush with up-to-date
  `TraceFlags` aligned to exported traces.
- Logs **without** trace context pass through **immediately** (no buffer).

**Non-goals:** replacing the SDK's OTLP stack, or eliminating all allocation — the library
intentionally extends `LogRecord` lifetime until span-end for correlated logs.

---

## Documentation

| Doc | Purpose |
|---|---|
| `README.md` | Quick-start, registration, config table, dev workflow |
| `docs/architecture.md` | Problem statement, data-model invariants, design decisions, benchmark history |
| `docs/consumer-playbook.md` | Tuning guide: `MaxBufferedRecords`, TTL, pool retain vs copy, signals |

---

## Layout

| Area | Role |
|---|---|
| `src/OtelTailLogs/` | Library: buffer, hub, tail activity processor, DI / OTLP helpers |
| `tests/OtelTailLogs.Tests/` | Unit + integration tests |
| `benchmarks/OtelTailLogs.Benchmarks/` | Macro stress harness (`--scenario tail|baseline`, GC flags) |
| `benchmarks/OtelTailLogs.MicroBenchmarks/` | BenchmarkDotNet micro-benchmarks |
| `docs/` | Architecture, consumer playbook |
| `examples/SimpleExample/` | Full OTLP + hybrid tail sampling example |
| `scripts/verify-change.sh` | `dotnet test` + paired macro `tail`/`baseline` snapshot gate |

---

## Build & test

```bash
dotnet build -c Release
dotnet test -c Release
```

### After every library or perf-affecting change

Run the full gate before considering work done:

```bash
./scripts/verify-change.sh                         # 8M logs, 8 threads (~2 min)
VERIFY_QUICK=1 ./scripts/verify-change.sh          # 500K logs, faster loop
VERIFY_APPEND_LOG=docs/benchmark-results/my-change.log ./scripts/verify-change.sh
```

Each run prints a `=== Comparison snapshot ===` block. Diff it against the previous run
(same `VERIFY_*` flags). Focus on **`bytesPerLog`** and **`gcCollections`**; `logs/sec` is
noisy.

**Current baseline (8M logs, 8 threads, noop export):**

| | `bytesPerLog` | gen0 | gen1 | gen2 |
|---|---|---|---|---|
| Tail | ~609 | ~658 | ~354 | ~67 |
| Baseline | ~613 | ~594 | ~1 | ~0 |

Tail-specific overhead ≈ −4 B/log (within noise — zero allocation above baseline).

---

## Conventions for agents

- Match existing style (nullable, naming, processor patterns). Keep diffs minimal and reviewable.
- **Every change to `src/` or the benchmark harness:** run `./scripts/verify-change.sh` and
  compare the snapshot to the prior run before calling work done.
- **Do not** widen the public API surface without updating `README.md` and XML docs.
- **Do not** add locking inside the buffer's critical section or call inner processor `OnEnd`
  while holding `_lock` — both violate the no-deadlock invariant.
- Commits only when the user explicitly asks.

---

## Git checkpoints

Use annotated or lightweight tags as "things were working here" markers before risky changes:

```bash
git tag checkpoint/<short-description>
git diff checkpoint/<short-description>..HEAD -- src/OtelTailLogs/
```

---

## Current state

The processor is complete. All optimization work is done. Tests: 8/8 green. See
`docs/architecture.md §8` for the full benchmark history and `docs/architecture.md §6`
for documented constraints (including the `[UnsafeAccessor]` ceiling and the remaining
gen1 driver).

There are no open performance work items. The remaining gen1 elevation (~354 vs baseline ~1)
is due to entry lifetime across span duration — a fundamental property with no library-level
lever remaining.
