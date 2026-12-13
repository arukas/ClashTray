using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class BackgroundRefreshPublicationTests
{
    [TestMethod]
    [DataRow("http")]
    [DataRow("invalid-data")]
    [DataRow("timeout")]
    [DataRow("unrelated-cancellation")]
    public async Task BackgroundFailurePublishesTheWarningToBothSnapshotConsumers(string failure)
    {
        foreach (string detail in new[]
        {
            "private fixture detail",
            "https://user:private-marker@example.invalid/file?token=private-marker",
            "Authorization: Bearer private-marker",
            @"C:\Users\private-marker\AppData\Local\ClashTray\settings.json"
        })
        {
            foreach (int padding in new[] { 0, 1000, 1024 })
            {
                await VerifyWarningAsync(failure, new string('x', padding) + " " + detail);
            }
        }
    }

    private static async Task VerifyWarningAsync(string failure, string detail)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(new(Path.Combine(root, "user"), Path.Combine(root, "service")));
            RuntimeSnapshot? legacy = null;
            AppSnapshot? app = null;
            runtime.SnapshotChanged += (_, value) => legacy = value;
            runtime.AppSnapshotChanged += (_, value) => app = value;
            Exception fault = failure switch
            {
                "http" => new HttpRequestException(detail, null, System.Net.HttpStatusCode.BadGateway),
                "invalid-data" => new InvalidDataException(detail),
                "timeout" => new TimeoutException(detail),
                _ => new OperationCanceledException(detail)
            };
            await runtime.RunOptionalRefreshAsync(_ => Task.FromException(fault));
            Assert.IsNotNull(legacy);
            Assert.IsNotNull(app);
            LogEntry warning = legacy.Logs.Single(entry => entry.Message.Contains("/metrics", StringComparison.Ordinal));
            Assert.AreEqual("warning", warning.Level);
            foreach (LogEntry entry in legacy.Logs.Concat(app.ActiveController.Logs))
            {
                Assert.IsFalse(entry.Message.Contains("private-marker", StringComparison.Ordinal));
                Assert.IsFalse(entry.Message.Contains("private fixture detail", StringComparison.Ordinal));
            }
            Assert.IsTrue(app.ActiveController.Logs.Contains(warning));
            Assert.IsTrue(runtime.Snapshot.Logs.Contains(warning));
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }
}
