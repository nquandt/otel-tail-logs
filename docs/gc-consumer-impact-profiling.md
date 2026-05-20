# GC / Gen1 profiling — consumer-impact lens

Once **`OtelTailLogs`** ships inside a consumer’s app we **cannot control** how long **`Activity`** instances stay **open**:

- Fast spans ⇒ buffered **`LogRecord` graphs stay mid‑alive briefly**.
- Slow spans ⇒ the same pooled / retained **`LogRecord`** survives **much longer**.

That uncontrollable variability is exactly why **`GC`** impact should be judged with **generation / promotion timelines**, **not only** **`GC.GetTotalAllocatedBytes` divide‑by‑logs** (“bytes / log”).

This doc gives a repeatable **`dotnet‑trace`** + **`dotnet‑gcdump`** workflow to answer:

1. Does tail alignment materially increase **`Gen1` / full blocking GC** pause risk vs the same OTLP pipeline without our buffer?
2. When **`Gen1` spikes**, **what survives long enough** to be promoted?

---

## Prerequisites

```bash
dotnet tool install -g dotnet-trace   # timelines (NetTrace / PerfView)
dotnet tool install -g dotnet-gcdump  # heap type counts (point-in-time)
```

Ensure **`$HOME/.dotnet/tools`** is on **`PATH`**.

### Attach to the benchmark **child**, not **`dotnet`** host

Patterns that work well:

```bash
dotnet-gcdump ps
CHILD=$(dotnet-gcdump ps | awk '/OtelTailLogs\.Benchmarks/ && !/MicroBenchmarks/ {print $1; exit}')
```

Wrong PID ⇒ you profile **SDK / MSBuild noise**, not the workload — see **`docs/allocation-profiling.md`**.

---

## Part A — Timeline: **`dotnet‑trace`** (`dotnet‑gc`)

Capture **GCCollect / GC heap stats / timing** alongside the workload.

### Baseline harness command (recommended compare pair)

Pick **steady load** knobs that match production shape as closely as reasonable (threads, OTLP noop vs HTTP, **`--head-sample-percent`**, **`--activity-listener-all-data` only when reproducing legacy tests**):

```bash
export PATH="$HOME/.dotnet/tools:$PATH"

dotnet-trace collect --profile dotnet-gc --duration 00:02:30 --format speedscope --output ./trace-gc-tail.speedscope.trace -- \
  dotnet run -c Release --project benchmarks/OtelTailLogs.Benchmarks -- \
    --scenario tail \
    --threads 8 \
    --total-logs 30000000 \
    --export noop \
    --gc-start \
    --head-sample-percent 50

dotnet-trace collect --profile dotnet-gc --duration 00:02:30 --format speedscope --output ./trace-gc-baseline.speedscope.trace -- \
  dotnet run -c Release --project benchmarks/OtelTailLogs.Benchmarks -- \
    --scenario baseline \
    --threads 8 \
    --total-logs 30000000 \
    --export noop \
    --gc-start \
    --head-sample-percent 50
```

**Viewers**

- **`speedscope`** (browser): good for coarse **timeline** intuition if you emitted speedscope (`--format speedscope`).
- **PerfView** (Windows): open **`.nettrace`** for rich **GCStats / GCStacks** whenever you omit speedscope-specific export.
- **`dotnet‑trace`** can also emit plain **`.nettrace`** (default NetTrace):

  ```bash
  dotnet-trace collect --profile dotnet-gc --duration 00:02:00 --output ./trace-gc-tail.nettrace -- \
    dotnet run -c Release --project benchmarks/OtelTailLogs.Benchmarks -- \
      --scenario tail --threads 8 --total-logs 20000000 --export noop --gc-start
  ```

For **slow-span** timelines, rerun with **`--simulate-span-delay-ms`** and **`--total-logs`** sized so `--duration` still covers steady state (see end of doc).

Interpretation cheatsheet inside the tooling:

| Signal | Typical meaning for **tail buffering** |
|--------|----------------------------------------|
| **`Gen1` collections elevated vs baseline** | More **mid‑lifetime** retention — objects escaping Gen0 briefly (buffered **`LogRecord` graphs + dependents** awaiting span end vs immediate batch drain). |
| **`Blocking Gen2` bursts** combined with spikes in live heap | Survivor pressure · investigate **capacity / inner batch backlog** / sustained slow spans downstream. |
| Steady **`GCCollect`/`PauseTime`** deltas tail > baseline under **same OTLP/export graph** | Our **deferral semantics** widening the **lifetime window** versus **straight batch** · expected trade; quantify how large. |

