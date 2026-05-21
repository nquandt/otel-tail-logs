namespace OtelTailLogs;

/// <summary>Head sampling percentages and tail sampling enablement.</summary>
public sealed class SamplingOptions
{
    /// <summary>
    /// When <c>true</c>, registers <see cref="TailSamplingActivityProcessor"/> and a
    /// <see cref="ParentBasedSampler"/> wrapping <see cref="TraceIdRatioBasedSampler"/>.
    /// When <c>false</c>, <see cref="TailSamplingTracerProviderBuilderExtensions.AddTailSampling(OpenTelemetry.Trace.TracerProviderBuilder, SamplingOptions)"/> is a no-op.
    /// </summary>
    public bool EnableTailSampling { get; set; }

    /// <summary>Root span sampling probability from 0–100 (percent). Values outside this range are clamped. Default 50.</summary>
    public double SamplingPercent { get; set; } = 50.0;
}
