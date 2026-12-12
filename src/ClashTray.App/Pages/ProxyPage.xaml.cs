using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ClashTray.App;

public sealed partial class ProxyPage : UserControl
{
    private sealed class GroupCard(Border view, ProxyGroup group)
    {
        internal Border View { get; } = view;
        internal Button Expand { get; } = (Button)view.FindName("ExpandGroup");
        internal Button Test { get; } = (Button)view.FindName("TestGroup");
        internal ListView List { get; } = (ListView)view.FindName("Members");
        internal ProxyGroup Group { get; set; } = group;
        internal IReadOnlyList<string> Members { get; set; } = [];
        internal bool Expanded { get; set; }
        internal bool Updating { get; set; }
    }

    private readonly ClashTrayRuntime _runtime;
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly HashSet<(EndpointCommandTarget Target, string Group)> _testingGroups = [];
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private Dictionary<(string Name, int Occurrence), GroupCard> _cards = [];
    private Dictionary<string, string?> _delays = new(StringComparer.Ordinal);
    private RuntimeSnapshot? _snapshot;
    private bool _controllerWritable;
    private EndpointCapability _controllerCapabilities;
    private EndpointCommandTarget? _expectedCommandTarget;
    private string _query = string.Empty;

    public ProxyPage(ClashTrayRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        InitializeComponent();
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            if (_snapshot is not null) { RenderGroups(_snapshot); }
        };
        Unloaded += (_, _) => _searchTimer.Stop();
        Loaded += (_, _) =>
        {
            if (_snapshot is not null && _query != NodeSearchBox.Text.Trim()) { RenderGroups(_snapshot); }
        };
    }

    internal void UpdateSnapshot(PanelSnapshotContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        RuntimeSnapshot? previous = _snapshot;
        RuntimeSnapshot snapshot = context.Pages;
        bool targetChanged = _expectedCommandTarget != context.CommandTarget;
        bool interactivityChanged = targetChanged || _controllerWritable != context.ControllerWritable
            || _controllerCapabilities != context.ControllerCapabilities;
        if (targetChanged) { DelayText.Text = string.Empty; }
        _controllerWritable = context.ControllerWritable;
        _controllerCapabilities = context.ControllerCapabilities;
        _expectedCommandTarget = context.CommandTarget;
        _snapshot = snapshot;
        bool stateChanged = previous?.Core.State != snapshot.Core.State;
        if (!interactivityChanged && !stateChanged && SnapshotDataComparer.HasSameProxyData(previous, snapshot)) { return; }
        if (stateChanged)
        {
            EmptyTitle.Text = snapshot.Core.State == CoreState.Running
                ? LocalizationService.Get("ProxyEmptyTitleRunning") : LocalizationService.Get("ProxyEmptyTitleStopped");
        }
        if (interactivityChanged || stateChanged || !ReferenceEquals(previous?.ProxyGroups, snapshot.ProxyGroups)
            || !ReferenceEquals(previous?.ProxyNodes, snapshot.ProxyNodes))
        {
            _expanded.IntersectWith(snapshot.ProxyGroups.Select(group => group.Name));
            RenderGroups(snapshot, interactivityChanged || stateChanged);
        }
        if (interactivityChanged || !ReferenceEquals(previous?.Providers, snapshot.Providers)) { RenderProviders(snapshot); }
    }

    private void RenderGroups(RuntimeSnapshot snapshot, bool actionsChanged = false)
    {
        string query = NodeSearchBox.Text.Trim();
        bool searching = query.Length > 0;
        bool queryChanged = _query != query;
        _query = query;
        Dictionary<string, string?> previousDelays = _delays;
        _delays = new(snapshot.ProxyNodes.Count + snapshot.ProxyGroups.Count, StringComparer.Ordinal);
        foreach (ProxyNode node in snapshot.ProxyNodes) { _delays.TryAdd(node.Name, node.Delay); }
        foreach (ProxyGroup group in snapshot.ProxyGroups) { _delays[group.Name] = group.Delay; }

        Dictionary<(string Name, int Occurrence), GroupCard> next = [];
        Dictionary<string, int> occurrences = new(StringComparer.Ordinal);
        foreach (ProxyGroup group in snapshot.ProxyGroups)
        {
            int occurrence = occurrences.GetValueOrDefault(group.Name);
            occurrences[group.Name] = occurrence + 1;
            IReadOnlyList<string> members = group.Members;
            if (searching && !group.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                members = members.Where(member => member.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (members.Count == 0) { continue; }
            }

            (string, int) key = (group.Name, occurrence);
            bool created = !_cards.Remove(key, out GroupCard? card);
            card ??= CreateCard(group);
            next.Add(key, card);
            ProxyGroup prior = card.Group;
            bool membersChanged = !ReferenceEquals(card.Members, members) && !card.Members.SequenceEqual(members);
            card.Group = group;
            card.Members = members;
            if (created || queryChanged) { card.Expanded = searching || _expanded.Contains(group.Name); }
            if (created || queryChanged || actionsChanged || membersChanged || prior.Current != group.Current || prior.Members.Count != group.Members.Count)
            {
                UpdateHeader(card);
            }
            else if (group.Current is { } current && previousDelays.GetValueOrDefault(current) != _delays.GetValueOrDefault(current))
            {
                ((TextBlock)card.View.FindName("GroupDelay")).Text = FormatDelay(_delays.GetValueOrDefault(current));
            }
            if (card.Expanded) { UpdateRows(card, membersChanged ? null : previousDelays, prior.Current); }
            else if (queryChanged) { card.List.Items.Clear(); }
        }

        foreach (GroupCard removed in _cards.Values) { GroupsPanel.Children.Remove(removed.View); }
        _cards = next;
        int index = 0;
        foreach (GroupCard card in next.Values)
        {
            if (index == GroupsPanel.Children.Count) { GroupsPanel.Children.Add(card.View); }
            else if (!ReferenceEquals(GroupsPanel.Children[index], card.View))
            {
                GroupsPanel.Children.Remove(card.View);
                GroupsPanel.Children.Insert(index, card.View);
            }
            index++;
        }
        int total = snapshot.ProxyGroups.Count;
        EmptyState.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
        NodeSearchBox.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;
        NodeCountText.Text = searching ? LocalizationService.Format("GroupCountSearchFormat", next.Count, total)
            : LocalizationService.Format("GroupCountFormat", total);
        NoResultsText.Visibility = searching && next.Count == 0 && total > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private GroupCard CreateCard(ProxyGroup group)
    {
        GroupCard card = new((Border)((DataTemplate)Resources["GroupTemplate"]).LoadContent(), group);
        string name = group.Name;
        ((TextBlock)card.View.FindName("GroupName")).Text = name;
        AutomationProperties.SetName(card.Test, LocalizationService.Format("AutomationTestGroupFormat", name));
        AutomationProperties.SetName(card.List, LocalizationService.Format("AutomationNodeListFormat", name));
        card.Test.Click += async (_, _) => await TestGroupAsync(name, card.Test, target => _runtime.TestProxyGroupDelayAsync(name, target));
        card.Expand.Click += (_, _) =>
        {
            card.Expanded = !card.Expanded;
            if (_query.Length == 0)
            {
                if (card.Expanded) { _expanded.Add(name); } else { _expanded.Remove(name); }
            }
            UpdateHeader(card);
            if (card.Expanded) { UpdateRows(card, null, null); }
            else { card.List.Items.Clear(); }
        };
        card.List.SelectionChanged += async (_, _) => await SelectMemberAsync(card);
        return card;
    }

    private void UpdateHeader(GroupCard card)
    {
        ProxyGroup group = card.Group;
        string current = group.Current ?? LocalizationService.Get("GroupNotSelected");
        ((TextBlock)card.View.FindName("CurrentNode")).Text = current;
        ((TextBlock)card.View.FindName("GroupDelay")).Text = FormatDelay(_delays.GetValueOrDefault(group.Current ?? string.Empty));
        ((FontIcon)card.View.FindName("Chevron")).Glyph = card.Expanded ? "\uE70E" : "\uE70D";
        ((StackPanel)card.View.FindName("GroupBody")).Visibility = card.Expanded ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)card.View.FindName("MemberCount")).Text = _query.Length > 0
            ? LocalizationService.Format("NodeCountSearchFormat", card.Members.Count, group.Members.Count)
            : LocalizationService.Format("NodeCountFormat", group.Members.Count);
        AutomationProperties.SetName(card.Expand, LocalizationService.Format("AutomationGroupHeaderFormat",
            LocalizationService.Get(card.Expanded ? "CollapseVerb" : "ExpandVerb"), group.Name, group.Current ?? string.Empty));
        ToolTipService.SetToolTip(card.Expand, LocalizationService.Format("ToolTipGroupHeaderFormat", group.Name, current));
        ToolTipService.SetToolTip(card.Test, GetActionTooltip("ToolTipTestGroup", EndpointCapability.TestDelay));
        card.Test.IsEnabled = CanTest(group);
        card.List.IsEnabled = HasCapability(EndpointCapability.SwitchProxy);
    }

    private void UpdateRows(GroupCard card, Dictionary<string, string?>? previousDelays, string? previousCurrent)
    {
        ListView list = card.List;
        bool rebuild = previousDelays is null || list.Items.Count != card.Members.Count;
        card.Updating = true;
        try
        {
            if (rebuild) { list.Items.Clear(); }
            int selectedIndex = -1;
            for (int i = 0; i < card.Members.Count; i++)
            {
                string name = card.Members[i];
                bool selected = name == card.Group.Current;
                if (selected && selectedIndex < 0) { selectedIndex = i; }
                string? delay = _delays.GetValueOrDefault(name);
                if (!rebuild && (previousCurrent == name) == selected && previousDelays!.GetValueOrDefault(name) == delay) { continue; }
                ListViewItem item = rebuild ? (ListViewItem)((DataTemplate)Resources["MemberTemplate"]).LoadContent() : (ListViewItem)list.Items[i];
                if (rebuild)
                {
                    item.Tag = name;
                    ToolTipService.SetToolTip(item, name);
                    ((TextBlock)item.FindName("MemberName")).Text = name;
                }
                ((FontIcon)item.FindName("SelectedMark")).Opacity = selected ? 1 : 0;
                ((TextBlock)item.FindName("MemberName")).FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
                TextBlock badge = (TextBlock)item.FindName("Badge");
                badge.Text = selected ? LocalizationService.Get("CurrentLabel") : string.Empty;
                badge.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                string detail = FormatDelay(delay);
                ((TextBlock)item.FindName("MemberDelay")).Text = detail;
                AutomationProperties.SetName(item, LocalizationService.Format("AutomationNodeItemFormat", name, detail,
                    selected ? LocalizationService.Get("CurrentNodeSuffix") : string.Empty));
                if (rebuild) { list.Items.Add(item); }
            }
            if (list.SelectedIndex != selectedIndex) { list.SelectedIndex = selectedIndex; }
        }
        finally { card.Updating = false; }
    }

    private async Task SelectMemberAsync(GroupCard card)
    {
        if (card.Updating || card.List.SelectedItem is not ListViewItem { Tag: string name } || name == card.Group.Current
            || _expectedCommandTarget is not { } target) { return; }
        if (HasCapability(EndpointCapability.SwitchProxy))
        {
            try
            {
                await _runtime.SelectProxyAsync(card.Group.Name, name, target);
                return;
            }
            catch (Exception exception)
            {
                if (_expectedCommandTarget != target || (card.List.SelectedItem as ListViewItem)?.Tag as string != name) { return; }
                DelayText.Text = ErrorSanitizer.Sanitize(exception);
            }
        }
        card.List.SelectedItem = card.List.Items.OfType<ListViewItem>().FirstOrDefault(item => (string?)item.Tag == card.Group.Current);
    }

    private bool CanTest(ProxyGroup group) => HasCapability(EndpointCapability.TestDelay)
        && _snapshot?.Core.State == CoreState.Running && group.Members.Count > 0
        && _expectedCommandTarget is { } target && !_testingGroups.Contains((target, group.Name));

    internal async Task TestGroupAsync(string name, Button button,
        Func<EndpointCommandTarget, Task<IReadOnlyDictionary<string, int?>>> request)
    {
        if (_expectedCommandTarget is not { } target || !HasCapability(EndpointCapability.TestDelay)
            || !_testingGroups.Add((target, name))) { return; }
        button.IsEnabled = false;
        DelayText.Text = LocalizationService.Format("TestingGroupFormat", name);
        try
        {
            IReadOnlyDictionary<string, int?> results = await request(target);
            if (_expectedCommandTarget != target) { return; }
            int available = results.Count(result => result.Value > 0);
            DelayText.Text = LocalizationService.Format("TestCompleteFormat", name, available, results.Count - available);
        }
        catch (Exception exception)
        {
            if (_expectedCommandTarget == target)
            {
                DelayText.Text = LocalizationService.Format("TestFailedFormat", name, ErrorSanitizer.Sanitize(exception));
            }
        }
        finally
        {
            _testingGroups.Remove((target, name));
            if (_expectedCommandTarget == target)
            {
                foreach (GroupCard card in _cards.Values)
                {
                    if (card.Group.Name == name) { card.Test.IsEnabled = CanTest(card.Group); }
                }
            }
        }
    }

    private void RenderProviders(RuntimeSnapshot snapshot)
    {
        ProvidersPanel.Children.Clear();
        ProviderSection.Visibility = snapshot.Providers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ProviderTitle.Text = LocalizationService.Format("ProviderSectionTitleFormat", snapshot.Providers.Count);
        foreach (ProviderStatus provider in snapshot.Providers)
        {
            Grid row = (Grid)((DataTemplate)Resources["ProviderTemplate"]).LoadContent();
            ((TextBlock)row.FindName("ProviderName")).Text = provider.Name;
            ((TextBlock)row.FindName("ProviderDetail")).Text = provider.Error ?? LocalizationService.Format("ProviderItemFormat",
                provider.Count, provider.UpdatedAt?.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty);
            Button refresh = (Button)row.FindName("RefreshProvider");
            refresh.IsEnabled = HasCapability(EndpointCapability.RefreshProvider);
            ToolTipService.SetToolTip(refresh, GetActionTooltip("ToolTipRefreshProviderFormat", EndpointCapability.RefreshProvider, provider.Name));
            AutomationProperties.SetName(refresh, LocalizationService.Format("AutomationRefreshProviderFormat", provider.Name));
            refresh.Click += async (_, _) =>
            {
                if (!HasCapability(EndpointCapability.RefreshProvider) || _expectedCommandTarget is not { } target) { return; }
                refresh.IsEnabled = false;
                try { await _runtime.RefreshProviderAsync(provider.Name, false, expectedTarget: target); }
                catch (Exception exception)
                {
                    if (target == _expectedCommandTarget) { DelayText.Text = ErrorSanitizer.Sanitize(exception); }
                }
                finally { refresh.IsEnabled = HasCapability(EndpointCapability.RefreshProvider); }
            };
            ProvidersPanel.Children.Add(row);
        }
    }

    private static string FormatDelay(string? delay) =>
        string.IsNullOrWhiteSpace(delay) || delay == "—" ? LocalizationService.Get("DelayNotTested") :
        int.TryParse(delay, out int value) ? value > 0 ? $"{value} ms" : LocalizationService.Get("DelayTimeout") : delay;

    private bool HasCapability(EndpointCapability capability) =>
        EndpointCapabilityPolicy.Allows(_controllerWritable, _controllerCapabilities, capability);

    private string GetActionTooltip(string resourceKey, EndpointCapability capability, params object[] arguments)
    {
        if (!_controllerWritable) { return LocalizationService.Get("RemoteControllerReadOnly"); }
        if ((_controllerCapabilities & capability) != capability) { return LocalizationService.Get("RemoteControllerCapabilityUnavailable"); }
        return arguments.Length == 0 ? LocalizationService.Get(resourceKey) : LocalizationService.Format(resourceKey, arguments);
    }

    private void NodeSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ToggleProviders_Click(object sender, RoutedEventArgs e) =>
        ProvidersPanel.Visibility = ProvidersPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
}
