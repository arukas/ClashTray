using System.Net;
using System.Net.Sockets;

namespace ClashTray.Core;

internal enum PortTransport
{
    Tcp,
    Udp
}

internal enum PortProbeStatus
{
    Available,
    InUse,
    AccessDenied,
    InvalidAddress,
    Unknown
}

internal sealed record PortProbeResult(PortProbeStatus Status, SocketError? SocketError = null)
{
    public bool IsAvailable => Status == PortProbeStatus.Available;
}

internal sealed record LocalPortBinding(
    string Name,
    IPAddress Address,
    int Port,
    PortTransport Transport,
    bool DualMode = false);

internal sealed record PortPlanConflict(
    LocalPortBinding Listener,
    PortProbeResult Probe,
    string? ConflictingWith = null)
{
    public bool IsInternalConflict => ConflictingWith is not null;
}

internal sealed record LocalPortPlanResult(PortPlanConflict? Conflict)
{
    public bool IsAvailable => Conflict is null;
}

/// <summary>
/// Probes the exact local address and transport Mihomo will bind by requesting
/// an exclusive socket bind. A failed connection attempt is not evidence that
/// a local port can be bound.
/// </summary>
internal sealed class LocalPortProbe
{
    public static PortProbeResult Probe(
        IPAddress address,
        int port,
        PortTransport transport,
        bool dualMode = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using Socket socket = CreateBoundSocket(
                new LocalPortBinding("probe", address, port, transport, dualMode),
                cancellationToken);
            return new PortProbeResult(PortProbeStatus.Available);
        }
        catch (SocketException exception)
        {
            return new PortProbeResult(Classify(exception), exception.SocketErrorCode);
        }
        catch (ArgumentException)
        {
            return new PortProbeResult(PortProbeStatus.InvalidAddress, SocketError.InvalidArgument);
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public static LocalPortPlanResult ProbePlan(
        IReadOnlyList<LocalPortBinding> listeners,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listeners);
        List<(LocalPortBinding Binding, Socket Socket)> reservations = new(listeners.Count);
        try
        {
            foreach (LocalPortBinding listener in listeners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Socket socket = CreateBoundSocket(listener, cancellationToken);
                    reservations.Add((listener, socket));
                }
                catch (SocketException exception)
                {
                    PortProbeStatus probeStatus = Classify(exception);
                    string? conflictingListener = probeStatus is PortProbeStatus.InUse or PortProbeStatus.AccessDenied
                        ? reservations
                            .Select(reservation => reservation.Binding)
                            .FirstOrDefault(previous => BindingsOverlap(previous, listener))
                            ?.Name
                        : null;
                    return new LocalPortPlanResult(new PortPlanConflict(
                        listener,
                        new PortProbeResult(probeStatus, exception.SocketErrorCode),
                        conflictingListener));
                }
                catch (ArgumentException)
                {
                    return new LocalPortPlanResult(new PortPlanConflict(
                        listener,
                        new PortProbeResult(PortProbeStatus.InvalidAddress, SocketError.InvalidArgument)));
                }
            }

            return new LocalPortPlanResult(null);
        }
        finally
        {
            foreach ((_, Socket socket) in reservations)
            {
                socket.Dispose();
            }
        }
    }

    internal static PortProbeStatus Classify(SocketException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.SocketErrorCode switch
        {
            SocketError.AddressAlreadyInUse => PortProbeStatus.InUse,
            SocketError.AccessDenied => PortProbeStatus.AccessDenied,
            SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported
                or SocketError.InvalidArgument => PortProbeStatus.InvalidAddress,
            _ => PortProbeStatus.Unknown
        };
    }

    private static Socket CreateBoundSocket(LocalPortBinding binding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding.Address);
        cancellationToken.ThrowIfCancellationRequested();
        if (binding.Port is < 1 or > 65535)
        {
            throw new ArgumentException("A port probe requires a fixed TCP or UDP port.", nameof(binding));
        }

        AddressFamily family = binding.Address.AddressFamily;
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("Only IPv4 and IPv6 local listeners can be probed.", nameof(binding));
        }

        Socket socket = new(
            family,
            binding.Transport == PortTransport.Tcp ? SocketType.Stream : SocketType.Dgram,
            binding.Transport == PortTransport.Tcp ? ProtocolType.Tcp : ProtocolType.Udp);
        try
        {
            if (family == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = binding.DualMode;
            }

            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(binding.Address, binding.Port));
            if (binding.Transport == PortTransport.Tcp)
            {
                socket.Listen(backlog: 1);
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool BindingsOverlap(LocalPortBinding left, LocalPortBinding right)
    {
        if (left.Port != right.Port || left.Transport != right.Transport)
        {
            return false;
        }

        if (left.Address.Equals(right.Address))
        {
            return true;
        }

        if (left.Address.AddressFamily == AddressFamily.InterNetwork
            && right.Address.AddressFamily == AddressFamily.InterNetwork)
        {
            return left.Address.Equals(IPAddress.Any) || right.Address.Equals(IPAddress.Any);
        }

        LocalPortBinding ipv6 = left.Address.AddressFamily == AddressFamily.InterNetworkV6 ? left : right;
        LocalPortBinding ipv4 = left.Address.AddressFamily == AddressFamily.InterNetwork ? left : right;
        return ipv6.Address.AddressFamily == AddressFamily.InterNetworkV6
            && ipv4.Address.AddressFamily == AddressFamily.InterNetwork
            && ipv6.DualMode
            && ipv6.Address.Equals(IPAddress.IPv6Any);
    }
}
