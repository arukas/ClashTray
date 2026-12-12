using ClashTray.Core;
using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using ClashTray.Presentation;

namespace ClashTray.App;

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
            Button button = (Button)((Grid)((StackPanel)card.Child).Children[0]).Children[0];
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
            Button button = (Button)((Grid)((StackPanel)((Border)groups.Children[index]).Child).Children[0]).Children[0];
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
        foreach (ListView list in VisualDescendants<ListView>(proxyPage).Where(list => list.Items.Count > 0))
        {
            AssertCurrent(list, "C");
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