**Macro harness parity:** The benchmark prints **`gcCollections gen0/gen1/gen2`** — use **`--scenario baseline`** vs **`tail`** quickly before deep traces. Those counters are blunt but catch **large Gen1 skew** instantly.

---

## Part B — **Who survives?** **`dotnet‑gcdump`** during load

Promotion questions need **survivorship type dominance**, not just byte totals.

Mid‑run (**while** **`OtelTailLogs.Benchmarks`** is active):

```bash
dotnet-gcdump report -p "$CHILD" | tee gcdump-consumer-inspect.txt
```

Focus lines (examples that repeatedly matter in OTel.Logging):

1. **`OpenTelemetry.Logs.LogRecord`** counts  
2. **`CircularBuffer` / queue / processor** types wrapping **`LogRecord`**  
3. **`List<KeyValuePair<string, object>>`** and related **structured logging shapes**  

Our own graphs (**`BufferedEntry`**, **`LinkedListNode`** when present) tend to stay **tiny** versus OTel internals — pooling those nodes won’t tame **`Gen1` driven by **`LogRecord` retention`**.

---

## What we optimize **versus** consumer span duration

Consumers control **business span latency**. **`OtelTailLogs`**, after ship, focuses on:

| Knob **we own** | Least-impact strategy |
|-----------------|-----------------------|
| **Hard caps + FIFO eviction** (`MaxBufferedRecords`, per‑trace caps, **`MaxDistinctPendingTraces`**) | **Predictable peak** mid‑lifetime graph count even if some traces slow. |
| **TTL** (`MaxRecordAge`, `TtlSweepInterval`) | **Upper bound residency** regardless of buggy / hung spans — lowers worst‑case **`Gen1` promotion** at the expense of flushing before tail flags finish cooking. Tune per SLO. |
| **`OnSignal`** + **`HeavyBufferFlush` / eviction kinds** | Let operators correlate **latency / GC regressions** with **pressure‑relief flushing**, not mysteries. |
| **Concurrency architecture** (**Tier B roadmap** striping / decoupled drain) | Shrinks **`lock`‑held latency** ⇒ faster movement into inner batch ⇒ shorter **median** retention (**helps fast + slow apps** uniformly). |

What **we intentionally do not** promise after ship:

- **Zero added mid‑lifetime heap** versus **straight batch**, when logs must correlate with traces that genuinely stay open seconds.

That’s semantic tail alignment economics: **lifetime extension is the feature buffer**.

---

## Suggested regression workflow (library maintainers)

1. **Smoke counters** macro harness tail vs baseline (same OTLP/export): **`gen1`** delta trending.
2. **Profile** (**`dotnet‑trace` `dotnet-gc`**), compare tail vs baseline on **matching flags**.
3. **Heap dominance** (**`gcdump report`**) mid‑run confirms whether **`Gen1`** is **`LogRecord` graphs** versus buffer bookkeeping.
4. After code changes (**Tier B** etc.**), rerun (1)-(3)** and optionally append summarized tables to **`docs/benchmark-results/`** + **`docs/optimization-plan-and-results.md`** history.

### Harness: **`--simulate-span-delay-ms`**

The macro harness can **hold each `Activity` open for N milliseconds after emitting the correlated log** (before **`using` dispose**). That stresses **worst‑case buffer residency** reproducibly (**Gen1**/promotion) without rewriting consumer apps:

```bash
# Small totals — delay multiplies linearly with emitted logs × threads contention
cd benchmarks/OtelTailLogs.Benchmarks

dotnet run -c Release -- --scenario tail --threads 8 --total-logs 8000 \
  --export noop --gc-start --simulate-span-delay-ms 50

dotnet run -c Release -- --scenario baseline --threads 8 --total-logs 8000 \
  --export noop --gc-start --simulate-span-delay-ms 50
```

- **Clamped** `0…120 000`; default **`0`** (no synthetic delay).
- **Wall-clock** grows quickly (e.g. **8 k × 50 ms** minimum **minutes** sequential per thread abstraction); **`Parallel.For`** mitigates but does not negate sleep cost · **tune `total-logs`**.

Pair with **`dotnet-trace`** (Part A): increase `--duration` so the workload stays alive while collecting.

---

## Cross-links

- Byte / heap dominance notes: **`docs/allocation-profiling.md`**
- Optimization backlog + harness numbers: **`docs/optimization-plan-and-results.md`**

