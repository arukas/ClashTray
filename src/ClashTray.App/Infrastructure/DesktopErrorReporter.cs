using System.Diagnostics;
using System.Reflection;
using ClashTray.Core;
using SentryException = Sentry.Protocol.SentryException;

namespace ClashTray.App;

internal enum DesktopOperation { Subscription, Settings, Command, Configuration, Unhandled }

internal sealed class DesktopErrorReporter(Func<bool> enabled) : IAsyncDisposable
{
    private static readonly string? Dsn = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "SentryDsn")?.Value ?? Environment.GetEnvironmentVariable("SENTRY_DSN");
    private static readonly string Release = $"clashtray@{typeof(App).Assembly.GetName().Version?.ToString(3)}";
#if DEBUG
    private const string EnvironmentName = "development";
#else
    private const string EnvironmentName = "production";
#endif
    private readonly Lock _gate = new();
    private SentryClient? _client;
    private bool _disposed;

    internal static bool IsConfigured => !string.IsNullOrWhiteSpace(Dsn);

    public void Capture(Exception exception, DesktopOperation operation)
    {
        if (!IsConfigured || !enabled() || exception is OperationCanceledException or OperationBusyException) { return; }
        try
        {
            lock (_gate)
            {
                if (_disposed || !enabled()) { return; }
                _client ??= CreateClient();
                _client.CaptureEvent(CreateEvent(exception, operation));
                if (operation == DesktopOperation.Unhandled)
                {
                    _client.FlushAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"Error reporting unavailable ({failure.GetType().Name}).");
        }
    }

    private static SentryClient CreateClient()
    {
        SentryOptions options = new()
        {
            Dsn = Dsn,
            Release = Release,
            Environment = EnvironmentName,
            SendDefaultPii = false,
            AutoSessionTracking = false,
            AttachStacktrace = false,
            SendClientReports = false,
            DisableFileWrite = true,
            MaxBreadcrumbs = 0,
            MaxQueueItems = 16,
            ShutdownTimeout = TimeSpan.FromSeconds(2)
        };
        options.DisableDiagnosticSourceIntegration();
        options.DisableSystemDiagnosticsMetricsIntegration();
        options.SetBeforeSend(source => new SentryEvent
        {
            Level = source.Level,
            Release = Release,
            Environment = EnvironmentName,
            SentryExceptions = source.SentryExceptions,
            Fingerprint = source.Fingerprint
        });
        return new SentryClient(options);
    }

    internal static SentryEvent CreateEvent(Exception exception, DesktopOperation operation)
    {
        List<SentryStackFrame> frames = [];
        foreach (StackFrame frame in new StackTrace(exception, fNeedFileInfo: true).GetFrames())
        {
            MethodBase? method = frame.GetMethod();
            if (method?.DeclaringType is not { } type || type.Assembly.GetName().Name is not
                ("ClashTray.App" or "ClashTray.Core" or "ClashTray.Presentation" or "ClashTray.Contracts")) { continue; }
            frames.Add(new SentryStackFrame
            {
                Module = type.FullName,
                Function = method.Name,
                FileName = Path.GetFileName(frame.GetFileName()),
                LineNumber = frame.GetFileLineNumber() is > 0 and var line ? line : null,
                InApp = true
            });
            if (frames.Count == 24) { break; }
        }
        frames.Reverse();
        Exception cause = exception is HttpRequestException or ServiceCommandException ? exception : exception.GetBaseException();
        string category = cause.GetType().Name;
        string code = cause switch
        {
            HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
            HttpRequestException http => http.HttpRequestError.ToString(),
            ServiceCommandException service => service.ErrorCode.ToString(),
            _ => $"0x{cause.HResult:X8}"
        };
        string detail = $"{operation} ({code}) [redacted]";
        return new SentryEvent
        {
            Level = operation == DesktopOperation.Unhandled ? SentryLevel.Fatal : SentryLevel.Error,
            Fingerprint = [operation.ToString(), category, code, frames.LastOrDefault()?.Module ?? "desktop"],
            SentryExceptions = [new SentryException
            {
                Type = category,
                Value = detail,
                Stacktrace = frames.Count > 0 ? new SentryStackTrace { Frames = frames } : null
            }]
        };
    }

    public async ValueTask DisposeAsync()
    {
        SentryClient? client;
        lock (_gate)
        {
            _disposed = true;
            client = _client;
            _client = null;
        }
        if (client is null) { return; }
        try
        {
            using (client) { await client.FlushAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"Error reporting shutdown failed ({failure.GetType().Name}).");
        }
    }
}
