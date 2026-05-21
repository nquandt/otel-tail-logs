using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OtelTailLogs.Internal;
// ReSharper disable InconsistentlySynchronizedField  (TLS pool uses its own strategy, not _lock)

namespace OtelTailLogs;

/// <summary>
/// Buffers span-correlated <see cref="LogRecord"/> instances until the owning <see cref="System.Diagnostics.Activity"/>
/// ends, stamps final <see cref="System.Diagnostics.ActivityTraceFlags"/>, then forwards to an inner processor
/// (typically <see cref="BatchLogRecordExportProcessor"/>). Logs without trace context pass through immediately.
/// </summary>
/// <remarks>
/// <b>Design principles:</b>
/// <list type="bullet">
///   <item>One lock (<c>_lock</c>) guards all shared state. No shard locks, no staging indirection.</item>
///   <item>Pool capacity equals <see cref="TailAlignedLogBufferOptions.MaxBufferedRecords"/> — zero allocations at steady state.</item>
///   <item>Delivery is synchronous on the span-end thread, immediately outside <c>_lock</c>. No thread-pool
///         pump: this keeps <see cref="BufferedEntry"/> lifetimes in gen0 for any GC that fires between log
///         emit and span end.</item>
///   <item>Thread-local <see cref="BufferedEntry"/> pool — each thread rents and returns entries to its own
///         <see cref="Stack{T}"/> with no lock. A shared overflow pool (guarded by <c>_overflowLock</c>) handles
///         cross-thread returns when a thread's TLS slot is full. In practice the overflow lock is almost never
///         acquired at steady state under balanced thread load.</item>
///   <item>Global FIFO is doubly-linked (O(1) removal from any position). Per-trace chain is singly-linked
///         (O(1) head removal, O(1) tail append). Three pointer fields per entry, not four.</item>
/// </list>
/// <b>Invariant:</b> the global-FIFO head is always the head of its trace's per-trace chain.
/// This makes TTL sweeps and force-flush O(1) per entry without scanning.
/// </remarks>
public sealed class TailAlignedLogBufferProcessor : BaseProcessor<LogRecord>
{
    private readonly BaseProcessor<LogRecord> _inner;
    private readonly TraceLogCoordinationHub _hub;
    private readonly TailAlignedLogBufferOptions _options;
    private readonly bool _captureParentSpanId;
    private readonly long _ttlThresholdTicks;
    private readonly int _maxBuffered;
    private readonly int _maxPerTrace;
    private readonly int _poolCapacity;
    private readonly Timer? _ttlTimer;

    // ── single lock for buffer state ──────────────────────────────────────────
    private readonly object _lock = new();

    // ── buffer state (all under _lock) ─────────────────────────────────────────
    private readonly Dictionary<ActivityTraceId, TraceChain> _byTrace;
    private BufferedEntry? _fifoHead;
    private BufferedEntry? _fifoTail;
    private int _count;

    // ── entry pool: thread-local slots + shared overflow ────────────────────────
    // Hot path (rent/return) is lock-free: each thread uses its own Stack<BufferedEntry>.
    // Only when a TLS slot is full does a return fall through to _overflowPool (rare at
    // steady state under balanced thread load). TLS slot capacity = _poolCapacity; this is
    // safe because total entries in circulation at any moment is ≤ _poolCapacity (the buffer cap).
    private readonly ThreadLocal<Stack<BufferedEntry>> _tlsPool;
    private readonly Stack<BufferedEntry> _overflowPool;
    private readonly object _overflowLock = new();

    // ── one-time initialization (separate init lock, never held on hot path) ───
    private readonly object _initLock = new();
    private volatile bool _initialized;
    private bool _poolCoerced;
    private BaseProvider? _parentForwarded;

    private volatile bool _disposed;

