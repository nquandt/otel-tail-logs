using System.Reflection;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace OtelTailLogs.Internal;

/// <summary>
/// Forwards <see cref="BaseProcessor{T}.SetParentProvider"/> to nested processors; required because that API is not overridable from external assemblies.
/// Falls back to a no-op if the internal method is not found (incompatible SDK version).
/// </summary>
internal static class ProcessorParentProvider
{
    private static readonly Action<BaseProcessor<LogRecord>, BaseProvider>? SetParent = CreateSetter();

    private static Action<BaseProcessor<LogRecord>, BaseProvider>? CreateSetter()
    {
        try
        {
            var method = typeof(BaseProcessor<LogRecord>).GetMethod(
                "SetParentProvider",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (method is null) return null;
            return (processor, provider) => method.Invoke(processor, [provider]);
        }
        catch
        {
            return null; // fail-open: parent provider forwarding is best-effort
        }
    }

    public static void ForwardTo(BaseProcessor<LogRecord> inner, BaseProvider? provider)
    {
        if (inner == null || provider == null || SetParent == null)
        {
            return;
        }

        SetParent(inner, provider);
    }
}
