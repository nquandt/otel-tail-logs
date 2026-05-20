namespace OtelTailLogs;

/// <summary>
/// Controls which span completion event releases buffered logs for a trace.
/// </summary>
public enum TailAlignedFlushTrigger
{
    /// <summary>Flush logs whose emit-time <see cref="System.Diagnostics.Activity.SpanId"/> equals the ended span.</summary>
    OnEmitSpanEnd = 0,

    /// <summary>Flush logs captured with <c>ParentSpanId</c> equal to the ended span (e.g. logs emitted in children when the parent ends).</summary>
    OnParentSpanEnd = 1,
}

/// <summary>
/// Memory and behavior bounds for <see cref="TailAlignedLogBufferProcessor"/>.
/// All limits are hard caps: the processor never grows unbounded while buffering.
/// </summary>
/// <remarks>
/// Under pressure the buffer flushes oldest entries first (FIFO) to make room.
/// On copy/reflection errors, the live record is passed through without buffering (fail-open).
/// </remarks>
public sealed class TailAlignedLogBufferOptions
{
    /// <summary>Maximum number of copied log records held pending flush globally.</summary>
    public int MaxBufferedRecords { get; set; } = 2048;

    /// <summary>Maximum buffered logs allowed per <see cref="System.Diagnostics.Activity.TraceId"/>.</summary>
    public int MaxBufferedLogsPerTrace { get; set; } = 256;

    /// <summary>Maximum distinct trace IDs with pending entries before oldest-trace entries are flushed.</summary>
    public int MaxDistinctPendingTraces { get; set; } = 1024;

    /// <summary>After this duration from enqueue, a record is flushed even if no span end was observed.</summary>
    public TimeSpan MaxRecordAge { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Wall-clock interval for a lightweight TTL sweep (single timer).</summary>
    public TimeSpan TtlSweepInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>When to release buffered logs relative to completed activities.</summary>
    public TailAlignedFlushTrigger FlushTrigger { get; set; } = TailAlignedFlushTrigger.OnEmitSpanEnd;

    /// <summary>Optional callback for low-allocation pressure signals (tests / metrics).</summary>
    public Action<TailAlignedBufferSignal>? OnSignal { get; set; }
}

/// <summary>Signals emitted by <see cref="TailAlignedLogBufferProcessor"/> for observability.</summary>
public readonly struct TailAlignedBufferSignal
{
    public TailAlignedBufferSignalKind Kind { get; init; }
    public int Depth { get; init; }
}

public enum TailAlignedBufferSignalKind
{
    EarlyFlushForCapacity,
    EarlyFlushForTtl,
    EarlyFlushForPerTraceCap,
    EarlyFlushForDistinctTracesCap,
    BypassCopyFailed,
    /// <summary>Emitted after drain from <see cref="TailAlignedLogBufferProcessor"/> force flush shutdown or dispose; see <see cref="TailAlignedBufferSignal.Depth"/> for count flushed.</summary>
    HeavyBufferFlush,
}
