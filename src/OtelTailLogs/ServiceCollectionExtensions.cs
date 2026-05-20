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
    /// Registers <see cref="TraceLogCoordinationHub"/> (singleton) and <see cref="TailAlignedLogBufferOptions"/>.
    /// Required for both tail-aligned logs and <see cref="TailSamplingTracerProviderBuilderExtensions.AddTailSampling(OpenTelemetry.Trace.TracerProviderBuilder, SamplingOptions)"/> (span-end → hub).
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
    /// Builds <see cref="TailAlignedLogBufferProcessor"/> wrapping OTLP batch (or simple) export, with optional <see cref="IHttpClientFactory"/> when registered (named client <see cref="OtelTailLogsHttpClients.OtlpLogExporter"/>).
    /// Prefer <see cref="TailAlignedOtlpLoggerExtensions.AddTailAlignedOtlpExporter(OpenTelemetryLoggerOptions, Action{OtlpExporterOptions, LogRecordExportProcessorOptions}?, bool)"/> when configuring <c>AddOpenTelemetry().WithLogging</c>; use this factory when you need a custom <c>Func&lt;IServiceProvider, …&gt;</c> processor registration.
    /// </summary>
    public static BaseProcessor<LogRecord> CreateTailAlignedOtlpLogProcessor(
        IServiceProvider serviceProvider,
        Action<OtlpExporterOptions, LogRecordExportProcessorOptions>? configureExporterAndProcessor = null,
        bool preferHttpClientFactory = true)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        TraceLogCoordinationHub hub;
        TailAlignedLogBufferOptions bufferOptions;
        try
        {
            hub = serviceProvider.GetRequiredService<TraceLogCoordinationHub>();
            bufferOptions = serviceProvider.GetRequiredService<IOptions<TailAlignedLogBufferOptions>>().Value;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                "Tail-aligned OTLP logging requires services.AddTailAlignedLogBuffering() on the same IServiceCollection (registers TraceLogCoordinationHub and TailAlignedLogBufferOptions). Call it before AddOpenTelemetry().",
                ex);
        }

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
            var client = httpClientFactory.CreateClient(OtelTailLogsHttpClients.OtlpLogExporter);
            client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
            return client;
        };
    }
}
