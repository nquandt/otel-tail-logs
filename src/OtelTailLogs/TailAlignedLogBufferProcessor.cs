using System.Collections.Generic;
using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OtelTailLogs.Internal;

namespace OtelTailLogs;

/// <summary>
/// Buffers correlated logs until matching span-end notifications arrive, then forwards to an inner processor (typically <see cref="BatchLogRecordExportProcessor"/>).
/// Logs without trace context are forwarded immediately.
/// When the inner processor is a batch exporter and the logger uses the SDK shared <see cref="LogRecord"/> pool,
/// buffered logs retain the live pooled instance (via refcount) instead of calling <see cref="LogRecordCopyHelper.Copy(OpenTelemetry.Logs.LogRecord)"/>.
/// Otherwise falls back to a full copy for correctness (e.g. thread-static pool with <see cref="SimpleLogRecordExportProcessor"/>).
/// </summary>
/// <remarks>
/// Locking: <see cref="_bufferLock"/> guards the FIFO + trace chains + entry pool. Parent/provider reflection uses
/// <see cref="_initializationLock"/> — never acquired while holding <see cref="_bufferLock"/>.
/// </remarks>
public sealed class TailAlignedLogBufferProcessor : BaseProcessor<LogRecord>
{
    private readonly BaseProcessor<LogRecord> _inner;
    private readonly TraceLogCoordinationHub _hub;
    private readonly TailAlignedLogBufferOptions _options;

    /// <summary>Protects buffer graph: global FIFO, trace chains, entry pool.</summary>
    private readonly object _bufferLock = new();

    /// <summary>Parent provider forward + shared pool coercion (never take while holding <see cref="_bufferLock"/>).</summary>
    private readonly object _initializationLock = new();
    private readonly Stack<BufferedEntry> _bufferedEntryPool = new();
    private readonly int _bufferedEntryPoolCapacity;
    private readonly LinkedList<BufferedEntry> _globalQueue = new();
    private readonly Dictionary<ActivityTraceId, TraceChain> _byTrace = new();
    private readonly Timer? _ttlTimer;

    private bool _disposed;
    private BaseProvider? _innerParentForwarded;
    private bool _loggerProviderCoercedForSharedPool;

    public TailAlignedLogBufferProcessor(
        BaseProcessor<LogRecord> innerProcessor,
        TraceLogCoordinationHub hub,
        TailAlignedLogBufferOptions options)
    {
        _inner = innerProcessor ?? throw new ArgumentNullException(nameof(innerProcessor));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        _bufferedEntryPoolCapacity = _options.MaxBufferedRecords > 0
            ? Math.Min(512, Math.Max(32, _options.MaxBufferedRecords))
            : 512;

        _hub.SpanEnded += OnSpanEnded;

        if (_options.MaxRecordAge > TimeSpan.Zero && _options.TtlSweepInterval > TimeSpan.Zero)
        {
            var periodMs = (int)Math.Clamp(_options.TtlSweepInterval.TotalMilliseconds, 500, int.MaxValue);
            _ttlTimer = new Timer(_ => FlushExpiredByTtl(), null, periodMs, periodMs);
        }
    }

    public override void OnEnd(LogRecord data)
    {
        EnsureLoggerProviderUsesSharedPoolWhenInnerIsBatch();
        EnsureInnerParentForwardedOnce();

        if (!HasTraceContext(data))
        {
            _inner.OnEnd(data);
            return;
        }

        LogRecord record;
        bool retainedLiveFromSharedPool;
        if (LogRecordSharedPoolReflectionHelper.TryRetainLiveForTailBuffer(data, out record))
        {
            retainedLiveFromSharedPool = true;
        }
        else
        {
            try
            {
                record = LogRecordCopyHelper.Copy(data);
            }
            catch (Exception)
            {
                EmitSignal(TailAlignedBufferSignalKind.BypassCopyFailed);
                _inner.OnEnd(data);
                return;
            }

            retainedLiveFromSharedPool = false;
        }

        var activity = Activity.Current;
        var emitSpanId = data.SpanId;
        var parentSpanId = activity?.ParentSpanId ?? default;
        var traceId = data.TraceId;
        var now = DateTime.UtcNow;

        lock (_bufferLock)
        {
            EnqueueCore(traceId, emitSpanId, parentSpanId, record, retainedLiveFromSharedPool, now);
            EnforceGlobalCapacityUnlocked();
            EnforcePerTraceCapUnlocked(traceId);
            EnforceDistinctTraceCapUnlocked();
        }
    }

