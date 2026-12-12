using ClashTray.App;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SubscriptionImportInputTests
{
    [TestMethod]
    [DataRow("  ", true, null)]
    [DataRow("1", true, 1)]
    [DataRow(" 168 ", true, 168)]
    [DataRow("0", false, null)]
    [DataRow("169", false, null)]
    [DataRow("1.5", false, null)]
    [DataRow("24h", false, null)]
    public void CustomRefreshHoursAcceptOnlyWholeHoursOrAnEmptyDefault(string text, bool accepted, int? expected)
    {
        Assert.AreEqual(accepted, SubscriptionImportInput.TryParseRefreshHours(text, out int? hours));
        Assert.AreEqual(expected, hours);
    }

    [TestMethod]
    [DataRow("HtTp", true)]
    [DataRow("HTTPS", true)]
    [DataRow("ftp", false)]
    [DataRow("ws", false)]
    [DataRow("file", false)]
    public void AuthorityAndEscapedPathSurviveTrimmingForEveryAcceptedScheme(string scheme, bool expected)
    {
        string[] authorities = ["example.invalid", "127.0.0.1:9091", "[::1]:8123"];
        string[] paddings = ["", "  ", "\t"];
        foreach (string authority in authorities)
        {
            foreach (string padding in paddings)
            {
                string source = $"{scheme}://{authority}/p%2Fq?fixture=1%202";
                bool accepted = SubscriptionImportInput.TryParseUri(padding + source + padding, out Uri? parsed);
                Assert.AreEqual(expected, accepted, source);
                if (accepted)
                {
                    Assert.IsNotNull(parsed);
                    Assert.AreEqual(new Uri(source).AbsoluteUri, parsed.AbsoluteUri);
                }
                else { Assert.IsNull(parsed); }
            }
        }
    }

    [TestMethod]
    [DataRow("https://example.invalid/mihomo.yaml", "https://example.invalid/mihomo.yaml")]
    [DataRow("  HTTP://EXAMPLE.INVALID/config  ", "http://example.invalid/config")]
    public void AcceptsAbsoluteHttpUrlsAndTrimsInput(string input, string expected)
    {
        Assert.IsTrue(SubscriptionImportInput.TryParseUri(input, out Uri? uri));
        Assert.IsNotNull(uri);
        Assert.AreEqual(expected, uri.AbsoluteUri);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("not a url")]
    [DataRow("/relative/config.yaml")]
    [DataRow("ftp://example.invalid/config.yaml")]
    [DataRow("file:///C:/config.yaml")]
    [DataRow("https:///missing-host")]
    public void RejectsMissingRelativeOrNonHttpUrls(string? input)
    {
        Assert.IsFalse(SubscriptionImportInput.TryParseUri(input, out Uri? uri));
        Assert.IsNull(uri);
    }
}
