using System.Security.Cryptography;
using System.Text;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record ConfigurationImportResult(
    ConfigurationProfile Profile,
    bool ContentChanged,
    string Sha256);

/// <summary>
/// A fully downloaded and validated subscription payload that has not been
/// committed yet. Network I/O and candidate validation happen here, outside the
/// runtime operation gate; the short commit phase re-reads the profile and
/// decides whether the payload is still current.
/// </summary>
internal sealed record SubscriptionDownload(
    string ProfileId,
    string Name,
    string Destination,
    Uri SubscriptionUri,
    byte[] Content,
    string Sha256,
    bool ContentChanged,
    DateTimeOffset DownloadedAt);

public sealed partial class ConfigurationStore
{
    public async Task<ConfigurationProfile> ImportSubscriptionAsync(Uri subscriptionUri, string? displayName = null, CancellationToken cancellationToken = default)
    {
        ConfigurationImportResult result = await ImportSubscriptionWithResultAsync(subscriptionUri, displayName, cancellationToken);
        return result.Profile;
    }

    public async Task<ConfigurationImportResult> ImportSubscriptionWithResultAsync(
        Uri subscriptionUri,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        SubscriptionDownload download = await DownloadSubscriptionAsync(
            subscriptionUri,
            displayName,
            cancellationToken: cancellationToken);
        return await CommitSubscriptionDownloadAsync(download, currentProfile: null, cancellationToken);
    }

