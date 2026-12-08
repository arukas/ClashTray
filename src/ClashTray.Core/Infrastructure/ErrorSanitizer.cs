using System.Text.RegularExpressions;

namespace ClashTray.Core;

public static partial class ErrorSanitizer
{
    private const int MaxErrorCharacters = 1024;

    public static string Sanitize(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Sanitize(exception.Message);
    }

    public static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "发生未知错误。";
        }

        string sanitized = AuthorizationHeaderRegex().Replace(
            message.Trim(),
            match => $"{match.Groups["name"].Value}: [已隐藏]");
        sanitized = UrlRegex().Replace(sanitized, RedactUrl);
        sanitized = QuerySecretRegex().Replace(sanitized, RedactQuerySecret);
        sanitized = UserPathRegex().Replace(sanitized, "%USERPROFILE%");
        if (sanitized.Length <= MaxErrorCharacters)
        {
            return sanitized;
        }

        return sanitized[..(MaxErrorCharacters - 1)] + "…";
    }

    public static string? SanitizeNullable(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message)) { return Sanitize(message); }
        return message is { Length: > MaxErrorCharacters } ? string.Empty : message;
    }

    private static string RedactUrl(Match match)
    {
        const string mask = "[已隐藏]";
        string value = match.Value;
        int authorityStart = value.IndexOf("://", StringComparison.Ordinal) + 3;
        ReadOnlySpan<char> authority = value.AsSpan(authorityStart);
        int delimiter = authority.IndexOfAny('/', '?', '#');
        if (delimiter >= 0) { authority = authority[..delimiter]; }
        int lastAt = authority.LastIndexOf('@');
        if (lastAt >= 0)
        {
            value = string.Concat(value.AsSpan(0, authorityStart), mask, value.AsSpan(authorityStart + lastAt));
        }

        int sensitive = value.AsSpan().IndexOfAny('?', '#');
        if (sensitive < 0) { return value; }

        // A mask's closing bracket belongs to the mask. Only preserve punctuation after it.
        int boundary = value.AsSpan(sensitive + 1).StartsWith(mask, StringComparison.Ordinal)
            ? sensitive + 1 + mask.Length : sensitive;
        int punctuation = value.Length;
        while (punctuation > boundary && IsSentencePunctuation(value[punctuation - 1])) { punctuation--; }
        return punctuation == sensitive
            ? value
            : string.Concat(value.AsSpan(0, sensitive + 1), mask, value.AsSpan(punctuation));
    }

    private static string RedactQuerySecret(Match match)
    {
        string value = match.Value;
        int separator = value.IndexOf('=', StringComparison.Ordinal);
        return separator < 0
            ? "[已隐藏]"
            : value[..(separator + 1)] + "[已隐藏]";
    }

    private static bool IsSentencePunctuation(char value) =>
        value is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}'
            or '。' or '，' or '；' or '：' or '！' or '？' or '）' or '】' or '》';

    [GeneratedRegex(
        @"(?i)\b(?<name>authorization|proxy-authorization)\s*:\s*(?:(?:bearer|basic|token)\s+)?[^\s,;，；]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(@"(?i)\bhttps?://[^\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(
        @"(?i)\b(?<name>token|access[_-]?token|auth|authorization|password|passwd|secret|api[_-]?key)\s*=\s*[^\s&#,;，；]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(
        @"(?i)\b[A-Z]:\\Users\\[^\\/:*?""<>|\r\n]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex UserPathRegex();
}
