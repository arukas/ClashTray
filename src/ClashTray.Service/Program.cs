using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.Extensions.Logging;

namespace ClashTray.Service;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--restore-owned-proxy", StringComparer.OrdinalIgnoreCase))
        {
            SystemProxyRecoveryResult result = SystemProxyRecovery.RestoreOwnedStatesForLoadedUsers();
            return result.ExitCode;
        }

        if (args.Contains("--verify-service", StringComparer.OrdinalIgnoreCase))
        {
            return await VerifyServiceAsync();
        }

        if (args.Contains("--stop-owned-core", StringComparer.OrdinalIgnoreCase))
        {
            return await StopOwnedCoreForUninstallAsync();
        }

        string userSid = args.FirstOrDefault(argument => argument.StartsWith("--user-sid=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2).ElementAtOrDefault(1)
            ?? System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Unable to resolve the service user SID.");

        AppPaths paths = new();
        try
        {
            paths.EnsureProgramDataDirectories(userSid);
        }
        catch (IOException)
        {
            // Directory/ACL setup failure must not block service start; the log
            // provider recreates the log directory without ACL hardening.
        }
        catch (UnauthorizedAccessException)
        {
        }

        // LoggerFactory does not dispose provider instances handed to AddProvider;
        // keep ownership explicit so the log handle is released on shutdown.
        using RollingFileLoggerProvider loggerProvider = new(paths.ServiceLogsRoot);
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
            builder.AddProvider(loggerProvider));
        ILogger logger = loggerFactory.CreateLogger("ClashTray.Service");
        bool serviceMode = !Environment.UserInteractive && !args.Contains("--console", StringComparer.OrdinalIgnoreCase);
        logger.LogInformation("ClashTray service starting (mode: {Mode}).", serviceMode ? "service" : "console");

        if (serviceMode)
        {
            using WindowsServiceHost serviceHost = new(userSid, loggerFactory);
            System.ServiceProcess.ServiceBase.Run(serviceHost);
            logger.LogInformation("ClashTray service stopped.");
            return 0;
        }

        await using ServiceCommandHost commandHost = new(userSid, loggerFactory);
        commandHost.Start();

        // Console mode must still run the full cleanup path on Ctrl+C /
        // process exit; otherwise the hosted core and TUN state leak.
        using CancellationTokenSource shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdown.Cancel();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, shutdown.Token);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
        }

        logger.LogInformation("ClashTray service stopped.");
        return 0;
    }

    internal static async Task<int> VerifyServiceAsync()
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            ServicePipeClient client = new();
            ServiceResponse response = await client.SendAsync(ServiceCommand.GetStatus, cancellationToken: timeout.Token);
            if (response.ProtocolVersion != ServiceProtocol.CurrentVersion)
            {
                return 3;
            }

            if (response.DispatchState != ServiceDispatchState.Completed)
            {
                return 4;
            }

            if (!response.Succeeded)
            {
                return 5;
            }

            if (response.Core == CoreState.Running
                && response.RuntimeBinding is not { ControllerReady: true })
            {
                return 6;
            }

            return 0;
        }
        catch (ServiceProtocolVersionMismatchException)
        {
            return 3;
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
        catch (IOException)
        {
            return 1;
        }
        catch (TimeoutException)
        {
            return 1;
        }
        catch (UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static async Task<int> StopOwnedCoreForUninstallAsync()
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(35));
            ServicePipeClient client = new();
            ServiceResponse response = await client.SendAsync(ServiceCommand.StopCore, cancellationToken: timeout.Token);
            return response is
            {
                ProtocolVersion: ServiceProtocol.CurrentVersion,
                DispatchState: ServiceDispatchState.Completed,
                Succeeded: true,
                Core: CoreState.Stopped,
                Tun: TunState.Off
            } ? 0 : 1;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException
            or OperationCanceledException or UnauthorizedAccessException or ServiceProtocolVersionMismatchException)
        {
            return 1;
        }
    }
}
