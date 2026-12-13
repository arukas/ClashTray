using ClashTray.Contracts;
using Microsoft.UI.Dispatching;

namespace ClashTray.App;

public partial class App
{
    private readonly object _snapshotDispatchGate = new();
    private AppSnapshot? _pendingAppSnapshot;
    private bool _snapshotDispatchScheduled;

    internal void OnAppSnapshotChanged(object? sender, AppSnapshot snapshot)
    {
        DispatcherQueue? dispatcher = _dispatcherQueue;
        if (dispatcher is null)
        {
            return;
        }

        bool schedule;
        lock (_snapshotDispatchGate)
        {
            if (_disposed)
            {
                return;
            }

            _pendingAppSnapshot = snapshot;
            schedule = !_snapshotDispatchScheduled;
            if (schedule)
            {
                _snapshotDispatchScheduled = true;
            }
        }

        if (schedule && !dispatcher.TryEnqueue(DrainLatestAppSnapshot))
        {
            lock (_snapshotDispatchGate)
            {
                _snapshotDispatchScheduled = false;
            }
        }
    }

    private void DrainLatestAppSnapshot()
    {
        AppSnapshot? snapshot;
        lock (_snapshotDispatchGate)
        {
            snapshot = _pendingAppSnapshot;
            _pendingAppSnapshot = null;
        }

        try
        {
            if (snapshot is not null && !_disposed)
            {
                UpdateTrayState(snapshot.LocalDevice);
                _mainWindow?.UpdateAppSnapshot(snapshot);
            }
        }
        finally
        {
            DispatcherQueue? dispatcher = _dispatcherQueue;
            bool schedule;
            lock (_snapshotDispatchGate)
            {
                schedule = !_disposed && _pendingAppSnapshot is not null;
                if (!schedule)
                {
                    _snapshotDispatchScheduled = false;
                }
            }

            if (schedule && (dispatcher is null || !dispatcher.TryEnqueue(DrainLatestAppSnapshot)))
            {
                lock (_snapshotDispatchGate)
                {
                    _snapshotDispatchScheduled = false;
                }
            }
        }
    }

    private void UpdateTrayState(LocalDeviceSnapshot device) =>
        _trayIcon?.SetState(TrayStateProjection.FromDevice(device));
}