    internal static ConfigurationProfile WithSubscriptionChanges(
        ConfigurationProfile profile, string name, Uri uri, int? refreshHours)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ValidateSubscriptionUri(uri);
        if (refreshHours is < 1 or > 168)
        {
            throw new ArgumentOutOfRangeException(nameof(refreshHours), "订阅刷新间隔必须为 1 到 168 小时。");
        }
        if (profile.SubscriptionUri is null) { throw new InvalidOperationException("只能编辑订阅配置。"); }
        return profile with { Name = SanitizeName(name), SubscriptionUri = uri, RefreshHours = refreshHours };
    }

    /// <summary>
    /// Downloads and validates subscription content without changing any
    /// persisted profile. The caller must re-read the current profile under its
    /// operation gate before calling <see cref="CommitSubscriptionDownloadAsync"/>.
    /// </summary>
    internal async Task<SubscriptionDownload> DownloadSubscriptionAsync(
        Uri subscriptionUri,
        string? displayName,
        ConfigurationProfile? target = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriptionUri);
        ValidateSubscriptionUri(subscriptionUri);

        if (target?.SubscriptionUri?.AbsoluteUri != subscriptionUri.AbsoluteUri)
        {
            ConfigurationProfile? existing = (await ListAsync(cancellationToken)).FirstOrDefault(
                profile => profile.SubscriptionUri?.AbsoluteUri == subscriptionUri.AbsoluteUri);
            if (target is not null && existing is not null)
            {
                throw new InvalidOperationException("其他订阅已使用这个地址。");
            }
            target ??= existing;
        }

        byte[] bytes;
        if (_subscriptionHandler is null)
        {
            bytes = await DownloadSubscriptionContentAsync(SharedSubscriptionClient, subscriptionUri, cancellationToken);
        }
        else
        {
            using HttpClient scopedClient = CreateSubscriptionClient(_subscriptionHandler);
            bytes = await DownloadSubscriptionContentAsync(scopedClient, subscriptionUri, cancellationToken);
        }

        ValidateYaml(bytes, cancellationToken);
        byte[] contentHash = SHA256.HashData(bytes);
        string id = target?.Id ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subscriptionUri.ToString())))[..16];
        // An edited subscription keeps its ID even when the old URL is imported again.
        while (target is null && File.Exists(MetadataPath(id)))
        {
            id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        }
        string safeName = SanitizeName(displayName ?? target?.Name ?? subscriptionUri.Host);
        string destination = target is null ? Path.Combine(_paths.ConfigurationsRoot, $"{id}.yaml")
            : ValidateConfigurationPath(id, target.Path);
        byte[]? previousHash = await ComputeFileHashAsync(destination, cancellationToken);
        bool contentChanged = previousHash is null
            || !CryptographicOperations.FixedTimeEquals(previousHash, contentHash);
        if (contentChanged)
        {
            await ValidateCandidateBytesAsync(bytes, ".yaml", cancellationToken);
        }

        return new SubscriptionDownload(
            id,
            safeName,
            destination,
            subscriptionUri,
            bytes,
            Convert.ToHexString(contentHash).ToLowerInvariant(),
            contentChanged,
            DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Commits a validated download. Imports resolve an existing subscription by
    /// address. Refreshes and edits retain the original profile identity.
    /// </summary>
    internal async Task<ConfigurationImportResult> CommitSubscriptionDownloadAsync(
        SubscriptionDownload download,
        ConfigurationProfile? currentProfile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        if (currentProfile is null && await FindAsync(download.ProfileId, cancellationToken) is { } existing)
        {
            currentProfile = existing with { Name = download.Name };
        }
        if (currentProfile is not null
            && (!string.Equals(currentProfile.Id, download.ProfileId, StringComparison.OrdinalIgnoreCase)
                || currentProfile.SubscriptionUri?.AbsoluteUri != download.SubscriptionUri.AbsoluteUri))
        {
            throw new InvalidDataException("订阅下载内容与当前配置不匹配。");
        }

        ConfigurationProfile profile = currentProfile is null
            ? new ConfigurationProfile(
                download.ProfileId,
                download.Name,
                download.Destination,
                download.SubscriptionUri,
                download.DownloadedAt,
                false)
            : currentProfile with
            {
                Path = download.Destination,
                SubscriptionUri = download.SubscriptionUri,
                LastRefreshed = download.DownloadedAt
            };
        bool contentChanged = download.ContentChanged;
        if (!contentChanged)
        {
            // The download ran outside the operation gate. Confirm that the bytes
            // we planned to keep are still the ones on disk before saving metadata.
            byte[]? currentHash = await ComputeFileHashAsync(download.Destination, cancellationToken);
            contentChanged = currentHash is null
                || !Convert.ToHexString(currentHash).Equals(download.Sha256, StringComparison.OrdinalIgnoreCase);
            if (contentChanged)
            {
                await ValidateCandidateBytesAsync(download.Content, ".yaml", cancellationToken);
            }
        }

        if (contentChanged)
        {
            profile = await CommitProfileAsync(download.Content, profile, cancellationToken);
        }
        else
        {
            await SaveMetadataAsync(profile, cancellationToken);
        }

        return new ConfigurationImportResult(
            profile,
            contentChanged,
            download.Sha256);
    }

    private static void ValidateSubscriptionUri(Uri subscriptionUri)
    {
        if (!subscriptionUri.IsAbsoluteUri || subscriptionUri.Scheme is not ("https" or "http"))
        {
            throw new InvalidDataException("Subscription URL must be an absolute HTTP or HTTPS URL.");
        }
    }

    private static HttpClient CreateSubscriptionClient(HttpMessageHandler? handler = null)
    {
        HttpClient client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BundledMihomo.UserAgent);
        return client;
    }

    private async Task<byte[]> DownloadSubscriptionContentAsync(
        HttpClient httpClient,
        Uri subscriptionUri,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = new(_subscriptionTimeout, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            using HttpResponseMessage response = await httpClient.GetAsync(
                subscriptionUri,
                HttpCompletionOption.ResponseHeadersRead,
                linked.Token);
            response.EnsureSuccessStatusCode();
            await using Stream responseStream = await response.Content.ReadAsStreamAsync(linked.Token);
            return await ReadBytesWithLimitAsync(responseStream, linked.Token);
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                "订阅下载的 TLS 握手失败。请检查系统时间、证书信任和订阅服务器支持的 TLS 版本及密钥交换组。", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("订阅下载超过 30 秒，请检查网络后重试。", exception);
        }
    }

    private static async Task<byte[]?> ComputeFileHashAsync(string path, CancellationToken cancellationToken)
    {
        FileInfo fileInfo = new FileInfo(path);
        if (!fileInfo.Exists || fileInfo.Length > MaxConfigurationBytes)
        {
            return null;
        }

        try
        {
            await using FileStream stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await SHA256.HashDataAsync(stream, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }
}
