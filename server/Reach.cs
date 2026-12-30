using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Mado;

/// <summary>
/// つなぐ先の生死の確認(docs/ping-wol.md)。TCP の接続と ICMP の echo を同時に試す。
/// 結果は少しの間使い回し、確かめている間に来た要求も同じものを待つ。何人が何度開いても、先へ送る量は増えない
/// </summary>
internal sealed class Reach(IReadOnlyList<Target> targets, Func<Target, Task<string>> probe, TimeProvider? time = null)
{
    /// <summary>つながった・本体だけ返事をした・返事が無い(画面の data-state)</summary>
    public const string Open = "open", Host = "host", None = "none";

    /// <summary>結果を使い回す時間</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(4);
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Lock gate = new();
    Task<Dictionary<string, string>>? last;
    long at;

    /// <summary>全部の先の結果(名前 → Open・Host・None)</summary>
    public Task<Dictionary<string, string>> Read()
    {
        lock (gate)
        {
            if (last is null || (last.IsCompleted && clock.GetElapsedTime(at) >= MaxAge)) last = All();
            return last;
        }
    }

    async Task<Dictionary<string, string>> All()
    {
        var states = await Task.WhenAll(targets.Select(probe));
        at = clock.GetTimestamp();
        return targets.Zip(states).ToDictionary(x => x.First.Name, x => x.Second);
    }

    /// <summary>host:port につながれば Open、断られたか ICMP だけ返れば Host、どちらも返らなければ None</summary>
    public static async Task<string> Probe(string host, int port)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        IPAddress[] ips;
        try
        {
            // DNS が返事をしないと、問い合わせそのものは ct で止まらない。待つほうを切り上げる
            ips = await Dns.GetHostAddressesAsync(host, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception e) when (e is SocketException or ArgumentException or OperationCanceledException)
        {
            return None;
        }
        var icmp = Icmp(ips[0], timeout.Token);
        var tcp = await Tcp(ips, port, timeout.Token);
        if (tcp != None)
        {
            // ICMP の返事は要らない
            timeout.Cancel();
            await icmp;
            return tcp;
        }
        return await icmp ? Host : None;
    }

    static async Task<string> Tcp(IPAddress[] ips, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(ips, port, ct);
            return Open;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return Host;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return None;
        }
    }

    /// <summary>
    /// ICMP の echo に返事があるか。.NET の Ping は Linux で権限(CAP_NET_RAW)か ping コマンドが要るので、
    /// Linux では権限の要らない datagram ソケットで送る(番号と checksum はカーネルが入れる)。使えなければ false で、TCP だけで決める
    /// </summary>
    internal static async Task<bool> Icmp(IPAddress ip, CancellationToken ct)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                using var ping = new Ping();
                return (await ping.SendPingAsync(ip, Timeout, cancellationToken: ct)).Status == IPStatus.Success;
            }
            var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
            using var socket = new Socket(ip.AddressFamily, SocketType.Dgram, v6 ? ProtocolType.IcmpV6 : ProtocolType.Icmp);
            await socket.ConnectAsync(new IPEndPoint(ip, 0), ct);
            var echo = new byte[8];
            echo[0] = (byte)(v6 ? 128 : 8);
            await socket.SendAsync(echo, ct);
            var reply = new byte[64];
            return await socket.ReceiveAsync(reply, ct) > 0 && reply[0] == (v6 ? 129 : 0);
        }
        catch (Exception e) when (e is SocketException or PingException or OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>同じ名前では、前の 1 回から every たつまで通さない</summary>
internal sealed class Cooldown(TimeSpan every, TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Dictionary<string, long> last = [];

    public bool Try(string name)
    {
        lock (last)
        {
            if (last.TryGetValue(name, out var at) && clock.GetElapsedTime(at) < every) return false;
            last[name] = clock.GetTimestamp();
            return true;
        }
    }
}
