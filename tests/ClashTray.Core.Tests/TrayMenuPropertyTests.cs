using ClashTray.App;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class TrayMenuPropertyTests
{
    private static readonly RuntimeSnapshot Stopped = new(
        new(CoreState.Stopped, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
        SystemProxyState.Off, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], null);

    [TestMethod]
    public void MenuResourceAndCommandAgreeForEveryConfirmedState()
    {
        foreach (CoreState core in Enum.GetValues<CoreState>())
        {
            foreach (SystemProxyState proxy in Enum.GetValues<SystemProxyState>())
            {
                foreach (TunState tun in Enum.GetValues<TunState>())
                {
                    RuntimeSnapshot snapshot = Stopped with { Core = Stopped.Core with { State = core }, SystemProxy = proxy, Tun = tun };
                    TrayMenuItem[] items = TrayMenu.Create(snapshot);
                    string coreVerb = core == CoreState.Running ? "RestartCore" : "StartCore";
                    string proxyVerb = proxy switch
                    {
                        SystemProxyState.On => "DisableSystemProxy",
                        SystemProxyState.RestoreRequired => "RestoreSystemProxy",
                        _ => "EnableSystemProxy"
                    };
                    string tunVerb = tun == TunState.On ? "DisableTun" : "EnableTun";
                    Check(items, coreVerb, core is CoreState.Stopped or CoreState.Running or CoreState.Missing or CoreState.Failed);
                    Check(items, proxyVerb, proxy is not (SystemProxyState.Enabling or SystemProxyState.Disabling));
                    Check(items, tunVerb, tun is not (TunState.Enabling or TunState.Disabling));
                    Assert.AreEqual(tun is TunState.Off or TunState.On,
                        TrayMenu.CanExecute(tun == TunState.On ? TrayCommand.DisableTun : TrayCommand.EnableTun, snapshot));
                }
            }
        }

        static void Check(TrayMenuItem[] items, string verb, bool enabled)
        {
            TrayMenuItem item = items.Single(item => item.ResourceKey == "Menu" + verb);
            Assert.AreEqual(verb, item.Command.ToString());
            Assert.AreEqual(enabled, item.Enabled, verb);
        }
    }

    [TestMethod]
    public void ACoreTransitionCannotTurnAnEarlierStartIntoRestartOrRestartIntoStart()
    {
        foreach (CoreState before in Enum.GetValues<CoreState>())
        {
            RuntimeSnapshot displayed = Stopped with { Core = Stopped.Core with { State = before } };
            TrayMenuItem action = TrayMenu.Create(displayed).Single(x => x.Command is TrayCommand.StartCore or TrayCommand.RestartCore);
            foreach (CoreState after in Enum.GetValues<CoreState>())
            {
                RuntimeSnapshot current = Stopped with { Core = Stopped.Core with { State = after } };
                bool expected = before == CoreState.Running ? after == CoreState.Running
                    : after is CoreState.Stopped or CoreState.Missing or CoreState.Failed;
                Assert.AreEqual(expected, TrayMenu.CanExecute(action.Command, current), $"{before} -> {after}");
            }
        }
    }
}
