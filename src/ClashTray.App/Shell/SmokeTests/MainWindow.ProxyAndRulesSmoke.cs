using ClashTray.Core;
using System.Net;
using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using ClashTray.Presentation;

namespace ClashTray.App;

internal sealed class SmokeSubscriptionHandler : HttpMessageHandler
{
    public static SmokeSubscriptionHandler Instance { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri?.AbsolutePath == "/updated" ? "proxies: []\nrules: []\n" : "proxies: []\n")
        });
    }
}

public sealed partial class MainWindow
{
    private async Task VerifyNodeScrollingAsync(string directory, RuntimeSnapshot sample)
    {
        string[] members = Enumerable.Range(1, 200).Select(i => $"香港 · {i:000}").ToArray();
        members[1] = "日本 · 超长节点名称用于检查截断与完整名称提示 · Tokyo Premium 02";
        RuntimeSnapshot crowded = sample with
        {
            ProxyNodes = members.Select((name, i) => new ProxyNode(name, "Shadowsocks", (30 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), i == 0, [])).ToArray(),
            ProxyGroups = [
                new("节点选择", "Selector", members[0], members),
                new("流媒体", "Selector", members[2], members.Take(5).ToArray()),
                new("自动选择", "URLTest", members[1], members.Take(3).ToArray())
            ]
        };
        UpdateSnapshot(crowded);
        RootGrid.UpdateLayout();
        StackPanel groups = (StackPanel)_proxyPage!.FindName("GroupsPanel");
        TextBox search = (TextBox)_proxyPage.FindName("NodeSearchBox");
        ListView[] listBeforeExpansion = VisualDescendants<ListView>(_proxyPage).ToArray();
        if (listBeforeExpansion.Any(list => list.Items.Count > 0))
        {
            throw new InvalidOperationException("Collapsed groups eagerly created node items.");
        }

        void InvokeGroup(int index)
        {
            Border card = (Border)groups.Children[index];
            Button button = (Button)card.FindName("ExpandGroup");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
        InvokeGroup(0);
        InvokeGroup(1);
        await Task.Delay(200);
        RootGrid.UpdateLayout();
        ListView[] lists = VisualDescendants<ListView>(_proxyPage).Where(list => list.Items.Count > 0).ToArray();
        if (lists.Length != 2 || lists[0].Items.Count != 200 || lists[1].Items.Count != 5)
        {
            throw new InvalidOperationException("Multiple expanded groups did not retain their nodes.");
        }

        if (lists.Any(list => ScrollViewer.GetVerticalScrollMode(list) != ScrollMode.Disabled))
        {
            throw new InvalidOperationException("Node list owns a nested scroll viewport.");
        }

        if (VisualDescendants<ScrollViewer>(_proxyPage).Any(scroll => scroll.ScrollableHeight > 1))
        {
            throw new InvalidOperationException("A nested node scrollbar has scrollable content.");
        }

        if (DashboardScrollViewer.ScrollableHeight <= 0)
        {
            throw new InvalidOperationException("Dashboard cannot scroll the expanded node content.");
        }

        foreach (string theme in new[] { "light", "dark" })
        {
            ApplyTheme(theme);
            DashboardScrollViewer.ChangeView(null, 210, null, true);
            await SaveDiagnosticFrameAsync(directory, $"expanded-{theme}");
        }
        DashboardScrollViewer.ChangeView(null, DashboardScrollViewer.ScrollableHeight, null, true);
        await Task.Delay(150);
        RootGrid.UpdateLayout();
        FrameworkElement lastCard = (FrameworkElement)groups.Children.Last();
        double bottom = lastCard.TransformToVisual(DashboardScrollViewer).TransformPoint(new Windows.Foundation.Point(0, lastCard.ActualHeight)).Y;
        if (bottom > DashboardScrollViewer.ActualHeight + 1)
        {
            throw new InvalidOperationException("Last group cannot be reached by the dashboard scrollbar.");
        }

        await SaveDiagnosticFrameAsync(directory, "last-group");

        search.Text = "香港 · 200";
        await Task.Delay(300);
        RootGrid.UpdateLayout();
        ListView[] filtered = VisualDescendants<ListView>(_proxyPage).Where(list => list.Items.Count > 0).ToArray();
        if (groups.Children.Count != 1 || filtered.Length != 1 || filtered[0].Items.Count != 1)
        {
            throw new InvalidOperationException("Node search did not isolate the last node.");
        }

        DashboardScrollViewer.ChangeView(null, 100, null, true);
        await SaveDiagnosticFrameAsync(directory, "search-result");
        search.Text = "no-such-node";
        await Task.Delay(300);
        if (((TextBlock)_proxyPage.FindName("NoResultsText")).Visibility != Visibility.Visible || groups.Children.Count != 0)
        {
            throw new InvalidOperationException("Missing search results did not show an empty state.");
        }

        search.Text = "";
        await Task.Delay(300);
        RootGrid.UpdateLayout();
        if (VisualDescendants<ListView>(_proxyPage).Count(list => list.Items.Count > 0) != 2)
        {
            throw new InvalidOperationException("Clearing search lost expansion state.");
        }

        // A metrics-only snapshot must preserve the current node controls.
        UIElement firstCard = groups.Children[0];
        UpdateSnapshot(crowded with { Core = crowded.Core with { ConnectionCount = 999 } });
        if (!ReferenceEquals(firstCard, groups.Children[0]))
        {
            throw new InvalidOperationException("Metrics update rebuilt node controls.");
        }

        ListView[] ExpandedLists() => VisualDescendants<ListView>(_proxyPage).Where(list => list.Items.Count > 0).ToArray();
        ListViewItem[] Items() => ExpandedLists().SelectMany(list => list.Items.Cast<ListViewItem>()).ToArray();
        ListViewItem[] original = Items();
        UIElement secondCard = groups.Children[1];
        StackPanel providers = (StackPanel)_proxyPage.FindName("ProvidersPanel");
        UIElement provider = providers.Children[0];
        ProxyNode[] nodes = crowded.ProxyNodes.ToArray();
        nodes[^1] = nodes[^1] with { Delay = "401" };
        PanelSnapshotContext changed = CreateLocalSmokeContext(crowded with { ProxyNodes = nodes });
        PanelSnapshotContext normal = CreateLocalSmokeContext(crowded);
        double[] milliseconds = new double[7];
        long[] allocations = new long[7];
        for (int i = -2; i < milliseconds.Length; i++)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _proxyPage.UpdateSnapshot(i % 2 == 0 ? changed : normal);
            TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            RootGrid.UpdateLayout();
            if (i >= 0)
            {
                milliseconds[i] = elapsed.TotalMilliseconds;
                allocations[i] = allocated;
            }
        }
        Array.Sort(milliseconds);
        Array.Sort(allocations);
        ListViewItem[] refreshed = Items();
        int reused = original.Zip(refreshed).Count(pair => ReferenceEquals(pair.First, pair.Second));
        if (refreshed.Length != 205 || !VisualDescendants<TextBlock>(refreshed[199]).Any(text => text.Text == "401 ms"))
        {
            throw new InvalidOperationException("A delay-only refresh did not update the last visible member.");
        }

        if (reused != 205 || !ReferenceEquals(firstCard, groups.Children[0]) || !ReferenceEquals(secondCard, groups.Children[1])
            || !ReferenceEquals(provider, providers.Children[0]))
        {
            throw new InvalidOperationException("A delay-only refresh replaced cards, node rows or providers.");
        }
        DashboardScrollViewer.ChangeView(null, 210, null, true);
        original[0].Focus(FocusState.Programmatic);
        await Task.Delay(100);
        RootGrid.UpdateLayout();
        double scrollBefore = DashboardScrollViewer.VerticalOffset;
        _proxyPage.UpdateSnapshot(normal);
        _proxyPage.UpdateSnapshot(changed);
        RootGrid.UpdateLayout();
        if (!ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot), original[0])
            || scrollBefore <= 0 || Math.Abs(DashboardScrollViewer.VerticalOffset - scrollBefore) > 1)
        {
            throw new InvalidOperationException($"Focus or scroll position changed during delay refresh ({scrollBefore} to {DashboardScrollViewer.VerticalOffset}).");
        }
        string accessibleName = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(refreshed[199]);
        if (accessibleName != LocalizationService.Format("AutomationNodeItemFormat", members[199], "401 ms", string.Empty))
        {
            throw new InvalidOperationException("The updated delay was missing from the accessible name.");
        }
        RuntimeSnapshot resized = crowded with
        {
            ProxyGroups = [crowded.ProxyGroups[0], crowded.ProxyGroups[1] with { Members = members.Take(4).ToArray() }, crowded.ProxyGroups[2]]
        };
        _proxyPage.UpdateSnapshot(CreateLocalSmokeContext(resized));
        RootGrid.UpdateLayout();
        ListView[] resizedLists = ExpandedLists();
        if (resizedLists[1].Items.Count != 4 || !ReferenceEquals(resizedLists[0].Items[199], original[199]))
        {
            throw new InvalidOperationException("A member change affected the wrong group.");
        }
        _proxyPage.UpdateSnapshot(CreateLocalSmokeContext(resized with { Providers = [resized.Providers[0] with { Count = 12 }] }));
        if (!ReferenceEquals(firstCard, groups.Children[0]) || !ReferenceEquals(secondCard, groups.Children[1])
            || ReferenceEquals(provider, providers.Children[0]))
        {
            throw new InvalidOperationException("Provider metadata did not refresh independently.");
        }

        RuntimeSnapshot reordered = resized with
        {
            ProxyGroups = [resized.ProxyGroups[1], resized.ProxyGroups[0], resized.ProxyGroups[1] with { Members = [members[2]] }]
        };
        _proxyPage.UpdateSnapshot(CreateReadOnlySmokeContext(reordered, "read-only", 1));
        RootGrid.UpdateLayout();
        ListView readOnly = (ListView)((Border)firstCard).FindName("Members");
        readOnly.SelectedIndex = 1;
        readOnly.SelectedIndex = 2;
        if (!ReferenceEquals(secondCard, groups.Children[0]) || !ReferenceEquals(firstCard, groups.Children[1])
            || ReferenceEquals(secondCard, groups.Children[2]) || readOnly.IsEnabled || readOnly.SelectedIndex != 0)
        {
            throw new InvalidOperationException("Reordering groups or rejecting a read-only selection lost confirmed state.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "node-scroll-checks.json"), JsonSerializer.Serialize(new
        {
            Nodes = 200,
            ExpandedGroups = 2,
            NestedScrollableViewports = 0,
            LastGroupReachable = true,
            SearchLastNode = true,
            NoResults = true,
            ExpansionRestored = true,
            MetricsPreserveControls = true,
            DelayRefreshReusedRows = reused,
            DelayRefreshMedianMilliseconds = milliseconds[3],
            DelayRefreshMedianManagedBytes = allocations[3],
            HighContrast = "Uses system resources; OS high-contrast mode not toggled by this test.",
            InputLimits = "Wheel, touch and physical keyboard require manual verification."
        }, DiagnosticJsonOptions));
        DashboardScrollViewer.ChangeView(null, 0, null, true);
    }

    private async Task VerifyRulesInteractionsAsync(string directory, RuntimeSnapshot sample)
    {
        RuleInfo[] rules =
        [
            new("DOMAIN", "duplicate.test", "DIRECT", 0),
            new("DOMAIN", "duplicate.test", "DIRECT", 0),
            new("DOMAIN", "needle.example.test", "Proxy", 1),
            new("IP-CIDR", "203.0.113.0/24", "DIRECT", 2)
        ];
        RuntimeSnapshot populated = sample with
        {
            Rules = rules,
            RulesSummary = new ControllerListSummary(rules.Length, false)
        };
        UpdateSnapshot(populated);
        NavigateTo(ControllerPanelPage.Rules);
        await Task.Delay(100);
        RootGrid.UpdateLayout();

        ListView list = (ListView)_rulesPage!.FindName("RulesListView");
        TextBox search = (TextBox)_rulesPage.FindName("SearchBox");
        ComboBox filter = (ComboBox)_rulesPage.FindName("FilterBox");
        if (list.Items.Count != rules.Length
            || list.Items.Cast<RuleRowViewModel>().Count(row => row.Rule.Payload == "duplicate.test") != 2)
        {
            throw new InvalidOperationException("Rules did not preserve duplicate source entries.");
        }

        RuleRowViewModel first = (RuleRowViewModel)list.Items[0];
        await WaitForSmokeConditionAsync(
            () => VisualDescendants<TextBlock>(list).Any(text => text.Text.Contains("duplicate.test", StringComparison.Ordinal)),
            "rule text rendering");
        // Capture after the ListView entrance transition has settled.
        await Task.Delay(1000);
        RootGrid.UpdateLayout();
        await SaveDiagnosticFrameAsync(directory, "rules-populated");
        TextBlock rendered = VisualDescendants<TextBlock>(list).First(text => text.Text.Contains("duplicate.test", StringComparison.Ordinal));
        ListViewItem? container = list.ContainerFromIndex(0) as ListViewItem;
        await File.WriteAllTextAsync(Path.Combine(directory, "rules-render-diagnostics.json"), JsonSerializer.Serialize(new
        {
            rendered.Text,
            TextWidth = rendered.ActualWidth,
            TextHeight = rendered.ActualHeight,
            TextOpacity = rendered.Opacity,
            TextVisibility = rendered.Visibility.ToString(),
            TextForeground = (rendered.Foreground as SolidColorBrush)?.Color.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ContainerWidth = container?.ActualWidth,
            ContainerHeight = container?.ActualHeight,
            ContainerOpacity = container?.Opacity,
            ContainerVisibility = container?.Visibility.ToString(),
            ListWidth = list.ActualWidth,
            ListHeight = list.ActualHeight,
            ListOpacity = list.Opacity,
            ListVisibility = list.Visibility.ToString()
        }, DiagnosticJsonOptions));

        search.Text = "needle";
        await WaitForSmokeConditionAsync(() => list.Items.Count == 1, "rule search");
        if (((RuleRowViewModel)list.Items[0]).Rule.Payload != "needle.example.test")
        {
            throw new InvalidOperationException("Rule search returned the wrong row.");
        }

        search.Text = string.Empty;
        await WaitForSmokeConditionAsync(() => list.Items.Count == rules.Length, "clearing rule search");
        if (!ReferenceEquals(first, list.Items[0]))
        {
            throw new InvalidOperationException("Rule filtering discarded a stable row instance.");
        }

        filter.SelectedIndex = 1;
        if (list.Items.Count != 3)
        {
            throw new InvalidOperationException("Domain rule filtering was incorrect.");
        }

        filter.SelectedIndex = 2;
        if (list.Items.Count != 1 || ((RuleRowViewModel)list.Items[0]).Rule.Type != "IP-CIDR")
        {
            throw new InvalidOperationException("IP rule filtering was incorrect.");
        }

        filter.SelectedIndex = 0;
        RuleInfo[] refreshed = rules.Select(rule => rule with { }).ToArray();
        _rulesPage.UpdateSnapshot(CreateLocalSmokeContext(populated with { Rules = refreshed }));
        if (list.Items.Count != rules.Length || !ReferenceEquals(first, list.Items[0]))
        {
            throw new InvalidOperationException("Equivalent rule data recreated a stable row.");
        }

        _rulesPage.UpdateSnapshot(CreateReadOnlySmokeContext(populated, "smoke-rules", 1));
        RuleRowViewModel previousGeneration = (RuleRowViewModel)list.Items[0];
        _rulesPage.UpdateSnapshot(CreateReadOnlySmokeContext(populated, "smoke-rules", 2));
        if (ReferenceEquals(previousGeneration, list.Items[0]))
        {
            throw new InvalidOperationException("Rule rows leaked across controller generations.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "rules-checks.json"), JsonSerializer.Serialize(new
        {
            DuplicateRowsPreserved = true,
            TypedTemplateRendered = true,
            SearchAndTypeFilters = true,
            StableRowsRetained = true,
            EquivalentDataRetained = true,
            GenerationSwitchRecreatedRows = true,
            NetworkStateChanged = false,
            TunTouched = false
        }, DiagnosticJsonOptions));
        NavigateTo(ControllerPanelPage.Proxy);
    }

    private async Task VerifySubscriptionValidationAsync(string directory)
    {
        int configurationCount = _runtime!.Snapshot.Configurations.Count;
        Task importTask = ImportSubscriptionAsync();
        await WaitForSmokeConditionAsync(() => FindOpenDialog("DialogAddSubscriptionTitle") is not null, "subscription dialog");
        ContentDialog dialog = FindOpenDialog("DialogAddSubscriptionTitle")!;
        TextBox urlBox = VisualDescendants<TextBox>(dialog).First();
        InfoBar validation = VisualDescendants<InfoBar>(dialog).Single();
        urlBox.Text = "not-a-valid-subscription-url";
        Button addButton = VisualDescendants<Button>(dialog).Single(button =>
            Equals(button.Content, LocalizationService.Get("DialogAdd")));
        IInvokeProvider addInvoker = (IInvokeProvider)new ButtonAutomationPeer(addButton).GetPattern(PatternInterface.Invoke);
        addInvoker.Invoke();
        await WaitForSmokeConditionAsync(() => validation.IsOpen, "subscription validation error");

        bool remainedOpen = FindOpenDialog("DialogAddSubscriptionTitle") is not null && !importTask.IsCompleted;
        bool correctMessage = validation.Message == LocalizationService.Get("DialogSubscriptionUrlInvalid");
        await Task.Delay(500);
        await SaveDiagnosticFrameAsync(directory, "subscription-invalid", dialog);
        if (!remainedOpen || !correctMessage)
        {
            throw new InvalidOperationException("Invalid subscription input did not keep the dialog open with localized guidance.");
        }

        Button cancelButton = VisualDescendants<Button>(dialog).Single(button =>
            Equals(button.Content, LocalizationService.Get("DialogCancel")));
        IInvokeProvider cancelInvoker = (IInvokeProvider)new ButtonAutomationPeer(cancelButton).GetPattern(PatternInterface.Invoke);
        cancelInvoker.Invoke();
        await importTask;
        bool importNotStarted = _runtime.Snapshot.Configurations.Count == configurationCount;
        if (!importNotStarted)
        {
            throw new InvalidOperationException("Invalid subscription input started an import unexpectedly.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "subscription-validation-checks.json"), JsonSerializer.Serialize(new
        {
            InvalidInputRemainedOpen = remainedOpen,
            LocalizedGuidanceVisible = correctMessage,
            CancelClosedDialog = importTask.IsCompletedSuccessfully,
            ImportNotStarted = importNotStarted,
            NetworkStateChanged = false,
            TunTouched = false
        }, DiagnosticJsonOptions));
    }

    private async Task VerifySubscriptionEditAsync(string directory)
    {
        static void Click(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        RuntimeSnapshot original = _snapshotContext!.Pages;
        NavigateTo(ControllerPanelPage.Proxy);
        Uri initial = new("https://example.invalid/initial");
        Uri updated = new("https://example.invalid/updated");
        ConfigurationProfile profile = await _runtime!.ImportSubscriptionAsync(initial, "示例订阅");
        UpdateSnapshot(_runtime.Snapshot);
        Click(ConfigButton);
        await WaitForSmokeConditionAsync(() => EditSubscriptionButton.IsLoaded && EditSubscriptionButton.IsEnabled, "configuration editor button");
        await SaveDiagnosticFrameAsync(directory, "subscription-picker", (FrameworkElement)((Flyout)ConfigButton.Flyout).Content);
        Click(RefreshSubscriptionButton);
        await WaitForSmokeConditionAsync(() => RefreshSubscriptionButton.IsEnabled
            && _runtime.Snapshot.Configurations.Single().LastRefreshed > profile.LastRefreshed
            && RefreshFeedback.Text == LocalizationService.Get("SubscriptionRefreshed"), "manual subscription refresh");
        if (_runtime.Snapshot.Configurations.Single().SubscriptionUri != initial || !EditSubscriptionButton.IsEnabled)
        { throw new InvalidOperationException("Manual refresh changed the subscription or blocked editing."); }
        Click(EditSubscriptionButton);
        const string title = "DialogEditSubscriptionTitle";
        await WaitForSmokeConditionAsync(() => FindOpenDialog(title) is not null, "subscription editor");
        ContentDialog dialog = FindOpenDialog(title)!;
        StackPanel fields = (StackPanel)dialog.Content;
        TextBox name = fields.Children.OfType<TextBox>().First();
        TextBox hours = fields.Children.OfType<TextBox>().Last();
        PasswordBox address = fields.Children.OfType<PasswordBox>().Single();
        InfoBar error = fields.Children.OfType<InfoBar>().Single();
        Button save = VisualDescendants<Button>(dialog).Single(button => Equals(button.Content, LocalizationService.Get("DialogSave")));
        if (name.Text != profile.Name || hours.Text.Length != 0 || address.Password != initial.AbsoluteUri
            || address.PasswordRevealMode != PasswordRevealMode.Hidden)
        { throw new InvalidOperationException("The editor did not show the selected subscription with its address hidden."); }
        await SaveDiagnosticFrameAsync(directory, "subscription-editor", dialog);
        name.Text = "更新后的订阅";
        address.Password = "invalid";
        Click(save);
        await WaitForSmokeConditionAsync(() => error.IsOpen && error.Message == LocalizationService.Get("DialogSubscriptionUrlInvalid"), "invalid edited URL");
        address.Password = updated.AbsoluteUri;
        hours.Text = "0";
        Click(save);
        await WaitForSmokeConditionAsync(() => error.IsOpen && error.Message == LocalizationService.Get("ErrorInvalidRefreshHours"), "invalid refresh interval");
        hours.Text = "6";
        Click(save);
        await WaitForSmokeConditionAsync(() => FindOpenDialog(title) is null, "saving subscription");
        ConfigurationProfile saved = _runtime.Snapshot.Configurations.Single();
        UpdateSnapshot(_runtime.Snapshot);
        if (saved.Id != profile.Id || saved.Name != "更新后的订阅" || saved.SubscriptionUri != updated || saved.RefreshHours != 6
            || !saved.IsActive || ConfigurationsComboBox.SelectedItem is not ConfigurationChoice { Name: "更新后的订阅" }
            || _runtime.Snapshot.SubscriptionSchedules!.Single().NextRefreshAt != saved.LastRefreshed?.AddHours(6))
        { throw new InvalidOperationException("Edited subscription, selection or next refresh time did not match."); }
        await _runtime.DeleteConfigurationAsync(saved);
        UpdateSnapshot(_runtime.Snapshot);
        if (EditSubscriptionButton.IsEnabled || RefreshSubscriptionButton.IsEnabled)
        { throw new InvalidOperationException("Missing subscription remained editable or refreshable."); }
        UpdateSnapshot(original);
    }

    private ContentDialog? FindOpenDialog(string titleKey) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot)
            .Select(popup => popup.Child as ContentDialog ?? VisualDescendants<ContentDialog>(popup.Child).FirstOrDefault())
            .FirstOrDefault(candidate => candidate is not null && Equals(candidate.Title, LocalizationService.Get(titleKey)));

    private async Task VerifyConfigurationDeletionDialogAsync(string directory)
    {
        RuntimeSnapshot original = _snapshotContext!.Pages;
        ConfigurationProfile[] profiles = Enumerable.Range(0, 512).Select(i =>
            new ConfigurationProfile($"id{i}", $"name{i}", "fixture.yaml", null, null, i == 511)).ToArray();
        RuntimeSnapshot fixture = original with { Configurations = profiles };
        UpdateSnapshot(fixture);
        object items = ConfigurationsComboBox.ItemsSource;
        UpdateSnapshot(fixture with { Core = fixture.Core with { ConnectionCount = 777 } });
        if (EditSubscriptionButton.IsEnabled) { throw new InvalidOperationException("A local configuration enabled subscription editing."); }
        if (!ReferenceEquals(items, ConfigurationsComboBox.ItemsSource) || SelectedConfigurationId != "id511" || _pendingSelections != 0)
        { throw new InvalidOperationException("A metrics update changed the configuration picker."); }
        ConfigurationProfile[] renamed = [.. profiles];
        renamed[^1] = renamed[^1] with { Name = "renamed" };
        UpdateSnapshot(fixture with { Configurations = renamed });
        if (ConfigurationsComboBox.SelectedItem is not ConfigurationChoice { Id: "id511", Name: "renamed" })
        { throw new InvalidOperationException("The renamed configuration lost its selection."); }
        UpdateSnapshot(fixture with { Configurations = profiles[..^1] });
        if (ConfigurationsComboBox.SelectedIndex != -1 || _pendingSelections != 0)
        { throw new InvalidOperationException("The deleted configuration remained selected."); }
        ConfigurationsComboBox.SelectedIndex = 0;
        UpdateSnapshot(fixture);
        ConfigurationsComboBox.SelectedIndex = 1;
        await WaitForSmokeConditionAsync(() => _pendingSelections == 0, "invalid profile selections");
        if (ConfigurationsComboBox.SelectedIndex != -1 || _runtime!.Snapshot.Configurations.Count != 0)
        { throw new InvalidOperationException("A failed selection replaced the confirmed configuration."); }
        UpdateSnapshot(original);
        int cases = 0;
        bool[] choices = [false, true];
        foreach (bool active in choices)
        {
            foreach (bool confirm in choices)
            {
                ConfigurationProfile profile = new("fixture", "delete-fixture", "fixture.yaml", null, null, active);
                Task<bool> result = ConfirmConfigurationDeletionAsync(profile);
                await WaitForSmokeConditionAsync(() => FindOpenDialog("DialogDeleteConfigTitle") is not null, "delete confirmation");
                ContentDialog dialog = FindOpenDialog("DialogDeleteConfigTitle")!;
                string text = LocalizationService.Format(active ? "DialogDeleteConfigActiveFormat" : "DialogDeleteConfigFormat", profile.Name);
                if (dialog.DefaultButton != ContentDialogButton.Close || !Equals(dialog.Content, text) || result.IsCompleted)
                {
                    throw new InvalidOperationException("The deletion prompt did not identify the profile and default to cancellation.");
                }
                string buttonText = LocalizationService.Get(confirm ? "DialogDelete" : "DialogCancel");
                Button button = VisualDescendants<Button>(dialog).Single(item => Equals(item.Content, buttonText));
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                if (await result != confirm) { throw new InvalidOperationException("Unexpected deletion consent."); }
                cases++;
            }
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "delete-confirmation-checks.json"),
            JsonSerializer.Serialize(new { Cases = cases }, DiagnosticJsonOptions));
    }

    private async Task VerifyProxyDelayDisplayAsync(string directory, RuntimeSnapshot sample)
    {
        ProxyPage proxyPage = _proxyPage!;
        RuntimeSnapshot state = sample with
        {
            ProxyGroups = [new("自动选择", "URLTest", "A", ["A", "B", "C"]),
                new("故障转移", "Fallback", "B", ["A", "B", "C"])],
            ProxyNodes = [new("A", "Direct", "42", false, []), new("B", "Direct", "0", false, []),
                new("C", "Direct", null, false, [])]
        };
        UpdateSnapshot(state);
        StackPanel groups = (StackPanel)proxyPage.FindName("GroupsPanel");
        for (int index = 0; index < 2; index++)
        {
            Button button = (Button)((Border)groups.Children[index]).FindName("ExpandGroup");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
        await Task.Delay(150);
        RootGrid.UpdateLayout();
        void AssertCurrent(ListView list, string name)
        {
            ListViewItem[] items = list.Items.OfType<ListViewItem>().ToArray();
            if ((list.SelectedItem as ListViewItem)?.Tag?.ToString() != name)
            {
                throw new InvalidOperationException("Automatic group selected row does not match core now.");
            }

            foreach (ListViewItem item in items)
            {
                bool current = item.Tag?.ToString() == name;
                if (VisualDescendants<TextBlock>(item).Any(text => text.Text == LocalizationService.Get("CurrentLabel")) != current)
                {
                    throw new InvalidOperationException("Current badge is missing or stale.");
                }

                FontIcon mark = ((Grid)item.Content).Children.OfType<FontIcon>().Single();
                if ((mark.Opacity == 1) != current)
                {
                    throw new InvalidOperationException("Current checkmark is missing or stale.");
                }
            }
        }
        ListView[] lists = VisualDescendants<ListView>(proxyPage).Where(list => list.Items.Count > 0).ToArray();
        if (lists.Length != 2)
        {
            throw new InvalidOperationException("Automatic groups did not expand.");
        }

        AssertCurrent(lists[0], "A");
        AssertCurrent(lists[1], "B");
        foreach (string expected in new[] { "42 ms", LocalizationService.Get("DelayTimeout"), LocalizationService.Get("DelayNotTested") })
        {
            if (!VisualDescendants<TextBlock>(lists[0]).Any(text => text.Text == expected))
            {
                throw new InvalidOperationException($"Latency state missing: {expected}");
            }
        }

        state = state with { ProxyGroups = state.ProxyGroups.Select(group => group with { Current = "C" }).ToArray() };
        proxyPage.UpdateSnapshot(CreateLocalSmokeContext(state));
        await Task.Delay(150);
        RootGrid.UpdateLayout();
        ListView[] updated = VisualDescendants<ListView>(proxyPage).Where(list => list.Items.Count > 0).ToArray();
        if (!updated.SequenceEqual(lists)) { throw new InvalidOperationException("Automatic selection replaced group lists."); }
        foreach (ListView list in updated)
        {
            AssertCurrent(list, "C");
            if (Microsoft.UI.Xaml.Automation.AutomationProperties.GetName((ListViewItem)list.SelectedItem)
                != LocalizationService.Format("AutomationNodeItemFormat", "C", LocalizationService.Get("DelayNotTested"), LocalizationService.Get("CurrentNodeSuffix")))
            {
                throw new InvalidOperationException("The current node's accessible name was not updated.");
            }
        }

        DashboardScrollViewer.ChangeView(null, 190, null, true);
        await SaveDiagnosticFrameAsync(directory, "proxy-delay-states");
        await File.WriteAllTextAsync(Path.Combine(directory, "proxy-delay-checks.json"), JsonSerializer.Serialize(new
        {
            UrlTestCurrentMarked = true,
            FallbackCurrentMarked = true,
            AutomaticSwitchMovesMarker = true,
            MillisecondsTimeoutAndUntestedDistinct = true
        }, DiagnosticJsonOptions));
        DashboardScrollViewer.ChangeView(null, 0, null, true);
    }
}
