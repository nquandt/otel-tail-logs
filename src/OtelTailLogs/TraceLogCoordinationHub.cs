using System.Diagnostics;
using System.Threading;

namespace OtelTailLogs;

/// <summary>
/// Singleton coordination point: trace processors publish completed activities; the log buffer subscribes.
/// Thread-safe multicast: subscribers mutate under <see cref="_sync"/> while <see cref="NotifyActivityEnded"/> reads volatile snapshots lock-free.
/// </summary>
public sealed class TraceLogCoordinationHub
{
    private readonly object _sync = new();
    private Action<ActivitySpanEnded>? _spanEndedBacking;
    private EventHandler<ActivitySpanEndedEventArgs>? _activityEndedBacking;

    private Action<ActivitySpanEnded>? _spanEndedPublished;

    private EventHandler<ActivitySpanEndedEventArgs>? _activityEndedPublished;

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
                _spanEndedBacking += value;
                Volatile.Write(ref _spanEndedPublished, _spanEndedBacking);
            }
        }

        remove
        {
            lock (_sync)
            {
                _spanEndedBacking -= value;
                Volatile.Write(ref _spanEndedPublished, _spanEndedBacking);
            }
        }
    }

    /// <summary>
    /// CLR event shape for compatibility. Allocates one <see cref="ActivitySpanEndedEventArgs"/> per
    /// span-end notification. Prefer <see cref="SpanEnded"/> for hot-path observers.
    /// </summary>
    public event EventHandler<ActivitySpanEndedEventArgs>? ActivityEnded
    {
        add
        {
            lock (_sync)
            {
                _activityEndedBacking += value;
                Volatile.Write(ref _activityEndedPublished, _activityEndedBacking);
            }
        }

        remove
        {
            lock (_sync)
            {
                _activityEndedBacking -= value;
                Volatile.Write(ref _activityEndedPublished, _activityEndedBacking);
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

        var compact = Volatile.Read(ref _spanEndedPublished);
        compact?.Invoke(detail);

        var wide = Volatile.Read(ref _activityEndedPublished);
        if (wide is not null)
        {
            wide.Invoke(this, new ActivitySpanEndedEventArgs { Detail = detail });
        }
    }
}
