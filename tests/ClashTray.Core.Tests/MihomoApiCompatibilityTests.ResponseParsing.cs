using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

public sealed partial class MihomoApiCompatibilityTests
{
    private static readonly string[] ExpectedProxyMembers = ["Node"];
    private static readonly string[] ExpectedConnectionBoundaryIds = ["selected/id", "other"];

    [TestMethod]
    public void RulesParserReadsOfficialObjectShape()
    {
        using JsonDocument document = JsonDocument.Parse("{\"rules\":[{\"type\":\"DOMAIN\",\"payload\":\"example.com\",\"proxy\":\"Proxy\",\"size\":-1}]} ");

        IReadOnlyList<RuleInfo> rules = MihomoDataParser.ParseRules(document);

        Assert.AreEqual(1, rules.Count);
        Assert.AreEqual("DOMAIN", rules[0].Type);
        Assert.AreEqual("example.com", rules[0].Payload);
        Assert.AreEqual("Proxy", rules[0].Proxy);
        Assert.AreEqual(-1, rules[0].Size);
    }

    [TestMethod]
    public void LogsParserReadsOfficialStructuredSingleMessage()
    {
        using JsonDocument document = JsonDocument.Parse(
            "{\"time\":\"12:34:56\",\"level\":\"warning\",\"message\":\"controller warning\",\"fields\":[{\"key\":\"value\"}]}");

        IReadOnlyList<LogEntry> logs = MihomoDataParser.ParseLogs(document, "mihomo");

        Assert.AreEqual(1, logs.Count);
        Assert.AreEqual("warning", logs[0].Level);
        Assert.AreEqual("controller warning", logs[0].Message);
        Assert.AreEqual("mihomo", logs[0].Source);
    }

    [TestMethod]
    public void ConnectionsParserReadsOfficialRulePayload()
    {
        using JsonDocument document = JsonDocument.Parse(
            "{\"connections\":[{\"id\":\"connection-1\",\"metadata\":{\"network\":\"tcp\",\"sourceIP\":\"127.0.0.1:1000\",\"destinationIP\":\"example.com:443\"},\"upload\":10,\"download\":20,\"start\":\"2026-09-07T12:34:56Z\",\"chains\":[\"Proxy\"],\"rule\":\"DOMAIN\",\"rulePayload\":\"example.com\"}]}");

        IReadOnlyList<ConnectionInfo> connections = MihomoDataParser.ParseConnections(document);

        Assert.AreEqual(1, connections.Count);
        Assert.AreEqual("DOMAIN", connections[0].Rule);
        Assert.AreEqual("example.com", connections[0].RulePayload);
    }

