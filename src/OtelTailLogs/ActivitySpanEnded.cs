using System.Diagnostics;

namespace OtelTailLogs;

/// <summary>
/// Immutable snapshot of a completed <see cref="Activity"/> captured after tail-sampling has applied
/// any flag mutations. Passed by value to <see cref="TraceLogCoordinationHub.SpanEnded"/> subscribers.
/// </summary>
public readonly record struct ActivitySpanEnded(
    ActivityTraceId TraceId,
    ActivitySpanId SpanId,
    ActivitySpanId ParentSpanId,
    ActivityTraceFlags TraceFlags);

/// <summary>
/// <see cref="EventArgs"/> wrapper for <see cref="ActivitySpanEnded"/> used by the
/// <see cref="TraceLogCoordinationHub.ActivityEnded"/> CLR event. Prefer
/// <see cref="TraceLogCoordinationHub.SpanEnded"/> (zero-allocation) for hot-path observers.
/// </summary>
public sealed class ActivitySpanEndedEventArgs : EventArgs
{
    public ActivitySpanEnded Detail { get; init; }
}
