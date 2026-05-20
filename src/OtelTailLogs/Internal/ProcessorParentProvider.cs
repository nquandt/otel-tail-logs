using System.Reflection;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace OtelTailLogs.Internal;

/// <summary>
/// Forwards <see cref="BaseProcessor{T}.SetParentProvider"/> to nested processors; required because that API is not overridable from external assemblies.
/// </summary>
internal static class ProcessorParentProvider
{
    private static readonly Action<BaseProcessor<LogRecord>, BaseProvider> SetParent = CreateSetter();

    private static Action<BaseProcessor<LogRecord>, BaseProvider> CreateSetter()
    {
        var method = typeof(BaseProcessor<LogRecord>).GetMethod(
            "SetParentProvider",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method is null)
        {
            throw new InvalidOperationException("OpenTelemetry BaseProcessor<LogRecord>.SetParentProvider not found; OTEL API may have changed.");
        }

        return (processor, provider) => method.Invoke(processor, [provider]);
    }

    public static void ForwardTo(BaseProcessor<LogRecord> inner, BaseProvider? provider)
    {
        if (inner == null || provider == null)
        {
            return;
        }

        SetParent(inner, provider);
    }
}
