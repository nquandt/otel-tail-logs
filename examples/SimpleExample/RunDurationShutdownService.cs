using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SimpleExample;

/// <summary>
/// When <c>SIMPLE_EXAMPLE_RUN_SECONDS</c> is set, stops the host after that many seconds so the process
/// exits cleanly (better for OTLP flush than <c>sleep</c> + <c>kill</c> in Docker).
/// </summary>
internal sealed class RunDurationShutdownService : BackgroundService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<RunDurationShutdownService> _logger;

    public RunDurationShutdownService(
        IHostApplicationLifetime lifetime,
        ILogger<RunDurationShutdownService> logger)
    {
        _lifetime = lifetime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var raw = Environment.GetEnvironmentVariable("SIMPLE_EXAMPLE_RUN_SECONDS");
        if (!int.TryParse(raw, out var seconds) || seconds <= 0)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _logger.LogInformation("Run duration {Seconds}s elapsed; stopping host.", seconds);
        _lifetime.StopApplication();
    }
}
