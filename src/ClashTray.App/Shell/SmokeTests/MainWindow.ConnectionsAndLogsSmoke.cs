using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task VerifyConnectionsAndLogsInteractionsAsync(string directory, RuntimeSnapshot sample)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        object connections = await VerifyConnectionsInteractionsAsync(directory, sample, now);
        object logs = await VerifyLogsInteractionsAsync(directory, sample, now);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "connections-logs-checks.json"),
            JsonSerializer.Serialize(new
            {
                Safety = "synthetic snapshots; isolated smoke storage; no core, service, proxy or TUN actions",
                Connections = connections,
                Logs = logs
            }, DiagnosticJsonOptions));
    }
}
