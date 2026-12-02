using System.Net;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeServicePollingReconciliationTests
{
    [TestMethod]
    public async Task ServiceUnavailableReconciliationRevokesOwnedProxyAndMarksTunUnavailable()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        AppSettings settings = RuntimeTestHelpers.CreatePortSafeSettings() with { SystemProxyEnabled = true };
        FakeSystemProxyController proxy = new(SystemProxyState.Off);
        using ControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            new TestSettingsStore(settings),
            proxy,
            ownership: new FixtureCoreOwnershipObservationSource(),
            controllerApiFactory: () => api);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            runtime.AttachControllerForTesting(api, usingServiceCore: true);
            await runtime.SetSystemProxyAsync(true);
            Assert.AreEqual(SystemProxyState.On, proxy.State);

            CoreBindingEpochs expected = runtime.CaptureCoreBindingEpochsForTesting();
            ServiceCoreReconciliation unavailable = new(
                ServiceCoreReconciliationStatus.ServiceUnavailable,
                ServiceFailure: new TimeoutException("service pipe unavailable"));

            bool applied = await runtime.ApplyServiceReconciliationForTestingAsync(unavailable, expected);

            Assert.IsTrue(applied);
            Assert.AreEqual(SystemProxyState.Off, proxy.State);
            Assert.AreEqual(SystemProxyState.Off, runtime.Snapshot.SystemProxy);
            Assert.AreEqual(TunState.Unavailable, runtime.Snapshot.Tun);
            Assert.IsFalse(runtime.IsCoreHealthConfirmedForTesting);
        }, async () =>
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task DelayedStatusCannotReplaceNewControllerSession()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        AppSettings settings = RuntimeTestHelpers.CreatePortSafeSettings();
        using ControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            new TestSettingsStore(settings),
            new FakeSystemProxyController(SystemProxyState.Off),
            ownership: new FixtureCoreOwnershipObservationSource(),
            controllerApiFactory: () => api);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            runtime.AttachControllerForTesting(api, usingServiceCore: true);
            CoreRuntimeBinding oldBinding = runtime.ActiveRuntimeBinding!;
            CoreBindingEpochs oldEpochs = runtime.CaptureCoreBindingEpochsForTesting();

            runtime.AttachControllerForTesting(api, usingServiceCore: true);
            CoreRuntimeBinding currentBinding = runtime.ActiveRuntimeBinding!;
            Assert.AreNotSame(oldBinding, currentBinding);

            ServiceResponse staleResponse = new(
                Guid.NewGuid(),
                true,
                TunState.Off,
                Core: CoreState.Running,
                RuntimeBinding: oldBinding);
            ServiceCoreReconciliation stale = new(
                ServiceCoreReconciliationStatus.ReattachRequired,
                staleResponse,
                ServiceCoreReconciler.Admit(staleResponse));

            bool applied = await runtime.ApplyServiceReconciliationForTestingAsync(stale, oldEpochs);

            Assert.IsFalse(applied);
            Assert.AreSame(currentBinding, runtime.ActiveRuntimeBinding,
                "A delayed response must not replace the current controller binding.");
            Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
        }, async () =>
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task NewServiceBindingIsAdoptedOnlyWithMatchingEpochs()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        AppSettings settings = RuntimeTestHelpers.CreatePortSafeSettings();
        using ControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient initialApi = new(
            httpClient,
            new Uri($"http://127.0.0.1:{settings.ControllerPort}/"),
            string.Empty);
        MihomoApiClient adoptedApi = new(
            httpClient,
            new Uri($"http://127.0.0.1:{settings.ControllerPort}/"),
            string.Empty);
        int factoryCalls = 0;
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            new TestSettingsStore(settings),
            new FakeSystemProxyController(SystemProxyState.Off),
            ownership: new FixtureCoreOwnershipObservationSource(),
            controllerApiFactory: () =>
            {
                Interlocked.Increment(ref factoryCalls);
                return adoptedApi;
            });

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            runtime.AttachControllerForTesting(initialApi, usingServiceCore: true);
            CoreBindingEpochs expected = runtime.CaptureCoreBindingEpochsForTesting();
            CoreRuntimeBinding adoptedBinding = runtime.ActiveRuntimeBinding! with
            {
                InstanceId = Guid.NewGuid(),
                OwnerInstanceId = Guid.NewGuid()
            };
            ServiceResponse running = new(
                Guid.NewGuid(),
                true,
                TunState.Off,
                Core: CoreState.Running,
                RuntimeBinding: adoptedBinding);
            ServiceCoreReconciliation reconciliation = new(
                ServiceCoreReconciliationStatus.ReattachRequired,
                running,
                ServiceCoreReconciler.Admit(running));

            bool applied = await runtime.ApplyServiceReconciliationForTestingAsync(reconciliation, expected);

            Assert.IsTrue(applied);
            Assert.AreSame(adoptedBinding, runtime.ActiveRuntimeBinding);
            Assert.AreEqual(1, factoryCalls);
            Assert.IsFalse(runtime.IsCoreHealthConfirmedForTesting,
                "Adopting a service binding must require a fresh health confirmation.");
        }, async () =>
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    private sealed class ControllerHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string body = request.RequestUri?.AbsolutePath switch
            {
                "/version" => "{\"version\":\"v1.19.30\"}",
                "/configs" => "{\"mode\":\"rule\",\"tun\":{\"enable\":false}}",
                "/proxies" => "{\"proxies\":{}}",
                "/traffic" => "{\"upTotal\":0,\"downTotal\":0,\"up\":0,\"down\":0}\n",
                "/memory" => "{\"inuse\":0}\n",
                "/connections" => "{\"connections\":[]}",
                "/rules" => "{\"rules\":[]}",
                "/providers/proxies" => "{\"providers\":{}}",
                "/providers/rules" => "{\"providers\":{}}",
                _ => "{}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }
}
