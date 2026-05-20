# Allocation profiling (heavy runs + GC heap)

This doc describes how to stress the benchmark harness, capture **managed heap** snapshots with **`dotnet-gcdump`**, and how to interpret results for **byte prioritization**.

## Prerequisites

Global tools (one-time):

```bash
dotnet tool install -g dotnet-trace
dotnet-gcdump collect -h   # verify
```

Ensure `$HOME/.dotnet/tools` is on your `PATH`.

## Heavy macro run (throughput + `GC.GetTotalAllocatedBytes`)

From `benchmarks/OtelTailLogs.Benchmarks`:

```bash
dotnet run -c Release -- \
  --scenario tail \
  --threads 8 \
  --total-logs 10000000 \
  --export noop
```

Example output (one machine, **tail**, 10M logs, 8 threads): ~1.37M logs/sec, ~**1.2 KB/log** process-wide allocated bytes (includes batch queue, log pipeline, `Parallel.For`,Gen0 churn). Use **`--gc-start`** for a cleaner start if comparing tweaks.

Compare **`baseline`** (no tail buffer, no tail sampling tracer) on the same flags to see incremental cost of **tail alignment** (buffer + hub + trace pipeline vs plain batch). With a **`BatchLogRecordExportProcessor`** inner, buffered correlated logs retain **live shared-pool** `LogRecord` instances after SDK **`Buffer()`** (refcount), not a full **`LogRecord.Copy()`**; **`bytesPerLog` tail > baseline** is still typical (coordination, tail sampling, hub, and different live-graph vs a deeper batch queue).

## Managed heap snapshot (`dotnet-gcdump report`)

**Important:** `dotnet run` is often a **parent** `dotnet` process; the **managed** workload is usually a **child** named **`OtelTailLogs.Benchmarks`**. Attaching to the wrong PID captures MSBuild/SDK noise.

1. Start a long run in the background:

   ```bash
   dotnet run -c Release -- --scenario tail --threads 8 --total-logs 35000000 --export noop &
   sleep 2
   ```

2. Resolve the benchmark PID and take a **heap stat** report:

   ```bash
   dotnet-gcdump ps
   CHILD=$(dotnet-gcdump ps | awk '/OtelTailLogs\.Benchmarks/ && !/MicroBenchmarks/ {print $1; exit}')
   dotnet-gcdump report -p "$CHILD" | tee heapstat.txt
   ```

3. Wait for the benchmark to finish (or `kill` if needed).

Reports are **point-in-time**: transient objects may already be collected. They still show **who dominates survivorship** (batch queues, pools, attribute lists).

### Example comparison (same machine, mid-run snapshot)

| Metric | **tail** (child) | **baseline** (child) |
|--------|------------------|----------------------|
| GC heap (reported) | ~**0.39 MB** | ~**0.99 MB** |
| `OpenTelemetry.Logs.LogRecord` (count) | ~**190** | ~**1,438** |
| `List<KeyValuePair<string, object>>` (count) | ~**187** | ~**1,443** |
| `OtelTailLogs` `BufferedEntry` | ~**5** | — |

**Reading this:** Baseline keeps **more live `LogRecord` instances** in the **batch export** pipeline at an arbitrary instant (queue + workers). Tail buffers **copies** but flushes on span end, so **fewer `LogRecord`s** may be alive at once while **more allocations occur over time** (copy + churn) — consistent with macro **`bytesPerLog`** tail > baseline.

Dominant **types** in both scenarios:

- **`OpenTelemetry.Logs.LogRecord`** and **`LogRecord[]`** (batch circular buffer)
- **`List<KeyValuePair<string, object>>`** / **`KeyValuePair<string, object>[]`** from structured logging / **`ParseStateValues`**
- **`BatchLogRecordExportProcessor`**, **`CircularBuffer<LogRecord>`**

Our types (**`BufferedEntry`**, **`LinkedListNode`**, trace **`Dictionary`**) are **tiny** in these snapshots relative to the OpenTelemetry log graph.

## Micro-benchmark (per-`Copy` cost)

```bash
cd benchmarks/OtelTailLogs.MicroBenchmarks
dotnet run -c Release -- --job short --filter '*LogRecordCopyBenchmarks*'
```

Typical: ~**25–30 ns/op**, ~**288 B managed** per **`LogRecordCopyHelper.Copy`** invocation — isolates SDK copy, not full logger overhead.

## Where to focus byte reduction (priority)

1. **`LogRecord.Copy()` path (OpenTelemetry + log shape)**  
   Every correlated tail-aligned log pays a **full copy** (extra `LogRecord` + duplicated attribute materialization). **Fewer / smaller attributes**, avoiding unnecessary **`IncludeFormattedMessage`**, and tuning **`ParseStateValues`** / scopes reduces work **in both** live and copied records.

2. **Structured logging / state**  
   Heap stats show large counts of **`KeyValuePair`/`List<>`** — message templates and state drive this. Rich `ILogger` state = more bytes **before** our buffer adds a second copy.

3. **Batch processor depth**  
   Higher **`MaxQueueSize`** / in-flight batches increase **peak live `LogRecord`** count (visible on **baseline** snapshots). Tail vs baseline trade **steady-state heap** vs **allocation rate**; tune for your SLO.

4. **`OtelTailLogs` buffer structures**  
   Already low in heap reports; further structural tweaks are **diminishing returns** vs (1)–(3).

## Optional: `dotnet trace` (timeline / GC)

```bash
export PATH="$HOME/.dotnet/tools:$PATH"
dotnet-trace collect --profile dotnet-gc --duration 00:00:45 --output ./trace.nettrace -- \
  dotnet run -c Release --project benchmarks/OtelTailLogs.Benchmarks -- \
    --scenario tail --threads 8 --total-logs 30000000 --export noop
```

Open **`trace.nettrace`** with **PerfView** (Windows) or other **NetTrace** viewers for GC timelines and CPU stacks. Allocation **tick** views are platform/tool-dependent.

For a **consumer-focused** workflow (span duration variability, **`Gen1`**, promotion timelines, what we optimize vs tune), see **`docs/gc-consumer-impact-profiling.md`**.

## Artifacts

Local heap reports and traces are ignored under **`artifacts/`** (see `.gitignore`). Regenerate on demand using the commands above.
