using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OtelTailLogs.Internal;

namespace OtelTailLogs;

/// <summary>
/// Buffers span-correlated <see cref="LogRecord"/> instances until the owning
/// <see cref="System.Diagnostics.Activity"/> ends, stamps the final
/// <see cref="System.Diagnostics.ActivityTraceFlags"/>, then forwards to an inner processor.
/// Logs without trace context pass through immediately.
/// </summary>
/// <remarks>
/// <b>Hot-path design:</b>
/// <list type="bullet">
///   <item><b>One lock per operation.</b> Buffer state is split across 16 independent
///         <see cref="StripeState"/> instances keyed by <c>SpanKey.GetHashCode()</c>. Each stripe
///         owns a plain <see cref="Dictionary{TKey,TValue}"/> guarded by a single <c>object</c>
///         lock. Different traces hash to different stripes and never contend. The same stripe
///         lock covers both the dictionary operation <em>and</em> the array append inside
///         <see cref="SpanBucket"/>, so <see cref="SpanBucket"/> needs no lock of its own.</item>
///   <item><b>Zero allocation at steady state.</b> <see cref="SpanBucket"/> instances are pooled
///         and reused. Their internal arrays are pre-allocated to 8 slots — enough for the vast
///         majority of spans without resizing. Only spans that emit more than
///         <c>2^n</c> logs trigger a single <see cref="Array.Resize"/> per doubling, and those
///         oversized buckets are not returned to the pool.</item>
///   <item><b>Lock-free flush.</b> <see cref="SpanBucket.FlushTo"/> runs after the bucket has
///         been removed from the stripe dictionary — it is exclusively owned by the flushing
///         thread and requires no synchronisation.</item>
///   <item><b>Pass-through on overflow.</b> When the global cap is reached, new logs are
///         forwarded immediately rather than evicting buffered entries. Data is never dropped;
///         downstream consumers sort by timestamp.</item>
/// </list>
/// </remarks>
public sealed class TailAlignedLogBufferProcessor : BaseProcessor<LogRecord>
{
    // ── stripe constants ───────────────────────────────────────────────────────
    private const int StripeCount = 16;
    private const int StripeMask  = StripeCount - 1;

    // SpanBucket pool limits
    private const int BucketPoolCapacity  = 256; // max pooled buckets
    private const int BucketMaxPooledSize = 32;  // don't pool buckets whose array grew past this

    private readonly BaseProcessor<LogRecord> _inner;
    private readonly TraceLogCoordinationHub _hub;
    private readonly TailAlignedLogBufferOptions _options;
    private readonly bool _useParentSpanId;
    private readonly long _ttlThresholdTicks;
    private readonly int _maxTotal;
    private readonly int _maxPerSpan;
    private readonly Timer? _ttlTimer;

    private readonly StripeState[] _stripes;
    private int _totalCount; // Interlocked — approximate total, used only as a hint

    private readonly Stack<SpanBucket> _bucketPool = new(BucketPoolCapacity);
    private readonly object _bucketPoolLock = new();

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
        _inner   = innerProcessor ?? throw new ArgumentNullException(nameof(innerProcessor));
        _hub     = hub            ?? throw new ArgumentNullException(nameof(hub));
        _options = options        ?? throw new ArgumentNullException(nameof(options));

        _useParentSpanId   = options.FlushTrigger == TailAlignedFlushTrigger.OnParentSpanEnd;
        _ttlThresholdTicks = DurationToStopwatchTicks(options.MaxRecordAge);
        _maxTotal          = options.MaxBufferedRecords;
        _maxPerSpan        = options.MaxBufferedLogsPerTrace;

        var totalDictCap  = options.MaxDistinctPendingTraces > 0
            ? options.MaxDistinctPendingTraces
            : Math.Max(64, options.MaxBufferedRecords);
        var stripeDictCap = Math.Max(4, totalDictCap / StripeCount);

        _stripes = new StripeState[StripeCount];
        for (var i = 0; i < StripeCount; i++)
            _stripes[i] = new StripeState(stripeDictCap);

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

