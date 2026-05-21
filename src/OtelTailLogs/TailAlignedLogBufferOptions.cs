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
/// Memory and behaviour bounds for <see cref="TailAlignedLogBufferProcessor"/>.
/// </summary>
/// <remarks>
/// On global cap overflow, new logs pass through to the inner processor immediately rather
/// than evicting buffered entries — data is never lost. On per-span cap overflow, the oldest
/// log in that span is dropped to make room for the newest.
/// On copy/reflection errors, the live record is passed through without buffering (fail-open).
/// </remarks>
public sealed class TailAlignedLogBufferOptions
{
    /// <summary>Maximum number of log records held in the buffer pending span-end flush, globally.</summary>
    public int MaxBufferedRecords { get; set; } = 2048;

    /// <summary>Maximum buffered logs allowed per <see cref="System.Diagnostics.Activity.TraceId"/>.</summary>
    public int MaxBufferedLogsPerTrace { get; set; } = 256;

    /// <summary>
    /// Pre-sizes the internal per-stripe dictionaries to reduce rehashing under
    /// sustained load with many concurrent traces. This is <b>not</b> a hard cap.
    /// To bound total memory, rely on <see cref="MaxBufferedRecords"/>.
    /// </summary>
    public int MaxDistinctPendingTraces { get; set; } = 1024;

    /// <summary>
    /// Maximum time a buffered record waits for its span to end before being flushed regardless.
    /// Set to <see cref="TimeSpan.Zero"/> to disable TTL eviction (entries only leave on span-end
    /// or global cap eviction). Default 30 seconds.
    /// </summary>
    public TimeSpan MaxRecordAge { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Wall-clock interval for a lightweight TTL sweep (single timer).</summary>
    public TimeSpan TtlSweepInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>When to release buffered logs relative to completed activities.</summary>
    public TailAlignedFlushTrigger FlushTrigger { get; set; } = TailAlignedFlushTrigger.OnEmitSpanEnd;

    /// <summary>
    /// Obsolete — has no effect. The rewritten processor always delivers synchronously on the
    /// span-end thread, outside all locks, which is strictly better for allocation and GC.
    /// The property is retained for source compatibility; it will be removed in a future major version.
    /// </summary>
    [Obsolete("DeferInnerDeliveriesToThreadPool has no effect. The processor always delivers synchronously. Remove this property from your configuration.")]
    public bool DeferInnerDeliveriesToThreadPool { get; set; } = true;

    /// <summary>Optional callback for low-allocation pressure signals (tests / metrics).</summary>
    public Action<TailAlignedBufferSignal>? OnSignal { get; set; }
}

/// <summary>Signals emitted by <see cref="TailAlignedLogBufferProcessor"/> for observability.</summary>
public readonly struct TailAlignedBufferSignal
{
    /// <summary>The kind of event that triggered this signal.</summary>
    public TailAlignedBufferSignalKind Kind { get; init; }

    /// <summary>
    /// Context-dependent depth: buffer entry count at the time of the signal for eviction/TTL kinds;
    /// number of entries drained for <see cref="TailAlignedBufferSignalKind.HeavyBufferFlush"/>.
    /// </summary>
    public int Depth { get; init; }
}

public enum TailAlignedBufferSignalKind
{
    EarlyFlushForCapacity,
    EarlyFlushForTtl,
    EarlyFlushForPerTraceCap,
    /// <summary>Obsolete — never emitted. Distinct-trace enforcement was removed in the processor rewrite; <see cref="TailAlignedLogBufferOptions.MaxDistinctPendingTraces"/> is now a dictionary pre-sizing hint only.</summary>
    [Obsolete("EarlyFlushForDistinctTracesCap is never emitted. MaxDistinctPendingTraces is a pre-sizing hint, not a hard cap.")]
    EarlyFlushForDistinctTracesCap,
    BypassCopyFailed,
    /// <summary>Emitted after drain from <see cref="TailAlignedLogBufferProcessor"/> force flush shutdown or dispose; see <see cref="TailAlignedBufferSignal.Depth"/> for count flushed.</summary>
    HeavyBufferFlush,
}
