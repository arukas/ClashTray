using System.Globalization;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record MihomoListenerPorts(int? Http, int? Socks, int? Mixed);

public static class MihomoDataParser
{
    private const int MaxProxyEntries = 2_000;
    private const int MaxConnectionEntries = 2_000;
    private const int MaxRuleEntries = 5_000;
    private const int MaxProviderEntries = 500;
    private const int MaxLogEntries = 500;
    private const int MaxIdentifierCharacters = 256;
    private const int MaxConnectionFieldCharacters = 1_024;
    private const int MaxRuleTextCharacters = 4_096;
    private const int MaxLogMessageCharacters = 4_096;
    private const int MaxGroupMemberEntries = 500;
    private const int MaxChainEntries = 64;

    public static string? ParseVersion(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return GetString(document.RootElement, "version");
    }

    public static ProxyMode? ParseMode(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.RootElement.TryGetProperty("mode", out JsonElement mode)
            || mode.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return mode.GetString()?.ToLowerInvariant() switch
        {
            "rule" => ProxyMode.Rule,
            "global" => ProxyMode.Global,
            "direct" => ProxyMode.Direct,
            _ => null
        };
    }

    internal static ProxyMode RequireMode(JsonDocument document) =>
        ParseMode(document) ?? throw new InvalidOperationException("Mihomo 未返回可识别的代理模式。");

    public static (IReadOnlyList<ProxyGroup> Groups, IReadOnlyList<ProxyNode> Nodes) ParseProxies(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.RootElement.TryGetProperty("proxies", out JsonElement proxies)
            || proxies.ValueKind != JsonValueKind.Object)
        {
            return ([], []);
        }

        List<ProxyGroup> groups = new List<ProxyGroup>();
        List<ProxyNode> nodes = new List<ProxyNode>();
        foreach (JsonProperty property in proxies.EnumerateObject().Take(MaxProxyEntries))
        {
            JsonElement value = property.Value;
            if (value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? delay = ReadLatestDelay(value);
            string type = GetString(value, "type", MaxIdentifierCharacters) ?? "Unknown";
            string? current = GetIdentifier(value, "now");
            string[] members = GetStringArray(value, "all", MaxGroupMemberEntries, MaxIdentifierCharacters);
            string name = property.Name;
            if (name.Length > MaxIdentifierCharacters)
            {
                continue;
            }

            bool isGroup = members.Length > 0 || type is "Selector" or "URLTest" or "Fallback" or "LoadBalance";
            if (isGroup)
            {
                groups.Add(new ProxyGroup(name, type, current, members, delay));
            }
            else
            {
                nodes.Add(new ProxyNode(name, type, delay, false, []));
            }
        }

        HashSet<string> currentNames = groups.Select(group => group.Current).OfType<string>().ToHashSet(StringComparer.Ordinal);
        for (int index = 0; index < nodes.Count; index++)
        {
            ProxyNode node = nodes[index];
            if (currentNames.Contains(node.Name))
            {
                nodes[index] = node with { IsCurrent = true };
            }
        }
        return (groups, nodes);
    }

    private static string? ReadLatestDelay(JsonElement proxy)
    {
        if (!proxy.TryGetProperty("history", out JsonElement history) || history.ValueKind != JsonValueKind.Array
            || history.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement latest = history[history.GetArrayLength() - 1];
        return ParseDelay(latest)?.ToString(CultureInfo.InvariantCulture);
    }

    internal static int? ParseDelay(JsonElement record) => ReadDelay(Property(record, "delay"));

    private static int? ReadDelay(JsonElement value) =>
        ReadInt(value) is >= 0 and int milliseconds ? milliseconds : null;

    public static IReadOnlyDictionary<string, int?> ParseGroupDelays(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Mihomo 组测速结果格式无效。");
        }

        Dictionary<string, int?> delays = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (JsonProperty property in document.RootElement.EnumerateObject().Take(MaxProxyEntries))
        {
            if (property.Name.Length > MaxIdentifierCharacters)
            {
                continue;
            }

            delays[property.Name] = ReadDelay(property.Value);
        }

        return delays;
    }

    public static TrafficSnapshot ParseTraffic(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        JsonElement root = document.RootElement;
        return new TrafficSnapshot(
            ReadMetric(root, ReadLong, "upTotal", "uploadTotal", "upload"),
            ReadMetric(root, ReadLong, "downTotal", "downloadTotal", "download"),
            ReadMetric(root, ReadDouble, "up", "upSpeed"),
            ReadMetric(root, ReadDouble, "down", "downSpeed"),
            DateTimeOffset.UtcNow);
    }

    public static long ParseMemoryBytes(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        JsonElement root = document.RootElement;
        return ReadMetric(root, ReadLong, "inuse", "inUse", "memory", "bytes");
    }

    public static bool? ParseTunEnabled(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.RootElement.TryGetProperty("tun", out JsonElement tun)
            || tun.ValueKind != JsonValueKind.Object
            || !tun.TryGetProperty("enable", out JsonElement enable))
        {
            return null;
        }

