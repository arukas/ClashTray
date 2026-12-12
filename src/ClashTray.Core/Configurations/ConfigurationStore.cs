using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ConfigurationStore
{
    private const int MaxConfigurationBytes = RuntimeConfigBuilder.MaximumInputBytes;
    private const int MaxMetadataBytes = 256 * 1024;
    private const int MaxBackupBytes = 24 * 1024 * 1024;
    private const int BackupSchemaVersion = 1;
    private const string DeleteMarkerSuffix = ".delete-pending";
    private static readonly string[] SupportedExtensions = [".yaml", ".yml"];
    // One recognizable root distinguishes a profile from unrelated YAML or a subscription error.
    // Other keys pass through untouched for Mihomo to interpret.
    private static readonly HashSet<string> ProfileRootKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "rules", "sub-rules", "rule-providers", "proxies", "proxy-groups", "proxy-providers",
        "port", "socks-port", "mixed-port", "redir-port", "tproxy-port", "listeners", "tunnels",
        "mode", "log-level", "ipv6", "allow-lan", "bind-address", "authentication", "external-controller",
        "dns", "hosts", "tun", "sniffer", "profile", "ntp", "tcp-concurrent", "geox-url"
    };
    // All store instances share the commit boundary for YAML, metadata, and legacy migration.
    private static readonly SemaphoreSlim MetadataChanges = new(1, 1);
    private static readonly HttpClient SharedSubscriptionClient = CreateSubscriptionClient();
    private readonly AppPaths _paths;
    private readonly HttpMessageHandler? _subscriptionHandler;
    private readonly IConfigurationCandidateValidator? _candidateValidator;
    private readonly TimeSpan _subscriptionTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public ConfigurationStore(
        AppPaths paths,
        HttpMessageHandler? subscriptionHandler = null,
        IConfigurationCandidateValidator? candidateValidator = null)
        : this(paths, subscriptionHandler, candidateValidator, TimeSpan.FromSeconds(30), TimeProvider.System)
    {
    }

    internal ConfigurationStore(
        AppPaths paths,
        HttpMessageHandler? subscriptionHandler,
        IConfigurationCandidateValidator? candidateValidator,
        TimeSpan subscriptionTimeout,
        TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(subscriptionTimeout, TimeSpan.Zero);
        _paths = paths;
        // An injected handler is owned by the caller; the complete download has one deadline.
        _subscriptionHandler = subscriptionHandler;
        _candidateValidator = candidateValidator;
        _subscriptionTimeout = subscriptionTimeout;
        _timeProvider = timeProvider;
        _paths.EnsureDirectories();
    }

    public async Task<IReadOnlyList<ConfigurationProfile>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await RecoverInterruptedDeletesAsync(cancellationToken);
        List<ConfigurationProfile> profiles = new List<ConfigurationProfile>();
        foreach (string path in Directory.EnumerateFiles(_paths.ConfigurationsRoot, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileId = Path.GetFileNameWithoutExtension(path);
            ConfigurationProfile? profile = await FindAsync(fileId, cancellationToken);
            if (profile is not null) { profiles.Add(profile); }
        }

        return profiles.OrderByDescending(profile => profile.IsActive).ThenBy(profile => profile.Name)
            .ThenBy(profile => profile.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<ConfigurationProfile> ImportLocalAsync(string sourcePath, string? displayName = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        string extension = Path.GetExtension(sourcePath);
        if (!SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Only .yaml and .yml configuration files are supported.");
        }

        await using FileStream source = File.OpenRead(sourcePath);
        byte[] bytes = await ReadBytesWithLimitAsync(source, cancellationToken);
        ValidateYaml(bytes, cancellationToken);
        string id = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
        string safeName = SanitizeName(displayName ?? Path.GetFileNameWithoutExtension(sourcePath));
        string destination = Path.Combine(_paths.ConfigurationsRoot, $"{id}{extension.ToLowerInvariant()}");
        ConfigurationProfile profile = new ConfigurationProfile(id, safeName, destination, null, DateTimeOffset.UtcNow, false);
        await ValidateCandidateBytesAsync(bytes, extension, cancellationToken);
        return await CommitProfileAsync(bytes, profile, cancellationToken);
    }

    internal async Task<ConfigurationProfile?> FindAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidProfileId(id))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            byte[]? bytes = await ReadExistingFileAsync(MetadataPath(id), MaxMetadataBytes, cancellationToken);
            if (bytes is null) { return null; }

            ConfigurationProfile? profile = TryParseMetadata(bytes, id, out bool requiresMigration);
            return requiresMigration ? await ReadAndMigrateLegacyMetadataAsync(id, cancellationToken) : profile;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    public async Task<ConfigurationProfile> ReloadAsync(ConfigurationProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.SubscriptionUri is not null)
        {
            throw new InvalidOperationException("订阅配置应使用刷新操作。");
        }

        string path = ValidateConfigurationPath(profile.Id, profile.Path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("配置文件不存在。", path);
        }

        await using FileStream source = File.OpenRead(path);
        byte[] bytes = await ReadBytesWithLimitAsync(source, cancellationToken);
        ValidateYaml(bytes, cancellationToken);
        await ValidateCandidateBytesAsync(bytes, Path.GetExtension(path), cancellationToken);
        ConfigurationProfile refreshed = profile with { LastRefreshed = DateTimeOffset.UtcNow };
        await SaveMetadataAsync(refreshed, cancellationToken);
        return refreshed;
    }

    public async Task ValidateCandidateAsync(
        ConfigurationProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string path = ValidateConfigurationPath(profile.Id, profile.Path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("配置文件不存在。", path);
        }

        await using FileStream source = File.OpenRead(path);
        byte[] bytes = await ReadBytesWithLimitAsync(source, cancellationToken);
        ValidateYaml(bytes, cancellationToken);
        await ValidateCandidateBytesAsync(bytes, Path.GetExtension(path), cancellationToken);
    }

    public async Task DeleteAsync(ConfigurationProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        string path = ValidateConfigurationPath(profile.Id, profile.Path);
        string metadataPath = MetadataPath(profile.Id);
        string marker = path + DeleteMarkerSuffix;
        await MetadataChanges.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(marker)) { await RecoverDeletionAsync(path, marker, metadataPath, cancellationToken); }
            bool staged = await AtomicFile.MoveIfPresentAsync(metadataPath, marker, cancellationToken);
            try { await AtomicFile.DeleteAsync(path, cancellationToken); }
            catch
            {
                if (staged) { await AtomicFile.MoveIfPresentAsync(marker, metadataPath, CancellationToken.None); }
                throw;
            }
            if (staged) { await AtomicFile.DeleteAsync(marker, CancellationToken.None); }
        }
        finally { MetadataChanges.Release(); }
    }

    private async Task RecoverInterruptedDeletesAsync(CancellationToken cancellationToken)
    {
        foreach (string marker in Directory.EnumerateFiles(_paths.ConfigurationsRoot, "*" + DeleteMarkerSuffix))
        {
            string path = marker[..^DeleteMarkerSuffix.Length];
            string id = Path.GetFileNameWithoutExtension(path);
            if (!IsValidProfileId(id) || !SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) { continue; }

            await MetadataChanges.WaitAsync(cancellationToken);
            try { await RecoverDeletionAsync(path, marker, MetadataPath(id), cancellationToken); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Keep an unreadable or locked record for the next catalog refresh.
            }
            finally { MetadataChanges.Release(); }
        }
    }

    private async Task RecoverDeletionAsync(string path, string marker, string metadataPath, CancellationToken cancellationToken)
    {
        byte[]? staged = await ReadExistingFileAsync(marker, MaxMetadataBytes, cancellationToken);
        if (staged is null || TryParseMetadata(staged, Path.GetFileNameWithoutExtension(path), out _) is not { } owner
            || !string.Equals(owner.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try { File.GetAttributes(path); }
        catch (FileNotFoundException)
        {
            // YAML deletion committed. Only the staged metadata still belongs to this operation.
            await AtomicFile.DeleteAsync(marker, cancellationToken);
            return;
        }

        // Never replace a subsequently registered profile with an older marker.
        if (File.Exists(metadataPath)) { await AtomicFile.DeleteAsync(marker, cancellationToken); }
        else { await AtomicFile.MoveIfPresentAsync(marker, metadataPath, cancellationToken); }
    }

    public static void ValidateYaml(ReadOnlySpan<byte> content, CancellationToken cancellationToken = default)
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

    private ConfigurationProfile? TryParseMetadata(byte[] content, string fileId, out bool requiresMigration)
    {
        requiresMigration = false;
        try
        {
            StoredConfigurationProfile? stored = JsonSerializer.Deserialize<StoredConfigurationProfile>(content, _jsonOptions);
            if (!string.Equals(stored?.Id, fileId, StringComparison.OrdinalIgnoreCase)) { return null; }
            ConfigurationProfile? profile = CreateProfile(stored, out requiresMigration);
            return profile is null ? null : profile with { Path = ValidateConfigurationPath(profile.Id, profile.Path) };
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            requiresMigration = false;
            return null;
        }
    }

    internal async Task<ConfigurationProfile?> ReadAndMigrateLegacyMetadataAsync(string id, CancellationToken cancellationToken)
    {
        await MetadataChanges.WaitAsync(cancellationToken);
        try
        {
            byte[]? current = await ReadExistingFileAsync(MetadataPath(id), MaxMetadataBytes, cancellationToken);
            if (current is null) { return null; }
            ConfigurationProfile? profile = TryParseMetadata(current, id, out bool requiresMigration);
            if (profile is not null && requiresMigration)
            {
                await WriteMetadataAsync(profile, cancellationToken);
            }
            return profile;
        }
        finally { MetadataChanges.Release(); }
    }

    internal async Task SaveMetadataAsync(ConfigurationProfile profile, CancellationToken cancellationToken)
    {
        await MetadataChanges.WaitAsync(cancellationToken);
        try { await WriteMetadataAsync(profile, cancellationToken); }
        finally { MetadataChanges.Release(); }
    }

    private async Task WriteMetadataAsync(ConfigurationProfile profile, CancellationToken cancellationToken)
    {
        string? protectedSubscriptionUri = profile.SubscriptionUri is null
            ? null
            : WindowsDataProtection.ProtectString(profile.SubscriptionUri.AbsoluteUri);
        PersistedConfigurationProfile persisted = new PersistedConfigurationProfile(
            profile.Id,
            profile.Name,
            profile.Path,
            protectedSubscriptionUri,
            profile.LastRefreshed,
            profile.IsActive,
            profile.RefreshHours);
        await AtomicFile.WriteJsonAsync(MetadataPath(profile.Id), persisted, _jsonOptions, cancellationToken);
    }

    private static ConfigurationProfile? CreateProfile(
        StoredConfigurationProfile? stored,
        out bool requiresMigration)
    {
        requiresMigration = false;
        if (stored is null
            || string.IsNullOrWhiteSpace(stored.Id)
            || string.IsNullOrWhiteSpace(stored.Name)
            || string.IsNullOrWhiteSpace(stored.Path))
        {
            return null;
        }

        Uri? subscriptionUri = null;
        if (!string.IsNullOrWhiteSpace(stored.SubscriptionUriProtected))
        {
            string decrypted;
            try
            {
                decrypted = WindowsDataProtection.UnprotectString(stored.SubscriptionUriProtected);
            }
            catch (CryptographicException exception)
            {
                throw new InvalidDataException("订阅地址无法解密。", exception);
            }

            if (!Uri.TryCreate(decrypted, UriKind.Absolute, out subscriptionUri))
            {
                throw new InvalidDataException("订阅地址无效。");
            }

            ValidateSubscriptionUri(subscriptionUri);
            requiresMigration = !string.IsNullOrWhiteSpace(stored.SubscriptionUri);
        }
        else if (!string.IsNullOrWhiteSpace(stored.SubscriptionUri))
        {
            if (!Uri.TryCreate(stored.SubscriptionUri, UriKind.Absolute, out subscriptionUri))
            {
                throw new InvalidDataException("订阅地址无效。");
            }

            ValidateSubscriptionUri(subscriptionUri);
            requiresMigration = true;
        }

        return new ConfigurationProfile(
            stored.Id,
            stored.Name,
            stored.Path,
            subscriptionUri,
            stored.LastRefreshed,
            stored.IsActive,
            subscriptionUri is not null && stored.RefreshHours is >= 1 and <= 168 ? stored.RefreshHours : null);
    }

    private async Task ValidateCandidateBytesAsync(
        byte[] bytes,
        string extension,
        CancellationToken cancellationToken)
    {
        if (_candidateValidator is null)
        {
            return;
        }

        string candidatePath = Path.Combine(
            _paths.ConfigurationsRoot,
            $".candidate-{Guid.NewGuid():N}{extension.ToLowerInvariant()}");
        try
        {
            await AtomicFile.WriteBytesAsync(candidatePath, bytes, cancellationToken);
            await _candidateValidator.ValidateAsync(candidatePath, cancellationToken);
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

    private async Task<ConfigurationProfile> CommitProfileAsync(
        byte[] bytes, ConfigurationProfile profile, CancellationToken cancellationToken)
    {
        string metadataPath = MetadataPath(profile.Id);
        await MetadataChanges.WaitAsync(cancellationToken);
        try
        {
            byte[]? previousMetadata = await ReadExistingFileAsync(metadataPath, MaxMetadataBytes, cancellationToken);
            if (profile.SubscriptionUri is null && previousMetadata is not null
                && TryParseMetadata(previousMetadata, profile.Id, out _) is { SubscriptionUri: null } existing)
            {
                // A local ID is derived from its bytes. Keep its registered extension on reimport.
                profile = profile with { Path = existing.Path };
            }

            byte[]? previousContent = await ReadExistingFileAsync(profile.Path, MaxConfigurationBytes, cancellationToken);
            await AtomicFile.WriteBytesAsync(profile.Path, bytes, cancellationToken);
            try
            {
                await WriteMetadataAsync(profile, cancellationToken);
            }
            catch (Exception commitException)
            {
                // Atomic metadata replacement failed, so the original metadata is still in place.
                try { await RestoreFileAsync(profile.Path, previousContent); }
                catch (Exception rollbackException)
                {
                    throw new IOException("配置提交失败，且无法恢复上一个配置。", new AggregateException(commitException, rollbackException));
                }
                throw;
            }
            return profile;
        }
        finally { MetadataChanges.Release(); }
    }

    private static async Task<byte[]?> ReadExistingFileAsync(
        string path,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            // Measure and read one open handle. Access failures must not be recorded as an absent backup.
            await using FileStream file = File.OpenRead(path);
            long length = file.Length;
            if (length > maxBytes)
            {
                throw new InvalidDataException("Existing configuration data exceeds the supported size limit.");
            }

            byte[] bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return bytes;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static async Task RestoreFileAsync(string path, byte[]? content)
    {
        if (content is null)
        {
            await AtomicFile.DeleteAsync(path);

            return;
        }

        await AtomicFile.WriteBytesAsync(path, content, CancellationToken.None);
    }

    private string MetadataPath(string id)
    {
        if (!IsValidProfileId(id))
        {
            throw new InvalidDataException("配置标识无效。");
        }

        return Path.Combine(_paths.ConfigurationsRoot, $"{id}.json");
    }

    private string ValidateConfigurationPath(string id, string path)
    {
        string extension = Path.GetExtension(path);
        if (IsValidProfileId(id) && SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            string expected = Path.GetFullPath(Path.Combine(_paths.ConfigurationsRoot, id + extension));
            try
            {
                if (string.Equals(expected, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    return expected;
                }
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException("配置文件路径无效。", exception);
            }
        }
        throw new InvalidDataException("配置文件路径与受管目录中的配置标识不匹配。");
    }

    private static bool IsValidProfileId(string? id) =>
        id is { Length: 16 } && id.All(Uri.IsHexDigit);

    private static Task<byte[]> ReadBytesWithLimitAsync(Stream source, CancellationToken cancellationToken) =>
        BoundedStreamCopy.ReadBytesAsync(source, MaxConfigurationBytes, "配置文件超过 16 MiB 大小限制。", cancellationToken);

    private static string SanitizeName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "未命名配置" : sanitized[..Math.Min(64, sanitized.Length)];
    }

    private sealed class StoredConfigurationProfile
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public string? Path { get; set; }

        public string? SubscriptionUri { get; set; }

        public string? SubscriptionUriProtected { get; set; }

        public DateTimeOffset? LastRefreshed { get; set; }

        public bool IsActive { get; set; }

        public int? RefreshHours { get; set; }
    }

    private sealed record PersistedConfigurationProfile(
        string Id,
        string Name,
        string Path,
        string? SubscriptionUriProtected,
        DateTimeOffset? LastRefreshed,
        bool IsActive,
        int? RefreshHours);
}
