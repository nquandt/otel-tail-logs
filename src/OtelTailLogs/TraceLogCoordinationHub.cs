using System.Diagnostics;

namespace OtelTailLogs;

/// <summary>
/// Singleton coordination point: trace processors publish completed activities; the log buffer subscribes.
/// Thread-safe event multicast.
/// </summary>
public sealed class TraceLogCoordinationHub
{
    private readonly object _sync = new();
    private EventHandler<ActivitySpanEndedEventArgs>? _activityEnded;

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
        lock (_sync)
        {
            handler = _activityEnded;
        }

        if (handler is null)
        {
            return;
        }

        handler.Invoke(this, new ActivitySpanEndedEventArgs { Detail = detail });
    }
}
