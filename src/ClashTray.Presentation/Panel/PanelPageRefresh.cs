using System.Diagnostics.CodeAnalysis;

namespace ClashTray.App;

// Called on the panel's UI thread. A navigation during an active read requests
// one follow-up read of the most recently selected page.
internal sealed class PanelPageRefresh(Func<Task> readActivePage, Func<bool> isVisible, Action<string> showError)
{
    private bool _running;
    private bool _requested;
    private long _revision;

    public void CancelPending()
    {
        _requested = false;
        _revision++;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A page read reports its current error to the panel and releases the next queued navigation.")]
    public async Task RequestAsync()
    {
        _requested = true;
        _revision++;
        if (_running)
        {
            return;
        }
        _running = true;
        try
        {
            while (_requested && isVisible())
            {
                _requested = false;
                long revision = _revision;
                try
                {
                    await readActivePage();
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    if (revision == _revision && isVisible())
                    {
                        showError(exception.Message);
                    }
                }
            }
        }
        finally
        {
            _running = false;
        }
    }
}
