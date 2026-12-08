using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class NetworkSwitchRuntimeControllerTests
{
    [TestMethod]
    public async Task InitializeLoadsRulesStartsPipelineAndExecutesConfigurationRequest()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new(paths);
        await store.SaveAsync(new NetworkSwitchRuleSet(
            true,
            null,
            [new NetworkSwitchRule("home-rule", "Home", "home")]));

        await using TestNetworkContextSource source = new(CreateContext(0, "Home", stable: false));
        List<ConfigurationSwitchRequest> requests = [];
        TaskCompletionSource<ConfigurationSwitchRequest> requestCompleted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<NetworkSwitchStatus> switching = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        NetworkSwitchRuntimeController controller = new(
            store,
            source,
            (context, rules) => new NetworkSwitchPolicyInput(
                rules.AutomaticSwitchingEnabled,
                context,
                rules.Rules,
                rules.DefaultConfigurationId,
                "office",
                new HashSet<string>(["home", "office"], StringComparer.OrdinalIgnoreCase)),
            (request, _) =>
            {
                requests.Add(request);
                requestCompleted.TrySetResult(request);
                return Task.FromResult(new ConfigurationSwitchResult(
                    request.OperationId,
                    ConfigurationSwitchOutcome.Committed,
                    ConfigurationSwitchStage.Committed,
                    ErrorCode.None));
            },
            debounce: TimeSpan.FromMilliseconds(20),
            cooldown: TimeSpan.FromSeconds(1));
        controller.StatusChanged += (_, status) =>
        {
            if (status.LastDecision?.State == NetworkSwitchState.Switching)
            {
                switching.TrySetResult(status);
            }
        };

        try
        {
            await controller.InitializeAsync();
            source.Publish(CreateContext(1, "Home"));
            NetworkSwitchStatus status = await WaitForAsync(switching.Task);

            Assert.IsTrue(status.Available);
            Assert.AreEqual("Home", status.Context!.CurrentSsid);
            Assert.AreEqual(NetworkSwitchReason.MappedRule, status.LastDecision!.Reason);
            ConfigurationSwitchRequest request = await WaitForAsync(requestCompleted.Task);
            Assert.AreEqual(1, requests.Count);
            Assert.AreEqual(ConfigurationSwitchSource.NetworkRule, request.Source);
            Assert.AreEqual("home", request.TargetConfigurationId);
            Assert.AreEqual(1, request.ExpectedNetworkRevision);
        }
        finally
        {
            await controller.DisposeAsync();
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ManualOverrideReevaluatesCurrentNetworkWithoutExecutingSwitch()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new(paths);
        await using TestNetworkContextSource source = new(CreateContext(1, "Home"));
        List<ConfigurationSwitchRequest> requests = [];
        TaskCompletionSource<NetworkSwitchStatus> manual = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        NetworkSwitchRuntimeController controller = new(
            store,
            source,
            (context, rules) => new NetworkSwitchPolicyInput(
                rules.AutomaticSwitchingEnabled,
                context,
                rules.Rules,
                rules.DefaultConfigurationId,
                "office",
                new HashSet<string>(["home", "office", "manual"], StringComparer.OrdinalIgnoreCase)),
            (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(new ConfigurationSwitchResult(
                    request.OperationId,
                    ConfigurationSwitchOutcome.Committed,
                    ConfigurationSwitchStage.Committed,
                    ErrorCode.None));
            },
            debounce: TimeSpan.FromMilliseconds(20),
            cooldown: TimeSpan.FromSeconds(1));
        controller.StatusChanged += (_, status) =>
        {
            if (status.LastDecision?.State == NetworkSwitchState.ManualOverride)
            {
                manual.TrySetResult(status);
            }
        };

        try
        {
            await controller.InitializeAsync();
            Assert.IsTrue(controller.SetManualOverrideForCurrentNetwork("manual"));
            await controller.SetRulesAsync(new NetworkSwitchRuleSet(
                true,
                null,
                [new NetworkSwitchRule("home-rule", "Home", "home")]));

            NetworkSwitchStatus status = await WaitForAsync(manual.Task);

            Assert.AreEqual(NetworkSwitchReason.ManualOverride, status.LastDecision!.Reason);
            Assert.AreEqual(1, status.LastDecision.NetworkRevision);
            Assert.AreEqual(0, requests.Count);
        }
        finally
        {
            await controller.DisposeAsync();
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task PermissionRequiredStatusCarriesStableErrorCode()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new(paths);
        await store.SaveAsync(new NetworkSwitchRuleSet(true, null, []));
        await using TestNetworkContextSource source = new(new NetworkContextSnapshot(
            1,
            DateTimeOffset.UtcNow,
            NetworkConnectivityKind.WiFi,
            null,
            "wifi-interface",
            NetworkPermissionState.Denied,
            false,
            true));
        NetworkSwitchRuntimeController controller = new(
            store,
            source,
            (context, rules) => new NetworkSwitchPolicyInput(
                rules.AutomaticSwitchingEnabled,
                context,
                rules.Rules,
                rules.DefaultConfigurationId,
                "office",
                new HashSet<string>(["home", "office"], StringComparer.OrdinalIgnoreCase)),
            (request, _) => Task.FromResult(new ConfigurationSwitchResult(
                request.OperationId,
                ConfigurationSwitchOutcome.Committed,
                ConfigurationSwitchStage.Committed,
                ErrorCode.None)),
            debounce: TimeSpan.FromMilliseconds(20),
            cooldown: TimeSpan.FromSeconds(1));

        try
        {
            await controller.InitializeAsync();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            while (controller.Status.State != NetworkSwitchState.PermissionRequired)
            {
                await Task.Delay(10, timeout.Token);
            }

            Assert.AreEqual(ErrorCode.NetworkPermissionRequired, controller.Status.ErrorCode);
        }
        finally
        {
            await controller.DisposeAsync();
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PublishingDuringDebounceNeverPairsANewContextWithAnOlderDecision(bool reenter)
    {
        await using ClashTray.Testing.TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        NetworkRuleStore store = new(paths);
        await using TestNetworkContextSource source = new(CreateContext(1, "Home"));
        await using NetworkSwitchRuntimeController controller = new(store, source,
            (context, rules) => new(rules.AutomaticSwitchingEnabled, context, rules.Rules, null, null, new HashSet<string>()),
            (_, _) => throw new AssertFailedException("Disabled switching must not execute."),
            debounce: TimeSpan.FromMilliseconds(40));
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(long? Context, long? Decision)> statuses = [];
        int promoted = 0;
        controller.StatusChanged += (_, status) =>
        {
            if (reenter && status.LastDecision?.NetworkRevision == 1 && Interlocked.Exchange(ref promoted, 1) == 0)
            {
                source.Publish(CreateContext(2, "Other"));
                controller.ClearManualOverride();
            }
        };
        controller.StatusChanged += (_, status) =>
        {
            lock (statuses) { statuses.Add((status.Context?.Revision, status.LastDecision?.NetworkRevision)); }
            if (status.LastDecision?.NetworkRevision == 1) { first.TrySetResult(); }
        };
        await controller.InitializeAsync();
        await first.Task.WaitAsync(TimeSpan.FromSeconds(3));
        for (int revision = 3; revision < 8; revision++)
        {
            source.Publish(CreateContext(revision, "Other"));
            controller.ClearManualOverride();
        }
        lock (statuses)
        {
            long seen = -1;
            foreach ((long? context, long? decision) in statuses)
            {
                if (decision.HasValue) { Assert.AreEqual(context, decision, $"context={context} decision={decision}"); }
                if (context is { } revision) { Assert.IsTrue(revision >= seen, $"Delivered {revision} after {seen}"); seen = revision; }
            }
        }
    }

    [TestMethod]
    [DataRow(ConfigurationSwitchOutcome.NoOp)]
    [DataRow(ConfigurationSwitchOutcome.Committed)]
    [DataRow(ConfigurationSwitchOutcome.Rejected)]
    [DataRow(ConfigurationSwitchOutcome.RolledBack)]
    [DataRow(ConfigurationSwitchOutcome.RollbackFailed)]
    public async Task EverySwitchOutcomeLeavesTheTransientSwitchingState(ConfigurationSwitchOutcome outcome)
    {
        await using ClashTray.Testing.TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        NetworkRuleStore store = new(paths);
        await store.SaveAsync(new(true, null, [new("home", "Home", "home")]));
        await using TestNetworkContextSource source = new(CreateContext(1, "Home"));
        await using NetworkSwitchRuntimeController controller = new(store, source, (context, rules) =>
            new(true, context, rules.Rules, null, "previous", new HashSet<string> { "home", "previous" }),
            (request, _) => Task.FromResult(new ConfigurationSwitchResult(request.OperationId, outcome,
                ConfigurationSwitchStage.Committed, ErrorCode.None)), debounce: TimeSpan.FromMilliseconds(10));
        TaskCompletionSource<NetworkSwitchStatus> final = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool started = false;
        controller.StatusChanged += (_, status) =>
        {
            if (status.State == NetworkSwitchState.Switching) { started = true; }
            else if (started && status.LastDecision is not null) { final.TrySetResult(status); }
        };
        await controller.InitializeAsync();
        NetworkSwitchStatus result = await final.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool succeeded = outcome is ConfigurationSwitchOutcome.NoOp or ConfigurationSwitchOutcome.Committed;
        Assert.AreEqual(succeeded ? NetworkSwitchReason.TargetAlreadyActive : NetworkSwitchReason.ExecutionFailed,
            result.LastDecision!.Reason);
        Assert.AreEqual(succeeded ? ErrorCode.None : ErrorCode.ConfigurationSwitchFailed, result.ErrorCode);
        Assert.AreEqual("home", result.LastDecision.TargetConfigurationId);
        if (!succeeded) { Assert.IsFalse(result.ErrorMessage!.Contains("已保持", StringComparison.Ordinal)); }
    }

    private static NetworkContextSnapshot CreateContext(
        long revision,
        string ssid,
        bool stable = true) => new(
        revision,
        DateTimeOffset.UtcNow,
        NetworkConnectivityKind.WiFi,
        ssid,
        "wifi-interface",
        NetworkPermissionState.Allowed,
        false,
        stable);

    private static async Task<T> WaitForAsync<T>(Task<T> task)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        try
        {
            return await task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("Timed out waiting for network switch status.");
            throw;
        }
    }

    private static string CreateRoot() =>
        Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

}
