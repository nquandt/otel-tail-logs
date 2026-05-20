using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;

namespace OtelTailLogs;

/// <summary>Registers <see cref="TraceLogCoordinationHub"/> and buffer options.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="TraceLogCoordinationHub"/> (singleton) and optional configuration for <see cref="TailAlignedLogBufferOptions"/>.
    /// </summary>
    public static IServiceCollection AddTailAlignedLogBuffering(
        this IServiceCollection services,
        Action<TailAlignedLogBufferOptions>? configureBuffer = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<TraceLogCoordinationHub>();
        if (configureBuffer is not null)
        {
            services.Configure(configureBuffer);
        }
        else
        {
            services.AddOptions<TailAlignedLogBufferOptions>();
        }

        return services;
    }

    /// <summary>
    /// Builds <see cref="TailAlignedLogBufferProcessor"/> wrapping OTLP batch (or simple) export, with optional <see cref="IHttpClientFactory"/> when registered (named client <c>OtlpLogExporter</c>).
    /// </summary>
    public static BaseProcessor<LogRecord> CreateTailAlignedOtlpLogProcessor(
        IServiceProvider serviceProvider,
        Action<OtlpExporterOptions, LogRecordExportProcessorOptions>? configureExporterAndProcessor = null,
        bool preferHttpClientFactory = true)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var hub = serviceProvider.GetRequiredService<TraceLogCoordinationHub>();
        var bufferOptions = serviceProvider.GetRequiredService<IOptions<TailAlignedLogBufferOptions>>().Value;

        var exporterOptions = new OtlpExporterOptions();
        var processorOptions = new LogRecordExportProcessorOptions();
        configureExporterAndProcessor?.Invoke(exporterOptions, processorOptions);

        if (preferHttpClientFactory)
        {
            TryBindHttpClientFactory(exporterOptions, serviceProvider);
        }

        var exporter = new OtlpLogExporter(exporterOptions);

        BaseProcessor<LogRecord> exportProcessor = processorOptions.ExportProcessorType == ExportProcessorType.Simple
            ? new SimpleLogRecordExportProcessor(exporter)
            : new BatchLogRecordExportProcessor(
                exporter,
                processorOptions.BatchExportProcessorOptions.MaxQueueSize,
                processorOptions.BatchExportProcessorOptions.ScheduledDelayMilliseconds,
                processorOptions.BatchExportProcessorOptions.ExporterTimeoutMilliseconds,
                processorOptions.BatchExportProcessorOptions.MaxExportBatchSize);

        return new TailAlignedLogBufferProcessor(exportProcessor, hub, bufferOptions);
    }

    private static void TryBindHttpClientFactory(OtlpExporterOptions exporterOptions, IServiceProvider serviceProvider)
    {
        if (exporterOptions.Protocol != OtlpExportProtocol.HttpProtobuf)
        {
            return;
        }

        var httpClientFactory = serviceProvider.GetService<IHttpClientFactory>();
        if (httpClientFactory is null)
        {
            return;
        }

        var timeoutMs = exporterOptions.TimeoutMilliseconds;
        exporterOptions.HttpClientFactory = () =>
        {
            var client = httpClientFactory.CreateClient("OtlpLogExporter");
            client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
            return client;
        };
    }
}
