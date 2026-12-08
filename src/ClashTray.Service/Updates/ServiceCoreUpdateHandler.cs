using System.Text;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.Service;

internal sealed record ServiceCoreUpdateResult(bool Succeeded, string? Path = null, string? Error = null);

// Called only while the dispatcher's lifecycle/TUN gate is held. This handler
// owns the update/validation/rollback transaction, never IPC or gate admission.
internal sealed class ServiceCoreUpdateHandler : IDisposable
{
    private readonly AppPaths _paths;
    private readonly MihomoProcessManager _processManager;
    private readonly CoreUpdater _coreUpdater;

    public ServiceCoreUpdateHandler(AppPaths paths, MihomoProcessManager processManager, HttpClient httpClient, string? managedUserSid)
    {
        _paths = paths;
        _processManager = processManager;
        _coreUpdater = new CoreUpdater(paths, httpClient, managedUserSid);
    }

    public void Dispose() => _coreUpdater.Dispose();

    internal static CoreUpdateManifest ValidateCoreUpdatePayload(ServiceCoreUpdatePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        CoreUpdateManifest manifest = new(payload.Version, payload.DownloadUri, payload.Sha256);
        CoreUpdater.ValidateManifest(manifest);
        return manifest;
    }

    public async Task<ServiceCoreUpdateResult> InstallAsync(ServiceCoreUpdatePayload payload, CancellationToken cancellationToken)
    {
        if (_processManager.State == CoreState.Running)
        {
            return new(false, Error: "请先停止 Mihomo 核心再安装更新。");
        }

        try
        {
            CoreUpdateManifest manifest = ValidateCoreUpdatePayload(payload);
            string path = await _coreUpdater.DownloadAndInstallAsync(manifest, ValidateInstalledCoreAsync, cancellationToken);
            return new(true, path);
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidDataException
            or TimeoutException
            or HttpRequestException
            or IOException
            or InvalidOperationException
            or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            return new(false, Error: $"核心安装失败：{ErrorSanitizer.Sanitize(exception)}");
        }
    }

    public async Task<ServiceCoreUpdateResult> RollbackAsync(CancellationToken cancellationToken)
    {
        if (_processManager.State == CoreState.Running)
        {
            return new(false, Error: "请先停止 Mihomo 核心再回滚。");
        }

        try
        {
            string path = await _coreUpdater.RollbackLastInstallAsync(cancellationToken);
            await _processManager.StopAsync(CancellationToken.None);
            return new(true, path);
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or InvalidDataException
            or IOException
            or UnauthorizedAccessException)
        {
            return new(false, Error: $"核心回滚失败：{ErrorSanitizer.Sanitize(exception)}");
        }
    }

    private async Task ValidateInstalledCoreAsync(CancellationToken cancellationToken)
    {
        string runtimeDirectory = _paths.MihomoWorkingDirectory;
        Directory.CreateDirectory(runtimeDirectory);
        string configurationPath = Path.Combine(
            runtimeDirectory,
            $"core-healthcheck-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(
                configurationPath,
                """
                mixed-port: 7890
                mode: rule
                log-level: silent
                external-controller: 127.0.0.1:19090
                secret: ''
                proxies: []
                """,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            MihomoProcessOptions options = new(_paths.ManagedCoreExecutable, configurationPath, runtimeDirectory, _paths.ExternalUiRoot);
            if (!await _processManager.ValidateAsync(options, cancellationToken))
            {
                throw new InvalidDataException("新 Mihomo 核心未通过最小配置健康检查。");
            }
        }
        finally
        {
            if (_processManager.State == CoreState.Failed)
            {
                await _processManager.StopAsync(CancellationToken.None);
            }
            if (File.Exists(configurationPath))
            {
                File.Delete(configurationPath);
            }
        }
    }
}
