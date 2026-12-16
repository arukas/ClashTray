using System.Diagnostics;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class MihomoSafePathsTests
{
    private static readonly string[] ExpectedProviderPaths =
        ["C:\\Users\\tester\\rules\\local.yaml", "D:\\Providers\\sub.yaml"];

    [TestMethod]
    public void CollectsAbsoluteProviderPathsFromBothProviderSections()
    {
        string[] lines =
        [
            "mixed-port: 7890",
            "rule-providers:",
            "  local:",
            "    type: file",
            "    behavior: domain",
            "    path: 'C:\\Users\\tester\\rules\\local.yaml'",
            "    # path: 'C:\\commented\\ignored.yaml'",
            "  relative:",
            "    type: file",
            "    behavior: domain",
            "    path: ./relative.yaml",
            "  remote:",
            "    type: http",
            "    behavior: domain",
            "    url: https://example.invalid/rules.yaml",
            "proxy-providers:",
            "  sub:",
            "    type: file",
            "    path: 'D:\\Providers\\sub.yaml'",
            "rules:",
            "  - RULE-SET,local,DIRECT",
            "  - MATCH,DIRECT"
        ];

        IReadOnlyList<string> paths = MihomoSafePaths.Collect(lines, CancellationToken.None);

        CollectionAssert.AreEqual(ExpectedProviderPaths, paths.ToArray());
    }

    [TestMethod]
    public void DuplicateAndQuotedPathsAreNormalizedOnce()
    {
        string[] lines =
        [
            "rule-providers:",
            "  a:",
            "    type: file",
            "    path: 'C:\\same\\rules.yaml'",
            "  b:",
            "    type: file",
            "    path: 'C:\\same\\rules.yaml'"
        ];

        IReadOnlyList<string> paths = MihomoSafePaths.Collect(lines, CancellationToken.None);

        Assert.HasCount(1, paths);
        Assert.AreEqual("C:\\same\\rules.yaml", paths[0]);
    }

    [TestMethod]
    public void ConfigWithoutProvidersYieldsNoAdditionalSafePaths()
    {
        string[] lines = ["mixed-port: 7890", "rules:", "  - MATCH,DIRECT"];

        Assert.IsEmpty(MihomoSafePaths.Collect(lines, CancellationToken.None));
    }

    [TestMethod]
    public void ProcessOptionsJoinAdditionalSafePathsForValidationAndLaunch()
    {
        MihomoProcessOptions options = new("mihomo.exe", "config.yaml", "D:\\runtime", "D:\\ui");
        options.AddSafePaths(["D:\\rules\\a.yaml", "D:\\ui", "D:\\rules\\a.yaml"]);

        ProcessStartInfo validation = options.CreateStartInfo(validateOnly: true);
        ProcessStartInfo launch = options.CreateStartInfo(validateOnly: false);

        string expected = string.Join(Path.PathSeparator, "D:\\ui", "D:\\rules\\a.yaml");
        Assert.AreEqual(expected, validation.Environment["SAFE_PATHS"]);
        Assert.AreEqual(expected, launch.Environment["SAFE_PATHS"]);
    }
}
