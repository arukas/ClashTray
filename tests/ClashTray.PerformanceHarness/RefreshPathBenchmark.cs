using System.Diagnostics;
using System.Globalization;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.PerformanceHarness;

internal static class RefreshPathBenchmark
{
    internal static void RunStateUpdates()
    {
        const string url = "https://example.test/config?token=fixture-private";
        const string masked = "https://example.test/config?[已隐藏]";
        string resources = string.Join(' ', Enumerable.Range(0, 16).Select(i => $"https://node{i}.test/config?token=key{i}"));
        string redacted = string.Join(' ', Enumerable.Range(0, 16).Select(i => $"https://node{i}.test/config?[已隐藏]"));
        RunCase("none", null, null);
        RunCase("short", "Timeout", null);
        RunCase("urls", url, url);
        RunCase("resources", resources, resources);
        RunCase("replace-one", url, resources, replaceOne: true);
        RunCase("replace-both", url, url, replaceOne: true, replaceBoth: true);

        void RunCase(string name, string? error, string? coreError, bool replaceOne = false, bool replaceBoth = false)
        {
            RuntimeSnapshot initial = new(new(CoreState.Stopped, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, coreError),
                SystemProxyState.Off, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], error);
            RuntimeStateStore store = new(initial);
            RuntimeSnapshot expected = initial with
            {
                ErrorMessage = Mask(error),
                Core = initial.Core with { ErrorMessage = Mask(coreError) }
            };
            Validate(expected, 0);
            long calls = 0;
            Func<RuntimeSnapshot, RuntimeSnapshot> reducer = Reduce;
            Measure("state/" + name, 64, () => store.Update(reducer) == ++calls ? 1 : 0, expected: 1);
            bool on = calls % 2 != 0;
            Validate(expected with
            {
                Tun = on ? TunState.On : TunState.Off,
                ErrorMessage = replaceOne ? Mask(NewError(on)) : expected.ErrorMessage,
                Core = replaceBoth ? expected.Core with { ErrorMessage = Mask(NewError(!on)) } : expected.Core
            }, calls);

            RuntimeSnapshot Reduce(RuntimeSnapshot current)
            {
                bool enable = current.Tun == TunState.Off;
                return current with
                {
                    Tun = enable ? TunState.On : TunState.Off,
                    ErrorMessage = replaceOne ? NewError(enable) : current.ErrorMessage,
                    Core = replaceBoth ? current.Core with { ErrorMessage = NewError(!enable) } : current.Core
                };
            }

            void Validate(RuntimeSnapshot snapshot, long revision)
            {
                if (store.Snapshot != snapshot || store.Revision != revision)
                {
                    throw new InvalidOperationException($"Unexpected snapshot or revision for {name}.");
                }
            }
        }

