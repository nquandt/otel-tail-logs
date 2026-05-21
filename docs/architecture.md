# OtelTailLogs — Architecture

> **Audience:** library contributors and maintainers. Covers the problem definition,
> correctness requirements, data-model invariants, and benchmark history.
> For tuning options see [`consumer-playbook.md`](consumer-playbook.md).

---

## 1. The problem

An `ILogger` call emits a log record **before** the sampling decision for the parent span is
known. The OTel SDK recycles `LogRecord` objects immediately after the logging call returns.
A tail-sampler that drops 50% of traces would still export 100% of logs — half with no
matching trace in the backend, and none with correct `TraceFlags`.

**The job of this library:** hold correlated log records in a bounded buffer until the parent
span ends, stamp the final `TraceFlags`, then forward to the normal export pipeline. Untraced
logs (no `TraceId`) bypass the buffer entirely.

That is the whole problem. It is narrow and well-defined.

---

## 2. Correctness requirements

These are non-negotiable. Every design decision must be evaluated against them.

| Property | What it means |
|---|---|
| **Correctness** | Every log that enters the buffer exits exactly once — either flushed on span-end or evicted (cap/TTL). Nothing is dropped silently. |
| **Semantic integrity** | `TraceFlags` is stamped at flush time, after the sampling decision is final. |
| **Bounded memory** | The buffer has a hard cap. Under pressure it evicts oldest entries (fail-open: they still reach the exporter, just without updated flags). |
| **Safe pass-through** | On any error (reflection failure, pool exhaustion, etc.) the log is forwarded immediately rather than lost. |
| **No deadlock** | The inner processor's `OnEnd` must never be called while holding a lock that the inner processor might need. |

---

## 3. Production-quality properties

Strong preferences, not hard constraints. They inform the design after correctness is satisfied.

| Property | What it means |
|---|---|
| **Zero steady-state allocation** | After warm-up, no new heap objects are created per log. All `BufferedEntry` shells cycle through a pool. |
| **Low GC pressure** | Objects touched on every log should not escape to gen1/gen2. Short lifetimes mean gen0 collection, not promotion. |
| **One lock, short critical sections** | One mutex protects all shared state. The critical section does only structural bookkeeping — never slow I/O or inner-processor calls. |
| **Deliver synchronously on span-end** | The span-end callback is the right moment to deliver. Deferring to a thread-pool pump extends object lifetimes (gen0→gen1 promotion) for no correctness benefit when the inner processor is a `BatchLogRecordExportProcessor` (non-blocking). |
| **Readable data model** | A new contributor should be able to understand the invariants in under ten minutes. |

---

## 4. Data model and algorithm

```
State (all under one lock):
  pool:    ThreadLocal<Stack<BufferedEntry>>           // idle shells — one stack per thread
  overflow: Stack<BufferedEntry>                       // cross-thread pool fallback
  buffer:  Dictionary<ActivityTraceId, TraceChain>     // live entries by trace
  fifo:    doubly-linked list of BufferedEntry          // global age order for eviction
  count:   int                                          // total buffered entries

OnEnd(log):
  if no TraceContext → inner.OnEnd(log); return         // fast bypass
  retain-live-pooled-record or Copy()                   // before acquiring lock
  lock:
    entry = tlsPool.Pop() ?? overflowPool.Pop() ?? new BufferedEntry()
    entry.Assign(log, retained)
    buffer[traceId].Append(entry)                       // O(1) singly-linked tail append
    fifo.AppendTail(entry)                              // O(1) doubly-linked tail append
    count++
    if count > MaxBufferedRecords:
      evict = fifo.Head                                 // O(1) — invariant: FIFO head == per-trace chain head
      detach from fifo + buffer; count--
  [outside lock]:
    if evicted: inner.OnEnd(evicted.record); tlsPool.Push(evicted)

OnSpanEnded(span):
  lock:
    chain = buffer[span.traceId]
    walk per-trace singly-linked chain:
      if ShouldFlush(entry, span): splice out of chain + detach from FIFO; stage
  [outside lock]:
    for each staged entry:
      entry.record.TraceFlags = span.flags
      inner.OnEnd(entry.record)
      tlsPool.Push(entry)

FlushExpiredByTtl():
  lock:
    while fifo.Head.age > MaxRecordAge:
      evict fifo.Head (invariant: head == per-trace chain head → O(1) removal from both)
  [outside lock]: deliver + recycle
```

