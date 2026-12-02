using System.Text.Json;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SystemProxyRecoveryTests
{
    [TestMethod]
    public void NoEvidenceIsAnIdempotentNoOp()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(root, root);
        FakeSystemProxyRegistry registry = new(OriginalState());

        try
        {
            Assert.AreEqual(
                SystemProxyRecoveryOutcome.NothingToRestore,
                SystemProxyRecovery.RestoreProfile(paths, registry));
            Assert.AreEqual(0, registry.RestoreWriteCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void OwnedStateIsRestoredAndEvidenceIsRemoved()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(root, root);
        ProxyRegistryState original = OriginalState();
        ProxyRegistryState owned = OwnedState();
        WriteEvidence(paths, original, owned);
        FakeSystemProxyRegistry registry = new(owned);

        try
        {
            Assert.AreEqual(
                SystemProxyRecoveryOutcome.Restored,
                SystemProxyRecovery.RestoreProfile(paths, registry));
            Assert.AreEqual(original, registry.State);
            Assert.IsFalse(File.Exists(paths.ProxyBackupFile));
            Assert.IsFalse(File.Exists(paths.ProxyOwnershipFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void OtherClientOwnershipIsReportedAsConflictAndEvidenceIsKept()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(root, root);
        ProxyRegistryState original = OriginalState();
        ProxyRegistryState owned = OwnedState();
        WriteEvidence(paths, original, owned);
        FakeSystemProxyRegistry registry = new(owned with { ProxyServer = "127.0.0.1:9999" });

        try
        {
            Assert.AreEqual(
                SystemProxyRecoveryOutcome.Conflict,
                SystemProxyRecovery.RestoreProfile(paths, registry));
            Assert.AreEqual(owned with { ProxyServer = "127.0.0.1:9999" }, registry.State);
            Assert.IsTrue(File.Exists(paths.ProxyBackupFile));
            Assert.IsTrue(File.Exists(paths.ProxyOwnershipFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void ReadBackMismatchIsAFailureAndKeepsRecoveryEvidence()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(root, root);
        WriteEvidence(paths, OriginalState(), OwnedState());
        FakeSystemProxyRegistry registry = new(OwnedState()) { IgnoreWrite = true };

        try
        {
            Assert.AreEqual(
                SystemProxyRecoveryOutcome.Failed,
                SystemProxyRecovery.RestoreProfile(paths, registry));
            Assert.IsTrue(File.Exists(paths.ProxyBackupFile));
            Assert.IsTrue(File.Exists(paths.ProxyOwnershipFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void IncompleteEvidenceIsAFailureInsteadOfSilentSuccess()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(root, root);
        File.WriteAllText(paths.ProxyBackupFile, JsonSerializer.Serialize(OriginalState()));
        FakeSystemProxyRegistry registry = new(OwnedState());

        try
        {
            Assert.AreEqual(
                SystemProxyRecoveryOutcome.Failed,
                SystemProxyRecovery.RestoreProfile(paths, registry));
            Assert.IsTrue(File.Exists(paths.ProxyBackupFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ProxyRegistryState OriginalState() =>
        new(0, null, null, null, 0);

    private static ProxyRegistryState OwnedState() =>
        new(1, "127.0.0.1:7890", "localhost;127.*", null, 0);

    private static void WriteEvidence(
        AppPaths paths,
        ProxyRegistryState original,
        ProxyRegistryState owned)
    {
        Directory.CreateDirectory(paths.LocalRoot);
        File.WriteAllText(paths.ProxyBackupFile, JsonSerializer.Serialize(original));
        File.WriteAllText(
            paths.ProxyOwnershipFile,
            JsonSerializer.Serialize(SystemProxyOwnershipPolicy.Create(owned)));
    }

    private sealed class FakeSystemProxyRegistry(ProxyRegistryState initialState) : ISystemProxyRegistry
    {
        public ProxyRegistryState State { get; private set; } = initialState;

        public bool IgnoreWrite { get; init; }

        public int RestoreWriteCount { get; private set; }

        public ProxyRegistryState ReadCurrentState() => State;

        public void SetProxyEnable(int value) => State = State with { ProxyEnable = value };

        public void SetProxyServer(string? value) => State = State with { ProxyServer = value };

        public void SetProxyOverride(string? value) => State = State with { ProxyOverride = value };

        public void WriteState(ProxyRegistryState state)
        {
            RestoreWriteCount++;
            if (!IgnoreWrite)
            {
                State = state;
            }
        }
    }
}
