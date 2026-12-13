using System.Text;

namespace ClashTray.Core;

internal sealed class ConfigurationCandidateValidation(AppPaths paths, IConfigurationCandidateValidator? validator)
{
    // One recognizable root distinguishes a profile from unrelated YAML or a subscription error.
    // Other keys pass through untouched for Mihomo to interpret.
    private static readonly HashSet<string> ProfileRootKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "rules", "sub-rules", "rule-providers", "proxies", "proxy-groups", "proxy-providers",
        "port", "socks-port", "mixed-port", "redir-port", "tproxy-port", "listeners", "tunnels",
        "mode", "log-level", "ipv6", "allow-lan", "bind-address", "authentication", "external-controller",
        "dns", "hosts", "tun", "sniffer", "profile", "ntp", "tcp-concurrent", "geox-url"
    };

    internal static void ValidateYaml(ReadOnlySpan<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.Length == 0)
        {
            throw new InvalidDataException("Configuration is empty.");
        }

        if (content.Length > RuntimeConfigBuilder.MaximumInputBytes)
        {
            throw new InvalidDataException("Configuration exceeds the 16 MiB limit.");
        }

        if (content.StartsWith(Encoding.UTF8.Preamble))
        {
            content = content[Encoding.UTF8.Preamble.Length..];
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(content);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Configuration must be valid UTF-8.", exception);
        }

        if (text.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidDataException("Configuration contains an invalid null character.");
        }

        using StringReader reader = new(text);
        List<string> lines = [];
        while (reader.ReadLine() is string line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length > RuntimeConfigBuilder.MaximumLineCharacters || lines.Count >= RuntimeConfigBuilder.MaximumInputLines)
            {
                throw new InvalidDataException("Configuration exceeds the runtime YAML line limits.");
            }
            lines.Add(line);
        }

        YamlStructureDocument document = YamlStructureDocument.Read(lines, cancellationToken);
        document.RequireMappingScope();
        if (!document.Roots.Any(node => ProfileRootKeys.Contains(node.Key)))
        {
            throw new InvalidDataException("The file does not look like a Mihomo configuration.");
        }
    }

    internal async Task ValidateCandidateBytesAsync(
        byte[] bytes,
        string extension,
        CancellationToken cancellationToken)
    {
        if (validator is null)
        {
            return;
        }

        string candidatePath = Path.Combine(
            paths.ConfigurationsRoot,
            $".candidate-{Guid.NewGuid():N}{extension}");
        try
        {
            await AtomicFile.WriteBytesAsync(candidatePath, bytes, cancellationToken);
            await validator.ValidateAsync(candidatePath, cancellationToken);
        }
        catch (Exception validationFailure)
        {
            try { await AtomicFile.DeleteAsync(candidatePath, CancellationToken.None); }
            catch (Exception cleanupFailure) when (cleanupFailure is IOException or UnauthorizedAccessException)
            {
                throw new IOException("候选配置验证失败，Windows 也未能清理该临时文件。",
                    new AggregateException(validationFailure, cleanupFailure));
            }
            throw;
        }
        await AtomicFile.DeleteAsync(candidatePath, CancellationToken.None);
    }
}
