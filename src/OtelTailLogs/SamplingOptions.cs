namespace OtelTailLogs;

/// <summary>Head sampling percentages and tail sampling enablement.</summary>
public sealed class SamplingOptions
{
    public bool EnableTailSampling { get; set; }

    /// <summary>Root span sampling probability from 0–100 (percent).</summary>
    public double SamplingPercent { get; set; } = 50.0;
}
