using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Mado;

/// <summary>
/// Wake-on-LAN のマジックパケットを送る(docs/ping-wol.md)。このファイルはエージェントも使う。
/// 送る先は、この機械の IPv4 のネットワークすべてのブロードキャストアドレスに決まっていて、選べるのは MAC だけ
/// </summary>
internal static class WakeOnLan
{
    /// <summary>MAC を 16 進 12 文字にする。区切りは : か -(無くてもよい)。形が違えば null</summary>
    public static string? Normalize(string? mac) =>
        PhysicalAddress.TryParse(mac, out var a) && a.GetAddressBytes().Length == 6 ? a.ToString() : null;

    /// <summary>FF を 6 つと、MAC を 16 回</summary>
    public static byte[] Packet(string mac)
    {
        var address = PhysicalAddress.Parse(mac).GetAddressBytes();
        var packet = new byte[6 + 16 * address.Length];
        packet.AsSpan(0, 6).Fill(0xff);
        for (var i = 6; i < packet.Length; i += address.Length) address.CopyTo(packet, i);
        return packet;
    }

    /// <summary>ネットワークごとに 1 つ送る。どこにも送れなければ IOException</summary>
    public static async Task Send(string mac, CancellationToken ct)
    {
        var packet = Packet(mac);
        var sent = 0;
        string? error = null;
        foreach (var (local, broadcast) in Networks())
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                await udp.SendAsync(packet, new IPEndPoint(broadcast, 9), ct);
                sent++;
            }
            catch (SocketException e)
            {
                error = e.Message;
            }
        }
        if (sent == 0) throw new IOException($"起動の合図を送れません({error ?? "LAN につながっていません"})");
    }

    static IEnumerable<(IPAddress Local, IPAddress Broadcast)> Networks() =>
        from nic in NetworkInterface.GetAllNetworkInterfaces()
        where nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
        from a in nic.GetIPProperties().UnicastAddresses
        // /31 と /32 にブロードキャストは無い
        where a.Address.AddressFamily == AddressFamily.InterNetwork && a.PrefixLength is > 0 and <= 30
        select (a.Address, Broadcast(a.Address, a.PrefixLength));

    internal static IPAddress Broadcast(IPAddress address, int prefix)
    {
        var b = address.GetAddressBytes();
        for (var i = prefix; i < 32; i++) b[i / 8] |= (byte)(0x80 >> (i % 8));
        return new IPAddress(b);
    }
}