**Invariant: the global-FIFO head is always the head of its trace's per-trace chain.**

This is maintained by the eviction/TTL logic: evictions always remove from the FIFO head,
and entries are appended to both structures in the same order (log emit order). It makes
TTL sweeps and forced-flush O(1) per entry without scanning.

### Entry layout

```csharp
sealed class BufferedEntry
{
    ActivityTraceId TraceId;
    ActivitySpanId  EmitSpanId;       // for OnEmitSpanEnd flush trigger
    ActivitySpanId  ParentSpanId;     // for OnParentSpanEnd flush trigger
    LogRecord?      Record;
    bool            RetainedLive;
    long            EnqueuedTicks;

    BufferedEntry?  FifoPrev;         // doubly-linked global FIFO
    BufferedEntry?  FifoNext;         // doubly-linked global FIFO / delivery-chain link post-detach
    BufferedEntry?  NextInTrace;      // singly-linked per-trace chain
}
```

Three pointer fields per entry: O(1) removal from the FIFO from any position
(`FifoPrev`/`FifoNext`) and O(1) per-trace flush iteration (`NextInTrace`). After
`DetachFifoUnlocked`, `FifoNext` is reused as the delivery-chain link — no extra field needed.

---

## 5. LogRecord retain vs copy

The OTel SDK has two `LogRecord` pool modes depending on whether a
`BatchLogRecordExportProcessor` is registered at the provider root:

- **Shared pool (`FromSharedPool`)** — the SDK retains live pooled records via `Buffer()` +
  `AddReference()`. This is the zero-copy path. The library coerces the provider to shared-pool
  mode automatically on first `SetParentProvider` via
  `LogRecordSharedPoolReflectionHelper.TryCoerceLoggerProviderToSharedLogRecordPool`.

- **Thread-static pool (`FromThreadStaticPool`) or manually created** — the library falls back
  to `LogRecordCopyHelper.Copy()` (reflected internal `LogRecord.Copy()`). This produces one
  heap-allocated copy per correlated log. It is fully correct and fail-open.

`ReturnAfterInnerBatchOnEnd` is called after the inner `BatchLogRecordExportProcessor.OnEnd`
returns to balance the refcount: the batch processor incremented it (via `AddReference`); the
logger SDK expects one matching return.

---

## 6. Design decisions and constraints

### Why one lock instead of shards

A sharded design (16 shard locks for the trace dictionary + a global FIFO lock) acquires 2+
monitors per `OnEnd` and gains nothing: the global FIFO is still under a single lock, so
shard locks add overhead without reducing contention on the FIFO path. One lock is simpler
and faster.

### Why synchronous delivery on the span-end thread

`OnSpanEnded` is called from `Activity.Dispose()`, which is already blocking the application
thread. Whether delivery happens inline or on a thread-pool pump makes no difference to the
caller — the thread is waiting either way. Synchronous delivery outside the lock:
- Keeps `BufferedEntry` lifetimes in gen0 for any GC that fires between log emit and span-end
- Avoids thread-pool scheduling and the associated object-lifetime extensions
- Removes the staging-list indirection entirely

### Why pool capacity = `MaxBufferedRecords`

With a smaller pool cap (e.g. 512 with `MaxBufferedRecords = 8192`), ~94% of entries miss the
pool and are re-allocated on every flush cycle — hundreds of MB of `BufferedEntry` gen0 churn
per 8M-log run. Setting pool capacity equal to buffer capacity ensures every entry has a home
after warm-up.

### Why thread-local pool instead of a shared pool

