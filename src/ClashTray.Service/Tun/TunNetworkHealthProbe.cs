using System.Net;
using System.Net.NetworkInformation;
using ClashTray.Core;

namespace ClashTray.Service;

internal enum TunNetworkExpectation
{
    Enabled,
    Disabled
}

internal sealed record TunNetworkHealth(
    bool InterfaceFound,
    bool HasValidAddress,
    bool HasRequiredRoute,
    bool HasRequiredDns,
    string? InterfaceName,
    string? Diagnostic,
    bool HasActiveRoute = false,
    bool HasActiveDns = false,
    bool ProbeSucceeded = true,
    bool RouteStateKnown = true,
    OperationalStatus Status = OperationalStatus.Unknown)
{
    private bool Disconnected => Status is OperationalStatus.Down or OperationalStatus.NotPresent or OperationalStatus.LowerLayerDown;

    public bool MeetsEnabled =>
        ProbeSucceeded && !Disconnected && InterfaceFound && HasValidAddress && HasRequiredRoute && HasRequiredDns;

    public bool MeetsDisabled =>
        ProbeSucceeded && RouteStateKnown && !HasActiveRoute
        && (Disconnected || (!HasValidAddress && !HasActiveDns));
}

internal interface ITunNetworkHealthProbe
{
    public Task<TunNetworkHealth> ProbeAsync(
        MihomoTunConfiguration configuration,
        TunNetworkExpectation expectation,
        CancellationToken cancellationToken);
}

/// <summary>
/// Read-only probe for the adapter state used by Mihomo TUN. It intentionally
/// does not delete an adapter or execute netsh/PowerShell commands: an adapter
/// may legitimately remain installed while its address, route, and DNS state
/// are released.
/// </summary>
internal sealed class WindowsTunNetworkHealthProbe : ITunNetworkHealthProbe
{
    private readonly ITunRouteTableReader _routeTableReader;

    public WindowsTunNetworkHealthProbe()
        : this(new WindowsTunRouteTableReader())
    {
    }

    internal WindowsTunNetworkHealthProbe(ITunRouteTableReader routeTableReader)
    {
        _routeTableReader = routeTableReader ?? throw new ArgumentNullException(nameof(routeTableReader));
    }

