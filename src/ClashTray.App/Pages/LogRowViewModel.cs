using System.ComponentModel;
using System.Runtime.CompilerServices;
using ClashTray.Contracts;

namespace ClashTray.App;

internal readonly record struct LogRowIdentity(string ControllerIdentity, long Sequence);

public sealed class LogRowViewModel : INotifyPropertyChanged
{
    public LogRowViewModel(LogEntry log)
    {
        ArgumentNullException.ThrowIfNull(log);
        Log = log;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public long Sequence => Log.Sequence;

    public LogEntry Log { get; private set; }

    public string DisplayText
    {
        get
        {
            string folded = Log.RepeatCount > 1 ? $" ×{Log.RepeatCount}" : string.Empty;
            return $"{Log.Timestamp:HH:mm:ss} [{Log.Source}/{Log.Level}] {Log.Message}{folded}";
        }
    }

    internal bool Update(LogEntry log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (Log == log)
        {
            return false;
        }

        Log = log;
        OnPropertyChanged(nameof(Log));
        OnPropertyChanged(nameof(DisplayText));
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
