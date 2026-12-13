using Microsoft.Win32;

namespace ClashTray.Core;

internal interface ISystemProxyRegistry
{
    public ProxyRegistryState ReadCurrentState();

    public void SetProxyEnable(int value);

    public void SetProxyServer(string? value);

    public void SetProxyOverride(string? value);

    public void WriteState(ProxyRegistryState state);
}

internal sealed class WindowsSystemProxyRegistry : ISystemProxyRegistry
{
    internal const string InternetSettingsPath =
        "Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";

    private readonly Func<RegistryKey?> _openKey;

    public WindowsSystemProxyRegistry(Func<RegistryKey?> openKey)
    {
        _openKey = openKey ?? throw new ArgumentNullException(nameof(openKey));
    }

    public static WindowsSystemProxyRegistry ForCurrentUser() =>
        new(() => Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true));

    public static WindowsSystemProxyRegistry ForUser(string sid) =>
        new(() => Registry.Users.OpenSubKey($"{sid}\\{InternetSettingsPath}", writable: true));

    public ProxyRegistryState ReadCurrentState()
    {
        using RegistryKey key = OpenKey();
        string[] names = key.GetValueNames();
        RegistryValueSnapshot enabled = ReadValue(key, names, "ProxyEnable");
        RegistryValueSnapshot server = ReadValue(key, names, "ProxyServer");
        RegistryValueSnapshot bypass = ReadValue(key, names, "ProxyOverride");
        RegistryValueSnapshot pac = ReadValue(key, names, "AutoConfigURL");
        RegistryValueSnapshot detect = ReadValue(key, names, "AutoDetect");
        return new ProxyRegistryState(enabled.Value is int flag ? flag : 0, server.Value as string,
            bypass.Value as string, pac.Value as string, detect.Value is int auto ? auto : 0)
        {
            HasNativeSnapshot = true,
            NativeProxyEnable = ProxyRegistryValue.Capture(enabled, RegistryValueKind.DWord),
            NativeProxyServer = ProxyRegistryValue.Capture(server, RegistryValueKind.String),
            NativeProxyOverride = ProxyRegistryValue.Capture(bypass, RegistryValueKind.String),
            NativeAutoConfigUrl = ProxyRegistryValue.Capture(pac, RegistryValueKind.String),
            NativeAutoDetect = ProxyRegistryValue.Capture(detect, RegistryValueKind.DWord)
        };
    }

    public void SetProxyEnable(int value)
    {
        using RegistryKey key = OpenKey();
        key.SetValue("ProxyEnable", value, RegistryValueKind.DWord);
    }

    public void SetProxyServer(string? value)
    {
        using RegistryKey key = OpenKey();
        SetOrDelete(key, "ProxyServer", value);
    }

    public void SetProxyOverride(string? value)
    {
        using RegistryKey key = OpenKey();
        SetOrDelete(key, "ProxyOverride", value);
    }

    public void WriteState(ProxyRegistryState state)
    {
        using RegistryKey key = OpenKey();
        if (state.NativeProxyEnable is { } enabled) { enabled.Restore(key, "ProxyEnable"); }
        else { key.SetValue("ProxyEnable", state.ProxyEnable, RegistryValueKind.DWord); }
        if (state.NativeProxyServer is { } server) { server.Restore(key, "ProxyServer"); }
        else { SetOrDelete(key, "ProxyServer", state.ProxyServer); }
        if (state.NativeProxyOverride is { } bypass) { bypass.Restore(key, "ProxyOverride"); }
        else { SetOrDelete(key, "ProxyOverride", state.ProxyOverride); }
        // Enabling never changes PAC or auto-detection. Leave both values in place.
    }

    private RegistryKey OpenKey() =>
        _openKey() ?? throw new InvalidOperationException("Windows Internet Settings registry key is unavailable.");

    private static RegistryValueSnapshot ReadValue(RegistryKey key, string[] names, string name)
    {
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) { return RegistryValueSnapshot.Missing; }
        RegistryValueKind kind = key.GetValueKind(name);
        object? value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null || kind == RegistryValueKind.Unknown || key.GetValueKind(name) != kind)
        {
            throw new IOException("无法确认 Windows 系统代理注册表值的类型。");
        }
        return new RegistryValueSnapshot(value, kind, Exists: true);
    }

    private static void SetOrDelete(RegistryKey key, string name, string? value)
    {
        if (value is null)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }
    }
}
