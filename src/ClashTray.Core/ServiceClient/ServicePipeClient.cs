using ClashTray.Contracts;

namespace ClashTray.Core;

internal interface IServicePipeClient
{
    public Task<ServiceResponse> SendAsync(ServiceCommand command, string? payload = null, CancellationToken cancellationToken = default);
}

public sealed class ServicePipeClient : IServicePipeClient
{
    public const string PipeName = "ClashTray.Service";

    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StatusCommandTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LifecycleCommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CoreUpdateCommandTimeout = TimeSpan.FromMinutes(6);
    private readonly NamedPipeRequestTransport _pipe = new();
    private readonly IServiceRequestTransport? _transport;

    public ServicePipeClient() { }

    internal ServicePipeClient(IServiceRequestTransport transport) => _transport = transport;

    public Task<ServiceResponse> SendAsync(ServiceCommand command, string? payload = null, CancellationToken cancellationToken = default) =>
        SendOperationAsync(new ServiceRequest(Guid.NewGuid(), command, payload, ServiceProtocol.CurrentVersion), cancellationToken);

    internal async Task<ServiceResponse> SendOperationAsync(ServiceRequest request, CancellationToken cancellationToken = default)
    {
        ServicePipeProtocol.ValidateRequest(request);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GetCommandTimeout(request.Command));
        ServiceRequestUnknownException firstFailure;
        try
        {
            return await SendValidatedAttemptAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (ServiceRequestUnknownException exception) when (!request.RecoveryOnly && !deadline.IsCancellationRequested)
        { firstFailure = exception; }
        try
        {
            // A recovery miss never executes a command after expiry/restart.
            return await SendValidatedAttemptAsync(request with { RecoveryOnly = true }, deadline.Token).ConfigureAwait(false);
        }
        catch (IOException exception)
        { throw ServiceRequestUnknownException.AfterDispatch(request, "服务原请求结果无法取回；需要核对已确认状态。", new AggregateException(firstFailure, exception)); }
        catch (OperationCanceledException exception)
        { throw ServiceRequestUnknownException.AfterDispatch(request, "等待原请求结果已取消；服务副作用可能已经发生。", new AggregateException(firstFailure, exception)); }
    }

    private async Task<ServiceResponse> SendValidatedAttemptAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        ServiceResponse response = await (_transport?.SendAsync(request, cancellationToken)
            ?? _pipe.SendAsync(request, cancellationToken)).ConfigureAwait(false);
        ServicePipeProtocol.ValidateResponse(request, response);
        return response;
    }

    internal static TimeSpan GetCommandTimeout(ServiceCommand command) => command switch
    {
        ServiceCommand.GetStatus => StatusCommandTimeout,
        ServiceCommand.StartCore
            or ServiceCommand.StopCore
            or ServiceCommand.RestartCore => LifecycleCommandTimeout,
        ServiceCommand.PrepareCoreUpdate
            or ServiceCommand.InstallCore
            or ServiceCommand.RollbackCore => CoreUpdateCommandTimeout,
        _ => DefaultCommandTimeout
    };
}
