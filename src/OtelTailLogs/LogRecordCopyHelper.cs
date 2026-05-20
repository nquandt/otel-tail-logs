using System.Reflection;
using OpenTelemetry.Logs;

namespace OtelTailLogs;

/// <summary>
/// Calls <c>LogRecord.Copy()</c> via reflection with a cached delegate (the method is internal on OpenTelemetry .NET).
/// The SDK copy preserves <see cref="LogRecord.Timestamp"/> (event time) and other <c>LogRecordData</c> fields needed for export.
/// </summary>
public static class LogRecordCopyHelper
{
    private static readonly Func<LogRecord, LogRecord> CopyDelegate = CreateCopyDelegate();

    private static Func<LogRecord, LogRecord> CreateCopyDelegate()
    {
        var method = typeof(LogRecord).GetMethod(
            "Copy",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);
        if (method is null || method.ReturnType != typeof(LogRecord))
        {
            throw new InvalidOperationException(
                "OpenTelemetry LogRecord.Copy() could not be resolved; check OpenTelemetry package version compatibility.");
        }

        return (Func<LogRecord, LogRecord>)Delegate.CreateDelegate(typeof(Func<LogRecord, LogRecord>), method);
    }

    /// <summary>
    /// Produces an independent copy safe to retain after the logging call stack returns.
    /// </summary>
    /// <exception cref="InvalidOperationException">If reflection setup failed at startup.</exception>
    public static LogRecord Copy(LogRecord source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CopyDelegate(source);
    }
}
