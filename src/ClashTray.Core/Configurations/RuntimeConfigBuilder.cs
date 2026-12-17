using System.Text;
using static ClashTray.Core.YamlStructure;
using ClashTray.Contracts;

namespace ClashTray.Core;

public static class RuntimeConfigBuilder
{
    public const int MaximumInputBytes = 16 * 1024 * 1024;
    public const int MaximumInputLines = 250_000;
    public const int MaximumLineCharacters = 64 * 1024;

    internal const int CancellationCheckLineMask = 0x3F;
    public static Task<string> BuildAsync(
        string sourcePath,
        string destinationPath,
        AppSettings settings,
        CancellationToken cancellationToken = default)
        => BuildAsync(
            sourcePath,
            destinationPath,
            settings,
            externalUiPath: null,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Builds the effective process configuration with TUN explicitly off.
    /// The user's source configuration is never changed; TUN is enabled later
    /// only through the service transaction after the core is healthy.
    /// </summary>
    public static Task<string> BuildForCoreStartAsync(
        string sourcePath,
        string destinationPath,
        AppSettings settings,
        string? externalUiPath,
        CancellationToken cancellationToken = default) =>
        BuildAsyncCore(
            sourcePath,
            destinationPath,
            settings,
            externalUiPath,
            tunEnabled: false,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Writes a service-owned candidate runtime config with the controller
    /// pinned to loopback and the only supported controller secret (empty).
    /// The managed listener settings and user profile are otherwise preserved.
    /// </summary>
    public static async Task<string> BuildControllerCandidateAsync(
        string sourcePath,
        string destinationPath,
        int controllerPort,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (controllerPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(controllerPort));
        }

        FileInfo sourceInfo = new(sourcePath);
        if (!sourceInfo.Exists || sourceInfo.Length > MaximumInputBytes)
        {
            throw new InvalidDataException("The managed runtime configuration is missing or exceeds its size limit.");
        }

        string[] source = await BoundedYamlReader.ReadFileAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        YamlStructureDocument structure = YamlStructureDocument.Read(source, cancellationToken);
        YamlDocumentScope scope = structure.RequireMappingScope();
        List<string> filtered = RemoveRootEntries(structure, IsControllerKey, cancellationToken);
        List<string> managed =
        [
            string.Empty,
            $"external-controller: 127.0.0.1:{controllerPort}",
            "secret: ''"
        ];
        InsertBeforeDocumentEnd(filtered, managed, scope);

        string? directory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("A managed candidate configuration must have a parent directory.");
        }

        return await WriteRuntimeFileAsync(directory, destinationPath, filtered, cancellationToken).ConfigureAwait(false);
    }

    public static Task<string> BuildAsync(
        string sourcePath,
        string destinationPath,
        AppSettings settings,
        string? externalUiPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return BuildAsyncCore(
            sourcePath,
            destinationPath,
            settings,
            externalUiPath,
            settings.TunEnabled,
            cancellationToken);
    }

    internal static void InsertBeforeDocumentEnd(
        List<string> destination,
        List<string> additions,
        YamlDocumentScope documentScope)
    {
        if (additions.Count == 0)
        {
            return;
        }

        int insertionIndex = documentScope.EndMarkerLine >= 0
            ? destination.FindIndex(IsYamlDocumentEndMarker)
            : destination.Count;
        if (insertionIndex < 0)
        {
            throw new InvalidDataException(
                "The YAML document end marker was lost while building the managed runtime configuration.");
        }

        if (insertionIndex > 0
            && !string.IsNullOrWhiteSpace(destination[insertionIndex - 1])
            && !string.IsNullOrWhiteSpace(additions[0]))
        {
            additions.Insert(0, string.Empty);
        }

        destination.InsertRange(insertionIndex, additions);
    }

