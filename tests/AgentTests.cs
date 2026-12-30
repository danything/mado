using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Mado.Tests.RelayTests;

namespace Mado.Tests;

/// <summary>
/// エージェントの先への中継(AgentHub)。WebSocket は手元の TCP の上に両端を作る。
/// エージェントの側は本物と同じく、回された口で Relay.Run を動かす(agent/AgentService.cs)
/// </summary>
[TestClass]
public class AgentTests
{
    public TestContext TestContext { get; set; } = null!;

    static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    static readonly string Auth = "Bearer " + Convert.ToBase64String(Key);
    static readonly Target Od00 = new("OD00", "", 0, TargetKind.Agent, KeySha256: Convert.ToHexString(SHA256.HashData(Key)));
    static readonly Target Other = new("other", "", 0, TargetKind.Agent, KeySha256: new string('0', 64));

    static AgentHub Hub(List<string>? logs = null, TimeSpan? wait = null) =>
        new(name => new[] { Od00, Other }.FirstOrDefault(t => t.Name == name), m => { if (logs is not null) lock (logs) logs.Add(m); }, wait);

    /// <summary>手元の TCP の上の WebSocket の両端。Server は mado の側、Client はエージェントの側</summary>
    static async Task<(WebSocket Server, WebSocket Client)> Pair()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var c = new TcpClient();
        var connect = c.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        var s = await l.AcceptTcpClientAsync();
        await connect;
        l.Stop();
        return (WebSocket.CreateFromStream(s.GetStream(), new WebSocketCreationOptions { IsServer = true }),
            WebSocket.CreateFromStream(c.GetStream(), new WebSocketCreationOptions { IsServer = false }));
    }

    /// <summary>/agent で来た中継の依頼の id を読む</summary>
    static async Task<string> ReadRelayId(WebSocket agent)
    {
        var buf = new byte[1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var r = await agent.ReceiveAsync(buf, cts.Token);
        return JsonSerializer.Deserialize(Encoding.UTF8.GetString(buf, 0, r.Count), AgentJson.Default.AgentMessage)!.Relay!;
    }

    static async Task<ulong> ErrorStatus(FakeChannel ch)
    {
        var resp = await ch.TakePdu();
        var error = Der.ReadAll(resp.Value).First(f => f.Tag == Der.Context(1));
        var status = Der.ReadAll(Der.Read(error.Value)!.Value.Value).First(f => f.Tag == Der.Context(1));
        return Der.ReadInteger(Der.Read(status.Value)!.Value);
    }

    [TestMethod]
    public async Task 名前と鍵の_SHA_256_が合うときだけ通す()
    {
        var hub = Hub();
        Assert.AreEqual(Od00, hub.Authenticate("OD00", Auth));
        Assert.IsNull(hub.Authenticate("other", Auth));
        Assert.IsNull(hub.Authenticate("nope", Auth));
        Assert.IsNull(hub.Authenticate(null, Auth));
        Assert.IsNull(hub.Authenticate("OD00", null));
        Assert.IsNull(hub.Authenticate("OD00", Convert.ToBase64String(Key)));
        Assert.IsNull(hub.Authenticate("OD00", "Bearer !!"));
        Assert.IsNull(hub.Authenticate("OD00", "Bearer " + Convert.ToBase64String(new byte[32])));
    }

    [TestMethod]
    public async Task 同じ名前の_2_本目が来たら古いほうを閉じる()
    {
        var logs = new List<string>();
        var hub = Hub(logs);
        var (s1, c1) = await Pair();
        var first = hub.RunControl(Od00, s1, CancellationToken.None);
        Assert.IsTrue(hub.IsOnline("OD00"));
        var (s2, c2) = await Pair();
        var second = hub.RunControl(Od00, s2, CancellationToken.None);
        await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.IsTrue(hub.IsOnline("OD00"));
        Assert.IsFalse(second.IsCompleted);
        // 古いほうが閉じても、新しいほうは外さない
        Assert.IsTrue(hub.IsOnline("OD00"));

        await c2.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.IsFalse(hub.IsOnline("OD00"));
        Assert.Contains("agent open: OD00(前の接続を閉じる)", logs);
        c1.Dispose();
    }

    [TestMethod]
    public async Task エージェントの先でなければ回さない()
    {
        var hub = Hub();
        var ch = new FakeChannel();
        Assert.IsFalse(await hub.Divert(new Target("pc", "127.0.0.1", 3389), ch, [], _ => { }, CancellationToken.None));
        Assert.IsFalse(ch.Closed);
    }

    [TestMethod]
    public async Task エージェントがいなければ_503()
    {
        var logs = new List<string>();
        var ch = new FakeChannel();
        Assert.IsTrue(await Hub().Divert(Od00, ch, [], logs.Add, CancellationToken.None));
        Assert.AreEqual(503UL, await ErrorStatus(ch));
        Assert.IsTrue(ch.Closed);
        Assert.Contains("offline", logs.Single());
    }

    [TestMethod]
    public async Task エージェントが中継を張りに来なければ_504_で_id_も消える()
    {
        var hub = Hub(wait: TimeSpan.FromMilliseconds(200));
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None);
        var ch = new FakeChannel();
        var divert = hub.Divert(Od00, ch, [], _ => { }, CancellationToken.None);
        var id = await ReadRelayId(c);
        await divert.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.AreEqual(504UL, await ErrorStatus(ch));
        Assert.IsNull(hub.Claim(Od00, id));
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 中継の_id_は出したエージェントが_1_度だけ使える()
    {
        var hub = Hub();
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None);
        var ch = new FakeChannel();
        var divert = hub.Divert(Od00, ch, [1, 2, 3], _ => { }, CancellationToken.None);
        var id = await ReadRelayId(c);
        Assert.IsNull(hub.Claim(Other, id));
        var relay = hub.Claim(Od00, id);
        Assert.IsNotNull(relay);
        Assert.IsNull(hub.Claim(Od00, id));

        // 受けた要求のバイトがそのまま届き、あとは両方向に流れる
        var (rs, rc) = await Pair();
        var attached = relay!.Attach(rs);
        var agent = new WebSocketChannel(rc);
        var buf = new byte[16];
        Assert.AreEqual(3, await agent.ReceiveAsync(buf, CancellationToken.None));
        Assert.IsTrue(buf[..3].SequenceEqual(new byte[] { 1, 2, 3 }));
        await agent.SendAsync("back"u8.ToArray(), CancellationToken.None);
        Assert.AreEqual("back", Encoding.ASCII.GetString(await ch.Take(4)));

        ch.End();
        await divert.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await attached.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.IsTrue(ch.Closed);
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    /// <summary>ブラウザ → mado(Relay.Run と Divert)→ エージェント(Relay.Run)→ 偽の RDP。RDCleanPath の応答と、その後のバイトが通る</summary>
    [TestMethod]
    public async Task ブラウザからエージェントの先の_RDP_まで通る()
    {
        var hub = Hub();
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None);
        var (l, rdpTarget) = Listen();
        using var cert = SelfSigned();
        var rdp = FakeRdp(l, 0x02, cert);

        var browser = new FakeChannel();
        var mado = Relay.Run(browser, auth => auth == "tok" ? Od00 : null, _ => { }, CancellationToken.None, divert: hub.Divert);
        browser.Feed(Request("tok", X224Request));
        // エージェント: 依頼を受けて中継の口を張り、proxy_auth は見ずに 127.0.0.1 の RDP へ
        var id = await ReadRelayId(c);
        var (rs, rc) = await Pair();
        var attached = hub.Claim(Od00, id)!.Attach(rs);
        var agent = Relay.Run(new WebSocketChannel(rc), _ => rdpTarget, _ => { }, CancellationToken.None);

        var resp = await browser.TakePdu();
        Assert.Contains(f => f.Tag == Der.Context(7), Der.ReadAll(resp.Value));
        browser.Feed("hi"u8.ToArray());
        Assert.AreEqual("HI", Encoding.ASCII.GetString(await browser.Take(2)));

        browser.End();
        await mado.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await attached.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await agent.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        l.Stop();
        await rdp.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    // ---- WebRTC の offer と answer(AgentHub.Offer)----

    static AgentHub RtcHub(TimeSpan? answerWait = null) =>
        new(name => new[] { Od00, Other }.FirstOrDefault(t => t.Name == name), _ => { }, answerWait: answerWait);

    /// <summary>/agent で来た offer を読む</summary>
    static async Task<RtcOffer> ReadOffer(WebSocket agent)
    {
        var buf = new byte[AgentProtocol.MaxMessage];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var r = await agent.ReceiveAsync(buf, cts.Token);
        return JsonSerializer.Deserialize(Encoding.UTF8.GetString(buf, 0, r.Count), AgentJson.Default.AgentMessage)!.Rtc!;
    }

    static Task Reply(WebSocket agent, RtcAnswer answer) =>
        agent.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new AgentReply(answer), AgentJson.Default.AgentReply),
            WebSocketMessageType.Text, true, CancellationToken.None);

    [TestMethod]
    public async Task offer_はエージェントに回り_answer_が返る()
    {
        var hub = RtcHub();
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None, rtc: true);
        var offer = hub.Offer(Od00, "v=0 offer", ["stun:stun.example:3478"], CancellationToken.None);
        var got = await ReadOffer(c);
        Assert.AreEqual("v=0 offer", got.Sdp);
        Assert.AreSequenceEqual(["stun:stun.example:3478"], got.Stun);
        await Reply(c, new RtcAnswer(got.Id, Sdp: "v=0 answer"));
        var r = await offer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.AreEqual(new RtcResult(200, "v=0 answer"), r);
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task エージェントがいなければ_503_で_WebRTC_に答えられなければ_501()
    {
        var hub = RtcHub();
        Assert.AreEqual(503, (await hub.Offer(Od00, "v=0", [], CancellationToken.None)).Status);
        var (s, c) = await Pair();
        // v0.20 のエージェントは X-Mado-Agent-Features を付けない。offer を送らずにすぐ断る
        var control = hub.RunControl(Od00, s, CancellationToken.None);
        Assert.AreEqual(501, (await hub.Offer(Od00, "v=0", [], CancellationToken.None)).Status);
        Assert.AreEqual(404, (await hub.Offer(new Target("pc", "127.0.0.1", 3389), "v=0", [], CancellationToken.None)).Status);
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 作れなければ_502_で_answer_が来なければ_504()
    {
        var hub = RtcHub(TimeSpan.FromMilliseconds(300));
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None, rtc: true);
        var failed = hub.Offer(Od00, "v=0", [], CancellationToken.None);
        await Reply(c, new RtcAnswer((await ReadOffer(c)).Id, Error: "libdatachannel を読めない"));
        Assert.AreEqual(new RtcResult(502, Error: "libdatachannel を読めない"), await failed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken));

        var silent = hub.Offer(Od00, "v=0", [], CancellationToken.None);
        var id = (await ReadOffer(c)).Id;
        Assert.AreEqual(504, (await silent.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken)).Status);
        // 待ち終えた id への answer は捨てる(接続は切らない)
        await Reply(c, new RtcAnswer(id, Sdp: "late"));
        Assert.IsTrue(hub.IsOnline("OD00"));
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ほかのエージェントへの_offer_には答えられない()
    {
        var hub = RtcHub(TimeSpan.FromMilliseconds(500));
        var (s1, c1) = await Pair();
        var (s2, c2) = await Pair();
        var od00 = hub.RunControl(Od00, s1, CancellationToken.None, rtc: true);
        var other = hub.RunControl(Other, s2, CancellationToken.None, rtc: true);
        var offer = hub.Offer(Od00, "v=0", [], CancellationToken.None);
        var id = (await ReadOffer(c1)).Id;
        await Reply(c2, new RtcAnswer(id, Sdp: "forged"));
        Assert.AreEqual(504, (await offer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken)).Status);
        await c1.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await c2.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Task.WhenAll(od00, other).WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 起動の依頼は_MAC_だけを送り_送れなければ理由を返す()
    {
        var hub = RtcHub(TimeSpan.FromMilliseconds(300));
        var offline = await Assert.ThrowsAsync<AgentUnavailable>(() => hub.Wake("OD00", "00005E005301", CancellationToken.None));
        Assert.AreEqual(503, offline.Status);

        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None, wol: true);
        async Task<WakeRequest> Read()
        {
            var buf = new byte[4096];
            var r = await c.ReceiveAsync(buf, TestContext.CancellationToken);
            return JsonSerializer.Deserialize(Encoding.UTF8.GetString(buf, 0, r.Count), AgentJson.Default.AgentMessage)!.Wake!;
        }
        var sent = hub.Wake("OD00", "00005E005301", CancellationToken.None);
        var got = await Read();
        Assert.AreEqual("00005E005301", got.Mac);
        await Reply(c, new RtcAnswer(got.Id));
        await sent.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);

        var failed = hub.Wake("OD00", "00005E005301", CancellationToken.None);
        await Reply(c, new RtcAnswer((await Read()).Id, Error: "だめ"));
        var e = await Assert.ThrowsAsync<AgentUnavailable>(() => failed);
        Assert.AreEqual(502, e.Status);
        Assert.Contains("だめ", e.Message);

        var silent = await Assert.ThrowsAsync<AgentUnavailable>(() => hub.Wake("OD00", "00005E005301", CancellationToken.None));
        Assert.AreEqual(504, silent.Status);
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 古いエージェントには起動を頼まず_501()
    {
        var hub = RtcHub();
        var (s, c) = await Pair();
        // v0.24 までのエージェントは wol を知らせない
        var control = hub.RunControl(Od00, s, CancellationToken.None, rtc: true, amt: true);
        var e = await Assert.ThrowsAsync<AgentUnavailable>(() => hub.Wake("OD00", "00005E005301", CancellationToken.None));
        Assert.AreEqual(501, e.Status);
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task offer_の候補から_PC_の中と同じリンクへ向くものを落とす()
    {
        string Cand(string addr) => $"a=candidate:1 1 udp 2122260223 {addr} 50000 typ host generation 0";
        var sdp = string.Join("\r\n",
            "v=0", "m=application 9 UDP/DTLS/SCTP webrtc-datachannel",
            Cand("192.168.1.10"), Cand("203.0.113.5"), Cand("2001:db8::1"), Cand("abcd-1234.local"),
            Cand("127.0.0.1"), Cand("::1"), Cand("169.254.1.1"), Cand("fe80::1"), Cand("224.0.0.1"), Cand("ff02::1"),
            Cand("0.0.0.0"), Cand("255.255.255.255"), Cand("::ffff:127.0.0.1"), Cand("not-an-ip"), "a=candidate:broken",
            "a=end-of-candidates", "");
        var got = RtcCandidates.Filter(sdp).Split("\r\n");
        Assert.AreSequenceEqual(["192.168.1.10", "203.0.113.5", "2001:db8::1", "abcd-1234.local"], got.Where(l => l.StartsWith("a=candidate:")).Select(l => l.Split(' ')[4]));
        Assert.Contains("a=end-of-candidates", got);
        Assert.AreEqual("v=0", got[0]);

        var many = string.Join("\r\n", Enumerable.Range(1, 30).Select(i => Cand($"10.0.0.{i}")));
        Assert.HasCount(RtcCandidates.MaxCandidates, RtcCandidates.Filter(many).Split("\r\n"));
    }
}
