using System.Security.Cryptography;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

public enum NetworkRuleStoreLoadStatus
{
    FirstRun,
    Loaded,
    Recovered,
    ReadFailed
}

public sealed record NetworkRuleStoreLoadResult(
    NetworkSwitchRuleSet Rules,
    NetworkRuleStoreLoadStatus Status,
    bool WasQuarantined,
    string? Message);

public sealed class NetworkRuleStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaxStoreBytes = 512 * 1024;
    private const int MaxRules = 128;
    private const int MaxSsidCharacters = 256;
    private const int MaxProtectedSsidCharacters = 4096;
    private const int MaxRuleIdCharacters = 128;
    private const int MaxConfigurationIdCharacters = 128;
    private readonly AppPaths _paths;
    private readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public NetworkRuleStore(AppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _paths.EnsureDirectories();
    }

    public async Task<NetworkRuleStoreLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using FileStream stream = File.OpenRead(_paths.NetworkRulesFile);
            if (stream.Length > MaxStoreBytes)
            {
                throw new InvalidDataException("网络规则文件超过支持的大小限制。");
            }

            PersistedNetworkRuleSet persisted = await JsonSerializer.DeserializeAsync<PersistedNetworkRuleSet>(
                    stream,
                    _options,
                    cancellationToken)
                ?? throw new InvalidDataException("网络规则文件为空。");
            NetworkSwitchRuleSet rules = ToDomain(persisted);
            return new NetworkRuleStoreLoadResult(
                rules,
                NetworkRuleStoreLoadStatus.Loaded,
                false,
                null);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(new(false, null, []), NetworkRuleStoreLoadStatus.FirstRun, false, null);
        }
        catch (JsonException)
        {
            return QuarantineCorrupt("网络规则文件格式无效，原文件已隔离。");
        }
        catch (CryptographicException)
        {
            return QuarantineCorrupt("网络规则中的受保护数据无效，原文件已隔离。");
        }
        catch (InvalidDataException)
        {
            return QuarantineCorrupt("网络规则文件无效，原文件已隔离。");
        }
        catch (ArgumentException)
        {
            return QuarantineCorrupt("网络规则内容无效，原文件已隔离。");
        }
        catch (UnauthorizedAccessException)
        {
            return new NetworkRuleStoreLoadResult(
                new NetworkSwitchRuleSet(false, null, []),
                NetworkRuleStoreLoadStatus.ReadFailed,
                false,
                "网络规则文件无权读取，已保留原文件；自动切换已停用。请检查权限后重试。" );
        }
        catch (IOException)
        {
            return new NetworkRuleStoreLoadResult(
                new NetworkSwitchRuleSet(false, null, []),
                NetworkRuleStoreLoadStatus.ReadFailed,
                false,
                "网络规则文件无法读取，已保留原文件；自动切换已停用。请检查磁盘或文件权限。" );
        }
    }

    public Task SaveAsync(NetworkSwitchRuleSet rules, CancellationToken cancellationToken = default) =>
        SaveSnapshotAsync(rules, cancellationToken);

    internal async Task<NetworkSwitchRuleSet> SaveSnapshotAsync(NetworkSwitchRuleSet rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        cancellationToken.ThrowIfCancellationRequested();
        NetworkSwitchRule[]? snapshot = rules.Rules?.Take(MaxRules + 1).ToArray();
        if (snapshot is null || snapshot.Length > MaxRules)
        {
            throw new ArgumentException("网络规则数量超过限制。", nameof(rules));
        }
        rules = rules with { Rules = Array.AsReadOnly(snapshot) };
        ValidateDomain(rules);
        PersistedNetworkRuleSet persisted = new(
            CurrentSchemaVersion,
            rules.AutomaticSwitchingEnabled,
            rules.DefaultConfigurationId,
            rules.Rules.Select(rule => new PersistedNetworkRule(
                rule.RuleId,
                WindowsDataProtection.ProtectString(rule.Ssid),
                rule.ConfigurationId,
                rule.Enabled,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow)).ToArray());
        await AtomicFile.WriteJsonAsync(
            _paths.NetworkRulesFile,
            persisted,
            _options,
            MaxStoreBytes,
            cancellationToken);
        return rules;
    }

    private static NetworkSwitchRuleSet ToDomain(PersistedNetworkRuleSet persisted)
    {
        if (persisted.SchemaVersion != CurrentSchemaVersion
            || persisted.Rules is null
            || persisted.Rules.Count > MaxRules)
        {
            throw new InvalidDataException("网络规则 schema 或数量无效。");
        }

        NetworkSwitchRule[] rules = persisted.Rules
            .Select(rule => rule is null
                ? throw new InvalidDataException("网络规则行为空。")
                : new NetworkSwitchRule(rule.RuleId, UnprotectSsid(rule.ProtectedSsid), rule.ConfigurationId, rule.Enabled))
            .ToArray();
        NetworkSwitchRuleSet result = new(
            persisted.AutomaticSwitchingEnabled,
            persisted.DefaultConfigurationId,
            Array.AsReadOnly(rules));
        ValidateDomain(result);
        return result;
    }

    private static string UnprotectSsid(string protectedSsid)
    {
        if (string.IsNullOrWhiteSpace(protectedSsid)
            || protectedSsid.Length > MaxProtectedSsidCharacters)
        {
            throw new InvalidDataException("网络规则中的 SSID 保护数据无效。");
        }

        return WindowsDataProtection.UnprotectString(protectedSsid);
    }

    private static void ValidateDomain(NetworkSwitchRuleSet rules)
    {
        if (rules.DefaultConfigurationId is not null
            && (string.IsNullOrWhiteSpace(rules.DefaultConfigurationId)
                || rules.DefaultConfigurationId.Length > MaxConfigurationIdCharacters))
        {
            throw new ArgumentException("默认配置 ID 为空白或超过长度限制。", nameof(rules));
        }

        HashSet<string> ruleIds = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> enabledSsids = new(StringComparer.Ordinal);
        foreach (NetworkSwitchRule rule in rules.Rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.RuleId);
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.Ssid);
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.ConfigurationId);
            if (rule.RuleId.Length > MaxRuleIdCharacters)
            {
                throw new ArgumentException("规则 ID 超过长度限制。", nameof(rules));
            }

            if (rule.Ssid.Length > MaxSsidCharacters)
            {
                throw new ArgumentException("SSID 长度超过限制。", nameof(rules));
            }

            if (rule.ConfigurationId.Length > MaxConfigurationIdCharacters)
            {
                throw new ArgumentException("规则目标配置 ID 超过长度限制。", nameof(rules));
            }

            if (!ruleIds.Add(rule.RuleId))
            {
                throw new ArgumentException("规则 ID 不能重复。", nameof(rules));
            }

            if (rule.Enabled && !enabledSsids.Add(rule.Ssid))
            {
                throw new ArgumentException("启用的 SSID 规则不能重复。", nameof(rules));
            }
        }
    }

    private NetworkRuleStoreLoadResult QuarantineCorrupt(string message)
    {
        string quarantinePath =
            $"{_paths.NetworkRulesFile}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        try
        {
            File.Move(_paths.NetworkRulesFile, quarantinePath);
            return new NetworkRuleStoreLoadResult(
                new NetworkSwitchRuleSet(false, null, []),
                NetworkRuleStoreLoadStatus.Recovered,
                true,
                message);
        }
        catch (UnauthorizedAccessException)
        {
            return new NetworkRuleStoreLoadResult(
                new NetworkSwitchRuleSet(false, null, []),
                NetworkRuleStoreLoadStatus.ReadFailed,
                false,
                "网络规则损坏但无权隔离，已停用自动切换；原文件未覆盖。" );
        }
        catch (IOException)
        {
            return new NetworkRuleStoreLoadResult(
                new NetworkSwitchRuleSet(false, null, []),
                NetworkRuleStoreLoadStatus.ReadFailed,
                false,
                "网络规则损坏且无法隔离，已停用自动切换；原文件未覆盖。" );
        }
    }

    private sealed record PersistedNetworkRuleSet(
        int SchemaVersion,
        bool AutomaticSwitchingEnabled,
        string? DefaultConfigurationId,
        IReadOnlyList<PersistedNetworkRule?>? Rules);

    private sealed record PersistedNetworkRule(
        string RuleId,
        string ProtectedSsid,
        string ConfigurationId,
        bool Enabled,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc);
}