        static string NewError(bool on) => on ? "https://a.test/?token=new-a" : "https://b.test/?token=new-b";
        string? Mask(string? value) => value == resources ? redacted : value switch
        {
            url => masked,
            "https://a.test/?token=new-a" => "https://a.test/?[已隐藏]",
            "https://b.test/?token=new-b" => "https://b.test/?[已隐藏]",
            _ => value
        };
    }

    internal static void RunControllerRefresh()
    {
        using MetricHandler handler = new();
        using HttpClient client = new(handler, disposeHandler: false);
        MihomoApiClient api = new(client, new Uri("http://127.0.0.1:9090/"), string.Empty);
        foreach (ControllerDataDemand demand in new[] { ControllerDataDemand.None, ControllerDataDemand.Metrics })
        {
            MihomoControllerSnapshotData? previous = null;
            Measure($"controller/{demand}", 512, () =>
            {
                previous = MihomoControllerSnapshotReader.ReadWithDemandAsync(api, "test", "test", previous,
                    includeLogs: false, demand).GetAwaiter().GetResult();
                return previous.ErrorMessage is null && previous.Status.Mode == ProxyMode.Global
                    ? (int)(previous.Status.MemoryBytes + previous.Status.UploadBytesPerSecond) : -1;
            }, demand == ControllerDataDemand.None ? 0 : 45, includeWorkerAllocations: true);
        }
    }

    private sealed class MetricHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath switch
                {
                    "/configs" => "{\"mode\":\"global\"}",
                    "/traffic" => "{\"upTotal\":100,\"downTotal\":200,\"up\":3,\"down\":4}\n",
                    "/memory" => "{\"inuse\":42}\n",
                    _ => throw new InvalidOperationException("Unexpected request.")
                })
            });
    }

    internal static void RunEndpointRows()
    {
        foreach (int count in new[] { 0, 8, 32 })
        {
            EndpointDescriptor[] displayed = [ControllerEndpointFactory.CreateLocal(9090), .. Enumerable.Range(0, count)
                .Select(i => EndpointUriNormalizer.CreateRemoteDescriptor(new($"remote-{i}"), $"Node {i}",
                    new Uri($"https://node-{i}.example.test/")))];
            string previous = Signature(displayed);
            foreach (bool changed in new[] { false, true })
            {
                EndpointDescriptor[] copy = [.. displayed];
                if (changed) { copy[^1] = copy[^1] with { DisplayName = "Renamed" }; }
                IReadOnlyList<EndpointDescriptor> observed = Array.AsReadOnly(copy);
                string caseName = $"editor/{count}/{(changed ? "changed" : "equal")}";
                int expected = changed ? 0 : 1;
                Measure(caseName + "/signature", 128, () => Signature(observed) == previous ? 1 : 0, expected);
                Measure(caseName + "/sequence", 128, () => displayed.SequenceEqual(observed) ? 1 : 0, expected);
                Measure(caseName + "/indexed", 128, () => SnapshotDataComparer.HasSameEndpoints(displayed, observed) ? 1 : 0, expected);
            }
        }

        static string Signature(IReadOnlyList<EndpointDescriptor> rows) =>
            EndpointId.Local.Value + '\u001D' + string.Empty + '\u001D' + string.Join('\u001F', rows.Select(endpoint =>
                $"{endpoint.Id.Value}\u001E{endpoint.DisplayName}\u001E{endpoint.BaseUri.AbsoluteUri}\u001E{endpoint.Security}\u001E{endpoint.IsEnabled}"));
    }

    internal static async Task RunCatalogAsync()
    {
        foreach (int count in new[] { 0, 8, 32 })
        {
            DirectoryInfo root = Directory.CreateTempSubdirectory("ClashTrayCatalogBenchmark-");
            try
            {
                AppPaths paths = new(Path.Combine(root.FullName, "user"), Path.Combine(root.FullName, "service"));
                EndpointRecord[] rows = Enumerable.Range(0, count).Select(i => new EndpointRecord(
                    EndpointUriNormalizer.CreateRemoteDescriptor(new($"remote-{i}"), $"Node {i}",
                        new Uri($"https://node-{i}.example.test/")))).ToArray();
                await new EndpointStore(paths).SaveAsync(rows);
                await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
                await runtime.LoadEndpointCatalogAsync();
                Validate(runtime.AppSnapshot);
                Measure($"catalog/{count}", 128, () => runtime.AppSnapshot.Endpoints.Count, count + 1);
                Validate(runtime.AppSnapshot);

                void Validate(AppSnapshot snapshot)
                {
                    if (snapshot.ActiveController.Endpoint.Id != EndpointId.Local
                        || snapshot.Endpoints[0] != snapshot.ActiveController.Endpoint
                        || !snapshot.Endpoints.Skip(1).SequenceEqual(rows.Select(row => row.Descriptor)))
                    {
                        throw new InvalidOperationException("Snapshot lost the selected controller or changed its endpoint catalog.");
                    }
                }
            }
            finally { root.Delete(recursive: true); }
        }
    }

    internal static void Run()
    {
        Console.WriteLine($"runtime={Environment.Version} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        List<RuleInfo> rules = Enumerable.Range(0, 5_000)
            .Select(i => new RuleInfo("DOMAIN", $"node-{i}.example", "DIRECT", 1)).ToList();
        List<RuleInfo> copy = rules.Select(rule => rule with { }).ToList();
        List<RuleInfo> changed = [.. copy];
        changed[^1] = changed[^1] with { Size = 2 };
        foreach ((string name, List<RuleInfo> current) in new[] { ("same-list", rules), ("fresh-equal", copy), ("last-changed", changed) })
        {
            Measure("rules/" + name, 128, () => ReferenceEquals(
                SnapshotDataComparer.ReuseIfEqual(rules, current),
                rules) ? 1 : 0, expected: name == "last-changed" ? 0 : 1);
        }

        string[] yaml = ["allow-lan: false", "mixed-port: 7890", "rules:", .. rules.Select(rule => $"  - DOMAIN,{rule.Payload},DIRECT")];
        Measure("yaml/effective-listeners", 8, () =>
            MihomoListenerPlanAnalyzer.AnalyzeEffectiveLines(yaml).ProxyBindings.Count, expected: 2);
        MeasureConfigurationBuild(yaml);

        foreach (int length in new[] { 48, 4096 })
        {
            string input = string.Concat(Enumerable.Repeat(new string('x', length) + "\r\n", 1_000));
            Measure($"stdout/1000x{length}", 4, () => CountOutputAsync(input).GetAwaiter().GetResult(),
                expected: 1_000 * length);
        }
    }

    private static void MeasureConfigurationBuild(string[] yaml)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("ClashTrayRefreshBenchmark-");
        try
        {
            string source = Path.Combine(root.FullName, "source.yaml");
            string destination = Path.Combine(root.FullName, "runtime.yaml");
            File.WriteAllLines(source, yaml);
            AppSettings settings = new();
            Measure("yaml/file-to-runtime", 2, () =>
                RuntimeConfigBuilder.BuildAsync(source, destination, settings).GetAwaiter().GetResult() == destination ? 1 : 0,
                expected: 1, includeWorkerAllocations: true);
            string result = File.ReadAllText(destination);
            if (!result.Contains(yaml[^1].Trim(), StringComparison.Ordinal)
                || !result.Contains("127.0.0.1", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The runtime configuration lost rules or the loopback controller.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<int> CountOutputAsync(string input)
    {
        int characters = 0;
        using StringReader reader = new(input);
        await MihomoProcessManager.DrainOutputAsync(reader, false, (line, _) => characters += line.Length,
            CancellationToken.None);
        return characters;
    }

    private static void Measure(string name, int repetitions, Func<int> run, int expected, bool includeWorkerAllocations = false)
    {
        // Calibrate each case so the clock measures a batch, even for the identity fast path.
        if (run() != expected) { throw new InvalidOperationException($"Incorrect benchmark output for {name}."); }
        while (true)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < repetitions; i++)
            {
                if (run() != expected) { throw new InvalidOperationException($"Incorrect benchmark output for {name}."); }
            }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 5) { break; }
            repetitions *= 2;
        }
        double[] elapsed = new double[11];
        long[] bytes = new long[elapsed.Length];
        for (int sample = -3; sample < elapsed.Length; sample++)
        {
            long before = AllocatedBytes();
            long start = Stopwatch.GetTimestamp();
            int checksum = 0;
            for (int i = 0; i < repetitions; i++)
            {
                checksum += run();
            }
            TimeSpan duration = Stopwatch.GetElapsedTime(start);
            long allocated = AllocatedBytes() - before;
            if (checksum != expected * repetitions)
            {
                throw new InvalidOperationException($"Incorrect benchmark output for {name}.");
            }
            if (sample >= 0)
            {
                elapsed[sample] = duration.TotalNanoseconds / repetitions;
                bytes[sample] = allocated / repetitions;
            }
        }
        Array.Sort(elapsed);
        Array.Sort(bytes);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name} batch={repetitions} ns/op median={elapsed[5]:F1} p95={elapsed[10]:F1} bytes/op={bytes[5]}"));

        long AllocatedBytes() => includeWorkerAllocations ? GC.GetTotalAllocatedBytes(precise: true) : GC.GetAllocatedBytesForCurrentThread();
    }
}