A shared `Stack<BufferedEntry>` under a single `_poolLock` creates contention on every
rent/return under multi-threaded load. Thread-local stacks make the hot path lock-free: each
thread rents from and returns to its own stack. A shared `_overflowPool` handles the rare
cross-thread case (TLS slot full). The impact on gen1 is marginal in practice (entry lifetime
is dominated by span duration, not pool-lock wait time), but the design is correct and removes
unnecessary synchronization.

### `[UnsafeAccessor]` for `LogRecord.Source` — blocked

The `Source` field is of type `LogRecord+LogRecordSource` (an internal nested enum). The CLR
enforces exact type-identity for `[UnsafeAccessor]` field access: neither `ref int` nor a
local mirror-enum return type is accepted — both throw `MissingFieldException` at runtime,
even on .NET 10. The compiled `Func<LogRecord, int>` delegate is the practical ceiling until
the runtime relaxes this restriction.

---

## 7. What is intentionally not in this library

- **The public API surface** (extension methods, options types, DI registration) — stable, no
  changes needed
- **`TraceLogCoordinationHub`** — already simple and correct; adding complexity here would
  hurt all observers, not just the buffer
- **`TailSamplingActivityProcessor`** — straightforward error-promotion + hub notification
- **The fail-open semantic** — reflection failure → pass-through is a hard requirement and must
  never be weakened
- **The TTL sweep** — Timer-based, single sweep, O(evicted) per tick; no need to complicate it

---

## 8. Benchmark history

All runs: threads=8, `--export noop --gc-start`, 8M total logs unless noted.

| State | 500K B/log | 8M B/log | 8M gen0 | 8M gen1 | 8M gen2 |
|---|---|---|---|---|---|
| Pre-Tier-A (original `LinkedList`) | 978.1 | 871.9 | 840 | 1 | 0 |
| After Tier A | 867.2 | 791.2 | 763 | 1 | 0 |
| After P1 hot-path opts | 743.2 | 692.8 | 705 | 197 | 36 |
| **Post-rewrite** | **658.5** | **~606** | **~661** | **~361** | **~73** |
| **Post-rewrite + TLS pool** | — | **~609** | **~658** | **~354** | **~67** |
| Baseline (no buffer) | 721.0 | 610.2 | 591 | 1 | 0 |

**Tail-specific overhead = tail B/log − baseline B/log:**
- Pre-Tier-A: **+257 B/log**
- After Tier A: **+146 B/log**
- Post-rewrite + TLS pool: **≈ −4 B/log** (within noise — zero allocation above baseline)

### Key changes that drove improvement

| Change | Impact |
|---|---|
| Pool capacity = `MaxBufferedRecords` (was capped at 512) | Eliminated ~800 MB of `BufferedEntry` gen0 churn per 8M logs |
| Compiled `Func<LogRecord,int>` for `GetSource` (was `FieldInfo.GetValue`) | Eliminated ~128 MB of boxed-int gen0 churn per 8M logs |
| One lock + synchronous delivery (was 3 locks + thread-pool drain) | Simplified code 980 → 566 lines; eliminated staging-list indirection |
| 3 pointer fields per entry (was 4) | Minor allocation reduction; fewer write-barrier events per recycle |
| Thread-local pool (was shared `_poolLock`) | Eliminated lock contention on rent/return; marginal gen1 impact |

### Notes on gen1/gen2

Gen1 (≈354) and gen2 (≈67) are elevated vs the old Tier-A implementation (gen1=1, gen2=0).
Root cause: with much lower total allocation per log, gen0 fills more slowly → when gen0
fires, more objects are alive → more promotions. This is the "less allocation → more
promotion" GC paradox.

The dominant gen1 driver is **entry lifetime**: entries live in the buffer for the full span
duration. Any gen0 GC that fires during that window finds them alive and promotes them.
This is an application-level concern (shorter spans → shorter entry lifetimes) with no
remaining library-level lever.

At realistic service rates (1K–100K logs/second), gen2 fires at most a few times per second,
which is normal and expected for .NET server GC.
