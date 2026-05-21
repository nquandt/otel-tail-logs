using System.Linq.Expressions;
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
    // Null when reflection setup failed (incompatible SDK version) — all public methods
    // degrade gracefully: TryRetainLiveForTailBuffer returns false (caller falls back to Copy()),
    // ReturnAfterInnerBatchOnEnd is a no-op.
    private static readonly ReflectionCache? Cache = TryCreate();

    private static ReflectionCache? TryCreate()
    {
        try { return new ReflectionCache(); }
        catch { return null; } // fail-open: processor falls back to LogRecordCopyHelper.Copy()
    }

    /// <summary>
    /// Best-effort: set <c>LoggerProviderSdk.threadStaticPool</c> to null so rentals use
    /// <see cref="LogRecord"/> shared pool when this processor wraps a batch exporter.
    /// The public SDK only switches pools when a <see cref="BatchLogRecordExportProcessor"/> is
    /// registered at the provider root; nested batch (inside tail buffer) does not, so we coerce once.
    /// </summary>
    public static void TryCoerceLoggerProviderToSharedLogRecordPool(BaseProvider loggerProvider)
    {
        ArgumentNullException.ThrowIfNull(loggerProvider);
        if (Cache is null) return; // reflection unavailable; no-op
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
        if (Cache is null) { record = data; return false; } // fall back to Copy()
        var source = Cache.GetSource(data);
        if (source != LogRecordSourceValues.FromSharedPool)
        {
            record = data;
            return false;
        }

        Cache.Buffer(data);
        Cache.AddReference(data);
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
        if (Cache is null) return; // reflection unavailable; no-op
        if (Cache.GetSource(data) != LogRecordSourceValues.FromSharedPool)
        {
            return;
        }

        Cache.SharedPoolReturn(data);
    }

    private enum LogRecordSourceValues
    {
        CreatedManually = 0,
        FromThreadStaticPool = 1,
        FromSharedPool = 2,
    }

    private sealed class ReflectionCache
    {
        private readonly Func<LogRecord, int> _getSource;
        private readonly Action<LogRecord> _buffer;
        private readonly Action<LogRecord> _addReference;
        private readonly Action<LogRecord> _sharedPoolReturn;

        public ReflectionCache()
        {
            var lr = typeof(LogRecord);
            var sourceField = lr.GetField("Source", BindingFlags.Instance | BindingFlags.NonPublic);

            // Compiled lambda: zero-allocation field read (avoids FieldInfo.GetValue boxing per call).
            //
            // Note: [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Source")] cannot be used here
            // even on .NET 10+ because the field type is LogRecord+LogRecordSource (an internal nested
            // enum). The CLR enforces exact type-identity for UnsafeAccessor field access, so neither
            // `ref int` nor a local mirror-enum return type is accepted (both throw MissingFieldException
            // at runtime). The compiled delegate is the practical zero-allocation ceiling until the
            // runtime relaxes this restriction. See docs/architecture.md §6 for context.
            if (sourceField != null)
            {
                var param = Expression.Parameter(typeof(LogRecord), "lr");
                _getSource = Expression.Lambda<Func<LogRecord, int>>(
                    Expression.ConvertChecked(Expression.Field(param, sourceField), typeof(int)),
                    param).Compile();
            }
            else
            {
                _getSource = static _ => 0; // CreatedManually fallback
            }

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
            => (LogRecordSourceValues)_getSource(data);

        public void Buffer(LogRecord data) => _buffer(data);

        public void AddReference(LogRecord data) => _addReference(data);

        public void SharedPoolReturn(LogRecord data) => _sharedPoolReturn(data);
    }
}
