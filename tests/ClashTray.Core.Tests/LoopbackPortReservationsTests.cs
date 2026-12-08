using System.Net;
using System.Net.Sockets;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class LoopbackPortReservationsTests
{
    [TestMethod]
    public void UdpConflictIsRetainedDuringSelectionAndAllReservationsAreReleased()
    {
        using UdpClient conflict = CreateUdpConflict();
        int conflictedPort = ((IPEndPoint)conflict.Client.LocalEndPoint!).Port;
        int attempts = 0;
        int[] ports = LoopbackPortReservations.Allocate(4, (attempt, candidate) =>
        {
            attempts++;
            if (attempt == 0) { return new TcpListener(IPAddress.Loopback, conflictedPort); }
            using TcpListener probe = new(IPAddress.Loopback, conflictedPort);
            Assert.ThrowsExactly<SocketException>(() => probe.Start());
            return new TcpListener(IPAddress.Loopback, candidate);
        });

        Assert.IsTrue(attempts >= 5, "The UDP-conflicted candidate must be rejected before allocating four ports.");
        Assert.AreEqual(4, ports.Distinct().Count());
        Assert.IsFalse(ports.Contains(conflictedPort));
        using TcpListener releasedConflict = new(IPAddress.Loopback, conflictedPort);
        releasedConflict.Start();
        foreach (int port in ports)
        {
            using TcpListener tcp = new(IPAddress.Loopback, port);
            tcp.Start();
            using UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, port));
        }
    }

    [TestMethod]
    public void ExhaustedUdpConflictsReportDiagnosticsAndReleaseTcpReservations()
    {
        List<UdpClient> conflicts = [];
        try
        {
            for (int i = 0; i < LoopbackPortReservations.AttemptsPerPort; i++)
            {
                conflicts.Add(CreateUdpConflict());
            }
            int[] ports = conflicts.Select(udp => ((IPEndPoint)udp.Client.LocalEndPoint!).Port).ToArray();
            int attempts = 0;
            InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() =>
                LoopbackPortReservations.Allocate(1, (attempt, _) =>
                {
                    attempts++;
                    return new TcpListener(IPAddress.Loopback, ports[attempt]);
                }));

            Assert.AreEqual(LoopbackPortReservations.AttemptsPerPort, attempts);
            StringAssert.Contains(error.Message, "requested=1, allocated=0", StringComparison.Ordinal);
            StringAssert.Contains(error.Message, $"attempts={attempts}, lastPort={ports[^1]}", StringComparison.Ordinal);
            StringAssert.Contains(error.Message, "SocketError=", StringComparison.Ordinal);
            Assert.IsInstanceOfType<SocketException>(error.InnerException);
            foreach (int port in ports)
            {
                using TcpListener tcp = new(IPAddress.Loopback, port);
                tcp.Start();
            }
        }
        finally
        {
            foreach (UdpClient udp in conflicts) { udp.Dispose(); }
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(997)]
    [DataRow(12345)]
    [DataRow(16383)]
    public void CandidatePortsCoverTheDynamicRangeWithoutRepeatingOrClumping(int startOffset)
    {
        int[] candidates = Enumerable.Range(0, 16384)
            .Select(attempt => LoopbackPortReservations.CandidatePort(startOffset, attempt))
            .ToArray();
        Assert.AreEqual(candidates.Length, candidates.Distinct().Count(), "Candidates must never repeat within a batch.");
        Assert.IsTrue(candidates.All(port => port is >= 49152 and <= 65535), "Candidates must stay inside the dynamic port range.");
        int clumped = candidates.Zip(candidates.Skip(1), (a, b) => Math.Abs(a - b)).Count(gap => gap < 256);
        Assert.AreEqual(0, clumped, "Consecutive candidates must jump clear of a locally blocked region.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExplicitPortRetriesCannotFallBackToSequentialOsAssignment(bool wildcard)
    {
        IPAddress address = wildcard ? IPAddress.IPv6Any : IPAddress.Loopback;
        Assert.ThrowsExactly<ArgumentException>(() =>
            LoopbackPortReservations.Allocate(1, (_, _) => new TcpListener(address, 0)));
    }

    [TestMethod]
    public void DefaultAllocationReservesPortsBindableForTcpAndUdpAfterRelease()
    {
        int[] ports = LoopbackPortReservations.Allocate(2);
        Assert.AreEqual(2, ports.Distinct().Count());
        foreach (int port in ports)
        {
            using TcpListener tcp = new(IPAddress.Loopback, port);
            tcp.Start();
            using UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, port));
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void DualStackWildcardRejectsConflictsOutsideThePrimaryLoopback(bool ipv6, bool udp)
    {
        IPAddress occupiedAddress = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Parse("127.0.0.2");
        using Socket occupied = new(occupiedAddress.AddressFamily,
            udp ? SocketType.Dgram : SocketType.Stream, udp ? ProtocolType.Udp : ProtocolType.Tcp);
        occupied.ExclusiveAddressUse = true;
        occupied.Bind(new IPEndPoint(occupiedAddress, LoopbackPortReservations.Allocate(IPAddress.IPv6Any)[0]));
        if (!udp) { occupied.Listen(1); }
        int port = ((IPEndPoint)occupied.LocalEndPoint!).Port;

        // The primary IPv4 loopback can bind both protocols even though the wildcard cannot.
        using (TcpListener loopback = new(IPAddress.Loopback, port))
        using (UdpClient datagrams = new(new IPEndPoint(IPAddress.Loopback, port)))
        {
            loopback.Start();
        }
        int[] result = LoopbackPortReservations.Allocate(1, (attempt, candidate) =>
            new TcpListener(IPAddress.IPv6Any, attempt == 0 ? port : candidate));
        Assert.AreNotEqual(port, result[0], $"Occupied {occupiedAddress} {(udp ? "UDP" : "TCP")}");
    }

    private static UdpClient CreateUdpConflict()
    {
        // The allocator under test takes exclusive ownership of every candidate.
        // Bind UDP on a port already checked for both protocols so only UDP conflicts.
        int port = LoopbackPortReservations.Allocate(1)[0];
        return new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
    }
}
