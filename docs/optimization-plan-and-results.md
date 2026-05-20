# Otel Tail Logs — optimization plan and benchmark log

Tracked work focuses on **GC pressure**, **lock contention**, and **host safety** (bounded buffers, fail-open copy path).

## Completed vs planned

Use this checklist as implementation proceeds; rerun benchmarks after each substantive change and paste summary rows into [Macro results](#macro-results-history).

### Tier A — targeted allocation fixes ✅ (completed 2026-05-20)

- [x] **A1.** `LogRecordSharedPoolReflectionHelper`: closed `Delegate.CreateDelegate(typeof(Action<LogRecord>), …)` for `SharedPool.Return` (no `MethodInfo.Invoke` + `object[]` per return).
- [x] **A2.** `TraceLogCoordinationHub.SpanEnded`: `Action<ActivitySpanEnded>` multicast **before** `ActivityEnded`; `TailAlignedLogBufferProcessor` uses `SpanEnded` (no `ActivitySpanEndedEventArgs` allocation on the tail hot path).
- [x] **A3.** `HeavyBufferFlush` emitted after draining all pending (`ForceFlush` / `Shutdown` / `Dispose`); `TailAlignedBufferSignal.Depth` = records flushed.

### Tier B — scalability _(in progress — see commits after `checkpoint/pre-tier-b-optimizations`)_

- [x] **B1a.** Split **initialization** lock (parent forward + logger shared-pool coercion) from **`_bufferLock`** — span-end / TTL / enqueue no longer contend on reflection/coercion (**`Ensure*`** remains on every **`OnEnd`**, **including** immediate pass-through, so inner export wiring stays consistent).
- [ ] **B1b.** Shard / partition **`_bufferLock`** workloads (risky: FIFO + eviction invariants · needs design spike).
- [x] **B2a.** ~~Replace `LinkedList<BufferedEntry>` + per-node allocation~~ **Deferred.** Instead: pool idle **`BufferedEntry`** instances bounded by capped stack (reuse under `_gate`; **`LinkedListNode` still allocates**).
- [ ] **B3.** Optionally decouple producers from flush work (channel / dedicated drain thread).

### Tier C — ecosystem / documentation _(not started)_

- [ ] **C1.** Extend upstream wish-list / versioning notes for OTel internals (`LogRecord.Copy`, pooled retain API).
- [ ] **C2.** Consumer playbook: structured log shape, batch sizes, when copy fallback triggers.

---

## How to reproduce

**Macro harness** (`benchmarks/OtelTailLogs.Benchmarks`):

```bash
dotnet run -c Release -- --scenario tail --threads 8 --total-logs 8000000 --export noop --gc-start
dotnet run -c Release -- --scenario baseline --threads 8 --total-logs 8000000 --export noop --gc-start
```

**Micro** (`BenchmarkDotNet`):

```bash
cd benchmarks/OtelTailLogs.MicroBenchmarks && dotnet run -c Release -- --job short --filter "*LogRecordCopyBenchmarks*"
```

**Managed heap snapshot** (`dotnet-gcdump`): see `docs/allocation-profiling.md`.

---

## Macro results history

Comparable runs: **`--threads 8`**, **`--export noop`**, **`--gc-start`**, Release.

| Snapshot | Scenario | Logs | Logs/sec | bytes/log (approx) | Gen0 |
|----------|----------|-----:|----------|-------------------:|-----:|
| Pre-opt (`docs/benchmark-results/20260520-pre-optimization-macro.txt`) | tail | 500k | 703 760 | 978 | 58 |
| Pre-opt (`docs/benchmark-results/20260520-pre-optimization-macro.txt`) | baseline | 500k | 1 745 720 | 721 | 43 |
| Pre-opt (`docs/benchmark-results/20260520-pre-optimization-macro.txt`) | tail | 8M | 1 338 793 | 872 | 840 |
| Pre-opt (`docs/benchmark-results/20260520-pre-optimization-macro.txt`) | baseline | 8M | 3 489 298 | 612 | 593 |
| Post Tier A (`docs/benchmark-results/20260520-post-tier-A-macro.txt`) | tail | 500k | 583 258 | **867** ↓≈ 11 % vs pre | **52** ↓6 |
| Post Tier A (`docs/benchmark-results/20260520-post-tier-A-macro.txt`) | baseline | 500k | 1 758 986 | **721** (~flat) | 43 |
| Post Tier A (`docs/benchmark-results/20260520-post-tier-A-macro.txt`) | tail | 8M | 1 241 154 | **791** ↓≈ 9 % vs pre | **763** ↓77 |
| Post Tier A (`docs/benchmark-results/20260520-post-tier-A-macro.txt`) | baseline | 8M | 3 431 325 | **612** (~flat) | 593 |

Throughput (`logs/sec`) is noisy wall-clock dominated; **`bytes/log` plus Gen0** are the stabilized signals for Tier A regressions/improvements.

---

## Micro results (reference)

BenchmarkDotNet with `CopyLogRecord` as baseline (**not expected to move** until OTel/copy path changes):

- See `benchmarks/OtelTailLogs.MicroBenchmarks/BenchmarkDotNet.Artifacts/results/*LogRecordCopy*` or rerun as above (~**288 B**/op historically).

For **generation / consumer span-lifetime** profiling (e.g. **`Gen1`**), use **`docs/gc-consumer-impact-profiling.md`**.

---

## Notes

- The historical `ActivityEnded` `EventHandler<ActivitySpanEndedEventArgs>?` stays for external subscribers; **`SpanEnded` is preferred** for zero-allocation hot paths.
- `HeavyBufferFlush` **`Depth`** is the number of records drained in that full flush when emitted from Tier A drains.
