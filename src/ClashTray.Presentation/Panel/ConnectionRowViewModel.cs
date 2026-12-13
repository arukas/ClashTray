using System.ComponentModel;
using System.Runtime.CompilerServices;
using ClashTray.Contracts;

namespace ClashTray.App;

internal readonly record struct ConnectionRowIdentity(string ControllerIdentity, string ConnectionId);

public sealed class ConnectionRowViewModel : INotifyPropertyChanged
{
    public ConnectionRowViewModel(ConnectionInfo connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Connection = connection;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id => Connection.Id;

    public ConnectionInfo Connection { get; private set; }

    public string DisplayText =>
        $"{Connection.Source} → {Connection.Destination} · {Connection.Rule} {Connection.RulePayload}";

    internal bool Update(ConnectionInfo connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (Connection == connection)
        {
            return false;
        }

        Connection = connection;
        OnPropertyChanged(nameof(Connection));
        OnPropertyChanged(nameof(DisplayText));
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
