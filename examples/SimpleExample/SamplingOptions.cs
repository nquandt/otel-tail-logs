namespace SimpleExample;

/// <summary>
/// Controls head vs hybrid tail sampling for traces.
/// </summary>
public sealed class SamplingOptions
{
    /// <summary>
    /// When <see langword="false"/>, no custom sampler or <see cref="TailSamplingProcessor"/> is registered.
    /// </summary>
    public bool EnableTailSampling { get; init; } = true;

    /// <summary>
    /// Head sampling probability for root spans, as a percentage from 0 through 100 (e.g. 50 means 50%).
    /// </summary>
    public double SamplingPercent { get; init; } = 50.0;
}