        if (data.TraceId == default) { _inner.OnEnd(data); return; }

        var waitForSpanId = _useParentSpanId
            ? (Activity.Current?.ParentSpanId ?? default)
            : data.SpanId;

        if (waitForSpanId == default) { _inner.OnEnd(data); return; }

        // Retain or copy before any lock — reflection is not lock-safe.
        LogRecord record;
        bool retained;
        if (LogRecordSharedPoolReflectionHelper.TryRetainLiveForTailBuffer(data, out record))
        {
            retained = true;
            Interlocked.Increment(ref LiveRetainCount);
        }
        else
        {
            Interlocked.Increment(ref CopyFallbackCount);
            try   { record = LogRecordCopyHelper.Copy(data); retained = false; }
            catch
            {
                EmitSignal(TailAlignedBufferSignalKind.BypassCopyFailed);
                _inner.OnEnd(data);
                return;
            }
        }

        // Global cap: pass through rather than evicting buffered entries.
        if (_maxTotal > 0 && Volatile.Read(ref _totalCount) >= _maxTotal)
        {
            _inner.OnEnd(record);
            if (retained) LogRecordSharedPoolReflectionHelper.ReturnAfterInnerBatchOnEnd(record);
            EmitSignal(TailAlignedBufferSignalKind.EarlyFlushForCapacity);
            return;
        }

        var key    = new SpanKey(data.TraceId, waitForSpanId);
        var stripe = StripeFor(in key);
        bool appended;

        lock (stripe.Lock)
        {
            if (!stripe.Buckets.TryGetValue(key, out var bucket))
            {
                bucket = RentBucket();
                stripe.Buckets[key] = bucket;
            }
            // TryAppend runs under the stripe lock — SpanBucket needs no lock of its own.
            appended = bucket.TryAppend(record, retained, _maxPerSpan);
        }

