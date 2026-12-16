namespace ClashTray.Core;

// Mihomo 1.19.31+ refuses provider file paths outside its home directory unless
// they are listed in SAFE_PATHS. Collect the absolute provider paths a config
// references so validation and the running core can be started with them.
internal static class MihomoSafePaths
{
    private static readonly HashSet<string> ProviderRootKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "rule-providers", "proxy-providers"
    };

    public static IReadOnlyList<string> Collect(IReadOnlyList<string> lines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lines);
        YamlStructureDocument document = YamlStructureDocument.Read(lines, cancellationToken);
        List<string> paths = [];
        foreach (YamlRootNode root in document.Roots)
        {
            if (!ProviderRootKeys.Contains(root.Key))
            {
                continue;
            }

            CollectProviderPaths(lines, root.Section, paths, cancellationToken);
        }

        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void CollectProviderPaths(
        IReadOnlyList<string> lines, YamlNodeRange section, List<string> paths, CancellationToken cancellationToken)
    {
        int providerIndent = -1;
        for (int index = section.FirstLine + 1; index <= section.LastLine && index < lines.Count; index++)
        {
            if ((index & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            string line = lines[index];
            string trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            int indent = YamlStructure.GetIndent(line);
            if (providerIndent < 0)
            {
                providerIndent = indent;
            }

            // Only block-style entries are inspected; a flow mapping that packs
            // "path" onto the provider line itself is left for Mihomo to report.
            if (indent <= providerIndent || !YamlMappingKeyReader.TryRead(trimmed, out string key, out int separator))
            {
                continue;
            }

            if (!key.Equals("path", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = YamlStructure.StripComment(trimmed[(separator + 1)..]).Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (value[0] is '\'' or '"')
            {
                if (!YamlMappingKeyReader.TryDecode(value, out value))
                {
                    continue;
                }
            }

            if (Path.IsPathFullyQualified(value))
            {
                paths.Add(value);
            }
        }
    }
}
