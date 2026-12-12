using ClashTray.Contracts;

namespace ClashTray.Core;

/// <summary>
/// Reuses published lists when the controller returns the same contents.
/// </summary>
public static class SnapshotDataComparer
{
    public static bool HasSameEndpoints(ReadOnlySpan<EndpointDescriptor> displayed, IReadOnlyList<EndpointDescriptor> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (displayed.Length != current.Count) { return false; }
        for (int i = 0; i < displayed.Length; i++)
        {
            if (displayed[i] != current[i]) { return false; }
        }
        return true;
    }

    public static bool HasSameProxyData(RuntimeSnapshot? previous, RuntimeSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return ReferenceEquals(previous, current) || previous is not null
            && SequenceEqual(previous.ProxyGroups, current.ProxyGroups, ProxyGroupsEqual)
            && SequenceEqual(previous.ProxyNodes, current.ProxyNodes, ProxyNodesEqual)
            && SequenceEqual(previous.Providers, current.Providers, static (a, b) => a == b);
    }

    internal static IReadOnlyList<T> ReuseIfEqual<T>(
        IReadOnlyList<T>? previous,
        IReadOnlyList<T>? current,
        Func<T, T, bool>? equals = null)
    {
        if (previous is null) { return current ?? []; }
        if (current is null || ReferenceEquals(previous, current)) { return previous; }
        bool same = equals is null ? previous.SequenceEqual(current) : SequenceEqual(previous, current, equals);
        return same ? previous : current;
    }

    private static bool SequenceEqual<T>(
        IReadOnlyList<T> previous,
        IReadOnlyList<T> current,
        Func<T, T, bool> equals)
    {
        if (ReferenceEquals(previous, current))
        {
            return true;
        }

        if (previous.Count != current.Count)
        {
            return false;
        }

        for (int index = 0; index < previous.Count; index++)
        {
            if (!equals(previous[index], current[index]))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool ProxyGroupsEqual(ProxyGroup left, ProxyGroup right) =>
        string.Equals(left.Name, right.Name, StringComparison.Ordinal)
        && string.Equals(left.Type, right.Type, StringComparison.Ordinal)
        && string.Equals(left.Current, right.Current, StringComparison.Ordinal)
        && string.Equals(left.Delay, right.Delay, StringComparison.Ordinal)
        && SequenceEqual(left.Members, right.Members, static (a, b) => a == b);

    internal static bool ProxyNodesEqual(ProxyNode left, ProxyNode right) =>
        string.Equals(left.Name, right.Name, StringComparison.Ordinal)
        && string.Equals(left.Type, right.Type, StringComparison.Ordinal)
        && string.Equals(left.Delay, right.Delay, StringComparison.Ordinal)
        && left.IsCurrent == right.IsCurrent
        && SequenceEqual(left.Providers, right.Providers, static (a, b) => a == b);
}
