using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;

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
