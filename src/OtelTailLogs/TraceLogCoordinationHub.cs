using System.Diagnostics;

namespace OtelTailLogs;

/// <summary>
/// Singleton coordination point: trace processors publish completed activities; the log buffer subscribes.
/// Thread-safe event multicast.
/// </summary>
public sealed class TraceLogCoordinationHub
{
    private readonly object _sync = new();
    private Action<ActivitySpanEnded>? _spanEnded;
    private EventHandler<ActivitySpanEndedEventArgs>? _activityEnded;

    /// <summary>
    /// Zero-allocation path: synchronous callbacks receive <see cref="ActivitySpanEnded"/> by value (no <see cref="ActivitySpanEndedEventArgs"/> heap object).
    /// Prefer this for hot-span-end observers such as <see cref="TailAlignedLogBufferProcessor"/>.
    /// </summary>
    public event Action<ActivitySpanEnded>? SpanEnded
    {
        add
        {
            lock (_sync)
            {
                _spanEnded += value;
            }
        }

        remove
        {
            lock (_sync)
            {
                _spanEnded -= value;
            }
        }
    }

    public event EventHandler<ActivitySpanEndedEventArgs>? ActivityEnded
    {
        add
        {
            lock (_sync)
            {
                _activityEnded += value;
            }
        }

        remove
        {
            lock (_sync)
            {
                _activityEnded -= value;
            }
        }
    }

    /// <summary>Publishes span completion after tail sampling has updated the activity.</summary>
    public void NotifyActivityEnded(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);

        var detail = new ActivitySpanEnded(
            activity.TraceId,
            activity.SpanId,
            activity.ParentSpanId,
            activity.ActivityTraceFlags);

        EventHandler<ActivitySpanEndedEventArgs>? handler;
        Action<ActivitySpanEnded>? compact;
        lock (_sync)
        {
            compact = _spanEnded;
            handler = _activityEnded;
        }

        compact?.Invoke(detail);

        if (handler is not null)
        {
            handler.Invoke(this, new ActivitySpanEndedEventArgs { Detail = detail });
        }
    }
}
