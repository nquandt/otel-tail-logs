using System.Collections.Generic;
using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OtelTailLogs.Internal;

namespace OtelTailLogs;

/// <summary>
/// Buffers correlated logs until matching span-end notifications arrive, then forwards copies to an inner processor (typically <see cref="BatchLogRecordExportProcessor"/>).
/// Logs without trace context are forwarded immediately. Never retains the live <see cref="LogRecord"/> from <see cref="OnEnd(LogRecord)"/>.
/// </summary>
public sealed class TailAlignedLogBufferProcessor : BaseProcessor<LogRecord>
{
    private readonly BaseProcessor<LogRecord> _inner;
    private readonly TraceLogCoordinationHub _hub;
    private readonly TailAlignedLogBufferOptions _options;
    private readonly object _gate = new();
    private readonly LinkedList<BufferedEntry> _queue = new();
    private readonly Dictionary<ActivityTraceId, int> _perTraceCounts = new();
    private readonly Timer? _ttlTimer;

    private bool _disposed;
    private int _distinctTraces;

    public TailAlignedLogBufferProcessor(
        BaseProcessor<LogRecord> innerProcessor,
        TraceLogCoordinationHub hub,
        TailAlignedLogBufferOptions options)
    {
        _inner = innerProcessor ?? throw new ArgumentNullException(nameof(innerProcessor));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        _hub.ActivityEnded += OnActivityEnded;

        if (_options.MaxRecordAge > TimeSpan.Zero && _options.TtlSweepInterval > TimeSpan.Zero)
        {
            var periodMs = (int)Math.Clamp(_options.TtlSweepInterval.TotalMilliseconds, 500, int.MaxValue);
            _ttlTimer = new Timer(_ => FlushExpiredByTtl(), null, periodMs, periodMs);
        }
    }

    public override void OnEnd(LogRecord data)
    {
        EnsureInnerParent(data);

        if (!HasTraceContext(data))
        {
            _inner.OnEnd(data);
            return;
        }

        LogRecord copy;
        try
        {
            copy = LogRecordCopyHelper.Copy(data);
        }
        catch (Exception)
        {
            EmitSignal(TailAlignedBufferSignalKind.BypassCopyFailed);
            _inner.OnEnd(data);
            return;
        }

        var activity = Activity.Current;
        var emitSpanId = data.SpanId;
        var parentSpanId = activity?.ParentSpanId ?? default;
        var traceId = data.TraceId;
        var now = DateTime.UtcNow;

        lock (_gate)
        {
            EnqueueCore(traceId, emitSpanId, parentSpanId, copy, now);
            EnforceGlobalCapacityUnlocked();
            EnforcePerTraceCapUnlocked(traceId);
            EnforceDistinctTraceCapUnlocked();
        }
    }

    protected override bool OnForceFlush(int timeoutMilliseconds)
    {
        FlushAllPendingToInner();
        return _inner.ForceFlush(timeoutMilliseconds);
    }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        FlushAllPendingToInner();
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
            _hub.ActivityEnded -= OnActivityEnded;
            FlushAllPendingToInner();
            _inner.Dispose();
        }

        _disposed = true;
        base.Dispose(disposing);
    }

    private void OnActivityEnded(object? sender, ActivitySpanEndedEventArgs e)
    {
        var ended = e.Detail;
        lock (_gate)
        {
            for (var node = _queue.First; node != null;)
            {
                var next = node.Next;
                if (ShouldFlush(node.Value, ended))
                {
                    PatchAndExportToInner(node.Value, ended);
                    _queue.Remove(node);
                    DecrementTraceCount(node.Value.TraceId);
                }

                node = next;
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

        lock (_gate)
        {
            for (var node = _queue.First; node != null;)
            {
                var next = node.Next;
                if (now - node.Value.EnqueuedUtc >= maxAge)
                {
                    _inner.OnEnd(node.Value.Copy);
                    _queue.Remove(node);
                    DecrementTraceCount(node.Value.TraceId);
                    EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForTtl);
                }

                node = next;
            }
        }
    }

    private bool HasTraceContext(LogRecord data)
        => data.TraceId != default;

    private void EnsureInnerParent(LogRecord _)
    {
        if (ParentProvider is not null)
        {
            ProcessorParentProvider.ForwardTo(_inner, ParentProvider);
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

    private void PatchAndExportToInner(BufferedEntry entry, ActivitySpanEnded ended)
    {
        entry.Copy.TraceFlags = ended.TraceFlags;
        _inner.OnEnd(entry.Copy);
    }

    private void EnqueueCore(
        ActivityTraceId traceId,
        ActivitySpanId emitSpanId,
        ActivitySpanId parentSpanId,
        LogRecord copy,
        DateTime enqueuedUtc)
    {
        if (!_perTraceCounts.TryGetValue(traceId, out var tc))
        {
            _perTraceCounts[traceId] = 1;
            _distinctTraces++;
        }
        else
        {
            _perTraceCounts[traceId] = tc + 1;
        }

        _queue.AddLast(new BufferedEntry(traceId, emitSpanId, parentSpanId, copy, enqueuedUtc));
    }

    private void DecrementTraceCount(ActivityTraceId traceId)
    {
        if (!_perTraceCounts.TryGetValue(traceId, out var c))
        {
            return;
        }

        if (c <= 1)
        {
            _perTraceCounts.Remove(traceId);
            _distinctTraces--;
        }
        else
        {
            _perTraceCounts[traceId] = c - 1;
        }
    }

    private void EnforceGlobalCapacityUnlocked()
    {
        var max = _options.MaxBufferedRecords;
        if (max <= 0)
        {
            return;
        }

        while (_queue.Count >= max && _queue.First is { } first)
        {
            _inner.OnEnd(first.Value.Copy);
            _queue.RemoveFirst();
            DecrementTraceCount(first.Value.TraceId);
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

        while (_perTraceCounts.GetValueOrDefault(traceId) > max)
        {
            if (!RemoveOldestForTrace(traceId))
            {
                break;
            }

            EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForPerTraceCap);
        }
    }

    private bool RemoveOldestForTrace(ActivityTraceId traceId)
    {
        for (var node = _queue.First; node != null; node = node.Next)
        {
            if (node.Value.TraceId != traceId)
            {
                continue;
            }

            _inner.OnEnd(node.Value.Copy);
            _queue.Remove(node);
            DecrementTraceCount(traceId);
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

        while (_distinctTraces > max && _queue.First is { } first)
        {
            _inner.OnEnd(first.Value.Copy);
            _queue.RemoveFirst();
            DecrementTraceCount(first.Value.TraceId);
            EmitSignalUnlocked(TailAlignedBufferSignalKind.EarlyFlushForDistinctTracesCap);
        }
    }

    private void FlushAllPendingToInner()
    {
        lock (_gate)
        {
            while (_queue.First is { } first)
            {
                _inner.OnEnd(first.Value.Copy);
                _queue.RemoveFirst();
                DecrementTraceCount(first.Value.TraceId);
            }
        }
    }

    private void EmitSignal(TailAlignedBufferSignalKind kind)
    {
        var cb = _options.OnSignal;
        if (cb is null)
        {
            return;
        }

        int depth;
        lock (_gate)
        {
            depth = _queue.Count;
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

        cb(new TailAlignedBufferSignal { Kind = kind, Depth = _queue.Count });
    }

    private sealed record BufferedEntry(
        ActivityTraceId TraceId,
        ActivitySpanId EmitSpanId,
        ActivitySpanId ParentSpanId,
        LogRecord Copy,
        DateTime EnqueuedUtc);
}
