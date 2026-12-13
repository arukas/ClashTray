using ClashTray.Core;
using ClashTray.Contracts;
using Microsoft.UI.Xaml.Controls;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task<object> VerifyLogsInteractionsAsync(string directory, RuntimeSnapshot sample, DateTimeOffset now)
    {
        const int logCapacity = 500;
        LogEntry[] logs = Enumerable.Range(1, logCapacity)
            .Select(sequence => new LogEntry(
                now.AddSeconds(sequence),
                sequence % 2 == 0 ? "mihomo" : "ClashTray",
                (sequence % 3) switch { 0 => "info", 1 => "warning", _ => "error" },
                sequence == 78 ? "needle-log-078" : $"event-bucket-{sequence % 10:00}",
                Sequence: sequence))
            .ToArray();
        NavigateTo(ControllerPanelPage.Logs);
        System.Diagnostics.Stopwatch logUpdate = System.Diagnostics.Stopwatch.StartNew();
        _logsPage!.UpdateSnapshot(
            CreateReadOnlySmokeContext(sample with { Logs = logs }, "smoke-logs", 1));
        logUpdate.Stop();
        RootGrid.UpdateLayout();
        ListView logList = (ListView)_logsPage.FindName("LogsListView");
        TextBox logSearch = (TextBox)_logsPage.FindName("SearchBox");
        ComboBox logLevel = (ComboBox)_logsPage.FindName("LevelBox");
        ComboBox logSource = (ComboBox)_logsPage.FindName("SourceBox");
        Button clearLogs = (Button)_logsPage.FindName("ClearLogsButton");
        if (logList.Items.Count != logCapacity || clearLogs.IsEnabled)
        {
            throw new InvalidOperationException("Logs initial bounded view or read-only clear state was incorrect.");
        }

        System.Diagnostics.Stopwatch logFiltering = System.Diagnostics.Stopwatch.StartNew();
        logLevel.SelectedIndex = 2;
        if (logList.Items.Count != 167
            || logList.Items.Cast<LogRowViewModel>().Any(row => row.Log.Level != "warning"))
        {
            throw new InvalidOperationException("Warning level filtering returned an unexpected log set.");
        }

        logLevel.SelectedIndex = 0;
        logSource.SelectedIndex = 2;
        if (logList.Items.Count != 250
            || logList.Items.Cast<LogRowViewModel>().Any(row => row.Log.Source != "mihomo"))
        {
            throw new InvalidOperationException("Mihomo source filtering returned an unexpected log set.");
        }

        logSource.SelectedIndex = 0;
        logSearch.Text = "needle-log-078";
        await WaitForSmokeConditionAsync(() => logList.Items.Count == 1, "log search");
        if (logList.Items.Count != 1
            || (logList.Items[0] as LogRowViewModel)?.Sequence != 78)
        {
            throw new InvalidOperationException("Log text filtering did not isolate its matching sequence.");
        }

        logSearch.Text = string.Empty;
        await WaitForSmokeConditionAsync(() => logList.Items.Count == logCapacity, "clearing log search");
        logFiltering.Stop();
        if (logList.Items.Count != logCapacity)
        {
            throw new InvalidOperationException("Clearing log filters did not restore the full bounded view.");
        }

        LogRowViewModel oldGenerationLog = logList.Items
            .Cast<LogRowViewModel>()
            .Single(row => row.Sequence == 78);
        logList.ScrollIntoView(logList.Items[^1]);
        logList.UpdateLayout();
        await Task.Delay(150);
        ScrollViewer? logScroll = VisualDescendants<ScrollViewer>(logList)
            .FirstOrDefault(viewer => viewer.ScrollableHeight > 1);
        if (logScroll is null)
        {
            throw new InvalidOperationException("Logs list did not expose a scrollable viewport.");
        }

        double logScrollRange = logScroll.ScrollableHeight;
        logScroll.ChangeView(null, logScrollRange, null, true);
        await Task.Delay(100);
        if (logScroll.VerticalOffset <= 0)
        {
            throw new InvalidOperationException("Logs list could not scroll to its tail.");
        }

        LogEntry[] nextGenerationLogs = logs
            .Select(entry => entry with { Message = $"generation-two-{entry.Message}" })
            .ToArray();
        System.Diagnostics.Stopwatch logGeneration = System.Diagnostics.Stopwatch.StartNew();
        _logsPage.UpdateSnapshot(
            CreateReadOnlySmokeContext(sample with { Logs = nextGenerationLogs }, "smoke-logs", 2));
        logGeneration.Stop();
        LogRowViewModel regeneratedLog = logList.Items
            .Cast<LogRowViewModel>()
            .Single(row => row.Sequence == 78);
        if (ReferenceEquals(oldGenerationLog, regeneratedLog)
            || !regeneratedLog.Log.Message.StartsWith("generation-two-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Log generation switch reused a row from the previous controller.");
        }

        LogEntry[] latestBoundedLogs = Enumerable.Range(logCapacity + 1, logCapacity)
            .Select(sequence => new LogEntry(
                now.AddSeconds(sequence),
                sequence % 2 == 0 ? "mihomo" : "ClashTray",
                (sequence % 3) switch { 0 => "info", 1 => "warning", _ => "error" },
                $"generation-two-event-{sequence}",
                Sequence: sequence))
            .ToArray();
        System.Diagnostics.Stopwatch logEviction = System.Diagnostics.Stopwatch.StartNew();
        _logsPage.UpdateSnapshot(
            CreateReadOnlySmokeContext(sample with { Logs = latestBoundedLogs }, "smoke-logs", 2));
        logEviction.Stop();
        if (logList.Items.Count != logCapacity
            || logList.Items.Cast<LogRowViewModel>().Min(row => row.Sequence) != logCapacity + 1
            || logList.Items.Cast<LogRowViewModel>().Max(row => row.Sequence) != logCapacity * 2
            || clearLogs.IsEnabled)
        {
            throw new InvalidOperationException("Log buffer eviction failed to replace the 500-row view or disabled clear state changed.");
        }

        logList.ScrollIntoView(logList.Items[^1]);
        logList.UpdateLayout();
        await Task.Delay(100);
        await SaveDiagnosticFrameAsync(directory, "logs-interactions");

        return new
        {
            Capacity = logCapacity,
            WarningRows = 167,
            MihomoRows = 250,
            SearchIsolatedSequence = 78,
            GenerationSwitchRecreatedRows = true,
            ScrollableHeight = logScrollRange,
            ScrolledToTail = true,
            OldestSequenceAfterEviction = logCapacity + 1,
            NewestSequenceAfterEviction = logCapacity * 2,
            EvictedOldRows = true,
            ClearRemainsDisabled = true,
            InitialUpdateMilliseconds = logUpdate.Elapsed.TotalMilliseconds,
            FilteringMilliseconds = logFiltering.Elapsed.TotalMilliseconds,
            GenerationUpdateMilliseconds = logGeneration.Elapsed.TotalMilliseconds,
            EvictionUpdateMilliseconds = logEviction.Elapsed.TotalMilliseconds
        };
    }
}
