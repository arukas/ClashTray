using ClashTray.Contracts;

namespace ClashTray.Core;

internal static class SettingsValidator
{
    private static readonly string[] AllowedLogLevels = ["info", "warning", "error", "debug"];
    private static readonly string[] AllowedThemes = ["system", "light", "dark", "nakhimov"];
    private static readonly string[] AllowedLanguages = ["system", "zh-CN", "en-US"];
    private static readonly string[] AllowedTunStacks = ["configuration", "system", "gvisor", "mixed", "mips"];

    internal static string? NormalizeLanguage(string? language)
    {
        string? trimmed = language?.Trim();
        return Array.Find(AllowedLanguages, candidate => string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static void Validate(AppSettings settings)
    {
        int[] ports = new[] { settings.HttpPort, settings.SocksPort, settings.MixedPort, settings.ControllerPort };
        if (ports.Any(port => port is < 1 or > 65535))
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "端口必须在 1 到 65535 之间。");
        }

        if (ports.Distinct().Count() != ports.Length)
        {
            throw new ArgumentException("HTTP、SOCKS、Mixed 和控制器端口不能重复。", nameof(settings));
        }

        if (!Enum.IsDefined(settings.ControllerPortConflictPolicy))
        {
            throw new ArgumentException("控制器端口冲突策略无效。", nameof(settings));
        }

        if (settings.SubscriptionRefreshHours is < 1 or > 168)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "订阅刷新间隔必须在 1 到 168 小时之间。");
        }

        if (!AllowedLogLevels.Contains(settings.LogLevel?.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("日志级别必须是 info、warning、error 或 debug。", nameof(settings));
        }

        if (!AllowedThemes.Contains(settings.Theme?.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("主题必须是 system、light、dark 或已解锁的 Nakhimov。", nameof(settings));
        }

        if (string.Equals(settings.Theme?.Trim(), "nakhimov", StringComparison.OrdinalIgnoreCase)
            && !settings.NakhimovUnlocked)
        {
            throw new ArgumentException("请先通过 Logo 解锁 Nakhimov 主题。", nameof(settings));
        }

        if (settings.BypassList is null
            || settings.BypassList.Length > 4096
            || settings.BypassList.Contains('\r', StringComparison.Ordinal)
            || settings.BypassList.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("系统代理绕过列表包含无效内容。", nameof(settings));
        }

        if (NormalizeLanguage(settings.Language) is null)
        {
            throw new ArgumentException("语言必须是 system、zh-CN 或 en-US。", nameof(settings));
        }

        if (!AllowedTunStacks.Contains(settings.TunStack?.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("TUN 协议栈必须是 configuration、system、gvisor、mixed 或 mips。", nameof(settings));
        }
    }
}
