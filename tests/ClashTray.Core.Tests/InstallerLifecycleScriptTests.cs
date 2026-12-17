namespace ClashTray.Core.Tests;

[TestClass]
public sealed class InstallerLifecycleScriptTests
{
    private static string ReadInstallerScript()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ClashTray.sln")))
        {
            directory = directory.Parent;
        }

        Assert.IsNotNull(directory, "Could not locate the repository root.");
        string path = Path.Combine(directory.FullName, "packaging", "ClashTray.iss");
        Assert.IsTrue(File.Exists(path), $"Missing installer script: {path}");
        return File.ReadAllText(path);
    }

    [TestMethod]
    public void UninstallCleanupRunsAfterConfirmationBeforeFileRemoval()
    {
        string script = ReadInstallerScript();

        Assert.IsFalse(
            script.Contains("function PrepareToUninstall", StringComparison.Ordinal),
            "Inno Setup 7 does not call PrepareToUninstall; cleanup must not depend on it.");
        int uninstallStep = script.IndexOf("if CurUninstallStep = usUninstall", StringComparison.Ordinal);
        int stopService = script.IndexOf("if not StopOwnedService(True)", uninstallStep, StringComparison.Ordinal);
        int restoreProxy = script.IndexOf("if not RestoreOwnedProxyState()", stopService, StringComparison.Ordinal);
        int removeService = script.IndexOf("if not RemoveOwnedService()", restoreProxy, StringComparison.Ordinal);
        int postUninstall = script.IndexOf("CurUninstallStep = usPostUninstall", removeService, StringComparison.Ordinal);

        Assert.IsTrue(uninstallStep >= 0, "usUninstall cleanup hook is missing.");
        Assert.IsTrue(stopService > uninstallStep, "The service must stop before proxy restoration.");
        Assert.IsTrue(restoreProxy > stopService, "Proxy restoration must run before service removal.");
        Assert.IsTrue(removeService > restoreProxy, "The service registration must be removed after cleanup.");
        Assert.IsTrue(postUninstall > removeService, "Data deletion must remain in usPostUninstall.");
    }

    [TestMethod]
    public void UpgradePreservesRegistrationAndFilesUntilNewServiceIsVerified()
    {
        string script = ReadInstallerScript();
        int prepare = script.IndexOf("or not CaptureOwnedServiceConfiguration()", StringComparison.Ordinal);
        int backup = script.IndexOf("if not BackupExistingInstall()", prepare, StringComparison.Ordinal);
        int verify = script.IndexOf("AfterInstall: InstallVerifiedService", StringComparison.Ordinal);
        int enforce = script.IndexOf("String: \"{code:RequireServiceVerification}\"", StringComparison.Ordinal);
        int rollback = script.IndexOf("if RollbackFailedInstall() then", backup, StringComparison.Ordinal);

        Assert.IsTrue(prepare >= 0, "Upgrade must capture the old service registration.");
        Assert.IsTrue(backup > prepare, "Upgrade must preserve old files before replacement.");
        Assert.IsTrue(verify >= 0, "Verification must run before Inno commits the payload.");
        Assert.IsTrue(enforce > verify, "Inno must enforce the verification result within its install transaction.");
        Assert.IsTrue(rollback > verify, "A failed verified upgrade must have a rollback path.");
    }

    [TestMethod]
    public void EveryUpgradeDirectoryBackupSlotIsInitialized()
    {
        string script = ReadInstallerScript();
        System.Text.RegularExpressions.Match declaration = System.Text.RegularExpressions.Regex.Match(
            script,
            @"UpgradeDirectories\s*:\s*array\s*\[0\.\.(\d+)\]\s*of\s*TUpgradeDirectory;");
        Assert.IsTrue(declaration.Success, "The upgrade directory array declaration is missing.");
        int lastIndex = int.Parse(declaration.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        int checkStart = script.IndexOf("function CheckUpgradeDirectories(): Boolean;", StringComparison.Ordinal);
        int checkEnd = script.IndexOf("function BackupExistingInstall(): Boolean;", checkStart, StringComparison.Ordinal);
        Assert.IsTrue(checkStart >= 0 && checkEnd > checkStart, "CheckUpgradeDirectories was not found.");
        string check = script[checkStart..checkEnd];

        for (int index = 0; index <= lastIndex; index++)
        {
            Assert.IsTrue(
                System.Text.RegularExpressions.Regex.IsMatch(
                    check,
                    $@"UpgradeDirectories\[{index}\]\.Path\s*:="),
                $"UpgradeDirectories[{index}] has no Path initialization; rollback would skip that directory.");
        }

        StringAssert.Contains(check, "ExpandConstant('{commonappdata}\\ClashTray\\geo')", StringComparison.Ordinal);
    }
}
