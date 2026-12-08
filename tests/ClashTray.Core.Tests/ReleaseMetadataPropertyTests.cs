using System.Diagnostics;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ReleaseMetadataPropertyTests
{
    [TestMethod]
    public async Task ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree()
    {
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "ClashTray.sln"))) { repo = repo.Parent; }
        Assert.IsNotNull(repo);
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            string script = Path.Combine(repo.FullName, "tests", "ClashTray.Core.Tests", "ReleaseMetadataProperties.ps1");
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", script, "-RepositoryRoot", repo.FullName, "-Fixture", root })
            {
                start.ArgumentList.Add(arg);
            }
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the release metadata probe.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(1));
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); }
            }
            Assert.AreEqual(0, process.ExitCode, (await output) + (await error));
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }
}
