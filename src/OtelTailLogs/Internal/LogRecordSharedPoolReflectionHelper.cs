using System.Reflection;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace OtelTailLogs.Internal;

/// <summary>
/// OpenTelemetry.Logs uses internal APIs for <see cref="LogRecord"/> pooling and buffering.
/// This helper mirrors the refcount handoff the SDK does between <see cref="LoggerSdk"/> and
/// <see cref="BatchLogRecordExportProcessor"/> so tail buffering can retain live pooled instances
/// without <see cref="LogRecordCopyHelper.Copy(OpenTelemetry.Logs.LogRecord)"/>.
/// </summary>
internal static class LogRecordSharedPoolReflectionHelper
{
    private static readonly Lazy<ReflectionCache> Cache = new(() => new ReflectionCache());

    /// <summary>
    /// Best-effort: set <c>LoggerProviderSdk.threadStaticPool</c> to null so rentals use
    /// <see cref="LogRecord"/> shared pool when this processor wraps a batch exporter.
    /// The public SDK only switches pools when a <see cref="BatchLogRecordExportProcessor"/> is
    /// registered at the provider root; nested batch (inside tail buffer) does not, so we coerce once.
    /// </summary>
    public static void TryCoerceLoggerProviderToSharedLogRecordPool(BaseProvider loggerProvider)
    {
        ArgumentNullException.ThrowIfNull(loggerProvider);
        var t = loggerProvider.GetType();
        if (t.Name != "LoggerProviderSdk")
        {
            return;
        }

        var field = t.GetField("threadStaticPool", BindingFlags.Instance | BindingFlags.NonPublic);
        field?.SetValue(loggerProvider, null);
    }

    /// <summary>
    /// If <paramref name="data"/> is <see cref="LogRecordSourceValues.FromSharedPool"/>, calls internal
    /// <c>Buffer()</c> and <c>AddReference()</c> so the record survives <see cref="LoggerSdk"/> pool return.
    /// </summary>
    /// <returns><c>true</c> when the live instance was prepared; <c>false</c> when the caller should copy (e.g. thread-static pool).</returns>
    public static bool TryRetainLiveForTailBuffer(LogRecord data, out LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(data);
        var c = Cache.Value;
        var source = c.GetSource(data);
        if (source != LogRecordSourceValues.FromSharedPool)
        {
            record = data;
            return false;
        }

        c.Buffer(data);
        c.AddReference(data);
        record = data;
        return true;
    }

    /// <summary>
    /// After forwarding a shared-pool record to an inner <see cref="BatchLogRecordExportProcessor"/>,
    /// invokes <c>LogRecordSharedPool.Current.Return</c> once so net refcount matches the normal
    /// logger path (batch raised refcount; logger return is deferred until now).
    /// </summary>
    public static void ReturnAfterInnerBatchOnEnd(LogRecord data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var c = Cache.Value;
        if (c.GetSource(data) != LogRecordSourceValues.FromSharedPool)
        {
            return;
        }

        c.SharedPoolReturn(data);
    }

    private enum LogRecordSourceValues
    {
        CreatedManually = 0,
        FromThreadStaticPool = 1,
        FromSharedPool = 2,
    }

    private sealed class ReflectionCache
    {
        private readonly FieldInfo? _sourceField;
        private readonly Action<LogRecord> _buffer;
        private readonly Action<LogRecord> _addReference;
        private readonly Action<LogRecord> _sharedPoolReturn;

        public ReflectionCache()
        {
            var lr = typeof(LogRecord);
            _sourceField = lr.GetField("Source", BindingFlags.Instance | BindingFlags.NonPublic);

            var buffer = lr.GetMethod("Buffer", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes);
            if (buffer is null)
            {
                throw new InvalidOperationException("LogRecord.Buffer() not found; incompatible OpenTelemetry package version.");
            }

            _buffer = (Action<LogRecord>)Delegate.CreateDelegate(typeof(Action<LogRecord>), buffer);

            var addRef = lr.GetMethod("AddReference", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes);
            if (addRef is null)
            {
                throw new InvalidOperationException("LogRecord.AddReference() not found; incompatible OpenTelemetry package version.");
            }

            _addReference = (Action<LogRecord>)Delegate.CreateDelegate(typeof(Action<LogRecord>), addRef);

            var asm = typeof(BatchLogRecordExportProcessor).Assembly;
            Type? poolType = null;
            foreach (var candidate in asm.GetTypes())
            {
                if (candidate.Name == "LogRecordSharedPool" && candidate.Namespace == "OpenTelemetry.Logs")
                {
                    poolType = candidate;
                    break;
                }
            }

            if (poolType is null)
            {
                throw new InvalidOperationException("LogRecordSharedPool type not found; incompatible OpenTelemetry package version.");
            }

            var current = poolType.GetField("Current", BindingFlags.Public | BindingFlags.Static);
            var returnMethod = poolType.GetMethod(
                "Return",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: [typeof(LogRecord)],
                modifiers: null);
            if (current is null || returnMethod is null)
            {
                throw new InvalidOperationException("LogRecordSharedPool.Current/Return not found; incompatible OpenTelemetry package version.");
            }

            var poolInstance = current.GetValue(null);
            if (poolInstance is null)
            {
                throw new InvalidOperationException("LogRecordSharedPool.Current returned null.");
            }

            // Closed-instance delegate avoids Invoke + object[] churn per pooled record return.
            _sharedPoolReturn = (Action<LogRecord>)Delegate.CreateDelegate(
                typeof(Action<LogRecord>),
                poolInstance,
                returnMethod);
        }

        public LogRecordSourceValues GetSource(LogRecord data)
        {
            if (_sourceField is null)
            {
                return LogRecordSourceValues.CreatedManually;
            }

            var raw = _sourceField.GetValue(data);
            return raw is null
                ? LogRecordSourceValues.CreatedManually
                : (LogRecordSourceValues)(int)raw;
        }

        public void Buffer(LogRecord data) => _buffer(data);

        public void AddReference(LogRecord data) => _addReference(data);

        public void SharedPoolReturn(LogRecord data) => _sharedPoolReturn(data);
    }
}
