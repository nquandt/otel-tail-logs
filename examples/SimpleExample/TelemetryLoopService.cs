using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SimpleExample;

public sealed class TelemetryLoopService : BackgroundService
{
    public const string ActivitySourceName = "SimpleExample";
    public const string MeterName = "SimpleExample";

    private static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> LoopIterations = Meter.CreateCounter<long>("simple_example.loop.iterations");

    private readonly ILogger<TelemetryLoopService> _logger;

    public TelemetryLoopService(ILogger<TelemetryLoopService> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                for (var i = 1; i <= 10; i++)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    // One root span per tick (no parent) — like handling a single message or request. Single StartActivity; no nested children.
                    using var work = ActivitySource.StartActivity(
                        "ProcessMessage",
                        ActivityKind.Consumer,
                        parentContext: default(ActivityContext));
                    work?.SetTag("iteration", i);
                    work?.SetTag("messaging.message_id", i.ToString());

                    if (i == 3)
                    {
                        work?.SetStatus(ActivityStatusCode.Error, "demo tail-sampled error");
                    }

                    _logger.LogInformation("Processed message {Iteration}", i);

                    LoopIterations.Add(1, new KeyValuePair<string, object?>("iteration", i));

                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful host shutdown (e.g. RunDurationShutdownService or SIGINT).
        }
    }
}
