using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeStateStorePropertyTests
{
    private enum Entry { Update, Revision, Condition, Stale, Rejected }
    private enum Change { Identity, Toggle, Top, Core, Both, Cancel }

    [TestMethod]
    public void GeneratedUpdatesMatchFullSanitizationAndRevisionRules()
    {
        string?[] errors = [null, "", " \t ", new string(' ', 1025), " Timeout ",
            "https://example.test/config?token=private-initial", "Authorization: Bearer private-initial",
            new string('x', 1014) + " token=private-initial"];
        foreach (string? error in errors)
        {
            RuntimeSnapshot initial = new(new(CoreState.Stopped, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, error),
                SystemProxyState.Off, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], error);
            foreach (Entry entry in Enum.GetValues<Entry>())
            {
                foreach (Change change in Enum.GetValues<Change>())
                {
                    Verify(initial, entry, change);
                }
            }
        }
    }

    private static void Verify(RuntimeSnapshot initial, Entry entry, Change change)
    {
        RuntimeStateStore store = new(initial);
        RuntimeSnapshot before = store.Snapshot;
        Assert.AreEqual(Sanitize(initial), before);
        Assert.AreEqual(0L, store.Revision);
        bool accepted = entry is not (Entry.Stale or Entry.Rejected);
        int calls = 0;
        RuntimeSnapshot candidate = before;
        long revision = -1;
        if (accepted && change == Change.Cancel)
        {
            Assert.ThrowsExactly<OperationCanceledException>(() => Apply());
        }
        else
        {
            Assert.AreEqual(accepted, Apply());
            Assert.AreEqual(store.Revision, revision);
        }

        Assert.AreEqual(accepted ? 1 : 0, calls);
        RuntimeSnapshot expected = accepted && change != Change.Cancel ? Sanitize(candidate) : before;
        bool unchanged = ReferenceEquals(candidate, before) && expected == before;
        Assert.AreEqual(unchanged ? 0L : 1L, store.Revision);
        Assert.AreEqual(unchanged, ReferenceEquals(before, store.Snapshot));
        Assert.AreEqual(expected, store.Snapshot);
        Assert.IsFalse(store.Snapshot.ErrorMessage?.Contains("private-", StringComparison.Ordinal) == true);
        Assert.IsFalse(store.Snapshot.Core.ErrorMessage?.Contains("private-", StringComparison.Ordinal) == true);

        bool Apply()
        {
            if (entry == Entry.Update)
            {
                revision = store.Update(Reduce);
                return true;
            }

            return entry is Entry.Revision or Entry.Stale
                ? store.TryUpdate(accepted ? 0 : -1, Reduce, out revision)
                : store.TryUpdate(snapshot => accepted && ReferenceEquals(snapshot, before), Reduce, out revision);
        }

        RuntimeSnapshot Reduce(RuntimeSnapshot current)
        {
            calls++;
            Assert.AreSame(before, current);
            if (change == Change.Cancel) { throw new OperationCanceledException(); }
            if (change == Change.Identity) { return current; }
            candidate = current with
            {
                Tun = TunState.On,
                ErrorMessage = change is Change.Top or Change.Both
                    ? $"https://node.test/{entry}?token=private-top" : current.ErrorMessage,
                Core = change is Change.Core or Change.Both
                    ? current.Core with { ErrorMessage = $"{entry} secret=private-core" } : current.Core
            };
            return candidate;
        }
    }

    private static RuntimeSnapshot Sanitize(RuntimeSnapshot snapshot) => snapshot with
    {
        ErrorMessage = ErrorSanitizer.SanitizeNullable(snapshot.ErrorMessage),
        Core = snapshot.Core with { ErrorMessage = ErrorSanitizer.SanitizeNullable(snapshot.Core.ErrorMessage) }
    };
}
