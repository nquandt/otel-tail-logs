using System.Diagnostics;

namespace OtelTailLogs;

/// <summary>Immutable snapshot when an <see cref="Activity"/> ends (after tail sampling mutates flags).</summary>
public readonly record struct ActivitySpanEnded(
    ActivityTraceId TraceId,
    ActivitySpanId SpanId,
    ActivitySpanId ParentSpanId,
    ActivityTraceFlags TraceFlags);

public sealed class ActivitySpanEndedEventArgs : EventArgs
{
    public ActivitySpanEnded Detail { get; init; }
}
