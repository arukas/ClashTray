using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ClashTray.Service;

internal interface ITunRouteTableReader
{
    public bool TryReadActiveRouteInterfaceIndices(
        out IReadOnlySet<uint> interfaceIndices,
        out string? diagnostic);
}

/// <summary>
/// Reads the Windows route table without invoking a shell. GatewayAddresses
/// cannot be used here: it describes configured IPv4 gateways, while Wintun
/// routes are commonly on-link entries whose next hop is all zeroes.
/// </summary>
internal sealed class WindowsTunRouteTableReader : ITunRouteTableReader
{
    private const ushort AfUnspecified = 0;
    private const uint NoError = 0;
    private const uint LocalRouteProtocol = 2;
    private const int ExpectedRowSizeX64 = 104;
    private const int FirstRowOffsetX64 = 8;

    internal static bool IsInteropLayoutSupported =>
        OperatingSystem.IsWindows()
        && IntPtr.Size == 8
        && Marshal.SizeOf<MibIpForwardRow2>() == ExpectedRowSizeX64
        && Marshal.OffsetOf<MibIpForwardRow2>(nameof(MibIpForwardRow2.InterfaceIndex)).ToInt32() == 8
        && Marshal.OffsetOf<MibIpForwardRow2>(nameof(MibIpForwardRow2.Protocol)).ToInt32() == 88
        && Marshal.OffsetOf<MibIpForwardRow2>(nameof(MibIpForwardRow2.Loopback)).ToInt32() == 92;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "A read-only native probe failure is returned as unknown and must never crash the service.")]
    public bool TryReadActiveRouteInterfaceIndices(
        out IReadOnlySet<uint> interfaceIndices,
        out string? diagnostic)
    {
        HashSet<uint> activeInterfaces = [];
        interfaceIndices = activeInterfaces;
        diagnostic = null;
        if (!IsInteropLayoutSupported)
        {
            diagnostic = "当前进程不支持安全读取 Windows 路由表布局。";
            return false;
        }

        nint table = nint.Zero;
        try
        {
            uint result = GetIpForwardTable2(AfUnspecified, out table);
            if (result != NoError)
            {
                diagnostic = $"读取 Windows 路由表失败：{new Win32Exception(checked((int)result)).Message}";
                return false;
            }

            if (table == nint.Zero)
            {
                diagnostic = "Windows 返回了空路由表指针。";
                return false;
            }

            uint count = unchecked((uint)Marshal.ReadInt32(table));
            if (count > 1_000_000)
            {
                diagnostic = "Windows 路由表条目数超出安全上限。";
                return false;
            }

            int rowSize = Marshal.SizeOf<MibIpForwardRow2>();
            for (uint index = 0; index < count; index++)
            {
                int offset = checked(FirstRowOffsetX64 + checked((int)index) * rowSize);
                MibIpForwardRow2 row = Marshal.PtrToStructure<MibIpForwardRow2>(table + offset);
                if (IsActiveRoute(row.InterfaceIndex, row.Loopback, row.Protocol))
                {
                    activeInterfaces.Add(row.InterfaceIndex);
                }
            }

            return true;
        }
        catch (Exception exception)
        {
            diagnostic = $"读取 Windows 路由表失败：{exception.GetType().Name}";
            return false;
        }
        finally
        {
            if (table != nint.Zero)
            {
                FreeMibTable(table);
            }
        }
    }

    internal static bool IsActiveRoute(uint index, byte loopback, uint protocol) =>
        index != 0 && loopback == 0 && protocol != LocalRouteProtocol;

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SockaddrInet
    {
        [FieldOffset(0)]
        public ushort Family;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct IpAddressPrefix
    {
        [FieldOffset(0)]
        public SockaddrInet Prefix;

        [FieldOffset(28)]
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public IpAddressPrefix DestinationPrefix;
        public SockaddrInet NextHop;
        public byte SitePrefixLength;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public uint Protocol;
        public byte Loopback;
        public byte AutoconfigureAddress;
        public byte Publish;
        public byte Immortal;
        public uint Age;
        public uint Origin;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out nint table);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(nint memory);
}