    public Task<TunNetworkHealth> ProbeAsync(
        MihomoTunConfiguration configuration,
        TunNetworkExpectation expectation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            NetworkInterface[] candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(networkInterface => IsCandidate(networkInterface, configuration.DeviceName))
                .ToArray();
            if (candidates.Length == 0)
            {
                return Task.FromResult(
                    new TunNetworkHealth(false, false, false, false, null, "未找到 Mihomo TUN 网卡。"));
            }

            IReadOnlySet<uint> activeRouteInterfaces = new HashSet<uint>();
            string? routeDiagnostic = null;
            bool routeStateKnown = _routeTableReader.TryReadActiveRouteInterfaceIndices(
                out activeRouteInterfaces,
                out routeDiagnostic);
            IEnumerable<TunNetworkHealth> observations = candidates.Select(networkInterface => ReadHealth(
                networkInterface,
                configuration,
                activeRouteInterfaces,
                routeStateKnown,
                routeDiagnostic));
            TunNetworkHealth health = expectation == TunNetworkExpectation.Enabled
                ? observations
                    .OrderByDescending(value => value.MeetsEnabled)
                    .ThenByDescending(value => value.HasValidAddress)
                    .First()
                : observations
                    .OrderBy(value => value.MeetsDisabled)
                    .ThenByDescending(value => value.HasValidAddress || value.HasActiveRoute || value.HasActiveDns)
                    .First();
            return Task.FromResult(health);
        }
        catch (NetworkInformationException exception)
        {
            return Task.FromResult(new TunNetworkHealth(
                InterfaceFound: false,
                HasValidAddress: false,
                HasRequiredRoute: false,
                HasRequiredDns: false,
                InterfaceName: null,
                Diagnostic: $"读取 Windows 网络状态失败：{exception.GetType().Name}",
                ProbeSucceeded: false,
                RouteStateKnown: false));
        }
    }

    private static TunNetworkHealth ReadHealth(
        NetworkInterface networkInterface,
        MihomoTunConfiguration configuration,
        IReadOnlySet<uint> activeRouteInterfaces,
        bool routeStateKnown,
        string? routeDiagnostic)
    {
        IPInterfaceProperties properties = networkInterface.GetIPProperties();
        bool hasAddress = properties.UnicastAddresses.Any(address => IsLegalAddress(address));
        bool? route = MatchActiveRoute(ReadInterfaceIndices(properties), activeRouteInterfaces, routeStateKnown);
        routeStateKnown = route.HasValue;
        bool hasActiveRoute = route == true;
        bool hasRequiredRoute = !configuration.AutoRoute || routeStateKnown && hasActiveRoute;
        bool hasActiveDns = configuration.RequiresDnsHealth
            && properties.DnsAddresses.Any(IsLegalAddress);
        bool hasRequiredDns = !configuration.RequiresDnsHealth || hasActiveDns;
        bool interfaceFound = networkInterface.OperationalStatus == OperationalStatus.Up
            || hasAddress
            || hasActiveRoute
            || hasActiveDns;
        return new TunNetworkHealth(
            interfaceFound,
            hasAddress,
            hasRequiredRoute,
            hasRequiredDns,
            networkInterface.Name,
            !routeStateKnown
                ? routeDiagnostic ?? "Windows 路由状态无法确认。"
                : interfaceFound
                    ? null
                    : $"接口 {networkInterface.Name} 尚未处于活动状态。",
            HasActiveRoute: hasActiveRoute,
            HasActiveDns: hasActiveDns,
            ProbeSucceeded: !configuration.AutoRoute || routeStateKnown,
            RouteStateKnown: routeStateKnown,
            Status: networkInterface.OperationalStatus);
    }

    internal static bool? MatchActiveRoute(IReadOnlyList<uint> indices, IReadOnlySet<uint> activeRoutes, bool tableRead) =>
        !tableRead || (indices.Count == 0 && activeRoutes.Count != 0) ? null : indices.Any(activeRoutes.Contains);

    private static List<uint> ReadInterfaceIndices(IPInterfaceProperties properties)
    {
        List<uint> indices = [];
        try
        {
            IPv4InterfaceProperties? ipv4 = properties.GetIPv4Properties();
            if (ipv4 is not null && ipv4.Index > 0)
            {
                indices.Add(checked((uint)ipv4.Index));
            }
        }
        catch (NetworkInformationException)
        {
            // Some Windows adapters expose only one IP family. The other family
            // must not make the complete TUN health probe indeterminate.
        }

        try
        {
            IPv6InterfaceProperties? ipv6 = properties.GetIPv6Properties();
            if (ipv6 is not null && ipv6.Index > 0)
            {
                indices.Add(checked((uint)ipv6.Index));
            }
        }
        catch (NetworkInformationException)
        {
            // See the IPv4 comment above.
        }

        return indices;
    }

    private static bool IsCandidate(NetworkInterface networkInterface, string? configuredName)
    {
        if (!string.IsNullOrWhiteSpace(configuredName))
        {
            return string.Equals(networkInterface.Name, configuredName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(networkInterface.Description, configuredName, StringComparison.OrdinalIgnoreCase);
        }

        string identity = $"{networkInterface.Name} {networkInterface.Description}";
        return identity.Contains("mihomo", StringComparison.OrdinalIgnoreCase)
            || identity.Contains("clashtray", StringComparison.OrdinalIgnoreCase)
            || identity.Contains("clash tunnel", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLegalAddress(UnicastIPAddressInformation address)
    {
        IPAddress value = address.Address;
        return IsLegalAddress(value)
            && address.PrefixLength <= (value.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
    }

    private static bool IsLegalAddress(IPAddress address) =>
        !IPAddress.IsLoopback(address)
        && !address.Equals(IPAddress.Any)
        && !address.Equals(IPAddress.IPv6Any);

}
