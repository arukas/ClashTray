using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ServicePipeClientTests
{
    [TestMethod]
    public async Task BothPipeDirectionsMeasureTheFirstFrameInUtf16Characters()
    {
        foreach (int limit in new[] { 1, 17, 1024, ServiceProtocol.MaximumRequestCharacters, ServiceProtocol.MaximumResponseCharacters })
        {
            foreach (int length in new[] { limit - 1, limit, limit + 1 })
            {
                foreach (string ending in new[] { "", "\nsecond", "\r\nsecond" })
                {
                    string payload = new('界', length);
                    using MemoryStream input = new(System.Text.Encoding.UTF8.GetBytes(payload + ending));
                    using StreamReader reader = new(input);
                    if (length + (ending.StartsWith('\r') ? 1 : 0) > limit)
                    {
                        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                            ServiceMessageReader.ReadLineAsync(reader, limit, CancellationToken.None));
                    }
                    else
                    {
                        string? result = await ServiceMessageReader.ReadLineAsync(reader, limit, CancellationToken.None);
                        Assert.AreEqual(length == 0 && ending.Length == 0 ? null : payload, result);
                    }
                }
            }
        }
    }

    [TestMethod]
    [DataRow(ServiceCommand.StartCore)]
    [DataRow(ServiceCommand.StopCore)]
    [DataRow(ServiceCommand.RestartCore)]
    [DataRow(ServiceCommand.EnableTun)]
    [DataRow(ServiceCommand.DisableTun)]
    [DataRow(ServiceCommand.PrepareCoreUpdate)]
    [DataRow(ServiceCommand.InstallCore)]
    [DataRow(ServiceCommand.RollbackCore)]
    public async Task LostResponseRejoinsTheOriginalBusinessOperationWithoutRepeatingItsSideEffect(ServiceCommand command)
    {
        LostResponseTransport transport = new();
        ServicePipeClient client = new(transport);
        ServiceResponse response = await client.SendAsync(command);
        Assert.IsTrue(response.Succeeded);
        Assert.AreEqual(1, transport.ExecutionCount);
        Assert.AreEqual(2, transport.Attempts.Count);
        Assert.AreEqual(transport.Attempts[0].RequestId, transport.Attempts[1].RequestId);
        Assert.AreEqual(transport.Attempts[0].Payload, transport.Attempts[1].Payload);
        Assert.IsTrue(transport.Attempts[1].RecoveryOnly);
    }

    [TestMethod]
    public async Task ResponseIdentityMismatchAndOldProtocolFailSafely()
    {
        DelegateTransport mismatch = new(request => new ServiceResponse(Guid.NewGuid(), true, TunState.Off, ProtocolVersion: ServiceProtocol.CurrentVersion));
        ServiceRequestUnknownException unknown = await Assert.ThrowsExactlyAsync<ServiceRequestUnknownException>(() => new ServicePipeClient(mismatch).SendAsync(ServiceCommand.StopCore));
        Assert.AreEqual(ServiceDispatchState.DispatchedAwaitingResult, unknown.DispatchState);
        Assert.AreEqual(2, mismatch.AttemptCount);
        DelegateTransport old = new(request => new ServiceResponse(request.RequestId, false, TunState.Off, ProtocolVersion: 2));
        await Assert.ThrowsExactlyAsync<ServiceProtocolVersionMismatchException>(() => new ServicePipeClient(old).SendAsync(ServiceCommand.StopCore));
        Assert.AreEqual(1, old.AttemptCount);
    }

    [TestMethod]
    public async Task BoundedWireReaderRejectsGrowingResponseAndObservesCancellation()
    {
        using MemoryStream stream = new(System.Text.Encoding.UTF8.GetBytes(new string('x', ServiceProtocol.MaximumResponseCharacters + 1)));
        using StreamReader reader = new(stream);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ServiceMessageReader.ReadLineAsync(reader, ServiceProtocol.MaximumResponseCharacters, CancellationToken.None));
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => ServiceMessageReader.ReadLineAsync(reader, 10, cancelled.Token));
    }

    private sealed class DelegateTransport(Func<ServiceRequest, ServiceResponse> createResponse) : IServiceRequestTransport
    {
        public int AttemptCount { get; private set; }
        public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            AttemptCount++;
            return Task.FromResult(createResponse(request));
        }
    }

    private sealed class LostResponseTransport : IServiceRequestTransport
    {
        public List<ServiceRequest> Attempts { get; } = [];
        public int ExecutionCount { get; private set; }
        public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            Attempts.Add(request);
            if (Attempts.Count == 1)
            {
                ExecutionCount++;
                throw new ServiceRequestUnknownException("isolated transport dropped the successful response", null, request.RequestId, ServiceDispatchState.DispatchedAwaitingResult);
            }
            return Task.FromResult(new ServiceResponse(request.RequestId, true, TunState.Off, ProtocolVersion: ServiceProtocol.CurrentVersion));
        }
    }

    [TestMethod]
    public async Task RecoverySharesTheOriginalDeadlineAndNeverRedispatchesAnUncertainCommand()
    {
        foreach (ServiceCommand command in Enum.GetValues<ServiceCommand>())
        {
            foreach (int cancelAt in new[] { 0, 1, 2 })
            {
                using CancellationTokenSource caller = new();
                DeadlineTransport transport = new(caller, cancelAt);
                ServiceRequest request = new(Guid.NewGuid(), command, "{}", ServiceProtocol.CurrentVersion,
                    ExpectedServiceInstanceId: Guid.NewGuid());
                ServicePipeClient client = new(transport);
                ServiceRequestUnknownException error = await Assert.ThrowsExactlyAsync<ServiceRequestUnknownException>(
                    () => client.SendOperationAsync(request, caller.Token));
                Assert.AreEqual(request.RequestId, error.RequestId);
                Assert.AreEqual(ServiceDispatchState.DispatchedAwaitingResult, error.DispatchState);
                Assert.HasCount(cancelAt == 1 ? 1 : 2, transport.Attempts);
                Assert.AreEqual(request, transport.Attempts[0].Request);
                CancellationToken budget = transport.Attempts[0].Token;
                Assert.IsTrue(budget.CanBeCanceled);
                Assert.AreNotEqual(caller.Token, budget);
                Assert.AreEqual(cancelAt != 0, budget.IsCancellationRequested);
                if (cancelAt != 1)
                {
                    Assert.AreEqual(request with { RecoveryOnly = true }, transport.Attempts[1].Request);
                    Assert.AreEqual(budget, transport.Attempts[1].Token);
                }
            }
        }
    }

    private sealed class DeadlineTransport(CancellationTokenSource caller, int cancelAt) : IServiceRequestTransport
    {
        internal List<(ServiceRequest Request, CancellationToken Token)> Attempts { get; } = [];

        public async Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            Attempts.Add((request, cancellationToken));
            if (Attempts.Count == cancelAt) { await caller.CancelAsync(); }
            if (request.RecoveryOnly) { cancellationToken.ThrowIfCancellationRequested(); }
            return new ServiceResponse(request.RequestId, false, TunState.Off,
                ProtocolVersion: ServiceProtocol.CurrentVersion, ErrorCode: ServiceErrorCode.RequestResultUnavailable);
        }
    }

    [TestMethod]
    public void CommandTimeoutPolicyUsesBoundedBudgets()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(3), ServicePipeClient.GetCommandTimeout(ServiceCommand.GetStatus));
        Assert.AreEqual(TimeSpan.FromSeconds(30), ServicePipeClient.GetCommandTimeout(ServiceCommand.StartCore));
        Assert.AreEqual(TimeSpan.FromSeconds(30), ServicePipeClient.GetCommandTimeout(ServiceCommand.StopCore));
        Assert.AreEqual(TimeSpan.FromSeconds(30), ServicePipeClient.GetCommandTimeout(ServiceCommand.RestartCore));
        Assert.AreEqual(TimeSpan.FromMinutes(6), ServicePipeClient.GetCommandTimeout(ServiceCommand.PrepareCoreUpdate));
        Assert.AreEqual(TimeSpan.FromMinutes(6), ServicePipeClient.GetCommandTimeout(ServiceCommand.InstallCore));
        Assert.AreEqual(TimeSpan.FromMinutes(6), ServicePipeClient.GetCommandTimeout(ServiceCommand.RollbackCore));
        Assert.AreEqual(TimeSpan.FromSeconds(15), ServicePipeClient.GetCommandTimeout(ServiceCommand.EnableTun));
        Assert.AreEqual(TimeSpan.FromSeconds(15), ServicePipeClient.GetCommandTimeout(ServiceCommand.DisableTun));
    }
}
