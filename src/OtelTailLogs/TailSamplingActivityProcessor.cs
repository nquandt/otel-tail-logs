using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace OtelTailLogs;

/// <summary>
/// Shipped tail-sampling <see cref="Activity"/> processor: promotes <see cref="ActivityTraceFlags.Recorded"/> on tail errors (hybrid tail sampling)
/// and notifies <see cref="TraceLogCoordinationHub"/> on every span end so <see cref="TailAlignedLogBufferProcessor"/> can flush correlated logs with
/// up-to-date trace flags. Use <see cref="TailSamplingTracerProviderBuilderExtensions.AddTailSampling(TracerProviderBuilder, SamplingOptions)"/> to register it together with the sampler.
/// </summary>
public sealed class TailSamplingActivityProcessor : BaseProcessor<Activity>
{
    private readonly TraceLogCoordinationHub _hub;
    private readonly string _statusTagName;

    public TailSamplingActivityProcessor(TraceLogCoordinationHub hub, string statusTagName = "otel.status_code")
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _statusTagName = statusTagName;
    }

    public override void OnEnd(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);

        if (!activity.Recorded)
        {
            var isError = false;

            if (activity.Status == ActivityStatusCode.Error)
            {
                isError = true;
            }
            else
            {
                foreach (var tag in activity.EnumerateTagObjects())
                {
                    if (tag.Key == _statusTagName && string.Equals(tag.Value?.ToString(), "ERROR", StringComparison.Ordinal))
                    {
                        isError = true;
                        break;
                    }
                }
            }

            if (isError)
            {
                activity.ActivityTraceFlags |= ActivityTraceFlags.Recorded;
            }
        }

        _hub.NotifyActivityEnded(activity);
    }
}
