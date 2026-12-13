using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeConfigTemporaryFileTests
{
    [TestMethod]
    [DataRow("normal", false)]
    [DataRow("normal", true)]
    [DataRow("startup", false)]
    [DataRow("startup", true)]
    [DataRow("candidate", false)]
    [DataRow("candidate", true)]
    public async Task FailureAfterStagingPreservesTheOriginalAndRemovesOnlyItsOwnTemporaryFile(string variant, bool cancel)
    {
        for (int mask = 0; mask < 4; mask++)
        {
            await VerifyStagingFailureAsync(variant, cancel, mask);
        }
    }

    private static async Task VerifyStagingFailureAsync(string variant, bool cancel, int mask)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string source = Path.Combine(root, "input.yaml");
            string runtime = Path.Combine(root, "runtime.yaml");
            List<string> preserved = [];
            if ((mask & 1) != 0) { preserved.Add(runtime + ".someone-else.tmp"); }
            if ((mask & 2) != 0) { preserved.Add($"{runtime}.{Guid.NewGuid():N}.tmp"); }
            await File.WriteAllTextAsync(source, "mode: direct\nrules: []");
            await File.WriteAllTextAsync(runtime, "previous");
            foreach (string file in preserved) { await File.WriteAllTextAsync(file, Path.GetFileName(file)); }
            using CancellationTokenSource lifetime = new();
            using FileStream reader = File.OpenRead(runtime);
            Task<string> write = variant switch
            {
                "normal" => RuntimeConfigBuilder.BuildAsync(source, runtime, new AppSettings(), lifetime.Token),
                "startup" => RuntimeConfigBuilder.BuildForCoreStartAsync(source, runtime, new AppSettings(), null, lifetime.Token),
                _ => RuntimeConfigBuilder.BuildControllerCandidateAsync(source, runtime, 9091, lifetime.Token)
            };
            if (cancel)
            {
                using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
                while (Directory.GetFiles(root, "runtime.yaml.*.tmp").Length == preserved.Count && !write.IsCompleted)
                {
                    await Task.Delay(1, deadline.Token);
                }
                await lifetime.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => write);
            }
            else
            {
                try { await write; Assert.Fail("Expected the locked destination to reject replacement."); }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
            }

            Assert.AreEqual("previous", await File.ReadAllTextAsync(runtime));
            Assert.AreEqual("mode: direct\nrules: []", await File.ReadAllTextAsync(source));
            CollectionAssert.AreEquivalent(preserved, Directory.GetFiles(root, "*.tmp"));
            foreach (string file in preserved) { Assert.AreEqual(Path.GetFileName(file), await File.ReadAllTextAsync(file)); }
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }
}
