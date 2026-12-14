using System.Text;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.Service;

internal sealed record ServiceCoreUpdateResult(bool Succeeded, string? Path = null, string? Error = null);

// Called only while the dispatcher's lifecycle/TUN gate is held. This handler
// owns the update/validation/rollback transaction, never IPC or gate admission.
internal sealed class ServiceCoreUpdateHandler : IAsyncDisposable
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

    private sealed record Candidate(Guid Id, CoreUpdater.PreparedCoreUpdate Update, long Created);
    private Candidate? _candidate;
    private CancellationTokenSource? _expiration;
    private Task _cleanup = Task.CompletedTask;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    public async ValueTask DisposeAsync()
    {
        try { await DiscardAsync(); }
        finally { _coreUpdater.Dispose(); }
    }

    public async Task DiscardAsync()
    {
        await StopExpirationAsync();
        Candidate? candidate = _candidate;
        _candidate = null;
        if (candidate is not null) { await candidate.Update.DisposeAsync(); }
    }

    private async Task StopExpirationAsync()
    {
        using CancellationTokenSource? expiration = _expiration;
        if (expiration is null) { return; }
        _expiration = null;
        await expiration.CancelAsync();
        await _cleanup;
    }

    private async Task ExpireAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        try { await Task.Delay(Lifetime, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        // The next consumer always joins this task before taking ownership of the files.
        _candidate = null;
        await candidate.Update.DisposeAsync();
    }

    internal static CoreUpdateManifest ValidateCoreUpdatePayload(ServiceCoreUpdatePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        CoreUpdateManifest manifest = new(payload.Version, payload.DownloadUri, payload.Sha256);
        CoreUpdater.ValidateManifest(manifest);
        return manifest;
    }

    public async Task<ServiceCoreUpdateResult> PrepareAsync(ServiceCoreUpdatePayload payload, CancellationToken cancellationToken)
    {
        CoreUpdateManifest manifest = ValidateCoreUpdatePayload(payload);
        await DiscardAsync();
        CoreUpdater.PreparedCoreUpdate update = await _coreUpdater.PrepareAsync(manifest, cancellationToken);
        Candidate candidate = new(Guid.NewGuid(), update, System.Diagnostics.Stopwatch.GetTimestamp());
        _candidate = candidate;
        _expiration = new CancellationTokenSource();
        _cleanup = ExpireAsync(candidate, _expiration.Token);
        return new(true, candidate.Id.ToString("D"));
    }

    public async Task<ServiceCoreUpdateResult> InstallAsync(Guid preparationId, CancellationToken cancellationToken)
    {
        if (_processManager.State == CoreState.Running)
        {
            return new(false, Error: "请先停止 Mihomo 核心再安装更新。");
        }

        try
        {
            if (_candidate?.Id != preparationId)
            {
                return new(false, Error: "核心更新准备记录无效，请重新准备。");
            }
            await StopExpirationAsync();
            Candidate? candidate = _candidate;
            if (candidate is null) { return new(false, Error: "核心更新准备记录已过期，请重新准备。"); }
            _candidate = null;
            await using CoreUpdater.PreparedCoreUpdate update = candidate.Update;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(candidate.Created) >= Lifetime)
            {
                return new(false, Error: "核心更新准备记录已过期，请重新准备。");
            }
            string path = await _coreUpdater.InstallAsync(update, ValidateInstalledCoreAsync, cancellationToken);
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
            await DiscardAsync();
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
