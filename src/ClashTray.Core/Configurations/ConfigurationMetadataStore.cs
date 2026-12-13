using System.Security.Cryptography;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed class ConfigurationMetadataStore(
    JsonSerializerOptions jsonOptions,
    Func<string, string, string> validateConfigurationPath,
    Func<string, string> metadataPath,
    Action<Uri> validateSubscriptionUri)
{
    internal ConfigurationProfile? TryParse(byte[] content, string fileId, out bool requiresMigration)
    {
        requiresMigration = false;
        try
        {
            StoredConfigurationProfile? stored = JsonSerializer.Deserialize<StoredConfigurationProfile>(content, jsonOptions);
            if (!string.Equals(stored?.Id, fileId, StringComparison.OrdinalIgnoreCase)) { return null; }
            ConfigurationProfile? profile = CreateProfile(stored, out requiresMigration);
            return profile is null ? null : profile with { Path = validateConfigurationPath(profile.Id, profile.Path) };
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            requiresMigration = false;
            return null;
        }
    }

    internal async Task WriteAsync(ConfigurationProfile profile, CancellationToken cancellationToken)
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
        await AtomicFile.WriteJsonAsync(metadataPath(profile.Id), persisted, jsonOptions, cancellationToken);
    }

    private ConfigurationProfile? CreateProfile(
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

            validateSubscriptionUri(subscriptionUri);
            requiresMigration = !string.IsNullOrWhiteSpace(stored.SubscriptionUri);
        }
        else if (!string.IsNullOrWhiteSpace(stored.SubscriptionUri))
        {
            if (!Uri.TryCreate(stored.SubscriptionUri, UriKind.Absolute, out subscriptionUri))
            {
                throw new InvalidDataException("订阅地址无效。");
            }

            validateSubscriptionUri(subscriptionUri);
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