        return enable.ValueKind is JsonValueKind.True or JsonValueKind.False ? enable.GetBoolean() : null;
    }

    public static MihomoTunConfiguration ParseTunConfiguration(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return MihomoTunConfigurationParser.Parse(document.RootElement, ParseTunEnabled(document));
    }

    public static bool? ParseAllowLan(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return GetBoolean(document.RootElement, "allow-lan", "allowLan");
    }

    public static bool? ParseIpv6(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return GetBoolean(document.RootElement, "ipv6");
    }

    public static MihomoListenerPorts ParseListenerPorts(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        JsonElement root = document.RootElement;
        return new MihomoListenerPorts(
            GetPortOrNull(root, "port"),
            GetPortOrNull(root, "socks-port"),
            GetPortOrNull(root, "mixed-port"));
    }

    public static IReadOnlyList<ConnectionInfo> ParseConnections(JsonDocument document)
        => ParseConnectionsWithSummary(document).Items;

    internal static ControllerListData<ConnectionInfo> ParseConnectionsWithSummary(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.RootElement.TryGetProperty("connections", out JsonElement connections)
            || connections.ValueKind != JsonValueKind.Array)
        {
            return new([], new(0, false));
        }

        List<ConnectionInfo> result = new List<ConnectionInfo>();
        HashSet<string> seenIds = new(StringComparer.Ordinal);
        foreach (JsonElement connection in connections.EnumerateArray().Take(MaxConnectionEntries))
        {
            if (connection.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? id = GetRawString(connection, "id");
            if (string.IsNullOrWhiteSpace(id)
                || id.Length > MaxIdentifierCharacters
                || !seenIds.Add(id))
            {
                continue;
            }

            JsonElement metadata = connection.TryGetProperty("metadata", out JsonElement metadataElement) ? metadataElement : default;
            string[] chains = GetStringArray(connection, "chains", MaxChainEntries, MaxConnectionFieldCharacters);
            result.Add(new ConnectionInfo(
                id,
                GetString(metadata, "network", MaxConnectionFieldCharacters) ?? "-",
                GetString(metadata, "sourceIP", MaxConnectionFieldCharacters)
                    ?? GetString(metadata, "source", MaxConnectionFieldCharacters)
                    ?? "-",
                GetString(metadata, "destinationIP", MaxConnectionFieldCharacters)
                    ?? GetString(metadata, "host", MaxConnectionFieldCharacters)
                    ?? GetString(metadata, "destination", MaxConnectionFieldCharacters)
                    ?? "-",
                GetString(connection, "rule", MaxConnectionFieldCharacters) ?? "-",
                string.Join(" → ", chains),
                ReadLong(Property(connection, "upload")) ?? 0,
                ReadLong(Property(connection, "download")) ?? 0,
                ParseTimestamp(GetString(connection, "start")) ?? DateTimeOffset.UtcNow,
                GetString(connection, "rulePayload", MaxConnectionFieldCharacters) ?? "-"));
        }

        return new(result, new(connections.GetArrayLength(), connections.GetArrayLength() > MaxConnectionEntries));
    }

    public static IReadOnlyList<RuleInfo> ParseRules(JsonDocument document)
        => ParseRulesWithSummary(document).Items;

    internal static ControllerListData<RuleInfo> ParseRulesWithSummary(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.RootElement.TryGetProperty("rules", out JsonElement rules)
            || rules.ValueKind != JsonValueKind.Array)
        {
            return new([], new(0, false));
        }

        List<RuleInfo> result = new List<RuleInfo>();
        foreach (JsonElement rule in rules.EnumerateArray().Take(MaxRuleEntries))
        {
            if (rule.ValueKind == JsonValueKind.Object)
            {
                result.Add(new RuleInfo(
                    GetString(rule, "type", MaxIdentifierCharacters) ?? "-",
                    GetString(rule, "payload", MaxRuleTextCharacters) ?? "-",
                    GetString(rule, "proxy", MaxIdentifierCharacters) ?? "-",
                    ReadInt(Property(rule, "size")) ?? 0));
                continue;
            }

            if (rule.ValueKind != JsonValueKind.Array || rule.GetArrayLength() < 3)
            {
                continue;
            }

            string type = GetText(rule[0], MaxIdentifierCharacters) ?? "-";
            string payload = GetText(rule[1], MaxRuleTextCharacters) ?? "-";
            string proxy = GetText(rule[2], MaxIdentifierCharacters) ?? "-";
            int? size = rule.GetArrayLength() > 3 ? ReadInt(rule[3]) : null;
            result.Add(new RuleInfo(type, payload, proxy, size ?? 0));
        }

        return new(result, new(rules.GetArrayLength(), rules.GetArrayLength() > MaxRuleEntries));
    }

    public static IReadOnlyList<ProviderStatus> ParseProviders(JsonDocument document, string fallbackType)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(fallbackType);
        if (!document.RootElement.TryGetProperty("providers", out JsonElement providers)
            || providers.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        List<ProviderStatus> result = new List<ProviderStatus>();
        foreach (JsonProperty property in providers.EnumerateObject().Take(MaxProviderEntries))
        {
            if (property.Name.Length > MaxIdentifierCharacters)
            {
                continue;
            }

            JsonElement value = property.Value;
            result.Add(new ProviderStatus(
                property.Name,
                fallbackType,
                GetString(value, "vehicleType", MaxIdentifierCharacters) ?? "-",
                ParseTimestamp(GetString(value, "updatedAt")),
                GetString(value, "message", MaxConnectionFieldCharacters),
                (int)Math.Min(int.MaxValue, (long)GetCount(value, "proxies") + GetCount(value, "rules"))));
        }

        return result;
    }

    public static IReadOnlyList<LogEntry> ParseLogs(JsonDocument document, string source)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(source);
        JsonElement root = document.RootElement;
        JsonElement logs = root.ValueKind == JsonValueKind.Array ? root : Property(root, "logs");
        if (logs.ValueKind == JsonValueKind.Array)
        {
            return logs.EnumerateArray().Take(MaxLogEntries).Select(item => ParseLog(item, source)).ToArray();
        }

        return root.ValueKind == JsonValueKind.Object && IsLogObject(root) ? [ParseLog(root, source)] : [];
    }

    private static LogEntry ParseLog(JsonElement item, string source)
    {
        DateTimeOffset timestamp = ParseTimestamp(GetString(item, "time")) ?? DateTimeOffset.UtcNow;
        string level = GetString(item, "type", MaxIdentifierCharacters)
            ?? GetString(item, "level", MaxIdentifierCharacters)
            ?? "info";
        string message = GetString(item, "payload", MaxLogMessageCharacters)
            ?? GetString(item, "message", MaxLogMessageCharacters)
            ?? LimitText(item.ToString(), MaxLogMessageCharacters)
            ?? "-";
        return new LogEntry(timestamp, source, level, message);
    }

    private static bool IsLogObject(JsonElement item) =>
        item.TryGetProperty("time", out _)
        || item.TryGetProperty("type", out _)
        || item.TryGetProperty("level", out _)
        || item.TryGetProperty("payload", out _)
        || item.TryGetProperty("message", out _);

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp)
            ? timestamp
            : null;

    private static string? GetString(
        JsonElement element,
        string property,
        int maxCharacters = MaxConnectionFieldCharacters)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out JsonElement value))
        {
            return null;
        }

        return LimitText(GetRawString(value), maxCharacters);
    }

    private static bool? GetBoolean(JsonElement element, params string[] properties)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string property in properties)
        {
            if (element.TryGetProperty(property, out JsonElement value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }
        }

        return null;
    }

    private static string? GetText(JsonElement element, int maxCharacters = MaxConnectionFieldCharacters) =>
        LimitText(
            element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => element.GetString(),
                _ => element.ToString()
            },
            maxCharacters);

    private static string[] GetStringArray(
        JsonElement element,
        string property,
        int maxEntries,
        int maxCharacters)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(property, out JsonElement value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Take(maxEntries)
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .OfType<string>()
            .Where(item => item.Length <= maxCharacters)
            .ToArray();
    }

    private static string? GetIdentifier(JsonElement element, string property)
    {
        string? value = GetRawString(element, property);
        return value is { Length: <= MaxIdentifierCharacters } ? value : null;
    }

    private static string? GetRawString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out JsonElement value))
        {
            return null;
        }

        return GetRawString(value);
    }

    private static string GetRawString(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => value.ToString()
        };

    private static string? LimitText(string? value, int maxCharacters)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length <= maxCharacters)
        {
            return value;
        }

        int prefixLength = maxCharacters - 1;
        if (prefixLength > 0 && char.IsHighSurrogate(value[prefixLength - 1]))
        {
            prefixLength--;
        }
        return string.Concat(value.AsSpan(0, prefixLength), "…");
    }

    private static JsonElement Property(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value)
            ? value : default;

    private static int? ReadInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    private static long? ReadLong(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;

    private static double? ReadDouble(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)
            ? number : null;

    private static T ReadMetric<T>(JsonElement root, Func<JsonElement, T?> read, params ReadOnlySpan<string> aliases)
        where T : struct
    {
        if (root.ValueKind != JsonValueKind.Object) { throw new JsonException("Expected a Mihomo metrics object."); }
        bool present = false;
        foreach (string alias in aliases)
        {
            if (root.TryGetProperty(alias, out JsonElement value))
            {
                if (read(value) is T number) { return number; }
                present = true;
            }
        }

        // Older cores omit some totals. An invalid reported value must go through
        // the resource sampler's failure path so it retains the last confirmed data.
        return present ? throw new JsonException($"Invalid Mihomo metric '{aliases[0]}'.") : default;
    }

    private static int? GetPortOrNull(JsonElement element, string property)
    {
        int? port = ReadInt(Property(element, property));
        return port is >= 0 and <= 65535 ? port : null;
    }

    private static int GetCount(JsonElement element, string property)
    {
        JsonElement value = Property(element, property);
        return value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : Math.Max(0, ReadInt(value) ?? 0);
    }
}
