using System.Net;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class CoreUpdateCheckerTests
{
    [TestMethod]
    public async Task MalformedReleaseMetadataIsNeverInterpretedAsAStableUncheckedUpdate()
    {
        string canonical = CreateReleaseJson();
        foreach (string token in new[] { "{}", "[]", "\"true\"", "1" })
        {
            foreach (string field in new[] { "draft", "prerelease", "size", "digest" })
            {
                if (field == "size" && token == "1") { continue; }
                System.Text.Json.Nodes.JsonNode release = System.Text.Json.Nodes.JsonNode.Parse(canonical)!;
                System.Text.Json.Nodes.JsonNode parent = field is "size" or "digest" ? release["assets"]![0]! : release;
                parent[field] = System.Text.Json.Nodes.JsonNode.Parse(token);
                using JsonHandler handler = new(release.ToJsonString());
                using CoreUpdateChecker checker = new(handler, TimeProvider.System);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => checker.CheckAsync("v1.0.0"));
            }
        }
    }

    private const string LatestSha256 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string LatestVersion = "v1.19.34";
    private const string LatestAssetName = "mihomo-windows-amd64-v1.19.34.zip";
    private const string LatestDownloadUrl = "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.34/mihomo-windows-amd64-v1.19.34.zip";

    [TestMethod]
    public async Task CheckReturnsOfficialLatestReleaseAndChecksum()
    {
        using JsonHandler handler = new(CreateReleaseJson());
        using CoreUpdateChecker checker = new(handler, TimeProvider.System);

        CoreUpdateCheckResult result = await checker.CheckAsync("v1.19.31");

        Assert.AreEqual(LatestVersion, result.LatestVersion);
        Assert.AreEqual("v1.19.31", result.InstalledVersion);
        Assert.AreEqual(new Uri(LatestDownloadUrl), result.DownloadUri);
        Assert.AreEqual(LatestSha256, result.Sha256);
        Assert.IsTrue(result.UpdateAvailable);
        Assert.IsNotNull(handler.UserAgent);
        Assert.IsTrue(handler.UserAgent.StartsWith("ClashTray/", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task CheckReportsNoUpdateWhenInstalledVersionIsCurrentOrNewer()
    {
        using JsonHandler handler = new(CreateReleaseJson());
        using CoreUpdateChecker checker = new(handler, TimeProvider.System);

        CoreUpdateCheckResult current = await checker.CheckAsync("v1.19.34");
        CoreUpdateCheckResult newer = await checker.CheckAsync("v1.19.35");

        Assert.IsFalse(current.UpdateAvailable);
        Assert.IsFalse(newer.UpdateAvailable);
    }

    [TestMethod]
    public async Task CheckReportsUpdateWhenCoreIsMissing()
    {
        using JsonHandler handler = new(CreateReleaseJson());
        using CoreUpdateChecker checker = new(handler, TimeProvider.System);

        CoreUpdateCheckResult result = await checker.CheckAsync(null);

        Assert.IsTrue(result.UpdateAvailable);
        Assert.IsNull(result.InstalledVersion);
    }

    [TestMethod]
    public async Task CheckTreatsStableReleaseAsNewerThanSamePrerelease()
    {
        using JsonHandler handler = new(CreateReleaseJson());
        using CoreUpdateChecker checker = new(handler, TimeProvider.System);

        CoreUpdateCheckResult result = await checker.CheckAsync("v1.19.34-rc.1");

        Assert.IsTrue(result.UpdateAvailable);
    }

    [TestMethod]
    public async Task CheckAllowsMissingPublishedChecksum()
    {
        using JsonHandler handler = new(CreateReleaseJson(digest: null));
        using CoreUpdateChecker checker = new(handler, TimeProvider.System);

        CoreUpdateCheckResult result = await checker.CheckAsync("v1.19.31");

        Assert.IsNull(result.Sha256);
        Assert.IsTrue(result.UpdateAvailable);
    }

    [TestMethod]
    [DataRow("v1.19.34", "v1.19.33", true)]
    [DataRow("v1.19.34", "v1.19.34", false)]
    [DataRow("v1.19.34", "v1.19.35", false)]
    [DataRow("v1.19.34", null, true)]
    [DataRow("v1.19.34", "1.19.34", false)]
    [DataRow("v1.20.0", "v1.19.99", true)]
    [DataRow("v1.19.34", "v1.19.34-rc.1", true)]
    public void IsNewerComparesSemanticVersions(string latest, string? installed, bool expected) =>
        Assert.AreEqual(expected, CoreUpdateChecker.IsNewer(latest, installed));

    [TestMethod]
    public async Task CheckRejectsPrereleaseAndDraftResponses()
    {
        using JsonHandler prereleaseHandler = new(CreateReleaseJson(prerelease: true));
        using CoreUpdateChecker prerelease = new(prereleaseHandler, TimeProvider.System);
        using JsonHandler draftHandler = new(CreateReleaseJson(draft: true));
        using CoreUpdateChecker draft = new(draftHandler, TimeProvider.System);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => prerelease.CheckAsync(null));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => draft.CheckAsync(null));
    }

    [TestMethod]
    public async Task CheckRejectsMissingAssetAndNonCanonicalDownloadUrl()
    {
        using JsonHandler missingAssetHandler = new(
            CreateReleaseJson(assetName: "mihomo-windows-amd64-v1.19.33.zip"));
        using CoreUpdateChecker missingAsset = new(missingAssetHandler, TimeProvider.System);
        using JsonHandler foreignUrlHandler = new(
            CreateReleaseJson(downloadUrl: "https://example.com/mihomo.zip"));
        using CoreUpdateChecker foreignUrl = new(foreignUrlHandler, TimeProvider.System);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => missingAsset.CheckAsync(null));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => foreignUrl.CheckAsync(null));
    }

    [TestMethod]
    public async Task CheckRejectsMalformedJsonAndUnsupportedDigest()
    {
        using JsonHandler malformedHandler = new("{");
        using CoreUpdateChecker malformed = new(malformedHandler, TimeProvider.System);
        using JsonHandler unsupportedDigestHandler = new(
            CreateReleaseJson(digest: "sha512:" + new string('a', 128)));
        using CoreUpdateChecker unsupportedDigest = new(unsupportedDigestHandler, TimeProvider.System);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => malformed.CheckAsync(null));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => unsupportedDigest.CheckAsync(null));
    }

    private static string CreateReleaseJson(
        string version = LatestVersion,
        string assetName = LatestAssetName,
        string? digest = "sha256:" + LatestSha256,
        string downloadUrl = LatestDownloadUrl,
        bool draft = false,
        bool prerelease = false)
    {
        string digestProperty = digest is null
            ? string.Empty
            : $",\n        \"digest\": \"{digest}\"";
        return $$"""
            {
              "tag_name": "{{version}}",
              "draft": {{(draft ? "true" : "false")}},
              "prerelease": {{(prerelease ? "true" : "false")}},
              "assets": [
                {
                  "name": "{{assetName}}",
                  "size": 22386201,
                  "browser_download_url": "{{downloadUrl}}"{{digestProperty}}
                }
              ]
            }
            """;
    }

    private sealed class JsonHandler(string json) : HttpMessageHandler
    {
        public string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json)
            });
        }
    }
}
