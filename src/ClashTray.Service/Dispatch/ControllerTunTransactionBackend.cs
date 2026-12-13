using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.Extensions.Logging;

namespace ClashTray.Service;

internal sealed class ControllerTunTransactionBackend(
    ServiceCoreLifecycle core,
    JsonSerializerOptions jsonOptions,
    ILogger logger,
    Func<ServiceRequest, CancellationToken, Task<ServiceResponse>> startCoreAsync) : ITunTransactionBackend
{
    internal object LogGate { get; } = new();
    private TunState _tunState = TunState.Off;
    private long _tunStateRevision;
    private long _tunListenerErrorSequence;
    private long _tunConfirmedListenerErrorSequence;
    private string? _lastTunListenerError;

    internal TunState State => _tunState;
    internal bool HasUnconfirmedListenerError => _tunListenerErrorSequence > _tunConfirmedListenerErrorSequence;

    internal void ConfirmListenerErrors()
    {
        lock (LogGate)
        {
            _tunConfirmedListenerErrorSequence = _tunListenerErrorSequence;
        }
    }

    /// <summary>
    /// Monotonic revision of the service-owned TUN state. Every mutation goes
    /// through <see cref="SetTunState"/> so the log listener, lifecycle
    /// commands and shutdown cleanup share one write boundary.
    /// </summary>
    internal long TunStateRevision
    {
        get
        {
            lock (LogGate)
            {
                return _tunStateRevision;
            }
        }
    }

    internal void SetTunState(TunState state)
    {
        lock (LogGate)
        {
            _tunState = state;
            _tunStateRevision++;
        }
    }

    internal void OnProcessLogLine(string line, bool _)
    {
        if (!line.Contains("Start TUN listening error:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (LogGate)
        {
            _tunListenerErrorSequence++;
            _lastTunListenerError = ErrorSanitizer.Sanitize(line);
            if (_tunState == TunState.On)
            {
                SetTunState(TunState.Unknown);
            }
        }
    }

    public long CurrentGeneration => core.ProcessManager.Generation;

    public bool IsControllerHealthy =>
        core.ProcessManager.State == CoreState.Running
        && core.Api is not null
        && core.ActiveCore is not null;

    public long CaptureListenerErrorMarker()
    {
        lock (LogGate)
        {
            return _tunListenerErrorSequence;
        }
    }

    public bool HasListenerErrorSince(long marker, out string? error)
    {
        lock (LogGate)
        {
            if (_tunListenerErrorSequence <= marker)
            {
                error = null;
                return false;
            }

            error = _lastTunListenerError;
            return true;
        }
    }

    public async Task<TunObservation> ReadAsync(CancellationToken cancellationToken)
    {
        MihomoApiClient api = core.Api
            ?? throw new InvalidOperationException("Mihomo 控制器尚未连接。");
        using JsonDocument document = await api.GetConfigurationAsync(force: false, cancellationToken)
            .ConfigureAwait(false);
        MihomoTunConfiguration configuration = MihomoDataParser.ParseTunConfiguration(document);
        return new TunObservation(
            configuration.Enabled,
            configuration,
            CurrentGeneration,
            IsControllerHealthy);
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        MihomoApiClient api = core.Api
            ?? throw new InvalidOperationException("Mihomo 控制器尚未连接。");
        await api.SetTunAsync(enabled, cancellationToken).ConfigureAwait(false);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Recovery restart is best-effort and reports success through its return value; it must not throw into the TUN shutdown guard.")]
    public async Task<bool> RestartCoreWithTunDisabledAsync(CancellationToken cancellationToken)
    {
        ServiceCorePayload? payload = core.ActiveCore;
        if (payload is null || core.ProcessManager.State != CoreState.Running)
        {
            return false;
        }

        try
        {
            // The coordinator has already confirmed controller=false and
            // the Windows probe's disabled convergence. This direct
            // service-owned stop is therefore the bounded, safe recovery
            // path; it does not blind-kill an unconfirmed TUN.
            await core.StopOwnedProcessAsync(cancellationToken).ConfigureAwait(false);
            SetTunState(TunState.Off);

            ServiceRequest request = new(
                Guid.NewGuid(),
                ServiceCommand.StartCore,
                JsonSerializer.Serialize(payload, jsonOptions),
                ProtocolVersion: ServiceProtocol.CurrentVersion);
            ServiceResponse response = await startCoreAsync(request, cancellationToken)
                .ConfigureAwait(false);
            return response.Succeeded && core.ProcessManager.State == CoreState.Running;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "Recovery restart after TUN shutdown failed: {Error}",
                ErrorSanitizer.Sanitize(exception));
            return false;
        }
    }
}
