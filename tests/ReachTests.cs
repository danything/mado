using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Mado.Tests;

/// <summary>生死の確認と Wake-on-LAN(docs/ping-wol.md)。通信は 127.0.0.1 の中だけ</summary>
[TestClass]
public class ReachTests
{
    public TestContext TestContext { get; set; } = null!;

    sealed class Clock : TimeProvider
    {
        public TimeSpan Now;
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    [TestMethod]
    public async Task つながれば_open_断られたら_host_名前が引けなければ_none()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        Assert.AreEqual(Reach.Open, await Reach.Probe("127.0.0.1", port));
        l.Stop();
        Assert.AreEqual(Reach.Host, await Reach.Probe("127.0.0.1", port));
        Assert.AreEqual(Reach.None, await Reach.Probe("mado.invalid", port));
        // 名前として長すぎるものも、ほかの先の結果を巻き込まない
        Assert.AreEqual(Reach.None, await Reach.Probe(new string('x', 300), port));
    }

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("::1")]
    public async Task ICMP_の返事を受ける(string host)
    {
        // カーネルの既定("1 0")では誰も送れない。docs/ping-wol.md の表
        if (OperatingSystem.IsLinux() && File.ReadAllText("/proc/sys/net/ipv4/ping_group_range").StartsWith('1')) Assert.Inconclusive("ping_group_range が閉じている");
        if (!NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(IPAddress.Parse(host)))) Assert.Inconclusive("アドレスが無い");
        Assert.IsTrue(await Reach.Icmp(IPAddress.Parse(host), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task 結果は使い回し_確かめている間の要求も同じものを待つ()
    {
        var clock = new Clock();
        var count = 0;
        var gate = new TaskCompletionSource();
        var reach = new Reach([new("a", "x", 1), new("b", "y", 1)], async t =>
        {
            Interlocked.Increment(ref count);
            await gate.Task;
            return t.Name == "a" ? Reach.Open : Reach.None;
        }, clock);
        var first = reach.Read();
        // 確かめるのに時間がかかっていても、重ねて送らない
        clock.Now = TimeSpan.FromMinutes(1);
        Assert.AreSame(first, reach.Read());
        gate.SetResult();
        var got = await first;
        Assert.AreEqual(Reach.Open, got["a"]);
        Assert.AreEqual(Reach.None, got["b"]);
        Assert.AreSame(first, reach.Read());
        Assert.AreEqual(2, count);
        clock.Now += Reach.MaxAge;
        await reach.Read();
        Assert.AreEqual(4, count);
    }

    [TestMethod]
    public void 同じ先には間を空ける()
    {
        var clock = new Clock();
        var c = new Cooldown(TimeSpan.FromSeconds(5), clock);
        Assert.IsTrue(c.Try("a"));
        Assert.IsFalse(c.Try("a"));
        Assert.IsTrue(c.Try("b"));
        clock.Now = TimeSpan.FromSeconds(5);
        Assert.IsTrue(c.Try("a"));
    }

    [TestMethod]
    [DataRow("00:00:5e:00:53:01", "00005E005301")]
    [DataRow("00-00-5E-00-53-01", "00005E005301")]
    [DataRow("00005E005301", "00005E005301")]
    [DataRow("00:00:5E:00:53", null)]
    [DataRow("00:00:5E:00:53:01:02:03", null)]
    [DataRow("00:00:5E:00:53:zz", null)]
    [DataRow("", null)]
    public void MAC_の形(string mac, string? want) => Assert.AreEqual(want, WakeOnLan.Normalize(mac));

    [TestMethod]
    public void マジックパケットは_FF_6_つと_MAC_16_回()
    {
        var p = WakeOnLan.Packet("00005E005301");
        Assert.AreEqual("FFFFFFFFFFFF" + string.Concat(Enumerable.Repeat("00005E005301", 16)), Convert.ToHexString(p));
    }

    [TestMethod]
    [DataRow("10.0.0.20", 24, "10.0.0.255")]
    [DataRow("10.0.5.20", 22, "10.0.7.255")]
    [DataRow("10.0.0.1", 30, "10.0.0.3")]
    public void ブロードキャストアドレス(string ip, int prefix, string want) =>
        Assert.AreEqual(IPAddress.Parse(want), WakeOnLan.Broadcast(IPAddress.Parse(ip), prefix));
}