    [TestMethod]
    public async Task ConnectionBoundaryKeepsUniqueRealIdsThroughSelectionAndClose()
    {
        const string initialJson = """
            {"connections":[
              {"id":"selected/id","metadata":{"network":"tcp","destinationIP":"first.example"}},
              {"id":"selected/id","metadata":{"network":"tcp","destinationIP":"duplicate.example"}},
              {"id":"","metadata":{"network":"tcp"}},
              {"id":"   ","metadata":{"network":"tcp"}},
              {"id":null,"metadata":{"network":"tcp"}},
              {"metadata":{"network":"tcp"}},
              {"id":"other","metadata":{"network":"tcp","destinationIP":"other.example"}}
            ]}
            """;
        const string refreshedJson = """
            {"connections":[
              {"id":"selected/id","metadata":{"network":"tcp","destinationIP":"updated.example"}},
              {"id":"selected/id","metadata":{"network":"tcp","destinationIP":"duplicate-after-refresh.example"}},
              {"id":"","metadata":{"network":"tcp"}},
              {"metadata":{"network":"tcp"}}
            ]}
            """;

        using JsonDocument initialDocument = JsonDocument.Parse(initialJson);
        IReadOnlyList<ConnectionInfo> initial = MihomoDataParser.ParseConnections(initialDocument);
        CollectionAssert.AreEqual(ExpectedConnectionBoundaryIds, initial.Select(item => item.Id).ToArray());

        StableRowReconciler<string, ConnectionInfo, ConnectionRow> rows = new(item => item.Id);
        rows.Reconcile(
            initial,
            initial.Select(item => item.Id).ToArray(),
            item => new ConnectionRow(item),
            (row, item) => row.Update(item));
        ConnectionRow selected = rows.Rows.Single(row => row.Connection.Id == "selected/id");

        using JsonDocument refreshedDocument = JsonDocument.Parse(refreshedJson);
        IReadOnlyList<ConnectionInfo> refreshed = MihomoDataParser.ParseConnections(refreshedDocument);
        StableRowReconcileResult refreshResult = rows.Reconcile(
            refreshed,
            refreshed.Select(item => item.Id).ToArray(),
            item => new ConnectionRow(item),
            (row, item) => row.Update(item));

        Assert.AreEqual(1, refreshed.Count);
        Assert.AreEqual(1, rows.Rows.Count);
        Assert.AreSame(selected, rows.Rows.Single());
        Assert.AreEqual("updated.example", selected.Connection.Destination);
        Assert.AreEqual(0, refreshResult.CreatedRows);
        Assert.AreEqual(1, refreshResult.RemovedRows);
        Assert.AreEqual(1, refreshResult.UpdatedRows);

        using RecordingHandler handler = new();
        using HttpClient httpClient = new(handler, disposeHandler: false);
        MihomoApiClient api = new(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await api.CloseConnectionAsync(selected.Connection.Id);

        Assert.AreEqual(HttpMethod.Delete, handler.Method);
        Assert.AreEqual("/connections/selected%2Fid", handler.PathAndQuery);
    }

    [TestMethod]
    public void ParserToleratesUnexpectedJsonShapes()
    {
        using JsonDocument proxies = JsonDocument.Parse(
            "{\"proxies\":{\"Group\":{\"type\":\"Selector\",\"all\":[\"Node\",17,null]}}}");
        using JsonDocument emptyLog = JsonDocument.Parse("{}");

        (IReadOnlyList<ProxyGroup> Groups, IReadOnlyList<ProxyNode> Nodes) proxyData = MihomoDataParser.ParseProxies(proxies);
        IReadOnlyList<LogEntry> logs = MihomoDataParser.ParseLogs(emptyLog, "mihomo");

        Assert.AreEqual(1, proxyData.Groups.Count);
        CollectionAssert.AreEqual(ExpectedProxyMembers, proxyData.Groups[0].Members.ToArray());
        Assert.AreEqual(0, logs.Count);
    }

    [TestMethod]
    public void ParserBoundsConnectionAndRuleLists()
    {
        string connectionItems = string.Join(
            ",",
            Enumerable.Range(0, 2_100)
                .Select(index => $"{{\"id\":\"connection-{index}\",\"metadata\":{{\"network\":\"tcp\"}}}}"));
        string ruleItems = string.Join(
            ",",
            Enumerable.Range(0, 5_100)
                .Select(index => $"{{\"type\":\"DOMAIN\",\"payload\":\"example-{index}.com\",\"proxy\":\"Proxy\"}}"));

        using JsonDocument connectionsDocument = JsonDocument.Parse($"{{\"connections\":[{connectionItems}]}}");
        using JsonDocument rulesDocument = JsonDocument.Parse($"{{\"rules\":[{ruleItems}]}}");

        Assert.AreEqual(2_000, MihomoDataParser.ParseConnections(connectionsDocument).Count);
        Assert.AreEqual(5_000, MihomoDataParser.ParseRules(rulesDocument).Count);
    }

    [TestMethod]
    public void ParserBoundsUntrustedDisplayFieldsAndIdentifiers()
    {
        string longIdentifier = new string('n', 300);
        string longText = new string('x', 5_000);
        using JsonDocument proxies = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            proxies = new Dictionary<string, object>
            {
                [longIdentifier] = new { type = "Direct" },
                ["Group"] = new { type = "Selector", all = new[] { longIdentifier, "Node" } }
            }
        }));
        using JsonDocument connections = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            connections = new object[]
            {
                new
                {
                    id = longIdentifier,
                    metadata = new { network = "tcp" }
                },
                new
                {
                    id = "connection-1",
                    metadata = new { network = longText, sourceIP = longText, destinationIP = longText },
                    chains = new[] { longText },
                    rule = longText,
                    rulePayload = longText
                }
            }
        }));
        using JsonDocument rules = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            rules = new object[]
            {
                new { type = "DOMAIN", payload = longText, proxy = longIdentifier },
                new object[] { "MATCH", longText, longIdentifier }
            }
        }));
        using JsonDocument providers = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            providers = new Dictionary<string, object>
            {
                [longIdentifier] = new { vehicleType = "HTTP" },
                ["Provider"] = new { message = longText }
            }
        }));
        using JsonDocument logs = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            logs = new[] { new { level = "warning", message = longText } }
        }));

        (IReadOnlyList<ProxyGroup> Groups, IReadOnlyList<ProxyNode> Nodes) proxyData =
            MihomoDataParser.ParseProxies(proxies);
        IReadOnlyList<ConnectionInfo> connectionData = MihomoDataParser.ParseConnections(connections);
        IReadOnlyList<RuleInfo> ruleData = MihomoDataParser.ParseRules(rules);
        IReadOnlyList<ProviderStatus> providerData = MihomoDataParser.ParseProviders(providers, "proxy");
        IReadOnlyList<LogEntry> logData = MihomoDataParser.ParseLogs(logs, "mihomo");

        Assert.AreEqual(1, proxyData.Groups.Count);
        CollectionAssert.AreEqual(ExpectedProxyMembers, proxyData.Groups[0].Members.ToArray());
        Assert.AreEqual(0, proxyData.Nodes.Count);
        Assert.AreEqual(1, connectionData.Count);
        Assert.IsTrue(connectionData[0].Network.Length <= 1_024);
        Assert.IsTrue(connectionData[0].RulePayload.Length <= 1_024);
        Assert.AreEqual(2, ruleData.Count);
        Assert.IsTrue(ruleData[0].Payload.Length <= 4_096);
        Assert.IsTrue(ruleData[1].Proxy.Length <= 256);
        Assert.AreEqual(1, providerData.Count);
        Assert.IsTrue(providerData[0].Error!.Length <= 1_024);
        Assert.AreEqual(1, logData.Count);
        Assert.IsTrue(logData[0].Message.Length <= 4_096);
    }

    private sealed class ConnectionRow(ConnectionInfo connection)
    {
        public ConnectionInfo Connection { get; private set; } = connection;

        public bool Update(ConnectionInfo value)
        {
            if (Connection == value)
            {
                return false;
            }

            Connection = value;
            return true;
        }
    }
}