    private static async Task<string> BuildAsyncCore(
        string sourcePath,
        string destinationPath,
        AppSettings settings,
        string? externalUiPath,
        bool tunEnabled,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(settings);
        SettingsValidator.Validate(settings);
        cancellationToken.ThrowIfCancellationRequested();

        string[] source = await BoundedYamlReader.ReadFileAsync(sourcePath, cancellationToken).ConfigureAwait(false);

        YamlDocumentScope documentScope = ValidateYamlDocumentScope(source, cancellationToken);
        string? managedStack = string.Equals(settings.TunStack, "configuration", StringComparison.OrdinalIgnoreCase)
            ? null
            : settings.TunStack.Trim().ToLowerInvariant();
        List<string> withTunOverride = TunConfigRewriter.Rewrite(
            source,
            documentScope,
            tunEnabled,
            managedStack,
            cancellationToken);
        List<string> filtered = RemoveRootEntries(YamlStructureDocument.Read(withTunOverride, cancellationToken),
            IsManagedRootKey, cancellationToken);
        List<string> managedSettings = [string.Empty, $"external-controller: 127.0.0.1:{settings.ControllerPort}", "secret: ''"];
        if (TryResolveExternalUiPath(externalUiPath, out string resolvedExternalUiPath))
        {
            managedSettings.Add($"external-ui: '{EscapeYamlSingleQuoted(resolvedExternalUiPath)}'");
        }

        managedSettings.Add($"allow-lan: {(settings.AllowLan ? "true" : "false")}");
        managedSettings.Add($"ipv6: {(settings.Ipv6 ? "true" : "false")}");
        managedSettings.Add($"tcp-concurrent: {(settings.TcpConcurrent ? "true" : "false")}");
        managedSettings.Add($"log-level: {settings.LogLevel.Trim().ToLowerInvariant()}");
        managedSettings.Add($"port: {settings.HttpPort}");
        managedSettings.Add($"mixed-port: {settings.MixedPort}");
        managedSettings.Add($"socks-port: {settings.SocksPort}");
        // The installer seeds the bundled geo databases into the Mihomo home
        // directory. Keep Mihomo's geo updater registered so those seeded files
        // are replaced with newer data once they age past the update interval.
        managedSettings.Add("geo-auto-update: true");
        managedSettings.Add("geo-update-interval: 24");
        InsertBeforeDocumentEnd(filtered, managedSettings, documentScope);

        return await WriteRuntimeFileAsync(Path.GetDirectoryName(destinationPath)!, destinationPath, filtered, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> WriteRuntimeFileAsync(
        string directory, string destinationPath, List<string> lines, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllLinesAsync(
                tempPath,
                lines,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            WindowsPathSecurity.ProtectRuntimeFile(tempPath);
            await AtomicFile.ReplaceAsync(tempPath, destinationPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        return destinationPath;
    }

    private static List<string> RemoveRootEntries(
        YamlStructureDocument structure, Func<string, bool> isManaged,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> source = structure.Lines;
        List<string> result = new(source.Count + 12);
        Dictionary<int, YamlRootNode> nodes = structure.Roots.ToDictionary(node => node.Section.FirstLine);
        for (int index = 0; index < source.Count;)
        {
            if ((index & CancellationCheckLineMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            string line = source[index];
            if (!nodes.TryGetValue(index, out YamlRootNode? node) || !isManaged(node.Key))
            {
                result.Add(line);
                index++;
                continue;
            }

            YamlNodeRange range = structure.ReplacementSpan(node, cancellationToken);
            index = range.LastLine + 1;
        }

        return result;
    }

    internal static async Task<bool> OnlyRoutingDataChangedAsync(string current, string candidate, CancellationToken token)
    {
        static async Task<List<string>?> ReadFixedSettingsAsync(string path, CancellationToken token)
        {
            string[] lines = await BoundedYamlReader.ReadFileAsync(path, token).ConfigureAwait(false);
            YamlStructureDocument document = YamlStructureDocument.Read(lines, token);
            if (document.ScopeError is not null || document.UnresolvedRoots.Count > 0) { return null; }
            return RemoveRootEntries(document, key => key is "proxies" or "proxy-groups" or "rules", token);
        }

        List<string>? before = await ReadFixedSettingsAsync(current, token).ConfigureAwait(false);
        List<string>? after = await ReadFixedSettingsAsync(candidate, token).ConfigureAwait(false);
        return before is not null && after is not null && before.SequenceEqual(after, StringComparer.Ordinal);
    }

    internal static int FindQuotedScalarEnd(IReadOnlyList<string> source, int firstLine, int parentIndent, char quote, CancellationToken cancellationToken) =>
        YamlStructure.FindQuotedScalarEnd(source, firstLine, parentIndent, quote, cancellationToken);

    private static bool IsControllerKey(string key) =>
        key.Equals("external-controller", StringComparison.OrdinalIgnoreCase)
        || key.Equals("secret", StringComparison.OrdinalIgnoreCase);

    private static bool IsManagedRootKey(string key) =>
        IsControllerKey(key) || key.Equals("external-ui", StringComparison.OrdinalIgnoreCase)
        || key.Equals("external-ui-name", StringComparison.OrdinalIgnoreCase)
        || key.Equals("external-ui-url", StringComparison.OrdinalIgnoreCase)
        || key.Equals("allow-lan", StringComparison.OrdinalIgnoreCase)
        || key.Equals("ipv6", StringComparison.OrdinalIgnoreCase)
        || key.Equals("tcp-concurrent", StringComparison.OrdinalIgnoreCase)
        || key.Equals("log-level", StringComparison.OrdinalIgnoreCase)
        || key.Equals("port", StringComparison.OrdinalIgnoreCase)
        || key.Equals("mixed-port", StringComparison.OrdinalIgnoreCase)
        || key.Equals("socks-port", StringComparison.OrdinalIgnoreCase)
        || key.Equals("geo-auto-update", StringComparison.OrdinalIgnoreCase)
        || key.Equals("geo-update-interval", StringComparison.OrdinalIgnoreCase);



    private static bool TryResolveExternalUiPath(string? path, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (!Directory.Exists(fullPath)
            || !File.Exists(Path.Combine(fullPath, "index.html")))
        {
            return false;
        }

        resolvedPath = fullPath;
        return true;
    }

    private static string EscapeYamlSingleQuoted(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
