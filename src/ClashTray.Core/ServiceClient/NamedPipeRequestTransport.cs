using System.IO.Pipes;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal interface IServiceRequestTransport
{
    public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken);
}

internal sealed class NamedPipeRequestTransport : IServiceRequestTransport
{
    private const int ConnectTimeoutMilliseconds = 2000;
    private readonly ServicePipeProtocol _protocol = new();

    public async Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        ServiceCommand command = request.Command;
        await using NamedPipeClientStream pipe = new(
            ".",
            ServicePipeClient.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        using CancellationTokenSource commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TimeSpan timeout = ServicePipeClient.GetCommandTimeout(command);
        commandTimeout.CancelAfter(timeout);
        try
        {
            await pipe.ConnectAsync(ConnectTimeoutMilliseconds, commandTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceUnavailableException(
                $"服务命令 {command} 连接超时。",
                null,
                request.RequestId,
                ServiceDispatchState.NotDispatched);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            throw ServiceUnavailableException.BeforeDispatch(request, exception);
        }

        await using StreamWriter writer = new(pipe, leaveOpen: true) { AutoFlush = true };
        using StreamReader reader = new(pipe, leaveOpen: true);
        bool writeStarted = false;
        bool dispatched = false;
        try
        {
            string requestJson = _protocol.SerializeRequest(request);
            writeStarted = true;
            await writer.WriteLineAsync(requestJson)
                .WaitAsync(commandTimeout.Token)
                .ConfigureAwait(false);
            dispatched = true;

            string? line = await ServiceMessageReader.ReadLineAsync(reader, ServiceProtocol.MaximumResponseCharacters, commandTimeout.Token).ConfigureAwait(false);
            return _protocol.DeserializeResponse(request, line);
        }
        catch (OperationCanceledException) when (dispatched || writeStarted)
        {
            throw ServiceRequestUnknownException.AfterDispatch(request, $"服务命令 {command} 已发送，但结果无法确认。");
        }
        catch (ServiceProtocolVersionMismatchException) { throw; }
        catch (JsonException exception)
        {
            throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service returned invalid data.", exception);
        }
        catch (IOException exception)
        {
            if (writeStarted)
            {
                throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service request result is unknown.", exception);
            }

            throw ServiceUnavailableException.BeforeDispatch(request, exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            if (writeStarted)
            {
                throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service request access was lost after dispatch.", exception);
            }

            throw ServiceUnavailableException.BeforeDispatch(request, exception);
        }
    }
}
