using System.Text.RegularExpressions;

namespace ClashTray.Core;

internal static partial class EndpointReferenceValidator
{
    internal const int MaxReferenceCharacters = 128;

    public static string Normalize(string reference, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference, parameterName);
        string normalized = reference.Trim();
        if (!IsValid(normalized))
        {
            throw new ArgumentException("Endpoint reference contains unsupported characters or is too long.", parameterName);
        }

        return normalized;
    }

    internal static bool IsValid(string? value) => value is { Length: > 0 and <= MaxReferenceCharacters } && ReferenceRegex().IsMatch(value);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceRegex();
}
