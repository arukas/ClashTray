namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SnapshotPublicationQueueTests
{
    [TestMethod]
    public void EveryReentrantBurstDeliversTheNewestAppAndNewestPendingLocalRevision()
    {
        for (int length = 1; length <= 8; length++)
        {
            for (int mask = 0; mask < (1 << length); mask++)
            {
                SnapshotPublicationQueue queue = new(new object());
                List<int> local = [];
                List<int> app = [];
                int[] expectedLocal = Enumerable.Range(1, length)
                    .Where(revision => (mask & (1 << (revision - 1))) != 0).TakeLast(1).ToArray();
                queue.Publish(() => new(() =>
                {
                    for (int i = 1; i <= length; i++)
                    {
                        int revision = i;
                        bool hasLocal = (mask & (1 << (i - 1))) != 0;
                        queue.Publish(() => new(hasLocal ? () => local.Add(revision) : null, () => app.Add(revision)));
                    }
                }, () => app.Add(0)));

                CollectionAssert.AreEqual(expectedLocal, local, $"length={length}, mask={mask}");
                CollectionAssert.AreEqual(new[] { 0, length }, app);
            }
        }
    }

    [TestMethod]
    public void ReentrantBurstCoalescesButAppOnlyPublicationRetainsPendingLocalNotification()
    {
        SnapshotPublicationQueue publisher = new(new object());
        List<string> delivered = [];
        publisher.Publish(() => new(
            () =>
            {
                publisher.Publish(() => new(() => delivered.Add("local-2"), () => delivered.Add("app-2")));
                publisher.Publish(() => new(null, () => delivered.Add("app-3")));
                publisher.Publish(() => new(null, () => delivered.Add("app-4")));
            },
            () => delivered.Add("app-1")));

        string[] expected = ["app-1", "local-2", "app-4"];
        CollectionAssert.AreEqual(expected, delivered);
    }

    [TestMethod]
    public void SubscriberFailureIsRethrownAfterPendingStateDeliveryAndDoesNotOrphanFuturePublications()
    {
        SnapshotPublicationQueue publisher = new(new object());
        List<string> delivered = [];
        InvalidOperationException expected = new("synthetic subscriber failure");
        InvalidOperationException actual = Assert.ThrowsExactly<InvalidOperationException>(() =>
            publisher.Publish(() => new(
                () =>
                {
                    publisher.Publish(() => new(null, () => delivered.Add("app-2")));
                    throw expected;
                },
                () => delivered.Add("app-1"))));
        publisher.Publish(() => new(null, () => delivered.Add("app-3")));

        Assert.AreSame(expected, actual);
        string[] expectedDelivery = ["app-1", "app-2", "app-3"];
        CollectionAssert.AreEqual(expectedDelivery, delivered);
    }
}
