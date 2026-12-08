using System.Globalization;
using ClashTray.App;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SettingsPresentationTests
{
    [TestMethod]
    public void SubmittedDraftKeepsLaterEditsAndMergesUneditedSavedFields()
    {
        SettingsDraftController controller = new();
        AppSettings original = new() { Language = "zh-CN", Theme = "system" };
        controller.Edit.Load(original);
        Capture(controller.Edit, original with { Language = "en-US" });
        Assert.IsTrue(controller.TryPrepareSave(original, CultureInfo.InvariantCulture, out SettingsDraftSubmission? submission, out _));
        Assert.IsTrue(submission!.LanguageChanged);

        Capture(controller.Edit, original with { Language = "en-US", Theme = "dark" });
        controller.AcceptSaved(original with { Language = "en-US", AllowLan = true }, submission);

        Assert.AreEqual("dark", controller.Edit.Values.Theme);
        Assert.AreEqual("en-US", controller.Edit.Values.Language);
        Assert.IsTrue(controller.Edit.Values.AllowLan);
        Assert.IsTrue(controller.Edit.IsModified);
    }

    [TestMethod]
    public void InvalidFocusedNumberTextCannotCreateASubmission()
    {
        SettingsDraftController controller = new();
        controller.Edit.Load(new());
        Dictionary<SettingsNumberField, SettingsNumberInput> numbers = controller.Edit.Numbers
            .ToDictionary(pair => pair.Key, pair => pair.Value.Input);
        numbers[SettingsNumberField.MixedPort] = new(7890, "unfinished", HasUncommittedText: true);
        controller.Edit.Capture(controller.Edit.Values, numbers);
        Assert.IsFalse(controller.TryPrepareSave(new(), CultureInfo.InvariantCulture, out SettingsDraftSubmission? submission, out SettingsEditValidationError? error));
        Assert.IsNull(submission);
        Assert.AreEqual(SettingsNumberField.MixedPort, error!.Field);
    }

    [TestMethod]
    public void NetworkPresentationUsesConfirmedStateAndRestrictsUnavailableActions()
    {
        RuntimeSnapshot snapshot = new(new(CoreState.Running, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
            SystemProxyState.Enabling, TunState.Unknown, SubscriptionState.Idle,
            [], [], [], [], [], [], [], [], null);
        SettingsNetworkPresentation pending = SettingsNetworkPresentation.Create(snapshot, false, false, true, true);
        Assert.IsFalse(pending.SystemProxy.IsOn);
        Assert.IsFalse(pending.SystemProxy.IsEnabled);
        Assert.AreEqual("SwitchStateEnabling", pending.SystemProxy.StateKey);
        Assert.IsFalse(pending.Tun.IsOn);
        Assert.IsFalse(pending.Tun.IsEnabled);

        SettingsNetworkPresentation remote = SettingsNetworkPresentation.Create(
            snapshot with { SystemProxy = SystemProxyState.On, Tun = TunState.On }, false, false, false, false);
        Assert.IsTrue(remote.SystemProxy.IsOn);
        Assert.IsTrue(remote.Tun.IsOn);
        Assert.IsFalse(remote.SystemProxy.IsEnabled);
        Assert.IsFalse(remote.Tun.IsEnabled);
        Assert.IsFalse(remote.CanStartWithAvailableControllerPort);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void RecoveryStateDoesNotOfferEnableThroughTheSettingsSwitch(bool busy, bool writable)
    {
        foreach (CoreState core in Enum.GetValues<CoreState>())
        {
            RuntimeSnapshot snapshot = new(new(core, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
                SystemProxyState.RestoreRequired, TunState.Off, SubscriptionState.Idle,
                [], [], [], [], [], [], [], [], null);
            SettingsNetworkPresentation result = SettingsNetworkPresentation.Create(snapshot, false, busy, writable, writable);
            Assert.IsFalse(result.SystemProxy.IsEnabled, $"{core}/{busy}/{writable}");
            Assert.AreEqual(writable, result.ShowSystemProxyRestore);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReturningToTheOriginalSettingWhileSavingSurvivesEverySnapshotOrder(bool initialValue)
    {
        for (int snapshots = 0; snapshots < 8; snapshots++)
        {
            AppSettings initial = new() { StartWithWindows = initialValue };
            SettingsDraftController controller = new();
            controller.Edit.Load(initial);
            Capture(controller.Edit, initial with { StartWithWindows = !initialValue });
            Assert.IsTrue(controller.TryPrepareSave(initial, CultureInfo.InvariantCulture, out SettingsDraftSubmission? save, out _));
            AppSettings saved = save!.Patch.Apply(initial);
            Capture(controller.Edit, initial);
            for (int i = 0; i < 3; i++)
            {
                controller.Edit.MergeExternal((snapshots & (1 << i)) == 0 ? initial : saved);
                Assert.AreEqual(initialValue, controller.Edit.Values.StartWithWindows, $"snapshots={snapshots}, i={i}");
                Capture(controller.Edit, controller.Edit.Values);
            }
            controller.AcceptSaved(saved, save);
            Assert.AreEqual(initialValue, controller.Edit.Values.StartWithWindows);
            Assert.IsTrue(controller.Edit.IsModified);
        }
    }

    [TestMethod]
    [DataRow(SettingsNumberField.HttpPort)]
    [DataRow(SettingsNumberField.SocksPort)]
    [DataRow(SettingsNumberField.MixedPort)]
    [DataRow(SettingsNumberField.ControllerPort)]
    [DataRow(SettingsNumberField.SubscriptionRefreshHours)]
    public void RevertingASubmittedNumberDuringSaveSurvivesTheCommittedSnapshot(SettingsNumberField field)
    {
        SettingsDraftController controller = new();
        AppSettings initial = new();
        controller.Edit.Load(initial);
        Dictionary<SettingsNumberField, SettingsNumberInput> controls = controller.Edit.Numbers.ToDictionary(p => p.Key, p => p.Value.Input);
        SettingsNumberInput original = controls[field];
        controls[field] = new(original.Value + 10, (original.Value + 10).ToString(CultureInfo.InvariantCulture));
        controller.Edit.Capture(initial, controls);
        Assert.IsTrue(controller.TryPrepareSave(initial, CultureInfo.InvariantCulture, out SettingsDraftSubmission? save, out _));
        controls[field] = original;
        controller.Edit.Capture(initial, controls);
        AppSettings saved = save!.Patch.Apply(initial);
        controller.Edit.MergeExternal(saved);
        controller.AcceptSaved(saved, save);
        Assert.AreEqual(original, controller.Edit.Numbers[field].Input);
        Assert.IsTrue(controller.Edit.IsModified);
    }

    [TestMethod]
    public void LiveChangesToUntouchedFieldsDoNotBecomeNewEditsOnAcknowledgement()
    {
        AppSettings initial = new();
        SettingsDraftController controller = new();
        controller.Edit.Load(initial);
        Capture(controller.Edit, initial with { StartCoreAutomatically = true });
        Assert.IsTrue(controller.TryPrepareSave(initial, CultureInfo.InvariantCulture, out SettingsDraftSubmission? save, out _));
        AppSettings saved = save!.Patch.Apply(initial);
        controller.Edit.MergeExternal(saved with { Theme = "dark", HttpPort = 8001 });
        Assert.AreEqual("dark", controller.Edit.Values.Theme);
        Assert.AreEqual(8001d, controller.Edit.Numbers[SettingsNumberField.HttpPort].Input.Value);
        Capture(controller.Edit, controller.Edit.Values);
        AppSettings newest = saved with { Theme = "light", HttpPort = 8002 };
        controller.AcceptSaved(newest, save);
        Assert.AreEqual("light", controller.Edit.Values.Theme);
        Assert.AreEqual(8002d, controller.Edit.Numbers[SettingsNumberField.HttpPort].Input.Value);
        Assert.IsFalse(controller.Edit.IsModified);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ATransientMatchingSnapshotDoesNotAcknowledgeUnsubmittedEdits(bool successfulSave)
    {
        AppSettings initial = new();
        SettingsDraftController controller = new();
        controller.Edit.Load(initial);
        Capture(controller.Edit, initial with { StartCoreAutomatically = true });
        Assert.IsTrue(controller.TryPrepareSave(initial, CultureInfo.InvariantCulture, out SettingsDraftSubmission? save, out _));
        AppSettings submitted = save!.Patch.Apply(initial);
        Dictionary<SettingsNumberField, SettingsNumberInput> controls = controller.Edit.Numbers.ToDictionary(p => p.Key, p => p.Value.Input);
        controls[SettingsNumberField.HttpPort] = new(8001, "8001");
        controller.Edit.Capture(submitted with { Theme = "dark" }, controls);
        controller.Edit.MergeExternal(submitted with { Theme = "dark", HttpPort = 8001 });
        Capture(controller.Edit, controller.Edit.Values);
        AppSettings latest = (successfulSave ? submitted : initial) with { Theme = "light", HttpPort = 8002 };
        controller.Edit.MergeExternal(latest);
        if (successfulSave) { controller.AcceptSaved(latest, save); }
        else { controller.Edit.RejectSave(latest, save.Checkpoint); }
        Assert.AreEqual("dark", controller.Edit.Values.Theme);
        Assert.AreEqual(8001d, controller.Edit.Numbers[SettingsNumberField.HttpPort].Input.Value);
        Assert.IsTrue(controller.Edit.Values.StartCoreAutomatically);
    }

    [TestMethod]
    public void AnEarlierSaveFinishingAgainCannotReplaceANewerAcknowledgement()
    {
        AppSettings initial = new();
        SettingsDraftController controller = new();
        controller.Edit.Load(initial);
        Capture(controller.Edit, initial with { Theme = "dark" });
        Assert.IsTrue(controller.TryPrepareSave(initial, CultureInfo.InvariantCulture, out SettingsDraftSubmission? first, out _));
        AppSettings firstResult = first!.Patch.Apply(initial);
        Capture(controller.Edit, firstResult with { Theme = "light" });
        Assert.IsTrue(controller.TryPrepareSave(firstResult, CultureInfo.InvariantCulture, out SettingsDraftSubmission? next, out _));
        AppSettings newest = next!.Patch.Apply(firstResult) with { HttpPort = 8123 };
        controller.AcceptSaved(newest, next);
        controller.AcceptSaved(firstResult, first);
        Assert.AreEqual("light", controller.Edit.Values.Theme);
        Assert.AreEqual(8123d, controller.Edit.Numbers[SettingsNumberField.HttpPort].Input.Value);
        Assert.IsFalse(controller.Edit.IsModified);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EverySubsetOfSubsequentSettingsEditsSurvivesSaveCompletion(bool success)
    {
        const int combinations = 1 << 12;
        AppSettings original = new();
        AppSettings submitted = SelectFields(combinations - 1);
        for (int mask = 0; mask < combinations; mask++)
        {
            SettingsDraftController controller = new();
            controller.Edit.Load(original);
            Capture(controller.Edit, submitted);
            Assert.IsTrue(controller.TryPrepareSave(original, CultureInfo.InvariantCulture, out SettingsDraftSubmission? save, out _));
            AppSettings local = SelectFields(mask);
            Capture(controller.Edit, local);
            controller.Edit.MergeExternal(SelectFields((combinations - 1) ^ mask));
            Capture(controller.Edit, controller.Edit.Values);
            AppSettings latest = (success ? submitted : original) with
            {
                ActiveConfigurationId = "new-profile", SystemProxyEnabled = true, TunEnabled = true, NakhimovUnlocked = true
            };
            if (success) { controller.AcceptSaved(latest, save!); }
            else { controller.Edit.RejectSave(latest, save!.Checkpoint); }
            AppSettings expected = local with
            {
                ActiveConfigurationId = "new-profile", SystemProxyEnabled = true, TunEnabled = true, NakhimovUnlocked = true
            };
            Assert.AreEqual(expected, controller.Edit.Values, $"mask={mask}");
            Assert.IsTrue(controller.Edit.TryCreatePatch(latest, CultureInfo.InvariantCulture, out AppSettingsPatch patch, out _));
            Assert.AreEqual(expected, patch.Apply(latest), $"next save, mask={mask}");
        }

        AppSettings SelectFields(int mask) => original with
        {
            StartWithWindows = (mask & 1) != 0,
            StartCoreAutomatically = (mask & 2) != 0,
            AllowLan = (mask & 4) != 0,
            Ipv6 = (mask & 8) != 0,
            TcpConcurrent = (mask & 16) != 0,
            DisconnectConnectionsAfterProxySwitch = (mask & 32) != 0,
            Theme = (mask & 64) != 0 ? "dark" : original.Theme,
            LogLevel = (mask & 128) != 0 ? "warning" : original.LogLevel,
            Language = (mask & 256) != 0 ? "en-US" : original.Language,
            TunStack = (mask & 512) != 0 ? "gvisor" : original.TunStack,
            BypassList = (mask & 1024) != 0 ? "localhost" : original.BypassList,
            ControllerPortConflictPolicy = (mask & 2048) != 0 ? ControllerPortConflictPolicy.Fixed : original.ControllerPortConflictPolicy
        };
    }

    private static void Capture(SettingsEditModel edit, AppSettings values) =>
        edit.Capture(values, edit.Numbers.ToDictionary(pair => pair.Key, pair => pair.Value.Input));
}
