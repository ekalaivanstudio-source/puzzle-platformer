using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// Room codes for online co-op (GDD "COOP Connect": "the game generates a room code").
///
/// A code is the host's IPv4 address and port, packed into 48 bits and written in Crockford
/// base-32: ten characters shown as two groups of five, e.g. "1R8F0-2QH9X". Crockford's
/// alphabet has no I, L, O or U, and reading a code back treats I/L as 1 and O as 0, so a code
/// read out loud or typed in lower case still works.
///
/// The code reaches the host directly — same network, or a forwarded port. Joining across the
/// internet without port forwarding needs a relay service; <see cref="CoopNetSession"/> keeps
/// the transport behind one class so a relay (e.g. Unity Relay join codes) can replace it.
/// </summary>
public static class CoopRoomCode
{
    private const string k_Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>Encodes an address and port as a room code.</summary>
    public static string Encode(IPAddress address, int port)
    {
        byte[] ip = address.MapToIPv4().GetAddressBytes();
        ulong v = ((ulong)ip[0] << 40) | ((ulong)ip[1] << 32) | ((ulong)ip[2] << 24) | ((ulong)ip[3] << 16) | (ushort)port;

        var sb = new StringBuilder(11);
        for (int i = 9; i >= 0; i--)
        {
            sb.Append(k_Alphabet[(int)((v >> (i * 5)) & 31)]);
            if (i == 5) sb.Append('-');
        }
        return sb.ToString();
    }

    /// <summary>Decodes a room code. False for anything that is not one.</summary>
    public static bool TryDecode(string code, out IPAddress address, out int port)
    {
        address = null;
        port = 0;
        if (string.IsNullOrWhiteSpace(code)) return false;

        ulong v = 0;
        int digits = 0;
        foreach (char raw in code.ToUpperInvariant())
        {
            char c = raw == 'O' ? '0' : raw == 'I' || raw == 'L' ? '1' : raw;
            if (c == '-' || c == ' ') continue;
            int d = k_Alphabet.IndexOf(c);
            if (d < 0) return false;
            v = (v << 5) | (uint)d;
            digits++;
        }
        if (digits != 10) return false;

        address = new IPAddress(new[] { (byte)(v >> 40), (byte)(v >> 32), (byte)(v >> 24), (byte)(v >> 16) });
        port = (int)(v & 0xFFFF);
        return port > 0;
    }

    /// <summary>
    /// The address other machines on this network can reach this one at: the first IPv4
    /// address of an interface that is up and not loopback. Loopback when there is none, which
    /// still lets a second copy of the game on the same machine join.
    /// </summary>
    public static IPAddress LocalAddress()
    {
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;   // link-local: no DHCP answer
                    return ua.Address;
                }
            }
        }
        catch (Exception) { /* fall through */ }
        return IPAddress.Loopback;
    }
}
