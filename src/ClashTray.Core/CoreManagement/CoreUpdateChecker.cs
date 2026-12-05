using System.Globalization;
using System.Text.Json;

namespace ClashTray.Core;

public sealed record CoreUpdateCheckResult(
    string? InstalledVersion,
    string LatestVersion,
    Uri DownloadUri,
    string? Sha256,
    bool UpdateAvailable);

/// <summary>
/// Reads the latest stable release metadata from the official Mihomo GitHub
/// repository. The response is only used to discover a version and checksum;
/// installation still flows through the existing canonical-manifest checks.
/// </summary>
public sealed class CoreUpdateChecker : IDisposable
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const long MaxArchiveBytes = 128L * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    private static readonly Uri LatestReleaseUri = new(
        "https://api.github.com/repos/MetaCubeX/mihomo/releases/latest",
        UriKind.Absolute);
    private static readonly string UserAgent = $"ClashTray/{GetProductVersion()}";
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private bool _disposed;

    public CoreUpdateChecker()
        : this(null, null, null)
    {
    }

    internal CoreUpdateChecker(
        HttpMessageHandler? handler,
        TimeProvider? timeProvider,
        TimeSpan? timeout = null)
    {
        _httpClient = handler is null
            ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        _ownsHttpClient = handler is null;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timeout = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_timeout, TimeSpan.Zero);
    }

    public async Task<CoreUpdateCheckResult> CheckAsync(
        string? installedVersion,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource deadline = new(_timeout, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, LatestReleaseUri);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                linked.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            byte[] payload = await ReadBoundedAsync(stream, MaxResponseBytes, linked.Token).ConfigureAwait(false);
            return ParseRelease(payload, installedVersion);
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"检查 Mihomo 核心更新超过 {_timeout.TotalSeconds:0} 秒。",
                exception);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static bool IsNewer(string latestVersion, string? installedVersion)
    {
        if (!TryParseVersion(latestVersion, out int latestMajor, out int latestMinor, out int latestPatch, out bool latestPrerelease))
        {
            throw new ArgumentException("The latest version is not a supported semantic version.", nameof(latestVersion));
        }

        if (string.IsNullOrWhiteSpace(installedVersion))
        {
            return true;
        }

        if (!TryParseVersion(installedVersion, out int installedMajor, out int installedMinor, out int installedPatch, out bool installedPrerelease))
        {
            return true;
        }

        int comparison = latestMajor.CompareTo(installedMajor);
        if (comparison == 0)
        {
            comparison = latestMinor.CompareTo(installedMinor);
        }

        if (comparison == 0)
        {
            comparison = latestPatch.CompareTo(installedPatch);
        }

        if (comparison != 0)
        {
            return comparison > 0;
        }

        return !latestPrerelease && installedPrerelease;
    }

    internal static bool TryParseVersion(
        string? value,
        out int major,
        out int minor,
        out int patch,
        out bool prerelease)
    {
        major = 0;
        minor = 0;
        patch = 0;
        prerelease = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> span = value.AsSpan().Trim();
        if (span.Length > 1 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        int prereleaseSeparator = span.IndexOf('-');
        if (prereleaseSeparator >= 0)
        {
            prerelease = true;
            span = span[..prereleaseSeparator];
        }

        if (span.IndexOf('+') >= 0)
        {
            return false;
        }

        int firstDot = span.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> remainder = span[(firstDot + 1)..];
        int secondDot = remainder.IndexOf('.');
        if (secondDot <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> patchSpan = remainder[(secondDot + 1)..];
        if (patchSpan.IndexOf('.') >= 0)
        {
            return false;
        }

        return TryParseComponent(span[..firstDot], out major)
            && TryParseComponent(remainder[..secondDot], out minor)
            && TryParseComponent(patchSpan, out patch);
    }

    private static bool TryParseComponent(ReadOnlySpan<char> value, out int result)
    {
        result = 0;
        if (value.Length == 0 || (value.Length > 1 && value[0] == '0'))
        {
            return false;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }

    private static CoreUpdateCheckResult ParseRelease(byte[] payload, string? installedVersion)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("GitHub 更新响应不是有效的 JSON。", exception);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("GitHub 更新响应格式无效。");
            }

            if (root.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True)
            {
                throw new InvalidDataException("GitHub 返回了草稿版本，已拒绝更新检查结果。");
            }

            if (root.TryGetProperty("prerelease", out JsonElement prerelease) && prerelease.ValueKind == JsonValueKind.True)
            {
                throw new InvalidDataException("GitHub 返回了预发布版本，已拒绝更新检查结果。");
            }

            string? tag = ReadString(root, "tag_name");
            if (!TryParseVersion(tag, out _, out _, out _, out bool isPrerelease) || isPrerelease)
            {
                throw new InvalidDataException("GitHub 更新响应缺少有效的稳定版本号。");
            }

            Uri downloadUri = CoreUpdatePresets.BuildOfficialDownloadUri(tag!);
            string expectedAssetName = $"mihomo-windows-amd64-{tag}.zip";
            if (!root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("GitHub 更新响应缺少发布资产列表。");
            }

            JsonElement asset = default;
            bool found = false;
            foreach (JsonElement candidate in assets.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object
                    || !string.Equals(ReadString(candidate, "name"), expectedAssetName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (found)
                {
                    throw new InvalidDataException("GitHub 更新响应包含重复的 Windows x64 核心资产。");
                }

                asset = candidate;
                found = true;
            }

            if (!found)
            {
                throw new InvalidDataException($"GitHub 更新响应缺少 {expectedAssetName}。");
            }

            string? browserDownloadUrl = ReadString(asset, "browser_download_url");
            if (!Uri.TryCreate(browserDownloadUrl, UriKind.Absolute, out Uri? assetUri)
                || !string.Equals(assetUri.AbsoluteUri, downloadUri.AbsoluteUri, StringComparison.Ordinal))
            {
                throw new InvalidDataException("GitHub 更新响应中的核心资产不是官方规范下载地址。");
            }

            if (!asset.TryGetProperty("size", out JsonElement sizeElement)
                || !sizeElement.TryGetInt64(out long size)
                || size <= 0
                || size > MaxArchiveBytes)
            {
                throw new InvalidDataException("GitHub 更新响应中的核心资产大小无效。");
            }

            string? sha256 = ReadDigest(asset);
            bool updateAvailable = IsNewer(tag!, installedVersion);
            return new CoreUpdateCheckResult(
                installedVersion,
                tag!,
                downloadUri,
                sha256,
                updateAvailable);
        }
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadDigest(JsonElement asset)
    {
        string? digest = ReadString(asset, "digest");
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("GitHub 更新响应中的核心资产校验算法不受支持。");
        }

        string sha256 = digest[prefix.Length..];
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("GitHub 更新响应中的核心资产 SHA-256 无效。");
        }

        return sha256.ToUpperInvariant();
    }

    private static async Task<byte[]> ReadBoundedAsync(
        Stream stream,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length > maximumBytes - read)
            {
                throw new InvalidDataException("GitHub 更新响应超过允许的大小限制。");
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static string GetProductVersion()
    {
        Version? version = typeof(CoreUpdateChecker).Assembly.GetName().Version;
        return version is null
            ? "unknown"
            : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
