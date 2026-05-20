using OpenTelemetry.Trace;

namespace SimpleExample;

/// <summary>
/// Extension methods for adding tail-based sampling to a tracing pipeline.
/// </summary>
public static class TailSamplingExtensions
{
    /// <summary>
    /// Configures <see cref="ParentBasedSampler"/> with a ratio root sampler and record-only fallback for
    /// unsampled parents. Does not add <see cref="TailSamplingProcessor"/> — use when you attach your own end processor.
    /// </summary>
    public static TracerProviderBuilder ApplyTailSamplingSampler(
        this TracerProviderBuilder builder,
        SamplingOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        if (!options.EnableTailSampling)
        {
            return builder;
        }

        var ratio = Math.Clamp(options.SamplingPercent / 100.0, 0.0, 1.0);
        var rootSampler = new TraceIdRatioBasedSampler(ratio);

        var sampler = new ParentBasedSampler(
            rootSampler,
            AlwaysOn,
            RecordOnly,
            AlwaysOn,
            RecordOnly);

        return builder.SetSampler(sampler);
    }

    /// <summary>
    /// Adds hybrid tail sampling: <see cref="ApplyTailSamplingSampler"/> plus <see cref="TailSamplingProcessor"/>.
    /// </summary>
    /// <returns>The same <see cref="TracerProviderBuilder"/> for chaining.</returns>
    public static TracerProviderBuilder AddTailSampling(
        this TracerProviderBuilder builder,
        SamplingOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        if (!options.EnableTailSampling)
        {
            return builder;
        }

        return builder.ApplyTailSamplingSampler(options)
            .AddProcessor(new TailSamplingProcessor());
    }

    private static readonly Sampler AlwaysOn = new AlwaysOnSampler();
    private static readonly Sampler RecordOnly = new RecordOnlySampler();
    private sealed class RecordOnlySampler : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
        {
            return new SamplingResult(SamplingDecision.RecordOnly);
        }
    }
}
