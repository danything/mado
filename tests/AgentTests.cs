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
public class AgentTests
{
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

    [Test]
    public async Task 名前と鍵の_SHA_256_が合うときだけ通す()
    {
        var hub = Hub();
        await Assert.That(hub.Authenticate("OD00", Auth)).IsEqualTo(Od00);
        await Assert.That(hub.Authenticate("other", Auth)).IsNull();
        await Assert.That(hub.Authenticate("nope", Auth)).IsNull();
        await Assert.That(hub.Authenticate(null, Auth)).IsNull();
        await Assert.That(hub.Authenticate("OD00", null)).IsNull();
        await Assert.That(hub.Authenticate("OD00", Convert.ToBase64String(Key))).IsNull();
        await Assert.That(hub.Authenticate("OD00", "Bearer !!")).IsNull();
        await Assert.That(hub.Authenticate("OD00", "Bearer " + Convert.ToBase64String(new byte[32]))).IsNull();
    }

    [Test]
    public async Task 同じ名前の_2_本目が来たら古いほうを閉じる()
    {
        var logs = new List<string>();
        var hub = Hub(logs);
        var (s1, c1) = await Pair();
        var first = hub.RunControl(Od00, s1, CancellationToken.None);
        await Assert.That(hub.IsOnline("OD00")).IsTrue();
        var (s2, c2) = await Pair();
        var second = hub.RunControl(Od00, s2, CancellationToken.None);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(hub.IsOnline("OD00")).IsTrue();
        await Assert.That(second.IsCompleted).IsFalse();
        // 古いほうが閉じても、新しいほうは外さない
        await Assert.That(hub.IsOnline("OD00")).IsTrue();

        await c2.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(hub.IsOnline("OD00")).IsFalse();
        await Assert.That(logs).Contains("agent open: OD00(前の接続を閉じる)");
        c1.Dispose();
    }

    [Test]
    public async Task エージェントの先でなければ回さない()
    {
        var hub = Hub();
        var ch = new FakeChannel();
        await Assert.That(await hub.Divert(new Target("pc", "127.0.0.1", 3389), ch, [], _ => { }, CancellationToken.None)).IsFalse();
        await Assert.That(ch.Closed).IsFalse();
    }

    [Test]
    public async Task エージェントがいなければ_503()
    {
        var logs = new List<string>();
        var ch = new FakeChannel();
        await Assert.That(await Hub().Divert(Od00, ch, [], logs.Add, CancellationToken.None)).IsTrue();
        await Assert.That(await ErrorStatus(ch)).IsEqualTo(503UL);
        await Assert.That(ch.Closed).IsTrue();
        await Assert.That(logs.Single()).Contains("offline");
    }

    [Test]
    public async Task エージェントが中継を張りに来なければ_504_で_id_も消える()
    {
        var hub = Hub(wait: TimeSpan.FromMilliseconds(200));
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None);
        var ch = new FakeChannel();
        var divert = hub.Divert(Od00, ch, [], _ => { }, CancellationToken.None);
        var id = await ReadRelayId(c);
        await divert.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await ErrorStatus(ch)).IsEqualTo(504UL);
        await Assert.That(hub.Claim(Od00, id)).IsNull();
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task 中継の_id_は出したエージェントが_1_度だけ使える()
    {
        var hub = Hub();
        var (s, c) = await Pair();
        var control = hub.RunControl(Od00, s, CancellationToken.None);
        var ch = new FakeChannel();
        var divert = hub.Divert(Od00, ch, [1, 2, 3], _ => { }, CancellationToken.None);
        var id = await ReadRelayId(c);
        await Assert.That(hub.Claim(Other, id)).IsNull();
        var relay = hub.Claim(Od00, id);
        await Assert.That(relay).IsNotNull();
        await Assert.That(hub.Claim(Od00, id)).IsNull();

        // 受けた要求のバイトがそのまま届き、あとは両方向に流れる
        var (rs, rc) = await Pair();
        var attached = relay!.Attach(rs);
        var agent = new WebSocketChannel(rc);
        var buf = new byte[16];
        await Assert.That(await agent.ReceiveAsync(buf, CancellationToken.None)).IsEqualTo(3);
        await Assert.That(buf[..3].SequenceEqual(new byte[] { 1, 2, 3 })).IsTrue();
        await agent.SendAsync("back"u8.ToArray(), CancellationToken.None);
        await Assert.That(Encoding.ASCII.GetString(await ch.Take(4))).IsEqualTo("back");

        ch.End();
        await divert.WaitAsync(TimeSpan.FromSeconds(10));
        await attached.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(ch.Closed).IsTrue();
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>ブラウザ → mado(Relay.Run と Divert)→ エージェント(Relay.Run)→ 偽の RDP。RDCleanPath の応答と、その後のバイトが通る</summary>
    [Test]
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
        await Assert.That(Der.ReadAll(resp.Value).Any(f => f.Tag == Der.Context(7))).IsTrue();
        browser.Feed("hi"u8.ToArray());
        await Assert.That(Encoding.ASCII.GetString(await browser.Take(2))).IsEqualTo("HI");

        browser.End();
        await mado.WaitAsync(TimeSpan.FromSeconds(10));
        await attached.WaitAsync(TimeSpan.FromSeconds(10));
        await agent.WaitAsync(TimeSpan.FromSeconds(10));
        l.Stop();
        await rdp.WaitAsync(TimeSpan.FromSeconds(10));
        await c.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await control.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
