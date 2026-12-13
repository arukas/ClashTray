using ClashTray.Core;
using ClashTray.Contracts;
using Microsoft.UI.Xaml.Controls;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task<object> VerifyConnectionsInteractionsAsync(string directory, RuntimeSnapshot sample, DateTimeOffset now)
    {
        const int connectionCount = 400;
        ConnectionInfo[] connections = Enumerable.Range(0, connectionCount)
            .Select(index => new ConnectionInfo(
                $"conn-{index:000}",
                "tcp",
                $"10.0.0.2:{10000 + index}",
                index == 42 ? "needle-connection.example.test:443" : $"host-{index:000}.example.test:443",
                "MATCH",
                $"chain-{index:000}",
                (index * 3L) + 1,
                (connectionCount - index) * 2L,
                now.AddMinutes(index),
                $"payload-{index:000}"))
            .ToArray();

        NavigateTo(ControllerPanelPage.Connections);
        System.Diagnostics.Stopwatch connectionUpdate = System.Diagnostics.Stopwatch.StartNew();
        _connectionsPage!.UpdateSnapshot(
            CreateReadOnlySmokeContext(sample with { Connections = connections }, "smoke-controller", 1));
        connectionUpdate.Stop();
        RootGrid.UpdateLayout();
        ListView connectionList = (ListView)_connectionsPage.FindName("ConnectionsListView");
        TextBox connectionSearch = (TextBox)_connectionsPage.FindName("SearchBox");
        ComboBox connectionSort = (ComboBox)_connectionsPage.FindName("SortBox");
        TextBlock connectionDetails = (TextBlock)_connectionsPage.FindName("DetailsText");
        Button closeSelected = (Button)_connectionsPage.FindName("CloseSelectedButton");
        Button closeAll = (Button)_connectionsPage.FindName("CloseAllButton");
        if (connectionList.Items.Count != connectionCount
            || (connectionList.Items[0] as ConnectionRowViewModel)?.Id != "conn-399")
        {
            throw new InvalidOperationException("Connections newest ordering did not show the latest connection first.");
        }

        ConnectionRowViewModel selectedConnection = connectionList.Items
            .Cast<ConnectionRowViewModel>()
            .Single(row => row.Id == "conn-042");
        connectionList.SelectedItem = selectedConnection;
        if (!connectionDetails.Text.Contains("chain-042", StringComparison.Ordinal)
            || closeSelected.IsEnabled
            || closeAll.IsEnabled)
        {
            throw new InvalidOperationException("Connection selection details or read-only action state was incorrect.");
        }

        System.Diagnostics.Stopwatch connectionSortFilter = System.Diagnostics.Stopwatch.StartNew();
        connectionSort.SelectedIndex = 1;
        if ((connectionList.Items[0] as ConnectionRowViewModel)?.Id != "conn-399"
            || !ReferenceEquals(connectionList.SelectedItem, selectedConnection))
        {
            throw new InvalidOperationException("Upload sorting lost the selected connection.");
        }

        connectionSort.SelectedIndex = 2;
        if ((connectionList.Items[0] as ConnectionRowViewModel)?.Id != "conn-000"
            || !ReferenceEquals(connectionList.SelectedItem, selectedConnection))
        {
            throw new InvalidOperationException("Download sorting lost the selected connection.");
        }

        connectionSearch.Text = "needle-connection";
        await WaitForSmokeConditionAsync(() => connectionList.Items.Count == 1, "connection search");
        if (connectionList.Items.Count != 1
            || (connectionList.Items[0] as ConnectionRowViewModel)?.Id != "conn-042"
            || !ReferenceEquals(connectionList.SelectedItem, selectedConnection))
        {
            throw new InvalidOperationException("Connection text filtering did not preserve the matching selected item.");
        }

        connectionSearch.Text = string.Empty;
        await WaitForSmokeConditionAsync(() => connectionList.Items.Count == connectionCount, "clearing connection search");
        connectionSortFilter.Stop();
        if (connectionList.Items.Count != connectionCount
            || !ReferenceEquals(connectionList.SelectedItem, selectedConnection))
        {
            throw new InvalidOperationException("Clearing connection search did not restore the selected full list.");
        }

        ConnectionInfo[] nextGenerationConnections = connections
            .Select(connection => connection with { Destination = $"generation-two-{connection.Destination}" })
            .ToArray();
        System.Diagnostics.Stopwatch connectionGeneration = System.Diagnostics.Stopwatch.StartNew();
        _connectionsPage.UpdateSnapshot(
            CreateReadOnlySmokeContext(sample with { Connections = nextGenerationConnections }, "smoke-controller", 2));
        connectionGeneration.Stop();
        ConnectionRowViewModel regeneratedConnection = connectionList.Items
            .Cast<ConnectionRowViewModel>()
            .Single(row => row.Id == "conn-042");
        if (connectionList.SelectedItem is not null
            || ReferenceEquals(selectedConnection, regeneratedConnection)
            || !regeneratedConnection.Connection.Destination.StartsWith("generation-two-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Connection generation switch retained selection or reused an old row.");
        }

        connectionList.ScrollIntoView(connectionList.Items[^1]);
        connectionList.UpdateLayout();
        await Task.Delay(150);
        ScrollViewer? connectionScroll = VisualDescendants<ScrollViewer>(connectionList)
            .FirstOrDefault(viewer => viewer.ScrollableHeight > 1);
        if (connectionScroll is null)
        {
            throw new InvalidOperationException("Connections list did not expose a scrollable viewport.");
        }

        double connectionScrollRange = connectionScroll.ScrollableHeight;
        connectionScroll.ChangeView(null, connectionScrollRange, null, true);
        await Task.Delay(100);
        if (connectionScroll.VerticalOffset <= 0)
        {
            throw new InvalidOperationException("Connections list could not scroll to its tail.");
        }

        await SaveDiagnosticFrameAsync(directory, "connections-interactions");

        return new
        {
            Rows = connectionCount,
            NewestSort = true,
            UploadSort = true,
            DownloadSort = true,
            SelectedDetails = true,
            SelectionRetainedThroughSortAndFilter = true,
            GenerationSwitchClearedSelection = true,
            GenerationSwitchRecreatedRows = true,
            ScrollableHeight = connectionScrollRange,
            ScrolledToTail = true,
            ReadOnlyActionsRemainDisabled = true,
            InitialUpdateMilliseconds = connectionUpdate.Elapsed.TotalMilliseconds,
            SortAndFilterMilliseconds = connectionSortFilter.Elapsed.TotalMilliseconds,
            GenerationUpdateMilliseconds = connectionGeneration.Elapsed.TotalMilliseconds
        };
    }
}
