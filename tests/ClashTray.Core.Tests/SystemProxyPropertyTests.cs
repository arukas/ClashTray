using System.Text.Json;
using System.Text.Json.Nodes;
using ClashTray.Contracts;
using ClashTray.Testing;
using Microsoft.Win32;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SystemProxyPropertyTests
{
    private static readonly ProxyRegistryState Original = new(0, "previous:8080", "previous-bypass", null, 1);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EveryExternalResetAfterCommitPreservesTheEntireState(bool uninstall)
    {
        for (int mask = 1; mask < 7; mask++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(fixture.Root, fixture.Root);
            MemoryRegistry registry = new(Original);
            SystemProxyManager manager = new(paths, registry, () => { });
            await manager.EnableAsync(7890, "local");
            ProxyRegistryState applied = registry.State;
            ProxyRegistryState external = applied with
            {
                ProxyEnable = (mask & 1) != 0 ? Original.ProxyEnable : applied.ProxyEnable,
                ProxyServer = (mask & 2) != 0 ? Original.ProxyServer : applied.ProxyServer,
                ProxyOverride = (mask & 4) != 0 ? Original.ProxyOverride : applied.ProxyOverride
            };
            registry.State = external;
            if (uninstall)
            {
                Assert.AreEqual(SystemProxyRecoveryOutcome.Conflict, SystemProxyRecovery.RestoreProfile(paths, registry), $"mask {mask}");
            }
            else
            {
                await manager.DisableAsync();
                Assert.AreEqual(SystemProxyState.RestoreRequired, manager.State, $"mask {mask}");
            }
            Assert.AreEqual(external, registry.State);
            Assert.AreEqual(0, registry.RestoreWrites);
            Assert.IsTrue(File.Exists(paths.ProxyOwnershipFile) && File.Exists(paths.ProxyBackupFile));
        }
    }

    [TestMethod]
    public async Task AnUnconfirmedDesktopRestoreKeepsTheOriginalBackupUntilRetry()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager manager = new(paths, registry, () => { });
        await manager.EnableAsync(7890, "local");
        registry.IgnoreRestore = true;
        try { await manager.DisableAsync(); } catch (IOException) { }
        Assert.AreEqual(SystemProxyState.RestoreRequired, manager.State);
        Assert.IsTrue(File.Exists(paths.ProxyBackupFile));
        registry.IgnoreRestore = false;
        await new SystemProxyManager(paths, registry, () => { }).DisableAsync();
        Assert.AreEqual(Original, registry.State);
        Assert.IsFalse(File.Exists(paths.ProxyBackupFile));
    }

    [TestMethod]
    public async Task NotificationFailureAfterCommitNeverDiscardsTheBackupOfTheLiveProxy()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager manager = new(paths, registry, () => throw new IOException("notification failed"));
        await Assert.ThrowsExactlyAsync<IOException>(() => manager.EnableAsync(7890, "local"));
        Assert.IsTrue(File.Exists(paths.ProxyBackupFile));
        SystemProxyManager reopened = new(paths, registry, () => { });
        Assert.AreEqual(SystemProxyState.On, reopened.DetectState());
        await reopened.DisableAsync();
        Assert.AreEqual(Original, registry.State);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task UninstallAfterInterruptedReconfigurationRestoresThePreClashTrayProxy(int writes)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        await new SystemProxyManager(paths, registry, () => { }).EnableAsync(7890, "local");
        ProxyRegistryState first = registry.State;
        ProxyOwnershipState owner = SystemProxyOwnershipPolicy.Create(first);
        ProxyRegistryState next = first with { ProxyServer = "127.0.0.1:7891", ProxyOverride = "next" };
        SystemProxyTransitionJournal interrupted = SystemProxyTransitionJournal.Create(first, next, owner, createdBackup: false)
            with { Stage = SystemProxyTransitionStage.Applying, LastWriteStarted = (SystemProxyRegistryField)writes };
        await new SystemProxyTransactionJournalStore(paths).SaveAsync(interrupted);
        if (writes >= 2) { registry.SetProxyServer(next.ProxyServer); }
        if (writes >= 3) { registry.SetProxyOverride(next.ProxyOverride); }

        Assert.AreEqual(SystemProxyRecoveryOutcome.Restored, SystemProxyRecovery.RestoreProfile(paths, registry));
        Assert.AreEqual(Original, registry.State);
        Assert.AreEqual(SystemProxyRecoveryOutcome.NothingToRestore, SystemProxyRecovery.RestoreProfile(paths, registry));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RegistryRoundTripPreservesMissingValuesAndUnexpandedStringKinds(bool populated)
    {
        await using TestFixtureDirectory fixture = new();
        string subkey = @"Software\ClashTray.ProxyTests-" + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(subkey, writable: true, RegistryOptions.Volatile);
            string[] strings = ["ProxyServer", "ProxyOverride", "AutoConfigURL"];
            if (populated)
            {
                foreach (string name in strings) { key.SetValue(name, "%SystemRoot%/" + name, RegistryValueKind.ExpandString); }
            }
            AppPaths paths = new(fixture.Root, fixture.Root);
            WindowsSystemProxyRegistry registry = new(() => Registry.CurrentUser.OpenSubKey(subkey, writable: true));
            SystemProxyManager manager = new(paths, registry, () => { });
            await manager.EnableAsync(7890, "local");
            await new SystemProxyManager(paths, registry, () => { }).DisableAsync();
            CollectionAssert.AreEquivalent(populated ? strings : Array.Empty<string>(), key.GetValueNames());
            if (populated)
            {
                foreach (string name in strings)
                {
                    Assert.AreEqual(RegistryValueKind.ExpandString, key.GetValueKind(name));
                    Assert.AreEqual("%SystemRoot%/" + name, key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                }
            }
        }
        finally { Registry.CurrentUser.DeleteSubKey(subkey, throwOnMissingSubKey: false); }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task RestartCompletesEveryPrefixOfAnInterruptedRelease(int restoredFields)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        await new SystemProxyManager(paths, registry, () => { }).EnableAsync(7890, "local");
        SystemProxyTransitionJournal release = SystemProxyTransitionJournal.Create(Original, registry.State, null, true)
            with { Stage = SystemProxyTransitionStage.Releasing, LastWriteStarted = SystemProxyRegistryField.ProxyOverride };
        await new SystemProxyTransactionJournalStore(paths).SaveAsync(release);
        if (restoredFields >= 1) { registry.SetProxyEnable(Original.ProxyEnable); }
        if (restoredFields >= 2) { registry.SetProxyServer(Original.ProxyServer); }
        if (restoredFields >= 3) { registry.SetProxyOverride(Original.ProxyOverride); }
        Assert.AreEqual(SystemProxyRecoveryOutcome.Restored, SystemProxyRecovery.RestoreProfile(paths, registry));
        Assert.AreEqual(Original, registry.State);
        Assert.IsFalse(File.Exists(paths.ProxyTransactionFile));
        Assert.AreEqual(SystemProxyRecoveryOutcome.NothingToRestore, SystemProxyRecovery.RestoreProfile(paths, registry));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CleanupRetryDoesNotRewriteTheRegistryAfterAnotherApplicationTakesOver(bool lockBackup)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager manager = new(paths, registry, () => { });
        await manager.EnableAsync(7890, "local");
        using (FileStream held = File.OpenRead(lockBackup ? paths.ProxyBackupFile : paths.ProxyOwnershipFile))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => manager.DisableAsync());
            Assert.AreEqual(SystemProxyState.RestoreRequired, manager.State);
            Assert.AreEqual(Original, registry.State);
        }
        ProxyRegistryState external = Original with { ProxyServer = "new-owner:1212" };
        registry.State = external;
        int writes = registry.RestoreWrites;
        Assert.AreEqual(SystemProxyRecoveryOutcome.Restored, SystemProxyRecovery.RestoreProfile(paths, registry));
        Assert.AreEqual(writes, registry.RestoreWrites);
        Assert.AreEqual(external, registry.State);
        Assert.IsFalse(File.Exists(paths.ProxyBackupFile) || File.Exists(paths.ProxyOwnershipFile) || File.Exists(paths.ProxyTransactionFile));
    }

    [TestMethod]
    [DataRow("ProxyEnable", RegistryValueKind.QWord)]
    [DataRow("ProxyServer", RegistryValueKind.ExpandString)]
    [DataRow("ProxyOverride", RegistryValueKind.ExpandString)]
    [DataRow("AutoConfigURL", RegistryValueKind.ExpandString)]
    [DataRow("AutoDetect", RegistryValueKind.QWord)]
    public async Task WindowsValueKindChangeAfterCommitIsAnOwnershipConflict(string field, RegistryValueKind kind)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        string subkey = @"Software\ClashTray.ProxyTests-" + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(subkey, writable: true, RegistryOptions.Volatile);
            key.SetValue("AutoDetect", 0, RegistryValueKind.DWord);
            key.SetValue("AutoConfigURL", "pac", RegistryValueKind.String);
            WindowsSystemProxyRegistry registry = new(() => Registry.CurrentUser.OpenSubKey(subkey, writable: true));
            SystemProxyManager manager = new(paths, registry, () => { });
            await manager.EnableAsync(7890, "local");
            object original = key.GetValue(field)!;
            key.SetValue(field, original, kind);
            ProxyRegistryState external = registry.ReadCurrentState();
            await manager.DisableAsync();
            Assert.AreEqual(SystemProxyState.RestoreRequired, manager.State);
            Assert.AreEqual(external, registry.ReadCurrentState());
            Assert.AreEqual(kind, key.GetValueKind(field));
        }
        finally { Registry.CurrentUser.DeleteSubKey(subkey, throwOnMissingSubKey: false); }
    }

    [TestMethod]
    public async Task UninstallCanRestoreUnderAPinnedLocalDirectory()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        await new SystemProxyManager(paths, registry, () => { }).EnableAsync(7890, "local");
        using ProxyRecoveryDirectory? lease = ProxyRecoveryDirectory.TryOpen(fixture.Root);
        Assert.IsNotNull(lease);
        Assert.AreEqual(SystemProxyRecoveryOutcome.Restored, SystemProxyRecovery.RestoreProfile(paths, registry));
        Assert.AreEqual(Original, registry.State);
    }

    [TestMethod]
    public void OnlyStatesReachableByOrderedRegistryWritesCanBeRecovered()
    {
        ProxyRegistryState next = Original.WithEndpoint(1, "127.0.0.1:7890", "local");
        SystemProxyTransitionJournal journal = SystemProxyTransitionJournal.Create(Original, next, null, true);
        foreach (SystemProxyTransitionStage stage in new[] { SystemProxyTransitionStage.Applying,
            SystemProxyTransitionStage.Restoring, SystemProxyTransitionStage.Releasing })
        {
            for (int last = stage == SystemProxyTransitionStage.Releasing ? 3 : 0; last <= 3; last++)
            {
                HashSet<int> reachable = [];
                for (int count = stage == SystemProxyTransitionStage.Releasing ? 3 : Math.Max(0, last - 1); count <= last; count++)
                {
                    int state = 0;
                    for (int i = 0; i < count; i++) { state |= 1 << i; }
                    reachable.Add(state);
                    if (stage == SystemProxyTransitionStage.Applying) { continue; }
                    for (int i = 0; i < count; i++) { state &= ~(1 << i); reachable.Add(state); }
                }
                for (int mask = 0; mask < 8; mask++)
                {
                    ProxyRegistryState current = Original with
                    {
                        ProxyEnable = (mask & 1) == 0 ? Original.ProxyEnable : next.ProxyEnable,
                        ProxyServer = (mask & 2) == 0 ? Original.ProxyServer : next.ProxyServer,
                        ProxyOverride = (mask & 4) == 0 ? Original.ProxyOverride : next.ProxyOverride
                    };
                    Assert.AreEqual(reachable.Contains(mask), SystemProxyTransactionRecovery.CanRecover(current,
                        journal with { Stage = stage, LastWriteStarted = (SystemProxyRegistryField)last }), $"{stage}/{last}/{mask}");
                }
            }
        }
    }

    [TestMethod]
    [DataRow(RegistryValueKind.Binary)]
    [DataRow(RegistryValueKind.MultiString)]
    [DataRow(RegistryValueKind.QWord)]
    [DataRow(RegistryValueKind.None)]
    public async Task WindowsNonstandardRegistryPayloadSurvivesAProcessRestart(RegistryValueKind kind)
    {
        await using TestFixtureDirectory fixture = new();
        string subkey = @"Software\ClashTray.ProxyTests-" + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(subkey, writable: true, RegistryOptions.Volatile);
            object data = kind switch
            {
                RegistryValueKind.MultiString => new[] { "first", "第二" },
                RegistryValueKind.QWord => 12345678912L,
                _ => new byte[] { 0, 128, 255 }
            };
            key.SetValue("ProxyServer", data, kind);
            AppPaths paths = new(fixture.Root, fixture.Root);
            WindowsSystemProxyRegistry registry = new(() => Registry.CurrentUser.OpenSubKey(subkey, writable: true));
            await new SystemProxyManager(paths, registry, () => { }).EnableAsync(7890, "local");
            Assert.AreEqual(SystemProxyRecoveryOutcome.Restored, SystemProxyRecovery.RestoreProfile(paths, registry));
            Assert.AreEqual(kind, key.GetValueKind("ProxyServer"));
            Assert.AreEqual(JsonSerializer.Serialize(data), JsonSerializer.Serialize(key.GetValue("ProxyServer")));
        }
        finally { Registry.CurrentUser.DeleteSubKey(subkey, throwOnMissingSubKey: false); }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(65536)]
    public async Task InvalidEndpointsLeaveNoRecoveryEvidence(int port)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager manager = new(paths, registry, () => { });
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => manager.EnableAsync(port, "local"));
        Assert.AreEqual(Original, registry.State);
        Assert.IsFalse(File.Exists(paths.ProxyBackupFile) || File.Exists(paths.ProxyOwnershipFile) || File.Exists(paths.ProxyTransactionFile));
    }

    [TestMethod]
    public async Task ConcurrentManagersRetainASingleOriginalAcrossReconfigurationAndRelease()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager[] managers = Enumerable.Range(0, 6)
            .Select(_ => new SystemProxyManager(paths, registry, () => { })).ToArray();
        await Task.WhenAll(managers.Select((manager, index) => manager.EnableAsync(7800 + index, "local")));
        Assert.AreEqual(Original, SystemProxyEvidence.Read<ProxyRegistryState>(paths.ProxyBackupFile));
        await Task.WhenAll(managers.Select((manager, index) => index % 2 == 0
            ? manager.DisableAsync() : manager.EnableAsync(8800 + index, "next")));
        await managers[0].DisableAsync();
        Assert.AreEqual(Original, registry.State);
        Assert.IsFalse(File.Exists(paths.ProxyBackupFile) || File.Exists(paths.ProxyOwnershipFile) || File.Exists(paths.ProxyTransactionFile));
    }

    [TestMethod]
    public async Task CancellingAQueuedManagerLeavesActiveOwnershipIntact()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager manager = new(paths, registry, () => { });
        await manager.EnableAsync(7890, "local");
        ProxyRegistryState applied = registry.State;
        using (await ProxyRecoveryDirectory.LockOperationAsync(paths, CancellationToken.None))
        using (CancellationTokenSource cancellation = new())
        {
            Task queued = manager.EnableAsync(7891, "other", cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued);
        }
        Assert.AreEqual(applied, registry.State);
        Assert.AreEqual(Original, SystemProxyEvidence.Read<ProxyRegistryState>(paths.ProxyBackupFile));
        await manager.DisableAsync();
        Assert.AreEqual(Original, registry.State);
    }

    [TestMethod]
    [DataRow("version")]
    [DataRow("stage")]
    [DataRow("missing-stage")]
    [DataRow("intendedState")]
    public async Task AnUnrecognizedJournalCannotAuthorizeRegistryChanges(string field)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(fixture.Root, fixture.Root);
        MemoryRegistry registry = new(Original);
        SystemProxyManager manager = new(paths, registry, () => { });
        await manager.EnableAsync(7890, "local");
        ProxyRegistryState applied = registry.State;
        SystemProxyTransitionJournal journal = SystemProxyTransitionJournal.Create(Original, applied, null, true);
        JsonObject document = JsonSerializer.SerializeToNode(journal, JsonSerializerOptions.Web)!.AsObject();
        switch (field)
        {
            case "version": document[field] = 2; break;
            case "stage": document[field] = 301; break;
            case "missing-stage": document.Remove("stage"); break;
            case "intendedState": document[field] = null; break;
            default: Assert.Fail("Unexpected fixture field."); break;
        }
        string original = document.ToJsonString();
        await File.WriteAllTextAsync(paths.ProxyTransactionFile, original);
        Assert.AreEqual(SystemProxyState.RestoreRequired, manager.DetectState());
        Assert.AreEqual(SystemProxyRecoveryOutcome.Failed, SystemProxyRecovery.RestoreProfile(paths, registry));
        Assert.AreEqual(original, await File.ReadAllTextAsync(paths.ProxyTransactionFile));
        Assert.AreEqual(applied, registry.State);
        Assert.AreEqual(0, registry.RestoreWrites);
    }

    [TestMethod]
    public void LegacyEvidenceCannotDistinguishAnInterruptedEnableFromAnExternalReset()
    {
        ProxyRegistryState applied = Original.WithEndpoint(1, "127.0.0.1:7890", "local");
        ProxyOwnershipState owner = new(applied.ProxyServer!, applied.ProxyOverride, applied.AutoConfigUrl, applied.AutoDetect);
        ProxyRegistryState afterTwoWrites = Original with { ProxyEnable = 1, ProxyServer = applied.ProxyServer };
        ProxyRegistryState afterExternalReset = applied with { ProxyOverride = Original.ProxyOverride };
        Assert.AreEqual(afterTwoWrites, afterExternalReset);
        Assert.AreEqual(SystemProxyOwnershipPolicy.CanRestore(afterTwoWrites, Original, owner),
            SystemProxyOwnershipPolicy.CanRestore(afterExternalReset, Original, owner));
    }

    private sealed class MemoryRegistry(ProxyRegistryState initial) : ISystemProxyRegistry
    {
        public ProxyRegistryState State { get; set; } = initial;
        public bool IgnoreRestore { get; set; }
        public int RestoreWrites { get; private set; }
        public ProxyRegistryState ReadCurrentState() => State;
        public void SetProxyEnable(int value) => State = State with { ProxyEnable = value };
        public void SetProxyServer(string? value) => State = State with { ProxyServer = value };
        public void SetProxyOverride(string? value) => State = State with { ProxyOverride = value };
        public void WriteState(ProxyRegistryState state)
        {
            RestoreWrites++;
            if (!IgnoreRestore) { State = state; }
        }
    }
}
