using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace OtelTailLogs;

/// <summary>
/// Hybrid tail sampling for traces, wired to <see cref="TraceLogCoordinationHub"/> so
/// <see cref="TailAlignedLogBufferProcessor"/> can release correlated logs. Prefer <see cref="AddTailSampling(TracerProviderBuilder, SamplingOptions)"/>.
/// </summary>
public static class TailSamplingTracerProviderBuilderExtensions
{
    /// <summary>
    /// Registers the supported tail-sampling setup for use with tail-aligned logs: head + parent-based samplers
    /// plus <see cref="TailSamplingActivityProcessor"/> (error promotion + hub notifications). Resolves
    /// <see cref="TraceLogCoordinationHub"/> from DI — register it via <see cref="ServiceCollectionExtensions.AddTailAlignedLogBuffering"/>.
    /// When <see cref="SamplingOptions.EnableTailSampling"/> is false, does nothing (supply your own span-end → hub wiring if you still buffer logs).
    /// </summary>
    public static TracerProviderBuilder AddTailSampling(this TracerProviderBuilder builder, SamplingOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        if (!options.EnableTailSampling)
        {
            return builder;
        }

        return builder
            .ApplyTailSamplingSampler(options)
            .AddProcessor(sp => new TailSamplingActivityProcessor(sp.GetRequiredService<TraceLogCoordinationHub>()));
    }

    /// <summary>
    /// Same as <see cref="AddTailSampling(TracerProviderBuilder, SamplingOptions)"/> but uses an explicit hub (tests, manual builds).
    /// </summary>
    public static TracerProviderBuilder AddTailSampling(
        this TracerProviderBuilder builder,
        SamplingOptions options,
        TraceLogCoordinationHub hub)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(hub);

        if (!options.EnableTailSampling)
        {
            return builder;
        }

        return builder
            .ApplyTailSamplingSampler(options)
            .AddProcessor(new TailSamplingActivityProcessor(hub));
    }

    /// <summary>
    /// Configures <see cref="ParentBasedSampler"/> with a ratio root sampler and record-only fallback for
    /// unsampled parents. Does not register <see cref="TailSamplingActivityProcessor"/> — use only if you provide your own activity processor that calls
    /// <see cref="TraceLogCoordinationHub.NotifyActivityEnded(System.Diagnostics.Activity)"/>.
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

    private static readonly Sampler AlwaysOn = new AlwaysOnSampler();

    private static readonly Sampler RecordOnly = new RecordOnlySampler();

    private sealed class RecordOnlySampler : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
            => new(SamplingDecision.RecordOnly);
    }
}
