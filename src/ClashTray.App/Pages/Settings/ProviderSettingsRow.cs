using ClashTray.Contracts;

namespace ClashTray.App;

public sealed class ProviderSettingsRow
{
    public ProviderSettingsRow(ProviderStatus provider, bool isRuleProvider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Provider = provider;
        IsRuleProvider = isRuleProvider;
        DisplayText = LocalizationService.Format("ProviderListItemFormat",
            LocalizationService.Get(isRuleProvider ? "ProviderItemKindRule" : "ProviderItemKindProxy"),
            provider.Name, provider.Count,
            provider.UpdatedAt?.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty);
    }

    public ProviderStatus Provider { get; }
    public bool IsRuleProvider { get; }
    public string DisplayText { get; }
}