    protected override bool OnForceFlush(int timeoutMilliseconds)
    {
        NotifyHeavyDrainIfNeeded(FlushAllPendingToInner());
        return _inner.ForceFlush(timeoutMilliseconds);
    }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        NotifyHeavyDrainIfNeeded(FlushAllPendingToInner());
        return _inner.Shutdown(timeoutMilliseconds);
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _ttlTimer?.Dispose();
            _hub.SpanEnded -= OnSpanEnded;
            NotifyHeavyDrainIfNeeded(FlushAllPendingToInner());
            _inner.Dispose();
        }

        _disposed = true;
        base.Dispose(disposing);
    }

    private void OnSpanEnded(ActivitySpanEnded ended)
    {
        lock (_bufferLock)
        {
            if (!_byTrace.TryGetValue(ended.TraceId, out var chain) || chain.Head is null)
            {
                return;
            }

            for (var entry = chain.Head; entry is not null;)
            {
                var next = entry.NextInTrace;
                if (ShouldFlush(entry, ended))
                {
                    (entry.Record ?? throw new InvalidOperationException("Buffered entry missing record.")).TraceFlags =
                        ended.TraceFlags;
                    ForwardBufferedToInnerUnlocked(entry);
                    DetachEntryUnlocked(entry);
                    if (!_byTrace.TryGetValue(ended.TraceId, out chain) || chain.Head is null)
                    {
                        break;
                    }
                }

                entry = next;
            }
        }
    }

    private void FlushExpiredByTtl()
    {
        if (_disposed)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var maxAge = _options.MaxRecordAge;
        if (maxAge <= TimeSpan.Zero)
        {
            return;
        }

        lock (_bufferLock)
        {
            for (var node = _globalQueue.First; node != null;)
            {
                var next = node.Next;
                var entry = node.Value;
                if (now - entry.EnqueuedUtc >= maxAge)
                {
                    ForwardBufferedToInnerUnlocked(entry);
                    DetachEntryUnlocked(entry);
                    EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForTtl);
                }

                node = next;
            }
        }
    }

    private bool HasTraceContext(LogRecord data)
        => data.TraceId != default;

    /// <summary>OpenTelemetry sets the parent provider once; forwarding repeatedly invokes reflection on every log.</summary>
    private void EnsureInnerParentForwardedOnce()
    {
        var p = ParentProvider;
        if (p is null)
        {
            return;
        }

        if (ReferenceEquals(_innerParentForwarded, p))
        {
            return;
        }

        lock (_initializationLock)
        {
            p = ParentProvider;
            if (p is null || ReferenceEquals(_innerParentForwarded, p))
            {
                return;
            }

            ProcessorParentProvider.ForwardTo(_inner, p);
            _innerParentForwarded = p;
        }
    }

    private bool ShouldFlush(BufferedEntry entry, ActivitySpanEnded ended)
    {
        if (entry.TraceId != ended.TraceId)
        {
            return false;
        }

        return _options.FlushTrigger switch
        {
            TailAlignedFlushTrigger.OnEmitSpanEnd => entry.EmitSpanId.Equals(ended.SpanId),
            TailAlignedFlushTrigger.OnParentSpanEnd => entry.ParentSpanId.Equals(ended.SpanId),
            _ => entry.EmitSpanId.Equals(ended.SpanId),
        };
    }

    private void EnqueueCore(
        ActivityTraceId traceId,
        ActivitySpanId emitSpanId,
        ActivitySpanId parentSpanId,
        LogRecord record,
        bool retainedLiveFromSharedPool,
        DateTime enqueuedUtc)
    {
        var entry = RentBufferedEntryUnlocked();
        entry.TraceId = traceId;
        entry.EmitSpanId = emitSpanId;
        entry.ParentSpanId = parentSpanId;
        entry.Record = record;
        entry.RetainedLiveFromSharedPool = retainedLiveFromSharedPool;
        entry.EnqueuedUtc = enqueuedUtc;
        entry.GlobalNode = null;

        var node = _globalQueue.AddLast(entry);
        entry.GlobalNode = node;

        if (!_byTrace.TryGetValue(traceId, out var chain))
        {
            chain = new TraceChain { Head = entry, Tail = entry, Count = 1 };
            _byTrace[traceId] = chain;
        }
        else
        {
            chain.Tail!.NextInTrace = entry;
            entry.PrevInTrace = chain.Tail;
            chain.Tail = entry;
            chain.Count++;
            _byTrace[traceId] = chain;
        }
    }

    /// <summary>Removes <paramref name="entry"/> from the global FIFO queue and per-trace chain (under <see cref="_bufferLock"/>). Does not export.</summary>
    private void DetachEntryUnlocked(BufferedEntry entry)
    {
        var node = entry.GlobalNode;
        if (node is not null)
        {
            _globalQueue.Remove(node);
            entry.GlobalNode = null;
        }

        if (!_byTrace.TryGetValue(entry.TraceId, out var chain))
        {
            ReturnBufferedEntryToPoolIfRoomUnlocked(entry);
            return;
        }

        if (entry.PrevInTrace is not null)
        {
            entry.PrevInTrace.NextInTrace = entry.NextInTrace;
        }
        else
        {
            chain.Head = entry.NextInTrace;
        }

        if (entry.NextInTrace is not null)
        {
            entry.NextInTrace.PrevInTrace = entry.PrevInTrace;
        }
        else
        {
            chain.Tail = entry.PrevInTrace;
        }

        chain.Count--;
        entry.PrevInTrace = null;
        entry.NextInTrace = null;

        if (chain.Count <= 0 || chain.Head is null)
        {
            _byTrace.Remove(entry.TraceId);
        }
        else
        {
            _byTrace[entry.TraceId] = chain;
        }

        ReturnBufferedEntryToPoolIfRoomUnlocked(entry);
    }

    private BufferedEntry RentBufferedEntryUnlocked()
    {
        return _bufferedEntryPool.Count > 0 ? _bufferedEntryPool.Pop() : new BufferedEntry();
    }

    private void ReturnBufferedEntryToPoolIfRoomUnlocked(BufferedEntry entry)
    {
        if (_bufferedEntryPool.Count >= _bufferedEntryPoolCapacity)
        {
            return;
        }

        entry.Record = null;
        entry.RetainedLiveFromSharedPool = false;
        entry.GlobalNode = null;
        entry.PrevInTrace = null;
        entry.NextInTrace = null;
        _bufferedEntryPool.Push(entry);
    }

    private void EnforceGlobalCapacityUnlocked()
    {
        var max = _options.MaxBufferedRecords;
        if (max <= 0)
        {
            return;
        }

        while (_globalQueue.Count >= max && _globalQueue.First is { Value: { } head })
        {
            ForwardBufferedToInnerUnlocked(head);
            DetachEntryUnlocked(head);
            EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForCapacity);
        }
    }

    private void EnforcePerTraceCapUnlocked(ActivityTraceId traceId)
    {
        var max = _options.MaxBufferedLogsPerTrace;
        if (max <= 0)
        {
            return;
        }

        while (_byTrace.TryGetValue(traceId, out var chain) && chain.Count > max)
        {
            if (!RemoveOldestForTraceUnlocked(traceId))
            {
                break;
            }

            EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForPerTraceCap);
        }
    }

    private bool RemoveOldestForTraceUnlocked(ActivityTraceId traceId)
    {
        for (var node = _globalQueue.First; node != null; node = node.Next)
        {
            var entry = node.Value;
            if (entry.TraceId != traceId)
            {
                continue;
            }

            ForwardBufferedToInnerUnlocked(entry);
            DetachEntryUnlocked(entry);
            return true;
        }

        return false;
    }

    private void EnforceDistinctTraceCapUnlocked()
    {
        var max = _options.MaxDistinctPendingTraces;
        if (max <= 0)
        {
            return;
        }

        while (_byTrace.Count > max && _globalQueue.First is { Value: { } head })
        {
            ForwardBufferedToInnerUnlocked(head);
            DetachEntryUnlocked(head);
            EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForDistinctTracesCap);
        }
    }

    private int FlushAllPendingToInner()
    {
        var flushed = 0;
        lock (_bufferLock)
        {
            while (_globalQueue.First is { Value: { } head })
            {
                ForwardBufferedToInnerUnlocked(head);
                DetachEntryUnlocked(head);
                flushed++;
            }
        }

        return flushed;
    }

    /// <summary>Emitted after a full synchronous drain initiated from force-flush/shutdown/dispose (<see cref="TailAlignedBufferSignalKind.HeavyBufferFlush"/>); <see cref="TailAlignedBufferSignal.Depth"/> is records flushed.</summary>
    private void NotifyHeavyDrainIfNeeded(int flushedRecords)
    {
        var cb = _options.OnSignal;
        if (cb is null || flushedRecords <= 0)
        {
            return;
        }

        cb(new TailAlignedBufferSignal { Kind = TailAlignedBufferSignalKind.HeavyBufferFlush, Depth = flushedRecords });
    }

    private void EmitSignal(TailAlignedBufferSignalKind kind)
    {
        var cb = _options.OnSignal;
        if (cb is null)
        {
            return;
        }

        int depth;
        lock (_bufferLock)
        {
            depth = _globalQueue.Count;
        }

        cb(new TailAlignedBufferSignal { Kind = kind, Depth = depth });
    }

    private void EmitSignalUnlocked(TailAlignedBufferSignalKind kind)
    {
        var cb = _options.OnSignal;
        if (cb is null)
        {
            return;
        }

        cb(new TailAlignedBufferSignal { Kind = kind, Depth = _globalQueue.Count });
    }

    /// <summary>Mimics <see cref="LoggerSdk"/> returning the record after the inner batch raises refcount.</summary>
    private void ForwardBufferedToInnerUnlocked(BufferedEntry entry)
    {
        var record = entry.Record ?? throw new InvalidOperationException("Buffered entry has no record to forward.");
        _inner.OnEnd(record);
        if (entry.RetainedLiveFromSharedPool)
        {
            LogRecordSharedPoolReflectionHelper.ReturnAfterInnerBatchOnEnd(record);
        }
    }

    /// <summary>Forces shared <see cref="LogRecord"/> rentals when this buffer wraps batch export (SDK only auto-switches pool for top-level batch).</summary>
    private void EnsureLoggerProviderUsesSharedPoolWhenInnerIsBatch()
    {
        if (_loggerProviderCoercedForSharedPool || _inner is not BatchLogRecordExportProcessor)
        {
            return;
        }

        var p = ParentProvider;
        if (p is null)
        {
            return;
        }

        lock (_initializationLock)
        {
            if (_loggerProviderCoercedForSharedPool)
            {
                return;
            }

            LogRecordSharedPoolReflectionHelper.TryCoerceLoggerProviderToSharedLogRecordPool(p);
            _loggerProviderCoercedForSharedPool = true;
        }
    }

    private struct TraceChain
    {
        public BufferedEntry? Head;
        public BufferedEntry? Tail;
        public int Count;
    }

    /// <remarks>Pooled up to <see cref="_bufferedEntryPoolCapacity"/> idle instances to reduce buffering Gen0 churn.</remarks>
    private sealed class BufferedEntry
    {
        public ActivityTraceId TraceId { get; set; }

        public ActivitySpanId EmitSpanId { get; set; }

        public ActivitySpanId ParentSpanId { get; set; }

        public LogRecord? Record { get; set; }

        public bool RetainedLiveFromSharedPool { get; set; }

        public DateTime EnqueuedUtc { get; set; }

        public LinkedListNode<BufferedEntry>? GlobalNode { get; set; }

        public BufferedEntry? PrevInTrace { get; set; }

        public BufferedEntry? NextInTrace { get; set; }
    }
}
