namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ErrorSanitizerTests
{
    [TestMethod]
    public void SensitiveErrorPartsAreRedacted()
    {
        string message =
            "下载 https://subscription.invalid/config?token=secret-token&user=alice 失败；"
            + "Authorization: Bearer top-secret；"
            + @"C:\Users\Zen\AppData\Local\ClashTray\settings.json";

        string sanitized = ErrorSanitizer.Sanitize(message);

        Assert.IsFalse(sanitized.Contains("secret-token", StringComparison.Ordinal));
        Assert.IsFalse(sanitized.Contains("top-secret", StringComparison.Ordinal));
        Assert.IsFalse(sanitized.Contains(@"C:\Users\Zen", StringComparison.Ordinal));
        StringAssert.Contains(sanitized, "https://subscription.invalid/config?[已隐藏]", StringComparison.Ordinal);
        StringAssert.Contains(sanitized, "Authorization: [已隐藏]", StringComparison.Ordinal);
        StringAssert.Contains(sanitized, @"%USERPROFILE%\AppData\Local\ClashTray", StringComparison.Ordinal);
    }

    [TestMethod]
    public void ErrorTextIsBoundedAndNullableValuesStayNullable()
    {
        string sanitized = ErrorSanitizer.Sanitize(new string('x', 2048));

        Assert.AreEqual(1024, sanitized.Length);
        Assert.IsNull(ErrorSanitizer.SanitizeNullable(null));
        Assert.AreEqual("发生未知错误。", ErrorSanitizer.Sanitize((string?)null));
    }
    [TestMethod]
    public void UrlUserInfoCredentialsAreRedactedWithTheQuery()
    {
        string sanitized = ErrorSanitizer.Sanitize(
            "https://alice:url-password@subscription.invalid/config?token=url-token failed");

        Assert.IsFalse(sanitized.Contains("alice", StringComparison.Ordinal));
        Assert.IsFalse(sanitized.Contains("url-password", StringComparison.Ordinal));
        Assert.IsFalse(sanitized.Contains("url-token", StringComparison.Ordinal));
        StringAssert.Contains(
            sanitized,
            "https://[已隐藏]@subscription.invalid/config?[已隐藏]",
            StringComparison.Ordinal);
    }

    [TestMethod]
    public void RepeatedRedactionPreservesEveryMaskedUrlAndItsSentencePunctuation()
    {
        string[] schemes = ["http", "HTTPS"];
        string[] users = ["", "user:fixture-private@"];
        string[] paths = ["", "/config", "/path@safe"];
        string[] tails = ["?token=fixture-private", "#fixture-private", "?fixture-private#second"];
        string[] marks = ["", ".", "）", "；", "]", "。！"];
        IEnumerable<(string, string, string, string, string)> inputs =
            from scheme in schemes from user in users from path in paths
            from tail in tails from mark in marks select (scheme, user, path, tail, mark);
        foreach ((string scheme, string user, string path, string tail, string punctuation) in inputs)
        {
            string input = $"{scheme}://{user}example.test{path}{tail}{punctuation}";
            string expected = $"{scheme}://{(user.Length == 0 ? "" : "[已隐藏]@")}example.test{path}{tail[0]}[已隐藏]{punctuation}";
            string sanitized = ErrorSanitizer.Sanitize(input);
            Assert.AreEqual(expected, sanitized, input);
            for (int layer = 0; layer < 3; layer++)
            {
                sanitized = ErrorSanitizer.Sanitize(sanitized);
                Assert.AreEqual(expected, sanitized, input);
            }
        }
    }

    [TestMethod]
    public void NullableBlankDiagnosticsStayBlankWithinTheErrorOutputLimit()
    {
        foreach (char blank in new[] { ' ', '\t', '\r', '\n', '\u3000' })
        {
            foreach (int length in new[] { 0, 1, 1023, 1024, 1025, 32768 })
            {
                string input = new(blank, length);
                string? result = ErrorSanitizer.SanitizeNullable(input);
                Assert.IsTrue(string.IsNullOrWhiteSpace(result));
                Assert.IsNotNull(result);
                Assert.IsLessThanOrEqualTo(1024, result.Length);
                if (length <= 1024) { Assert.AreEqual(input, result); }
            }
        }
    }
}
