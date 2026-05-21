# OtelTailLogs — Consumer Playbook

Tuning guide for `TailAlignedLogBufferOptions`, `LogRecord` pool retain vs copy, and
formatter trade-offs. Read this after the README quick-start.

---

## 1. Sizing `MaxBufferedRecords`

This is the **single meaningful memory knob**. The buffer holds at most this many
`LogRecord` instances simultaneously. When the cap is hit, the oldest entry is forwarded
to the exporter immediately (without waiting for span-end), so no log is ever lost —
it just may export with stale `TraceFlags`.

**Rule of thumb:**

```
MaxBufferedRecords = peak_concurrent_spans × avg_logs_per_span × 2
```

| Service type | Typical value |
|---|---|
| Low-volume service (< 1K req/s) | 512–2048 (default 2048 is fine) |
| Mid-volume (1K–10K req/s) | 4096–8192 |
| High-volume (> 10K req/s, short spans) | 8192–16384 |

Memory cost per entry ≈ **104 bytes** (the `BufferedEntry` shell) plus the `LogRecord`
itself (size depends on formatter options; with `IncludeFormattedMessage=true` add the
formatted string allocation). After warm-up the processor holds exactly
`MaxBufferedRecords` shells — no additional allocation per log at steady state.

---

## 2. `MaxBufferedLogsPerTrace`

Hard per-trace cap. Prevents a single runaway trace from monopolizing the global buffer.
The evicted entry is flushed immediately (fail-open, with whatever `TraceFlags` are
known at that moment).

Default `256` is generous for most request traces. Long-running batch jobs that emit
thousands of logs per span should raise this to match their log volume, or accept that
later logs will be flushed early.

---

## 3. `MaxDistinctPendingTraces`

**Not a hard cap.** This value only pre-sizes the internal
`Dictionary<ActivityTraceId, TraceChain>` to reduce rehashing under sustained load with
many concurrent traces. The dictionary grows past this value if needed. To bound memory,
use `MaxBufferedRecords` — that is the only enforced global limit.

---

## 4. `MaxRecordAge` and TTL sweep

`MaxRecordAge` (default 30 s) and `TtlSweepInterval` (default 1 s) protect against
orphaned entries: logs for spans that never ended (crash, forget to dispose the activity,
etc.). The TTL timer scans the FIFO head; the cost is O(evicted entries) per sweep.

Set `MaxRecordAge = TimeSpan.Zero` to disable TTL entirely (entries only leave on span-end
or global cap eviction). Useful in tests where you want deterministic flush behaviour.

---

## 5. `Copy()` vs live pooled-record retain

When the inner processor is a `BatchLogRecordExportProcessor` **and** the logger provider
is configured with the shared `LogRecord` pool (the library coerces this automatically on
first `SetParentProvider`), buffered log records are **retained live** via
`Buffer() + AddReference()` — no heap copy. This is the common production path and the
lowest-allocation mode.

If the SDK falls back to the thread-static pool (e.g. older SDK version, custom logger
provider, or pool coercion failed), the processor calls `LogRecordCopyHelper.Copy()` and
holds a heap copy instead. The copy path allocates one `LogRecord`-equivalent struct per
log but is fully correct and fail-open.

You can observe which path is active by counting `BypassCopyFailed` signals from
`TailAlignedLogBufferOptions.OnSignal` — zero in normal operation.

---

## 6. Formatter options and allocation

`OpenTelemetryLoggerOptions` has two options that add significant per-log allocation:

| Option | Allocation | Recommendation |
|---|---|---|
| `IncludeFormattedMessage = true` | One formatted string per log | Keep if your backend requires the pre-formatted message |
| `ParseStateValues = true` | Heap copy of structured state | Keep for rich structured search; drop for minimal overhead |

These are orthogonal to the tail-buffer. The benchmark harness uses both (pessimistic
default) to measure worst-case `bytesPerLog`.

---

## 7. `DeferInnerDeliveriesToThreadPool` — obsolete, remove from your config

This option has **no effect** in the current processor. The processor always delivers
synchronously on the span-end thread, immediately outside the buffer lock. This is
strictly better than deferred delivery: it keeps `BufferedEntry` lifetimes in gen0 for
any GC that fires between log emit and span-end, and it avoids thread-pool scheduling
overhead when the inner processor is a non-blocking `BatchLogRecordExportProcessor`.

If you have `DeferInnerDeliveriesToThreadPool = false` in your configuration to force
synchronous behaviour in tests: that setting is now the only behaviour — remove it.

---

## 8. `OnSignal` — lightweight observability hook

```csharp
options.OnSignal = signal =>
{
    // zero-allocation path — signal is a readonly struct
    metrics.BufferSignals.Add(1, new TagList { { "kind", signal.Kind.ToString() } });
};
```

Signal kinds emitted in production:

| Kind | Meaning |
|---|---|
| `EarlyFlushForCapacity` | Global cap (`MaxBufferedRecords`) hit; oldest entry flushed early |
| `EarlyFlushForPerTraceCap` | Per-trace cap (`MaxBufferedLogsPerTrace`) hit for this trace |
| `EarlyFlushForTtl` | TTL sweep flushed an entry older than `MaxRecordAge` |
| `BypassCopyFailed` | `LogRecord.Copy()` threw; live record forwarded directly |
| `HeavyBufferFlush` | Force-flush or shutdown drained all pending entries; `Depth` = count |

`EarlyFlushForDistinctTracesCap` is **obsolete** and never emitted.
