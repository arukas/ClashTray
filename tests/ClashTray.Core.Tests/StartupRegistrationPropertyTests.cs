using Microsoft.Win32;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class StartupRegistrationPropertyTests
{
    [TestMethod]
    public void OwnedStartupEntryRequiresTheExactCommandAndRegistryType()
    {
        string path = Environment.ProcessPath!;
        string expected = StartupManager.BuildCommand(path);
        RegistryValueSnapshot[] initial =
        [
            RegistryValueSnapshot.Missing,
            new(expected, RegistryValueKind.String, true),
            new(expected, RegistryValueKind.ExpandString, true),
            new("\"C:\\other\\program.exe\" --startup", RegistryValueKind.String, true),
            new(12, RegistryValueKind.DWord, true)
        ];
        bool[] choices = [false, true];
        foreach (RegistryValueSnapshot before in initial)
        {
            foreach (bool blockedByWindows in choices)
            {
                foreach (bool enable in choices)
                {
                    InMemoryStartupRegistry registry = new() { Current = before, StartupApprovedDisabled = blockedByWindows };
                    StartupManager manager = new(registry);
                    bool owned = before.Kind == RegistryValueKind.String && Equals(before.Value, expected);
                    StartupRegistrationStatus status = manager.GetStatus();
                    Assert.AreEqual(before.Exists, status.IsRegistered);
                    Assert.AreEqual(before.Exists && !owned, status.RequiresRepair);
                    Assert.AreEqual(owned, status.IsOwnedByClashTray, before.ToString());
                    Assert.AreEqual(owned && !blockedByWindows, status.IsEnabled);
                    StartupRegistrationChange change = manager.Ensure(enable, path);
                    RegistryValueSnapshot after = enable ? new(expected, RegistryValueKind.String, true)
                        : owned ? RegistryValueSnapshot.Missing : before;
                    Assert.AreEqual(after, registry.Current);
                    Assert.AreEqual(before != after, change.Changed);
                    manager.Rollback(change);
                    Assert.AreEqual(before, registry.Current);
                    Assert.AreEqual(blockedByWindows, registry.StartupApprovedDisabled);
                }
            }
        }
    }

    [TestMethod]
    public void RollbackLeavesThirdPartyReplacementsIncludingTypeOnlyChangesIntact()
    {
        string path = Environment.ProcessPath!;
        string command = StartupManager.BuildCommand(path);
        RegistryValueSnapshot[] replacements =
        [
            new(command, RegistryValueKind.ExpandString, true),
            new(command + " /changed", RegistryValueKind.String, true),
            new(3, RegistryValueKind.DWord, true)
        ];
        foreach (RegistryValueSnapshot replacement in replacements)
        {
            InMemoryStartupRegistry registry = new();
            StartupManager manager = new(registry);
            StartupRegistrationChange change = manager.Ensure(true, path);
            registry.Current = replacement;
            manager.Rollback(change);
            Assert.AreEqual(replacement, registry.Current);
        }
    }
}
