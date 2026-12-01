using System.Buffers.Binary;
using System.Net.Sockets;

namespace OrchardScreen.Client;

internal static class WindowsTcpInfo
{
    // mstcpip.h: SIO_TCP_INFO = _WSAIORW(IOC_VENDOR, 39), with a DWORD version as input.
    private const int SioTcpInfo = unchecked((int)0xD8000027);
    private static readonly byte[] Version0 = new byte[4];

    internal static double? RoundTripTimeMs(Socket? socket)
    {
        if (!OperatingSystem.IsWindows() || socket is null) return null;

        // TCP_INFO_v0 has the same layout on x86, x64 and ARM64. RttUs follows
        // State, Mss, ConnectionTimeMs and the four-byte slot for TimestampsEnabled.
        const int size = 88, rttOffset = 20;
        var info = new byte[size];
        try
        {
            if (socket.IOControl(SioTcpInfo, Version0, info) < rttOffset + sizeof(uint)) return null;
            uint microseconds = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(rttOffset));
            return microseconds == uint.MaxValue ? null : microseconds / 1000.0;
        }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }
}
