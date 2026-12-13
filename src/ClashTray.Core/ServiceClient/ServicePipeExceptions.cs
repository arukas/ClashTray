using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed class ServiceUnavailableException : IOException
{
    public ServiceUnavailableException()
        : this("ClashTray service is unavailable.", null, Guid.Empty, ServiceDispatchState.NotDispatched)
    {
    }

    public ServiceUnavailableException(string message)
        : this(message, null, Guid.Empty, ServiceDispatchState.NotDispatched)
    {
    }

    public ServiceUnavailableException(string message, Exception innerException)
        : this(message, innerException, Guid.Empty, ServiceDispatchState.NotDispatched)
    {
    }

    public ServiceUnavailableException(
        string message,
        Exception? innerException,
        Guid requestId,
        ServiceDispatchState dispatchState)
        : base(message, innerException)
    {
        RequestId = requestId;
        DispatchState = dispatchState;
    }

    public Guid RequestId { get; }

    public ServiceDispatchState DispatchState { get; }

    internal static ServiceUnavailableException BeforeDispatch(ServiceRequest request, Exception exception) =>
        new("ClashTray service is unavailable.", exception, request.RequestId, ServiceDispatchState.NotDispatched);
}

internal sealed class ServiceProtocolVersionMismatchException : IOException
{
    public ServiceProtocolVersionMismatchException()
        : this("ClashTray 服务协议版本不兼容。", Guid.Empty, 0)
    {
    }

    public ServiceProtocolVersionMismatchException(string message)
        : this(message, Guid.Empty, 0)
    {
    }

    public ServiceProtocolVersionMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ServiceProtocolVersionMismatchException(string message, Guid requestId, int actualVersion)
        : base(message)
    {
        RequestId = requestId;
        ActualVersion = actualVersion;
    }

    public Guid RequestId { get; }

    public int ActualVersion { get; }
}

internal sealed class ServiceRequestUnknownException : IOException
{
    public ServiceRequestUnknownException()
        : this("ClashTray service request result is unknown.", null, Guid.Empty, ServiceDispatchState.DispatchedAwaitingResult)
    {
    }

    public ServiceRequestUnknownException(string message)
        : this(message, null, Guid.Empty, ServiceDispatchState.DispatchedAwaitingResult)
    {
    }

    public ServiceRequestUnknownException(string message, Exception innerException)
        : this(message, innerException, Guid.Empty, ServiceDispatchState.DispatchedAwaitingResult)
    {
    }

    public ServiceRequestUnknownException(
        string message,
        Exception? innerException,
        Guid requestId,
        ServiceDispatchState dispatchState)
        : base(message, innerException)
    {
        RequestId = requestId;
        DispatchState = dispatchState;
    }

    public Guid RequestId { get; }

    public ServiceDispatchState DispatchState { get; }

    internal static ServiceRequestUnknownException AfterDispatch(
        ServiceRequest request,
        string message,
        Exception? innerException = null) =>
        new(
            message,
            innerException,
            request.RequestId,
            ServiceDispatchState.DispatchedAwaitingResult);
}
