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
                "http" => new HttpRequestException("private fixture detail", null, System.Net.HttpStatusCode.BadGateway),
                "invalid-data" => new InvalidDataException("private fixture detail"),
                "timeout" => new TimeoutException("private fixture detail"),
                _ => new OperationCanceledException("private fixture detail")
            };
            await runtime.RunOptionalRefreshAsync(_ => Task.FromException(fault));
            Assert.IsNotNull(legacy);
            Assert.IsNotNull(app);
            LogEntry warning = legacy.Logs.Single(entry => entry.Message.Contains("/metrics", StringComparison.Ordinal));
            Assert.AreEqual("warning", warning.Level);
            Assert.IsFalse(warning.Message.Contains("private fixture detail", StringComparison.Ordinal));
            Assert.IsTrue(app.ActiveController.Logs.Contains(warning));
            Assert.IsTrue(runtime.Snapshot.Logs.Contains(warning));
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }
}
