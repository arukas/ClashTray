using System.Text;
using System.Text.Json;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class AtomicFileTests
{
    [TestMethod]
    public async Task PersistentDenyDeleteHandleLeavesTheRecoverableJournalIntact()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            ConfigurationSwitchJournalStore store = new(paths);
            await File.WriteAllTextAsync(paths.ConfigurationSwitchJournalFile, "original");
            using (FileStream held = File.OpenRead(paths.ConfigurationSwitchJournalFile))
            {
                try
                {
                    await store.ClearAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Fail("The journal was deleted while a reader denied replacement.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Assert.AreEqual("original", await File.ReadAllTextAsync(paths.ConfigurationSwitchJournalFile));
                }
            }
            await store.ClearAsync();
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ReaderOverlappingCommitPreservesOriginalUntilReplacementOrCancellation(bool json, bool cancel)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string path = Path.Combine(root, "state.json");
            await File.WriteAllTextAsync(path, "123");
            using CancellationTokenSource lifetime = new();
            Task writer;
            using (FileStream reader = File.OpenRead(path))
            {
                writer = json
                    ? AtomicFile.WriteJsonAsync(path, 456, JsonSerializerOptions.Web, lifetime.Token)
                    : AtomicFile.WriteBytesAsync(path, "456"u8.ToArray(), lifetime.Token);
                using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
                while (!writer.IsCompleted && !Directory.EnumerateFiles(root, "*.tmp").Any())
                {
                    await Task.Delay(1, deadline.Token);
                }
                byte[] observed = new byte[3];
                await reader.ReadExactlyAsync(observed);
                Assert.AreEqual("123", Encoding.ASCII.GetString(observed));
                if (cancel)
                {
                    await lifetime.CancelAsync();
                    // Keep the deny-delete handle until the writer has observed cancellation.
                    // A move already entering the OS may otherwise win when we release it.
                    await Assert.ThrowsAsync<OperationCanceledException>(() => writer);
                }
            }

            if (!cancel) { await writer; }
            Assert.AreEqual(cancel ? "123" : "456", await File.ReadAllTextAsync(path));
            Assert.IsFalse(Directory.EnumerateFiles(root, "*.tmp").Any());
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }
}
