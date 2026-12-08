using ClashTray.Contracts;

namespace ClashTray.App;

internal enum TrayCommand : uint
{
    Separator, OpenPanel, StartCore, RestartCore, StopCore, EnableSystemProxy, DisableSystemProxy,
    RestoreSystemProxy, EnableTun, DisableTun, Rule, Global, Direct, Quit
}

internal readonly record struct TrayMenuItem(TrayCommand Command, string ResourceKey, bool Enabled);

internal static class TrayMenu
{
    internal static TrayMenuItem[] Create(RuntimeSnapshot snapshot)
    {
        TrayMenuItem Item(TrayCommand command, string key) => new(command, key, CanExecute(command, snapshot));
        return
        [
            Item(TrayCommand.OpenPanel, "MenuOpenPanel"),
            snapshot.Core.State == CoreState.Running ? Item(TrayCommand.RestartCore, "MenuRestartCore") : Item(TrayCommand.StartCore, "MenuStartCore"),
            Item(TrayCommand.StopCore, "MenuStopCore"),
            Item(TrayCommand.Separator, ""),
            snapshot.SystemProxy switch
            {
                SystemProxyState.On => Item(TrayCommand.DisableSystemProxy, "MenuDisableSystemProxy"),
                SystemProxyState.RestoreRequired => Item(TrayCommand.RestoreSystemProxy, "MenuRestoreSystemProxy"),
                _ => Item(TrayCommand.EnableSystemProxy, "MenuEnableSystemProxy")
            },
            // Selecting TUN in an unconfirmed state opens the explanation without changing it.
            snapshot.Tun == TunState.On ? Item(TrayCommand.DisableTun, "MenuDisableTun")
                : new(TrayCommand.EnableTun, "MenuEnableTun", snapshot.Tun is not (TunState.Enabling or TunState.Disabling)),
            Item(TrayCommand.Separator, ""),
            Item(TrayCommand.Rule, "MenuModeRule"),
            Item(TrayCommand.Global, "MenuModeGlobal"),
            Item(TrayCommand.Direct, "MenuModeDirect"),
            Item(TrayCommand.Separator, ""),
            Item(TrayCommand.Quit, "MenuQuit")
        ];
    }

    internal static bool CanExecute(TrayCommand command, RuntimeSnapshot current) => command switch
    {
        TrayCommand.StartCore => current.Core.State is CoreState.Stopped or CoreState.Missing or CoreState.Failed,
        TrayCommand.RestartCore => current.Core.State == CoreState.Running,
        TrayCommand.EnableSystemProxy or TrayCommand.DisableSystemProxy or TrayCommand.RestoreSystemProxy =>
            current.SystemProxy is not (SystemProxyState.Enabling or SystemProxyState.Disabling),
        TrayCommand.EnableTun or TrayCommand.DisableTun => current.Tun is TunState.Off or TunState.On,
        TrayCommand.OpenPanel or TrayCommand.StopCore or TrayCommand.Rule or TrayCommand.Global
            or TrayCommand.Direct or TrayCommand.Quit => true,
        _ => false
    };
}