    public TailAlignedLogBufferProcessor(
        BaseProcessor<LogRecord> innerProcessor,
        TraceLogCoordinationHub hub,
        TailAlignedLogBufferOptions options)
    {
        _inner = innerProcessor ?? throw new ArgumentNullException(nameof(innerProcessor));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        _captureParentSpanId = options.FlushTrigger == TailAlignedFlushTrigger.OnParentSpanEnd;
        _ttlThresholdTicks = DurationToStopwatchTicks(options.MaxRecordAge);
        _maxBuffered = options.MaxBufferedRecords;
        _maxPerTrace = options.MaxBufferedLogsPerTrace;

        // Pool sized to match buffer capacity: after warm-up no new BufferedEntry allocations.
        _poolCapacity = Math.Max(32, options.MaxBufferedRecords);
        _tlsPool = new ThreadLocal<Stack<BufferedEntry>>(
            () => new Stack<BufferedEntry>(_poolCapacity));
        _overflowPool = new Stack<BufferedEntry>(_poolCapacity);

        // Single dictionary pre-sized to expected distinct-trace count.
        var dictCap = options.MaxDistinctPendingTraces > 0
            ? options.MaxDistinctPendingTraces
            : Math.Max(64, options.MaxBufferedRecords);
        _byTrace = new Dictionary<ActivityTraceId, TraceChain>(dictCap);

        _hub.SpanEnded += OnSpanEnded;

        if (options.MaxRecordAge > TimeSpan.Zero && options.TtlSweepInterval > TimeSpan.Zero)
        {
            var ms = (int)Math.Clamp(options.TtlSweepInterval.TotalMilliseconds, 500, int.MaxValue);
            _ttlTimer = new Timer(_ => FlushExpiredByTtl(), null, ms, ms);
        }
    }

    // ── hot path ───────────────────────────────────────────────────────────────

