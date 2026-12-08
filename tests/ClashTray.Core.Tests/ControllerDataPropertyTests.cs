using System.Globalization;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ControllerDataPropertyTests
{
    [TestMethod]
    public void OnlyExactControllerNamesCanBeMarkedCurrent()
    {
        string[] names = ["Node", "node", "NODE", "Nöde", "NO\u0308DE", "代理"];
        foreach (string selected in names)
        {
            Dictionary<string, object> entries = names.ToDictionary(name => name, _ => (object)new { type = "Direct" }, StringComparer.Ordinal);
            entries.Add("selector", new { type = "Selector", all = names, now = selected });
            using JsonDocument doc = JsonSerializer.SerializeToDocument(new { proxies = entries });
            IReadOnlyList<ProxyNode> nodes = MihomoDataParser.ParseProxies(doc).Nodes;
            Assert.AreEqual(selected, nodes.Single(node => node.IsCurrent).Name);
        }
    }

    [TestMethod]
    public void FirstRepresentableMetricWinsIncludingZero()
    {
        string[] tokens = ["null", "false", "{}", "[]", "\"12\"", "1.5", "0", "17", "9223372036854775808"];
        foreach (string first in tokens)
        {
            foreach (string second in tokens)
            {
                using JsonDocument document = JsonDocument.Parse(
                    $$"""{"inuse":{{first}},"inUse":{{second}},"bytes":23,"upTotal":{{first}},"uploadTotal":{{second}},"upload":23}""");
                long expected = ReadInteger(first) ?? ReadInteger(second) ?? 23L;
                Assert.AreEqual(expected, MihomoDataParser.ParseMemoryBytes(document), document.RootElement.ToString());
                Assert.AreEqual(expected, MihomoDataParser.ParseTraffic(document).UploadBytes, document.RootElement.ToString());
            }
        }

        static long? ReadInteger(string input) =>
            long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : null;
    }

    [TestMethod]
    public void BothRuleRepresentationsPreserveUnicodeAtEveryDisplayBoundary()
    {
        System.Text.UTF8Encoding strict = new(false, true);
        foreach (int limit in new[] { 256, 4096 })
        {
            for (int offset = -6; offset <= 2; offset++)
            {
                string value = new string('a', limit + offset) + "🚀XYZ";
                string payload = limit == 4096 ? value : "MATCH";
                string type = limit == 256 ? value : "RULE-SET";
                using JsonDocument document = JsonSerializer.SerializeToDocument(new
                {
                    rules = new object[] { new { type, payload, proxy = type, size = -1 }, new object[] { type, payload, type, -1 } }
                });
                IReadOnlyList<RuleInfo> rows = MihomoDataParser.ParseRules(document);
                Assert.AreEqual(rows[0], rows[1]);
                string actual = limit == 4096 ? rows[0].Payload : rows[0].Type;
                _ = strict.GetBytes(actual);
                Assert.IsTrue(actual.Length <= limit);
                if (value.Length <= limit) { Assert.AreEqual(value, actual); }
                else
                {
                    Assert.IsTrue(actual.EndsWith('…'));
                    Assert.IsTrue(value.StartsWith(actual[..^1], StringComparison.Ordinal));
                }
            }
        }
    }

    [TestMethod]
    public void InvalidOptionalNumbersDoNotHideValidSiblingFieldsOrRows()
    {
        int[] expectedSizes = [0, 0, 4];
        long[] expectedUploads = [0, 17];
        foreach (string token in new[] { "null", "\"3\"", "[]", "{}", "false", "1.1", "1e400" })
        {
            using JsonDocument doc = JsonDocument.Parse($$"""
                {"connections":[{"id":"a","upload":{{token}}},{"id":"b","upload":17}],
                 "providers":{"p":{"rules":{{token}},"proxies":["x"]} },
                 "rules":[["MATCH","","DIRECT",{{token}}],{"size":{{token}}},{"size":4}],
                 "port":{{token}},"mixed-port":1234}
                """);
            Assert.AreEqual(new MihomoListenerPorts(null, null, 1234), MihomoDataParser.ParseListenerPorts(doc), token);
            CollectionAssert.AreEqual(expectedUploads, MihomoDataParser.ParseConnections(doc).Select(c => c.UploadBytes).ToArray(), token);
            CollectionAssert.AreEqual(expectedSizes, MihomoDataParser.ParseRules(doc).Select(r => r.Size).ToArray(), token);
            Assert.AreEqual(1, MihomoDataParser.ParseProviders(doc, "proxy").Single().Count, token);
        }
    }

    [TestMethod]
    public void UnstructuredScalarLogFramesProduceNoEntries()
    {
        foreach (string scalar in new[] { "null", "false", "true", "0", "4.2", "\"noise\"" })
        {
            using JsonDocument doc = JsonDocument.Parse(scalar);
            Assert.AreEqual(0, MihomoDataParser.ParseLogs(doc, "mihomo").Count, scalar);
        }
    }

    [TestMethod]
    public void ProviderCountsAreNonnegativeAndSaturateWithoutDiscardingTheProvider()
    {
        int[] values = [int.MinValue, -1, 0, 1, 512, int.MaxValue];
        foreach (int proxies in values)
        {
            foreach (int rules in values)
            {
                using JsonDocument doc = JsonDocument.Parse($$"""{"providers":{"p":{"rules":{{rules}},"proxies":{{proxies}} } } }""");
                ProviderStatus provider = MihomoDataParser.ParseProviders(doc, "rule").Single();
                Assert.AreEqual((int)Math.Min(int.MaxValue, (long)Math.Max(0, rules) + Math.Max(0, proxies)), provider.Count);
                Assert.IsNull(provider.UpdatedAt);
            }
        }
    }

    [TestMethod]
    public void GroupAndSingleMeasurementsAgreeForEveryDelayToken()
    {
        foreach (string token in new[] { "null", "false", "-1", "0", "217", "2147483648", "\"11\"", "{}", "[]" })
        {
            using JsonDocument doc = JsonDocument.Parse($$"""{"delay":{{token}} }""");
            int? expected = token switch { "0" => 0, "217" => 217, _ => null };
            Assert.AreEqual(expected, MihomoDataParser.ParseDelay(doc.RootElement), token);
            Assert.AreEqual(expected, MihomoDataParser.ParseGroupDelays(doc)["delay"], token);
        }
    }

    [TestMethod]
    public void RatesOnlyUseFiniteNumbersFromSupportedAliases()
    {
        foreach (string token in new[] { "false", "null", "[]", "{}", "\"10\"", "1e400", "-1e400", "0", "1.25" })
        {
            using JsonDocument doc = JsonDocument.Parse($$"""{"up":{{token}},"down":{{token}},"upSpeed":3.5,"downSpeed":3.5}""");
            double expected = token switch { "0" => 0, "1.25" => 1.25, _ => 3.5 };
            TrafficSnapshot traffic = MihomoDataParser.ParseTraffic(doc);
            Assert.AreEqual(expected, traffic.DownloadBytesPerSecond, token);
            Assert.AreEqual(expected, traffic.UploadBytesPerSecond, token);
        }
    }

    [TestMethod]
    public async Task UnusableMetricsPreserveTheLastConfirmedReading()
    {
        foreach (string sample in new[] { """{"inuse":null}""", """{"bytes":"42"}""", """{"bytes":1e400}""", "[]" })
        {
            ControllerResourceRead<long> read = await ControllerResourceSampler.ReadDocumentAsync(
                () => Task.FromResult(JsonDocument.Parse(sample)), MihomoDataParser.ParseMemoryBytes,
                () => 42L, CancellationToken.None);
            Assert.IsFalse(read.Succeeded, sample);
            Assert.AreEqual(42L, read.Value, sample);
        }
    }
}
