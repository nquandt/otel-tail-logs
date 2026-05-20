using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;

namespace OtelTailLogs;

/// <summary>
/// Log pipeline helpers that mirror <c>OpenTelemetry.Logs.OtlpLogExporterHelperExtensions.AddOtlpExporter</c>, but register
/// <see cref="TailAlignedLogBufferProcessor"/> around OTLP batch (or simple) export.
/// </summary>
/// <remarks>
/// <para>
/// OpenTelemetry does not expose the processor instance created by <c>AddOtlpExporter</c>, so you cannot reliably do
/// <c>AddProcessor(buffer)</c> and then <c>AddOtlpExporter</c> expecting the buffer to wrap only OTLP without duplicating
/// exporters or depending on undocumented ordering. Use <c>AddTailAlignedOtlpExporter</c> <strong>instead of</strong>
/// <c>AddOtlpExporter</c> for logs (one OTLP export path). A longer upstream wish list lives in <c>docs/opentelemetry-dotnet-log-pipeline.md</c>.
/// </para>
/// <para>
/// Requires <see cref="ServiceCollectionExtensions.AddTailAlignedLogBuffering(IServiceCollection, Action{TailAlignedLogBufferOptions}?)"/> on the same <c>IServiceCollection</c> so <see cref="TraceLogCoordinationHub"/> and buffer options are available.
/// For Http/protobuf OTLP, register <c>AddHttpClient(</c><see cref="OtelTailLogsHttpClients.OtlpLogExporter"/><c>)</c>.
/// </para>
/// </remarks>
public static class TailAlignedOtlpLoggerExtensions
{
    /// <inheritdoc cref="AddTailAlignedOtlpExporter(OpenTelemetryLoggerOptions, Action{OtlpExporterOptions, LogRecordExportProcessorOptions}?, bool)"/>
    public static OpenTelemetryLoggerOptions AddTailAlignedOtlpExporter(
        this OpenTelemetryLoggerOptions loggerOptions,
        Action<OtlpExporterOptions>? configureExporter,
        bool preferHttpClientFactory = true)
    {
        ArgumentNullException.ThrowIfNull(loggerOptions);
        return loggerOptions.AddTailAlignedOtlpExporter(
            configureExporter is null ? null : (e, _) => configureExporter(e),
            preferHttpClientFactory);
    }

    /// <summary>
    /// Registers a tail-aligned buffer processor that forwards to <see cref="OtlpLogExporter"/> with the same processor options
    /// shape as <c>AddOtlpExporter(Action&lt;OtlpExporterOptions, LogRecordExportProcessorOptions&gt;)</c>.
    /// </summary>
    public static OpenTelemetryLoggerOptions AddTailAlignedOtlpExporter(
        this OpenTelemetryLoggerOptions loggerOptions,
        Action<OtlpExporterOptions, LogRecordExportProcessorOptions>? configureExporterAndProcessor = null,
        bool preferHttpClientFactory = true)
    {
        ArgumentNullException.ThrowIfNull(loggerOptions);
        loggerOptions.AddProcessor(sp => ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor(
            sp,
            configureExporterAndProcessor,
            preferHttpClientFactory));
        return loggerOptions;
    }

    /// <inheritdoc cref="AddTailAlignedOtlpExporter(LoggerProviderBuilder, Action{OtlpExporterOptions, LogRecordExportProcessorOptions}?, bool)"/>
    public static LoggerProviderBuilder AddTailAlignedOtlpExporter(
        this LoggerProviderBuilder builder,
        Action<OtlpExporterOptions>? configureExporter,
        bool preferHttpClientFactory = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddTailAlignedOtlpExporter(
            configureExporter is null ? null : (e, _) => configureExporter(e),
            preferHttpClientFactory);
    }

    /// <summary>Same as <see cref="AddTailAlignedOtlpExporter(OpenTelemetryLoggerOptions, Action{OtlpExporterOptions, LogRecordExportProcessorOptions}?, bool)"/> for host <see cref="LoggerProviderBuilder"/>.</summary>
    public static LoggerProviderBuilder AddTailAlignedOtlpExporter(
        this LoggerProviderBuilder builder,
        Action<OtlpExporterOptions, LogRecordExportProcessorOptions>? configureExporterAndProcessor = null,
        bool preferHttpClientFactory = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddProcessor(sp => ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor(
            sp,
            configureExporterAndProcessor,
            preferHttpClientFactory));
    }
}
