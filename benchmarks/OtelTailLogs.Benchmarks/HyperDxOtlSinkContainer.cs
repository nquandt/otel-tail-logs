using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace OtelTailLogs.Benchmarks;

/// <summary>Starts the same HyperDX local image as <c>docker-compose.yml</c> (OTLP HTTP on 4318).</summary>
internal static class HyperDxOtlSinkContainer
{
    internal const string DefaultImage = "docker.hyperdx.io/hyperdx/hyperdx-local:latest";

    internal static IContainer Create(string? image = null)
    {
        image ??= Environment.GetEnvironmentVariable("BENCHMARK_HYPERDX_IMAGE") ?? DefaultImage;

        return new ContainerBuilder()
            .WithImage(image)
            .WithEnvironment("USAGE_STATS_ENABLED", "false")
            .WithPortBinding(4318, assignRandomHostPort: true)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilInternalTcpPortIsAvailable(
                        4318,
                        w => w.WithTimeout(TimeSpan.FromMinutes(6))))
            .Build();
    }

    internal static string GetOtlpBaseUrl(IContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        // Mapped port is on the test host; use localhost unless overridden (e.g. remote Docker).
        var host = Environment.GetEnvironmentVariable("BENCHMARK_DOCKER_HOST") ?? "localhost";
        var port = container.GetMappedPublicPort(4318);
        return $"http://{host}:{port}".TrimEnd('/');
    }
}
