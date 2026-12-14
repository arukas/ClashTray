using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClashTray.Core;

public sealed record CoreUpdateManifest(string Version, Uri DownloadUri, string Sha256);

public sealed class CoreUpdater : IDisposable
{
    private const long MaxArchiveBytes = 128L * 1024 * 1024;
    private const string OfficialArchiveExecutableName = "mihomo-windows-amd64.exe";
    private const long MaxExecutableBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly AppPaths _paths;
    private readonly string? _managedUserSid;
    private readonly ICoreUpdatePermissionPolicy _permissions;

    public CoreUpdater(
        AppPaths paths,
        HttpClient? httpClient = null,
        string? managedUserSid = null)
        : this(paths, httpClient, managedUserSid, new WindowsCoreUpdatePermissionPolicy())
    {
    }

    internal CoreUpdater(AppPaths paths, HttpClient? httpClient, string? managedUserSid, ICoreUpdatePermissionPolicy permissions)
    {
        _paths = paths;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _managedUserSid = managedUserSid;
        _permissions = permissions;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    public Task<string> DownloadAndInstallAsync(CoreUpdateManifest manifest, CancellationToken cancellationToken = default) =>
        DownloadAndInstallAsync(manifest, validateInstalled: null, cancellationToken);

    internal async Task<string> DownloadAndInstallAsync(CoreUpdateManifest manifest,
        Func<CancellationToken, Task>? validateInstalled, CancellationToken cancellationToken)
    {
        await using PreparedCoreUpdate prepared = await PrepareAsync(manifest, cancellationToken);
        return await InstallAsync(prepared, validateInstalled, cancellationToken);
    }

    internal sealed record PreparedCoreUpdate(CoreUpdateTransaction Transaction, ManagedCoreMetadata Metadata, bool CoreExisted) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Transaction.DisposeAsync();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "PreparedCoreUpdate owns the transaction on success. The catch disposes it on every preparation failure.")]
    internal async Task<PreparedCoreUpdate> PrepareAsync(CoreUpdateManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ValidateManifest(manifest);
        _permissions.PrepareDirectories(_paths, _managedUserSid);

        CoreUpdateTransaction transaction = await CoreUpdateTransaction.OpenAsync(_paths, cancellationToken);
        try
        {
            (ManagedCoreMetadata metadata, bool coreExisted) = await StageAsync(transaction, manifest, cancellationToken);
            return new PreparedCoreUpdate(transaction, metadata, coreExisted);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private async Task<(ManagedCoreMetadata Metadata, bool CoreExisted)> StageAsync(CoreUpdateTransaction transaction, CoreUpdateManifest manifest, CancellationToken cancellationToken)
    {
        string stagingRoot = transaction.StagingDirectory;
        Directory.CreateDirectory(stagingRoot);
        string archivePath = Path.Combine(stagingRoot, "mihomo.zip");
        string extractedCorePath = Path.Combine(stagingRoot, "mihomo.exe");
        string targetPath = _paths.ManagedCoreExecutable;
        string metadataPath = _paths.ManagedCoreMetadata;
        string candidateMetadataPath = Path.Combine(stagingRoot, "manifest.json");
        bool coreExisted = File.Exists(targetPath);
        bool metadataExisted = File.Exists(metadataPath);

        if (coreExisted || metadataExisted)
        {
            if (!coreExisted || !metadataExisted)
            {
                throw new InvalidDataException("现有 Mihomo 核心不是 ClashTray 管理的核心，服务不会覆盖它。");
            }

            await ManagedCoreVerifier.ValidateAsync(_paths, cancellationToken);
        }

        using HttpResponseMessage response = await _httpClient.GetAsync(
            manifest.DownloadUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        await DownloadToFileAsync(response.Content, archivePath, cancellationToken);

        if (!string.IsNullOrEmpty(manifest.Sha256))
        {
            await using FileStream hashStream = File.OpenRead(archivePath);
            string archiveHash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, cancellationToken));
            if (!archiveHash.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Mihomo core checksum validation failed.");
            }
        }

        using ZipArchive archive = await ZipFile.OpenReadAsync(archivePath, cancellationToken);
        ZipArchiveEntry[] namedCoreEntries = archive.Entries
            .Where(entry => string.Equals(entry.Name, OfficialArchiveExecutableName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (namedCoreEntries.Length != 1
            || !namedCoreEntries[0].FullName.Equals(OfficialArchiveExecutableName, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"The Mihomo archive must contain exactly one root {OfficialArchiveExecutableName} entry.");
        }

        await ExtractEntryAsync(namedCoreEntries[0], extractedCorePath, cancellationToken);
        ManagedCoreVerifier.ValidateWindowsAmd64Executable(extractedCorePath);
        string executableHash;
        await using (FileStream executable = File.OpenRead(extractedCorePath))
        {
            executableHash = Convert.ToHexString(await SHA256.HashDataAsync(executable, cancellationToken));
        }

        ManagedCoreMetadata metadata = new(
            manifest.Version,
            manifest.DownloadUri,
            manifest.Sha256,
            executableHash);
        await File.WriteAllTextAsync(
            candidateMetadataPath,
            JsonSerializer.Serialize(metadata, JsonOptions),
            cancellationToken);
        string previousCore = Path.Combine(stagingRoot, "previous.exe");
        string previousMetadata = Path.Combine(stagingRoot, "previous.json");
        if (coreExisted)
        {
            File.Copy(targetPath, previousCore);
            File.Copy(metadataPath, previousMetadata);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (metadata, coreExisted);
    }

    internal async Task<string> InstallAsync(PreparedCoreUpdate prepared,
        Func<CancellationToken, Task>? validateInstalled, CancellationToken cancellationToken)
    {
        CoreUpdateTransaction transaction = prepared.Transaction;
        string stagingRoot = transaction.StagingDirectory;
        string targetPath = _paths.ManagedCoreExecutable;
        string metadataPath = _paths.ManagedCoreMetadata;
        string extractedCorePath = Path.Combine(stagingRoot, "mihomo.exe");
        string candidateMetadataPath = Path.Combine(stagingRoot, "manifest.json");
        string previousCore = Path.Combine(stagingRoot, "previous.exe");
        string previousMetadata = Path.Combine(stagingRoot, "previous.json");
        string backupPath = targetPath + ".previous";
        string backupMetadataPath = metadataPath + ".previous";
        bool coreExisted = prepared.CoreExisted;
        await transaction.ApplyAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Replace(targetPath, extractedCorePath);
            transaction.Replace(metadataPath, candidateMetadataPath);
            _permissions.ProtectInstalledFiles(_paths, _managedUserSid, protectDirectory: true);
            await ManagedCoreVerifier.ValidateFilesAsync(_paths, targetPath, metadataPath,
                requireExactManagedPaths: true, cancellationToken);
            // Bind both files to the service's in-memory candidate before executing it.
            await using (FileStream installed = File.OpenRead(targetPath))
            {
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(installed, cancellationToken));
                if (hash != prepared.Metadata.ExecutableSha256
                    || await File.ReadAllTextAsync(metadataPath, cancellationToken) != JsonSerializer.Serialize(prepared.Metadata, JsonOptions))
                {
                    throw new InvalidDataException("待安装的 Mihomo 核心或清单已更改。");
                }
            }
            if (validateInstalled is not null) { await validateInstalled(cancellationToken); }
            if (coreExisted)
            {
                transaction.Replace(backupPath, previousCore);
                transaction.Replace(backupMetadataPath, previousMetadata);
            }
            cancellationToken.ThrowIfCancellationRequested();
        });
        return targetPath;
    }

    public async Task<string> RollbackLastInstallAsync(CancellationToken cancellationToken = default)
    {
        _permissions.PrepareDirectories(_paths, _managedUserSid);
        await using CoreUpdateTransaction transaction = await CoreUpdateTransaction.OpenAsync(_paths, cancellationToken);

        string targetPath = _paths.ManagedCoreExecutable;
        string metadataPath = _paths.ManagedCoreMetadata;
        string backupPath = targetPath + ".previous";
        string backupMetadataPath = metadataPath + ".previous";
        if (!File.Exists(targetPath)
            || !File.Exists(metadataPath)
            || !File.Exists(backupPath)
            || !File.Exists(backupMetadataPath))
        {
            throw new InvalidOperationException("没有可用的 Mihomo 核心回滚版本。");
        }

        await ManagedCoreVerifier.ValidateFilesAsync(
            _paths,
            backupPath,
            backupMetadataPath,
            cancellationToken: cancellationToken);

        string stagingRoot = transaction.StagingDirectory;
        Directory.CreateDirectory(stagingRoot);
        string executable = Path.Combine(stagingRoot, "previous.exe");
        string metadata = Path.Combine(stagingRoot, "previous.json");
        File.Copy(backupPath, executable);
        File.Copy(backupMetadataPath, metadata);
        await transaction.ApplyAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Replace(targetPath, executable);
            transaction.Replace(metadataPath, metadata);
            _permissions.ProtectInstalledFiles(_paths, _managedUserSid, protectDirectory: false);
            await ManagedCoreVerifier.ValidateFilesAsync(_paths, targetPath, metadataPath,
                requireExactManagedPaths: true, cancellationToken);
            transaction.Remove(backupPath);
            transaction.Remove(backupMetadataPath);
            cancellationToken.ThrowIfCancellationRequested();
        });
        return targetPath;
    }

    public static void ValidateManifest(CoreUpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Uri? downloadUri = manifest.DownloadUri;
        string version = manifest.Version ?? string.Empty;
        bool checksumValid = string.IsNullOrEmpty(manifest.Sha256)
            || (manifest.Sha256.Length == 64 && manifest.Sha256.All(IsAsciiHexDigit));
        if (downloadUri is null
            || !IsSupportedVersionTag(version)
            || !IsCanonicalOfficialReleaseUri(downloadUri, version)
            || !checksumValid)
        {
            throw new ArgumentException("Mihomo update manifest is not an approved official release manifest.", nameof(manifest));
        }
    }

    private static bool IsCanonicalOfficialReleaseUri(Uri downloadUri, string version)
    {
        if (!downloadUri.IsAbsoluteUri
            || !downloadUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !downloadUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || downloadUri.Port != 443
            || !downloadUri.IsDefaultPort
            || downloadUri.UserInfo.Length != 0
            || downloadUri.Query.Length != 0
            || downloadUri.Fragment.Length != 0)
        {
            return false;
        }

        string original = downloadUri.OriginalString;
        int authorityStart = original.IndexOf("://", StringComparison.Ordinal);
        int pathStart = authorityStart < 0 ? -1 : original.IndexOf('/', authorityStart + 3);
        if (authorityStart != Uri.UriSchemeHttps.Length
            || !original.AsSpan(0, authorityStart).Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || pathStart < 0
            || !original.AsSpan(authorityStart + 3, pathStart - authorityStart - 3)
                .Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rawPath = original[(pathStart + 1)..];
        if (rawPath.IndexOfAny(['%', '\\', '?', '#']) >= 0)
        {
            return false;
        }

        string[] segments = rawPath.Split('/');
        if (segments.Length != 6
            || segments.Any(string.IsNullOrEmpty)
            || segments[0] != "MetaCubeX"
            || segments[1] != "mihomo"
            || segments[2] != "releases"
            || segments[3] != "download"
            || !segments[4].Equals(version, StringComparison.Ordinal)
            || !segments[5].Equals($"mihomo-windows-amd64-{version}.zip", StringComparison.Ordinal))
        {
            return false;
        }

        return downloadUri.AbsolutePath.Equals($"/{rawPath}", StringComparison.Ordinal);
    }

    private static bool IsSupportedVersionTag(string version) =>
        version.Length is > 0 and <= 128
        && Regex.IsMatch(
            version,
            @"\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*))?\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds(100));

    private static bool IsAsciiHexDigit(char value) =>
        value is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static async Task DownloadToFileAsync(
        HttpContent content,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxArchiveBytes)
        {
            throw new InvalidDataException("The Mihomo archive exceeds the maximum allowed size.");
        }

        await using Stream input = await content.ReadAsStreamAsync(cancellationToken);
        await WriteNewFileAsync(input, destinationPath, MaxArchiveBytes,
            "The Mihomo archive exceeds the maximum allowed size.", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExtractEntryAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (entry.Length <= 0 || entry.Length > MaxExecutableBytes)
        {
            throw new InvalidDataException("The Mihomo executable entry exceeds the maximum allowed size.");
        }

        await using Stream input = await entry.OpenAsync(cancellationToken);
        await WriteNewFileAsync(input, destinationPath, MaxExecutableBytes,
            "The Mihomo executable entry exceeds the maximum allowed size.", cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteNewFileAsync(
        Stream input, string destinationPath, long limit, string limitMessage, CancellationToken cancellationToken)
    {
        await using FileStream output = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous);
        await BoundedStreamCopy.CopyAsync(input, output, limit, limitMessage, cancellationToken).ConfigureAwait(false);
    }

}