    public override void OnEnd(LogRecord data)
    {
        if (!_initialized) EnsureInitializedOnce();

        // Untraced logs bypass the buffer entirely.
        if (data.TraceId == default)
        {
            _inner.OnEnd(data);
            return;
        }

        // Retain live pooled record (or copy) before taking _lock — reflection is not lock-safe.
        LogRecord record;
        bool retainedLive;
        if (LogRecordSharedPoolReflectionHelper.TryRetainLiveForTailBuffer(data, out record))
        {
            retainedLive = true;
        }
        else
        {
            try
            {
                record = LogRecordCopyHelper.Copy(data);
                retainedLive = false;
            }
            catch
            {
                EmitSignal(TailAlignedBufferSignalKind.BypassCopyFailed);
                _inner.OnEnd(data);
                return;
            }
        }

        var traceId = data.TraceId;
        var emitSpanId = data.SpanId;
        var parentSpanId = _captureParentSpanId ? (Activity.Current?.ParentSpanId ?? default) : default;
        var ticks = Stopwatch.GetTimestamp();

        // Rent from pool BEFORE acquiring _lock (pool uses _poolLock, independent).
        var entry = RentFromPool();
        entry.TraceId = traceId;
        entry.EmitSpanId = emitSpanId;
        entry.ParentSpanId = parentSpanId;
        entry.Record = record;
        entry.RetainedLive = retainedLive;
        entry.EnqueuedTicks = ticks;
        entry.NextInTrace = null;

        // Entries to deliver outside the lock (chained via FifoNext, which is null post-detach).
        BufferedEntry? deliverHead = null;
        BufferedEntry? deliverTail = null;

        lock (_lock)
        {
            // Append to per-trace chain.
            if (_byTrace.TryGetValue(traceId, out var chain))
            {
                chain.Tail!.NextInTrace = entry;
                chain.Tail = entry;
                chain.Count++;
                _byTrace[traceId] = chain;

                // Per-trace cap: evict oldest entry for this trace (O(1) — chain head).
                if (_maxPerTrace > 0 && chain.Count > _maxPerTrace)
                {
                    var evict = chain.Head!;
                    chain.Head = evict.NextInTrace;
                    if (chain.Head == null) chain.Tail = null;
                    chain.Count--;
                    _byTrace[traceId] = chain;
                    evict.NextInTrace = null;
                    DetachFifoUnlocked(evict);   // FifoNext/Prev now null
                    _count--;
                    LinkDelivery(ref deliverHead, ref deliverTail, evict);
                    EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForPerTraceCap);
                }
            }
            else
            {
                _byTrace[traceId] = new TraceChain { Head = entry, Tail = entry, Count = 1 };
            }

            // Append to global FIFO.
            AppendFifoUnlocked(entry);
            _count++;

            // Global cap: evict from FIFO head until within limit.
            // Invariant: FIFO head == per-trace chain head for that trace.
            while (_maxBuffered > 0 && _count >= _maxBuffered && _fifoHead != null)
            {
                var evict = _fifoHead;
                DetachFifoUnlocked(evict);
                _count--;
                RemoveTraceChainHeadUnlocked(evict);
                evict.NextInTrace = null;
                LinkDelivery(ref deliverHead, ref deliverTail, evict);
                EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForCapacity);
            }
        }

        DeliverChain(deliverHead);
    }

    // ── span-end flush ─────────────────────────────────────────────────────────

    private void OnSpanEnded(ActivitySpanEnded ended)
    {
        if (_count == 0) return;

        BufferedEntry? deliverHead = null;
        BufferedEntry? deliverTail = null;

        lock (_lock)
        {
            if (!_byTrace.TryGetValue(ended.TraceId, out var chain)) return;

            // Walk the singly-linked per-trace chain, splice out matching entries.
            BufferedEntry? prev = null;
            var entry = chain.Head;
            while (entry != null)
            {
                var next = entry.NextInTrace;
                if (ShouldFlush(entry, ended))
                {
                    // Remove from per-trace chain.
                    if (prev == null) chain.Head = next;
                    else prev.NextInTrace = next;
                    if (next == null) chain.Tail = prev;
                    chain.Count--;
                    _count--;

                    // Remove from global FIFO (O(1) — doubly linked).
                    DetachFifoUnlocked(entry);
                    entry.NextInTrace = null;
                    entry.Record!.TraceFlags = ended.TraceFlags;
                    LinkDelivery(ref deliverHead, ref deliverTail, entry);
                }
                else
                {
                    prev = entry;
                }
                entry = next;
            }

            if (chain.Head == null) _byTrace.Remove(ended.TraceId);
            else _byTrace[ended.TraceId] = chain;
        }

        DeliverChain(deliverHead);
    }

    // ── TTL sweep ──────────────────────────────────────────────────────────────

    private void FlushExpiredByTtl()
    {
        if (_disposed || _ttlThresholdTicks <= 0 || _count == 0) return;

        var now = Stopwatch.GetTimestamp();
        BufferedEntry? deliverHead = null;
        BufferedEntry? deliverTail = null;

        lock (_lock)
        {
            // FIFO is oldest-first. Once the head hasn't expired, nothing after it has.
            // Invariant: FIFO head == per-trace chain head → O(1) removal from both structures.
            while (_fifoHead != null
                   && ElapsedTicks(now, _fifoHead.EnqueuedTicks) >= _ttlThresholdTicks)
            {
                var evict = _fifoHead;
                DetachFifoUnlocked(evict);
                _count--;
                RemoveTraceChainHeadUnlocked(evict);
                evict.NextInTrace = null;
                LinkDelivery(ref deliverHead, ref deliverTail, evict);
                EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForTtl);
            }
        }

        DeliverChain(deliverHead);
    }

    // ── force-flush / shutdown / dispose ──────────────────────────────────────

    protected override bool OnForceFlush(int timeoutMilliseconds)
    {
        var flushed = FlushAllPendingToInner();
        NotifyHeavyDrain(flushed);
        return _inner.ForceFlush(timeoutMilliseconds);
    }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        var flushed = FlushAllPendingToInner();
        NotifyHeavyDrain(flushed);
        return _inner.Shutdown(timeoutMilliseconds);
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            _ttlTimer?.Dispose();
            _hub.SpanEnded -= OnSpanEnded;
            var flushed = FlushAllPendingToInner();
            NotifyHeavyDrain(flushed);
            _inner.Dispose();
            // Dispose TLS pool: releases per-thread Stack instances. All BufferedEntry shells held
            // in TLS at this point have null Record fields (delivered above) — safe to GC.
            _tlsPool.Dispose();
        }
        _disposed = true;
        base.Dispose(disposing);
    }

    private int FlushAllPendingToInner()
    {
        BufferedEntry? deliverHead = null;
        BufferedEntry? deliverTail = null;
        int count = 0;

        lock (_lock)
        {
            // Drain FIFO head-first (invariant: head == per-trace chain head).
            while (_fifoHead != null)
            {
                var evict = _fifoHead;
                DetachFifoUnlocked(evict);
                _count--;
                RemoveTraceChainHeadUnlocked(evict);
                evict.NextInTrace = null;
                LinkDelivery(ref deliverHead, ref deliverTail, evict);
                count++;
            }
        }

        DeliverChain(deliverHead);
        return count;
    }

    // ── delivery helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Delivers all entries in the chain (linked via <see cref="BufferedEntry.FifoNext"/>)
    /// to the inner processor, then returns shells to the pool.
    /// Neither pass holds <c>_lock</c> — pool uses its own <c>_poolLock</c> so delivery
    /// never blocks concurrent <see cref="OnEnd"/> or <see cref="OnSpanEnded"/> callers.
    /// </summary>
    private void DeliverChain(BufferedEntry? head)
    {
        if (head == null) return;

        // Pass 1: deliver — no lock held.
        for (var cur = head; cur != null; cur = cur.FifoNext)
        {
            var rec = cur.Record!;
            _inner.OnEnd(rec);
            if (cur.RetainedLive) LogRecordSharedPoolReflectionHelper.ReturnAfterInnerBatchOnEnd(rec);
        }

        // Pass 2: return shells to pool via _poolLock (never blocks buffer ops).
        var node = head;
        while (node != null)
        {
            var next = node.FifoNext;
            ReturnToPool(node);
            node = next;
        }
    }

    // ── structural helpers (all called under _lock) ───────────────────────────

    private void AppendFifoUnlocked(BufferedEntry entry)
    {
        entry.FifoPrev = _fifoTail;
        entry.FifoNext = null;
        if (_fifoTail != null) _fifoTail.FifoNext = entry;
        else _fifoHead = entry;
        _fifoTail = entry;
    }

    private void DetachFifoUnlocked(BufferedEntry entry)
    {
        var prev = entry.FifoPrev;
        var next = entry.FifoNext;
        if (prev != null) prev.FifoNext = next; else _fifoHead = next;
        if (next != null) next.FifoPrev = prev; else _fifoTail = prev;
        entry.FifoPrev = null;
        entry.FifoNext = null;  // now safe to reuse FifoNext as delivery-chain link
    }

    /// <summary>
    /// Removes the per-trace chain entry that is the current head for <paramref name="entry"/>'s trace.
    /// Must only be called for entries that ARE the per-trace chain head (i.e., removed from FIFO head
    /// or via TTL sweep which advances head-first). See invariant in class doc.
    /// </summary>
    private void RemoveTraceChainHeadUnlocked(BufferedEntry entry)
    {
        if (!_byTrace.TryGetValue(entry.TraceId, out var tc)) return;
        tc.Head = entry.NextInTrace;
        tc.Count--;
        if (tc.Head == null) _byTrace.Remove(entry.TraceId);
        else _byTrace[entry.TraceId] = tc;
    }

    /// <summary>
    /// Rents a <see cref="BufferedEntry"/> shell: TLS slot first (no lock), shared overflow
    /// second (brief lock), fresh allocation last.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BufferedEntry RentFromPool()
    {
        var tls = _tlsPool.Value!;
        if (tls.Count > 0) return tls.Pop();
        lock (_overflowLock)
        {
            if (_overflowPool.Count > 0) return _overflowPool.Pop();
        }
        return new BufferedEntry();
    }

    /// <summary>
    /// Returns a cleared <see cref="BufferedEntry"/> shell: TLS slot first (no lock, up to
    /// <c>_poolCapacity</c> per slot), shared overflow second (brief lock).
    /// </summary>
    private void ReturnToPool(BufferedEntry entry)
    {
        entry.Record = null;
        entry.RetainedLive = false;
        entry.FifoPrev = null;
        entry.FifoNext = null;
        entry.NextInTrace = null;
        entry.EnqueuedTicks = 0;

        var tls = _tlsPool.Value!;
        if (tls.Count < _poolCapacity)
        {
            tls.Push(entry);
            return;
        }
        lock (_overflowLock)
        {
            if (_overflowPool.Count < _poolCapacity)
                _overflowPool.Push(entry);
            // else: let GC collect the surplus shell
        }
    }

    /// <summary>Links <paramref name="entry"/> into the delivery-chain via its <see cref="BufferedEntry.FifoNext"/> field (null after FIFO detachment).</summary>
    private static void LinkDelivery(ref BufferedEntry? head, ref BufferedEntry? tail, BufferedEntry entry)
    {
        entry.FifoNext = null;
        if (tail == null) { head = tail = entry; }
        else { tail.FifoNext = entry; tail = entry; }
    }

    private bool ShouldFlush(BufferedEntry entry, ActivitySpanEnded ended)
        => _captureParentSpanId
            ? entry.ParentSpanId.Equals(ended.SpanId)
            : entry.EmitSpanId.Equals(ended.SpanId);

    // ── signal helpers ────────────────────────────────────────────────────────

    private void EmitSignal(TailAlignedBufferSignalKind kind)
    {
        var cb = _options.OnSignal;
        if (cb == null) return;
        int depth;
        lock (_lock) { depth = _count; }
        cb(new TailAlignedBufferSignal { Kind = kind, Depth = depth });
    }

    private void EmitSignalUnlocked(TailAlignedBufferSignalKind kind)
        => _options.OnSignal?.Invoke(new TailAlignedBufferSignal { Kind = kind, Depth = _count });

    private void NotifyHeavyDrain(int flushed)
    {
        if (flushed <= 0 || _options.OnSignal is not { } cb) return;
        cb(new TailAlignedBufferSignal { Kind = TailAlignedBufferSignalKind.HeavyBufferFlush, Depth = flushed });
    }

    // ── one-time initialization (not on hot path after first log) ─────────────

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureInitializedOnce()
    {
        var p = ParentProvider;
        if (p == null) return;

        lock (_initLock)
        {
            p = ParentProvider;
            if (p == null || _initialized) return;

            if (!_poolCoerced && _inner is BatchLogRecordExportProcessor)
            {
                LogRecordSharedPoolReflectionHelper.TryCoerceLoggerProviderToSharedLogRecordPool(p);
                _poolCoerced = true;
            }

            if (!ReferenceEquals(_parentForwarded, p))
            {
                ProcessorParentProvider.ForwardTo(_inner, p);
                _parentForwarded = p;
            }

            if ((_poolCoerced || _inner is not BatchLogRecordExportProcessor)
                && _parentForwarded != null)
            {
                _initialized = true;
            }
        }
    }

    // ── static utilities ──────────────────────────────────────────────────────

    private static long DurationToStopwatchTicks(TimeSpan d)
    {
        if (d <= TimeSpan.Zero) return 0;
        var raw = d.Ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond);
        return double.IsInfinity(raw) || raw >= long.MaxValue ? long.MaxValue : (long)Math.Max(1, raw);
    }

    private static long ElapsedTicks(long laterTicks, long earlierTicks)
    {
        var delta = unchecked(laterTicks - earlierTicks);
        return delta >= 0 ? delta : 0;
    }

    // ── inner types ───────────────────────────────────────────────────────────

    private struct TraceChain
    {
        public BufferedEntry? Head;
        public BufferedEntry? Tail;
        public int Count;
    }

    /// <remarks>
    /// Three pointer fields: two for the global doubly-linked FIFO (O(1) removal from any position)
    /// and one for the per-trace singly-linked chain (O(1) head removal, O(1) tail append).
    /// After FIFO detachment, <see cref="FifoNext"/> is reused as the delivery-chain link.
    /// </remarks>
    private sealed class BufferedEntry
    {
        public ActivityTraceId TraceId;
        public ActivitySpanId EmitSpanId;
        public ActivitySpanId ParentSpanId;
        public LogRecord? Record;
        public bool RetainedLive;
        public long EnqueuedTicks;

        public BufferedEntry? FifoPrev;   // doubly-linked global FIFO
        public BufferedEntry? FifoNext;   // doubly-linked global FIFO / delivery-chain link post-detach
        public BufferedEntry? NextInTrace; // singly-linked per-trace chain
    }
}
