using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.App;

public partial class App
{
    internal async Task SetModeAsync(ProxyMode mode, EndpointCommandTarget? expectedTarget = null)
    {
        try
        {
            await _runtime.SetModeAsync(mode, expectedTarget);
        }
        catch (Exception exception)
        {
            ShowCommandError(exception);
        }
    }

    private void OnTrayInteraction(TrayInteraction interaction)
    {
        if (interaction == TrayInteraction.LeftClick)
        {
            _mainWindow?.TogglePanel();
        }
        else
        {
            TrayCommand command = _trayIcon?.ShowContextMenu(TrayMenu.Create(_runtime.Snapshot)) ?? TrayCommand.Separator;
            if (command != TrayCommand.Separator)
            {
                _dispatcherQueue?.TryEnqueue(() => _ = ExecuteTrayCommandAsync(command));
            }
        }
    }

    internal async Task ExecuteTrayCommandAsync(TrayCommand command)
    {
        RuntimeSnapshot current = _runtime.Snapshot;
        if (!TrayMenu.CanExecute(command, current))
        {
            if (command is TrayCommand.EnableTun or TrayCommand.DisableTun
                && current.Tun is TunState.Unavailable or TunState.Unknown or TunState.Failed)
            {
                _mainWindow?.ShowError(LocalizationService.Get("TunStateUnknown"));
            }
            return;
        }

        try
        {
            switch (command)
            {
                case TrayCommand.OpenPanel:
                    _mainWindow?.ShowPanel();
                    break;
                case TrayCommand.StartCore:
                    await _runtime.StartCoreAsync();
                    break;
                case TrayCommand.RestartCore:
                    await _runtime.RestartCoreAsync();
                    break;
                case TrayCommand.StopCore:
                    await _runtime.StopCoreAsync();
                    break;
                case TrayCommand.EnableSystemProxy:
                case TrayCommand.DisableSystemProxy:
                case TrayCommand.RestoreSystemProxy:
                    await _runtime.SetSystemProxyAsync(command == TrayCommand.EnableSystemProxy);
                    break;
                case TrayCommand.EnableTun:
                case TrayCommand.DisableTun:
                    await _runtime.SetTunAsync(command == TrayCommand.EnableTun);
                    break;
                case TrayCommand.Rule:
                    await _runtime.SetLocalModeAsync(ProxyMode.Rule);
                    break;
                case TrayCommand.Global:
                    await _runtime.SetLocalModeAsync(ProxyMode.Global);
                    break;
                case TrayCommand.Direct:
                    await _runtime.SetLocalModeAsync(ProxyMode.Direct);
                    break;
                case TrayCommand.Quit:
                    await RequestQuitEnsuringExitAsync();
                    break;
            }
        }
        catch (Exception exception)
        {
            ShowCommandError(exception);
        }
    }

    private void OnActivationRequested()
    {
        _dispatcherQueue?.TryEnqueue(() => _mainWindow?.ShowPanel());
    }

    private void ShowCommandError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Errors.Capture(exception, DesktopOperation.Command);
        string message = exception switch
        {
            OperationBusyException => LocalizationService.Get("OperationBusy"),
            ServiceCommandException { ErrorCode: ServiceErrorCode.OperationBusy }
                => LocalizationService.Get("OperationBusy"),
            ServiceCommandException { ErrorCode: ServiceErrorCode.TunConfigurationMissingAddress }
                => LocalizationService.Get("TunConfigurationMissingAddress"),
            ServiceCommandException { ErrorCode: ServiceErrorCode.TunMissingInterfaceAddress }
                => LocalizationService.Get("TunRecoveryMissingAddress"),
            ServiceCommandException { ErrorCode: ServiceErrorCode.TunStateUnknown }
                => LocalizationService.Get("TunRecoveryUnknown"),
            _ => exception.Message
        };
        _mainWindow?.ShowError(message);
    }
}
