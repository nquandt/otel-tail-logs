namespace OtelTailLogs;

/// <summary>
/// <see cref="Microsoft.Extensions.Http.IHttpClientFactory"/> client name used by
/// <see cref="ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor"/> when binding HTTP/protobuf OTLP log export.
/// Register with <c>AddHttpClient(</c><see cref="OtlpLogExporter"/><c>)</c> on the same <c>IServiceCollection</c>.
/// </summary>
public static class OtelTailLogsHttpClients
{
    /// <summary>
    /// The named <see cref="System.Net.Http.HttpClient"/> used by
    /// <see cref="ServiceCollectionExtensions.CreateTailAlignedOtlpLogProcessor"/> for HTTP/Protobuf OTLP log export.
    /// Register with <c>services.AddHttpClient(OtelTailLogsHttpClients.OtlpLogExporter)</c>.
    /// </summary>
    public const string OtlpLogExporter = "OtlpLogExporter";
}
