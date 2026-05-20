using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace SimpleExample;

/// <summary>
/// A custom activity processor that implements tail-based sampling:
/// when a span completes, if it represents a failure, it forces the
/// <see cref="ActivityTraceFlags.Recorded"/> flag so the span is exported
/// even when head sampling only marked it as record-only.
/// </summary>
/// <remarks>
/// <para>
/// Pairs with <see cref="ParentBasedSampler"/> plus a <see cref="SamplingDecision.RecordOnly"/> fallback
/// (see <see href="https://opentelemetry.io/docs/languages/dotnet/traces/tail-based-sampling">OpenTelemetry tail-based sampling</see>).
/// Failures are detected via <see cref="ActivityStatusCode.Error"/> or the conventional
/// <c>otel.status_code</c> tag value <c>ERROR</c>.
/// </para>
/// </remarks>
public sealed class TailSamplingProcessor : BaseProcessor<Activity>
{
    private readonly string _statusTagName;

    /// <summary>
    /// Initializes a new instance of the <see cref="TailSamplingProcessor"/> class.
    /// </summary>
    /// <param name="statusTagName">Tag name to inspect for OTLP-style error encoding (default <c>otel.status_code</c>).</param>
    public TailSamplingProcessor(string statusTagName = "otel.status_code")
    {
        _statusTagName = statusTagName;
    }

    /// <inheritdoc />
    public override void OnEnd(Activity activity)
    {
        if (activity.Recorded)
        {
            return;
        }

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
}
