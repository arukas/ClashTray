using ClashTray.App;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class PanelPageRefreshTests
{
    [TestMethod]
    public async Task NavigationCoalescesReadsAndOnlyReportsTheCurrentPagesError()
    {
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> errors = [];
        int reads = 0;
        PanelPageRefresh refresh = new(
            () => ++reads == 1 ? first.Task : Task.FromException(new IOException("current")),
            () => true, errors.Add);
        Task reading = refresh.RequestAsync();
        await refresh.RequestAsync();
        await refresh.RequestAsync();
        Assert.AreEqual(1, reads);
        first.SetException(new IOException("stale"));
        await reading;
        Assert.AreEqual(2, reads);
        Assert.AreEqual("current", errors.Single());
    }

    [TestMethod]
    public async Task HidingPanelDropsQueuedReadAndLateFailure()
    {
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> errors = [];
        int reads = 0;
        bool visible = true;
        PanelPageRefresh refresh = new(() => { reads++; return first.Task; }, () => visible, errors.Add);
        Task reading = refresh.RequestAsync();
        await refresh.RequestAsync();
        visible = false;
        refresh.CancelPending();
        first.SetException(new IOException("hidden"));
        await reading;
        Assert.AreEqual(1, reads);
        Assert.IsEmpty(errors);
    }
}
