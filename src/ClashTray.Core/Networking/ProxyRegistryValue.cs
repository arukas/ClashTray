using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace ClashTray.Core;

// Only non-default representations need extra data in the recovery files. Older JSON records
// contain just the five logical values and remain readable.
public sealed record ProxyRegistryValue([property: JsonRequired] RegistryValueKind Kind, string? Data)
{
    internal static ProxyRegistryValue? Capture(RegistryValueSnapshot value, RegistryValueKind standard)
    {
        if (!value.Exists) { return standard == RegistryValueKind.DWord ? new(RegistryValueKind.Unknown, null) : null; }
        return value.Kind == standard ? null : new(value.Kind, JsonSerializer.Serialize(value.Value));
    }

    internal void Restore(RegistryKey key, string name)
    {
        object? value = Decode();
        if (value is null)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
            return;
        }

        key.SetValue(name, value, Kind);
    }

    internal object? Decode()
    {
        if (Kind == RegistryValueKind.Unknown && Data is null) { return null; }
        if (Data is null) { throw new InvalidDataException("系统代理备份缺少注册表值。"); }
        object? value = Kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => JsonSerializer.Deserialize<string>(Data),
            RegistryValueKind.DWord => JsonSerializer.Deserialize<int>(Data),
            RegistryValueKind.QWord => JsonSerializer.Deserialize<long>(Data),
            RegistryValueKind.Binary or RegistryValueKind.None => JsonSerializer.Deserialize<byte[]>(Data),
            RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(Data),
            _ => throw new InvalidDataException("系统代理备份包含无法还原的注册表类型。")
        };
        return value ?? throw new InvalidDataException("系统代理备份注册表数据无效。");
    }
}