        if (appended)
        {
            Interlocked.Increment(ref _totalCount);
        }
        else
        {
            // Per-span cap hit: pass through.
            _inner.OnEnd(record);
            if (retained) LogRecordSharedPoolReflectionHelper.ReturnAfterInnerBatchOnEnd(record);
            EmitSignal(TailAlignedBufferSignalKind.EarlyFlushForPerTraceCap);
        }
    }

    // ── span-end flush ─────────────────────────────────────────────────────────

    private void OnSpanEnded(ActivitySpanEnded ended)
    {
        if (Volatile.Read(ref _totalCount) == 0) return;

        var key    = new SpanKey(ended.TraceId, ended.SpanId);
        var stripe = StripeFor(in key);
        SpanBucket? bucket;

        lock (stripe.Lock)
        {
            // Remove hands us exclusive ownership of the bucket — no further contention.
            if (!stripe.Buckets.Remove(key, out bucket)) return;
        }

        var flushed = bucket.FlushTo(_inner, ended.TraceFlags);
        Interlocked.Add(ref _totalCount, -flushed);
        ReturnBucket(bucket);
    }

    // ── TTL sweep ──────────────────────────────────────────────────────────────

    private void FlushExpiredByTtl()
    {
        if (_disposed || _ttlThresholdTicks <= 0 || Volatile.Read(ref _totalCount) == 0) return;

        var now = Stopwatch.GetTimestamp();

        foreach (var stripe in _stripes)
        {
            // Collect expired keys first (minimize lock hold time).
            List<SpanKey>? expired = null;
            lock (stripe.Lock)
            {
                foreach (var kv in stripe.Buckets)
                {
                    if (ElapsedTicks(now, kv.Value.CreatedTicks) >= _ttlThresholdTicks)
                    {
                        expired ??= new List<SpanKey>();
                        expired.Add(kv.Key);
                    }
                }
            }

            if (expired is null) continue;

            foreach (var key in expired)
            {
                SpanBucket? bucket;
                lock (stripe.Lock) { stripe.Buckets.Remove(key, out bucket); }
                if (bucket is null) continue;

                var flushed = bucket.FlushTo(_inner, traceFlags: null);
                Interlocked.Add(ref _totalCount, -flushed);
                EmitSignal(TailAlignedBufferSignalKind.EarlyFlushForTtl);
                ReturnBucket(bucket);
            }
        }
    }

    // ── force-flush / shutdown / dispose ──────────────────────────────────────

    protected override bool OnForceFlush(int timeoutMilliseconds)
    {
        var flushed = FlushAll();
        NotifyHeavyDrain(flushed);
        return _inner.ForceFlush(timeoutMilliseconds);
    }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        var flushed = FlushAll();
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
            var flushed = FlushAll();
            NotifyHeavyDrain(flushed);
            _inner.Dispose();
        }
        _disposed = true;
        base.Dispose(disposing);
    }

    private int FlushAll()
    {
        int total = 0;
        foreach (var stripe in _stripes)
        {
            List<SpanBucket>? buckets = null;
            lock (stripe.Lock)
            {
                if (stripe.Buckets.Count == 0) continue;
                buckets = new List<SpanBucket>(stripe.Buckets.Values);
                stripe.Buckets.Clear();
            }
            foreach (var bucket in buckets)
            {
                total += bucket.FlushTo(_inner, traceFlags: null);
                ReturnBucket(bucket);
            }
        }
        Interlocked.Add(ref _totalCount, -total);
        return total;
    }

    // ── bucket pool ────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SpanBucket RentBucket()
    {
        lock (_bucketPoolLock)
        {
            if (_bucketPool.Count > 0)
            {
                var b = _bucketPool.Pop();
                b.Reinitialize();
                return b;
            }
        }
        return new SpanBucket();
    }

    private void ReturnBucket(SpanBucket bucket)
    {
        // Don't pool buckets whose arrays ballooned — they'd hold large arrays indefinitely.
        if (bucket.ArraySize > BucketMaxPooledSize) return;
        lock (_bucketPoolLock)
        {
            if (_bucketPool.Count < BucketPoolCapacity)
                _bucketPool.Push(bucket);
        }
    }

    // ── stripe selection ───────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StripeState StripeFor(in SpanKey key)
        => _stripes[(key.GetHashCode() >>> 1) & StripeMask];

    // ── signals ────────────────────────────────────────────────────────────────

    private void EmitSignal(TailAlignedBufferSignalKind kind)
    {
        var cb = _options.OnSignal;
        if (cb is null) return;
        cb(new TailAlignedBufferSignal { Kind = kind, Depth = Volatile.Read(ref _totalCount) });
    }

    private void NotifyHeavyDrain(int flushed)
    {
        if (flushed <= 0 || _options.OnSignal is not { } cb) return;
        cb(new TailAlignedBufferSignal { Kind = TailAlignedBufferSignalKind.HeavyBufferFlush, Depth = flushed });
    }

    // ── diagnostics ───────────────────────────────────────────────────────────
    internal long LiveRetainCount;
    internal long CopyFallbackCount;

    // ── one-time initialization ───────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureInitializedOnce()
    {
        var p = ParentProvider;
        if (p is null) return;
        lock (_initLock)
        {
            p = ParentProvider;
            if (p is null || _initialized) return;
            if (!_poolCoerced)
            {
                LogRecordSharedPoolReflectionHelper.TryCoerceLoggerProviderToSharedLogRecordPool(p);
                _poolCoerced = true;
            }
            if (!ReferenceEquals(_parentForwarded, p))
            {
                ProcessorParentProvider.ForwardTo(_inner, p);
                _parentForwarded = p;
            }
            if (_poolCoerced && _parentForwarded is not null)
                _initialized = true;
        }
    }

    // ── static utilities ──────────────────────────────────────────────────────

    private static long DurationToStopwatchTicks(TimeSpan d)
    {
        if (d <= TimeSpan.Zero) return 0;
        var raw = d.Ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond);
        return double.IsInfinity(raw) || raw >= long.MaxValue ? long.MaxValue : (long)Math.Max(1, raw);
    }

    private static long ElapsedTicks(long later, long earlier)
    {
        var delta = unchecked(later - earlier);
        return delta >= 0 ? delta : 0;
    }

    // ── inner types ───────────────────────────────────────────────────────────

    /// <summary>
    /// One independent buffer partition. The stripe lock covers both the
    /// <see cref="Buckets"/> dictionary and every <see cref="SpanBucket.TryAppend"/>
    /// call, so <see cref="SpanBucket"/> itself needs no synchronisation.
    /// </summary>
    private sealed class StripeState
    {
        internal readonly object Lock = new();
        internal readonly Dictionary<SpanKey, SpanBucket> Buckets;
        internal StripeState(int initialCapacity)
            => Buckets = new Dictionary<SpanKey, SpanBucket>(capacity: initialCapacity);
    }

    /// <summary>
    /// Per-span log store. <b>Not thread-safe on its own</b> — all mutations
    /// (<see cref="TryAppend"/>) happen under the owning stripe's lock.
    /// <see cref="FlushTo"/> is called after the bucket has been removed from the stripe
    /// and is therefore exclusively owned by the flushing thread.
    /// Pre-allocated to 8 slots; resizes by doubling only when a span emits more logs
    /// than the current capacity. Pooled and reused via <see cref="RentBucket"/>/
    /// <see cref="ReturnBucket"/>.
    /// </summary>
    private sealed class SpanBucket
    {
        private const int InitialCapacity = 8;

        internal long CreatedTicks = Stopwatch.GetTimestamp();

        private (LogRecord Record, bool Retained)[] _items
            = new (LogRecord, bool)[InitialCapacity];
        private int _count;

        internal int ArraySize => _items.Length;

        /// <summary>Reset state for pool reuse — O(1), no allocation.</summary>
        internal void Reinitialize()
        {
            // _items slots were cleared to default by the previous FlushTo call.
            _count = 0;
            CreatedTicks = Stopwatch.GetTimestamp();
        }

        /// <summary>
        /// Append a log record. Returns <c>false</c> if the per-span cap is reached
        /// (caller should pass the record through immediately).
        /// Must be called under the owning stripe's lock.
        /// </summary>
        internal bool TryAppend(LogRecord record, bool retained, int maxPerSpan)
        {
            if (maxPerSpan > 0 && _count >= maxPerSpan) return false;
            if (_count == _items.Length)
                Array.Resize(ref _items, _items.Length * 2);
            _items[_count++] = (record, retained);
            return true;
        }

        /// <summary>
        /// Forward all buffered records to <paramref name="inner"/> and clear the bucket.
        /// Pass <c>null</c> for <paramref name="traceFlags"/> to leave flags unchanged
        /// (TTL / force-flush paths where the final sampling decision is unknown).
        /// No lock required — caller has exclusive ownership after stripe removal.
        /// </summary>
        internal int FlushTo(BaseProcessor<LogRecord> inner, ActivityTraceFlags? traceFlags)
        {
            for (var i = 0; i < _count; i++)
            {
                var (record, retained) = _items[i];
                if (traceFlags.HasValue) record.TraceFlags = traceFlags.Value;
                inner.OnEnd(record);
                if (retained) LogRecordSharedPoolReflectionHelper.ReturnAfterInnerBatchOnEnd(record);
                _items[i] = default; // release reference so GC can collect the LogRecord
            }
            var count = _count;
            _count = 0;
            return count;
        }
    }

    /// <summary>
    /// Buffer key: the specific span whose end event releases this bucket.
    /// Combining TraceId and SpanId gives a globally unique key without any hash
    /// collision between different traces that happen to share a SpanId.
    /// </summary>
    private readonly struct SpanKey : IEquatable<SpanKey>
    {
        private readonly ActivityTraceId _traceId;
        private readonly ActivitySpanId  _spanId;

        internal SpanKey(ActivityTraceId traceId, ActivitySpanId spanId)
        {
            _traceId = traceId;
            _spanId  = spanId;
        }

        public bool Equals(SpanKey other) => _traceId == other._traceId && _spanId == other._spanId;
        public override bool Equals(object? obj) => obj is SpanKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(_traceId, _spanId);
    }
}
