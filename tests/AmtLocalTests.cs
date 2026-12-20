using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Mado.Tests.AmtTests;

namespace Mado.Tests;

/// <summary>
/// AMT の中からの道(docs/amt-local.md)。設定の machine と key_sha256、どちらの道を使うか(担当)、
/// エージェント経由の WS-Man(AgentHub.OpenAmt と AmtWsman の Inside)
/// </summary>
[TestClass]
public class AmtLocalTests
{
    public TestContext TestContext { get; set; } = null!;

    static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    static readonly string KeySha = Convert.ToHexString(SHA256.HashData(Key));

    static Config Load(string targets)
    {
        var dir = Directory.CreateTempSubdirectory("mado-config-").FullName;
        var file = Path.Combine(dir, "mado.json");
        File.WriteAllText(file, $$"""
            {
              "host": "md.example.com",
              "acme": { "email": "a@example.com" },
              "oidc": { "issuer": "https://idp.example.com", "client_id": "id", "client_secret": "s" },
              "targets": [{{targets}}]
            }
            """);
        return Config.Load(["--config", file]);
    }

    static void Fails(string targets, string contains) =>
        Assert.Contains(contains, Assert.ThrowsExactly<ConfigException>(() => Load(targets)).Message);

    [TestMethod]
    public void machine_と鍵を書いた_AMT_の先は中のエージェントが名乗れる()
    {
        var c = Load($$"""{ "name": "Z440(AMT)", "type": "amt", "host": "10.0.0.3", "machine": "main", "key_sha256": "{{KeySha.ToLowerInvariant()}}" }""");
        var amt = c.Amt("Z440(AMT)")!;
        Assert.AreEqual("main", amt.Machine);
        Assert.AreEqual(KeySha, amt.KeySha256);
        var agent = c.AgentIdentity("main")!;
        Assert.AreEqual(TargetKind.Agent, agent.Kind);
        Assert.AreEqual(KeySha, agent.KeySha256);
        // 一覧の名前では名乗れない。agent の先でもない(RDP の先として一覧に出ない)
        Assert.IsNull(c.AgentIdentity("Z440(AMT)"));
        Assert.IsNull(c.Agent("main"));
    }

    [TestMethod]
    public void host_の無い_AMT_の先は中からだけで鍵が要る()
    {
        var c = Load($$"""{ "name": "pc", "type": "amt", "machine": "pc", "key_sha256": "{{KeySha}}" }""");
        Assert.AreEqual("", c.Amt("pc")!.Host);
        Assert.AreEqual(KeySha, c.AgentIdentity("pc")!.KeySha256);
        // 名前の既定は machine
        Assert.AreEqual("pc", Load($$"""{ "type": "amt", "machine": "pc", "key_sha256": "{{KeySha}}" }""").Targets[0].Name);
        Fails("""{ "name": "pc", "type": "amt", "machine": "pc" }""", "host が無いので");
        // host があれば鍵は無くてよい(machine は自分の機械かの判定にだけ使う)
        Assert.IsNull(Load("""{ "name": "z", "type": "amt", "host": "10.0.0.3", "machine": "main" }""").AgentIdentity("main"));
    }

    [TestMethod]
    public void agent_の先と同じ名前の_machine_はその鍵を使う()
    {
        var c = Load($$"""
            { "name": "PC1", "type": "agent", "key_sha256": "{{KeySha}}" },
            { "name": "PC1(AMT)", "type": "amt", "host": "10.0.0.9", "machine": "PC1" }
            """);
        Assert.AreEqual(KeySha, c.AgentIdentity("PC1")!.KeySha256);
    }

    [TestMethod]
    public void 間違った書き方は止める()
    {
        Fails("""{ "name": "a", "type": "amt" }""", "host か machine");
        Fails($$"""{ "name": "a", "type": "amt", "host": "10.0.0.3", "key_sha256": "{{KeySha}}" }""", "machine と一緒");
        Fails("""{ "name": "a", "type": "amt", "machine": "m", "key_sha256": "zz" }""", "key_sha256");
        Fails("""{ "name": "a", "type": "amt", "host": "10.0.0.3", "machine": "" }""", "machine は空");
        Fails("""{ "name": "a", "host": "10.0.0.5", "machine": "m" }""", "machine は type が amt");
        Fails("""{ "name": "a", "type": "agent", "key_sha256": "{{KeySha}}", "machine": "m" }""".Replace("{{KeySha}}", KeySha), "name と key_sha256 だけ");
        // 同じ名前に鍵が 2 か所
        Fails($$"""
            { "name": "PC1", "type": "agent", "key_sha256": "{{KeySha}}" },
            { "name": "PC1(AMT)", "type": "amt", "machine": "PC1", "key_sha256": "{{KeySha}}" }
            """, "2 か所");
        Fails($$"""
            { "name": "A", "type": "amt", "machine": "m", "key_sha256": "{{KeySha}}" },
            { "name": "B", "type": "amt", "machine": "m", "key_sha256": "{{new string('0', 64)}}" }
            """, "2 か所");
    }

    [TestMethod]
    public void 担当は外からが先で_自分の機械なら中から()
    {
        var c = Load("""{ "name": "z", "type": "amt", "host": "10.0.0.3", "machine": "main" }""");
        var z = c.Amt("z")!;
        bool None(string _) => false;
        bool Main(string m) => m == "main";
        // 別の機械の mado: 外から
        Assert.AreEqual(AmtRoute.Outside, (c with { Machine = "OD00" }).RouteOf(z, Main));
        // 同じ機械の mado(大文字と小文字は区別しない): エージェントがいれば中から、いなければ届かない
        Assert.AreEqual(AmtRoute.Inside, (c with { Machine = "MAIN" }).RouteOf(z, Main));
        Assert.AreEqual(AmtRoute.None, (c with { Machine = "main" }).RouteOf(z, None));
        // host が無ければ、どの mado でも中からだけ
        var inside = z with { Host = "" };
        Assert.AreEqual(AmtRoute.Inside, (c with { Machine = "OD00" }).RouteOf(inside, Main));
        Assert.AreEqual(AmtRoute.None, (c with { Machine = "OD00" }).RouteOf(inside, None));
        // machine の無い AMT の先は今までどおり外から
        Assert.AreEqual(AmtRoute.Outside, (c with { Machine = "main" }).RouteOf(z with { Machine = null }, None));
    }

    [TestMethod]
    public void mado_の機械の名前は_MADO_MACHINE_か_OS_のホスト名()
    {
        Assert.AreEqual("main", Config.MachineOf("main"));
        Assert.AreEqual(Environment.MachineName, Config.MachineOf(null));
        Assert.AreEqual(Environment.MachineName, Config.MachineOf(""));
    }

    // ---- エージェント経由の WS-Man ----

    static readonly Target Main = new("main", "", 0, TargetKind.Agent, KeySha256: KeySha);
    static readonly Target Z440 = new("Z440(AMT)", "", Target.AmtHttp, TargetKind.Amt, Machine: "main");

    static async Task<(WebSocket Server, WebSocket Client)> Pair()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var c = new TcpClient();
        var connect = c.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)l.LocalEndpoint).Port);
        var s = await l.AcceptTcpClientAsync();
        await connect;
        l.Stop();
        return (WebSocket.CreateFromStream(s.GetStream(), new WebSocketCreationOptions { IsServer = true }),
            WebSocket.CreateFromStream(c.GetStream(), new WebSocketCreationOptions { IsServer = false }));
    }

    /// <summary>
    /// 偽のエージェント。/agent の依頼を読み、{"amt":"&lt;id&gt;"} なら中継の口を張って、ME の位置(偽の AMT の port)へバイトを流す。
    /// 見た依頼を残す
    /// </summary>
    static async Task FakeAgent(AgentHub hub, WebSocket control, int mePort, List<AgentMessage> seen, CancellationToken ct)
    {
        var buf = new byte[4096];
        while (true)
        {
            WebSocketReceiveResult r;
            try { r = await control.ReceiveAsync(buf, ct); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { return; }
            if (r.MessageType == WebSocketMessageType.Close) return;
            var m = JsonSerializer.Deserialize(Encoding.UTF8.GetString(buf, 0, r.Count), AgentJson.Default.AgentMessage)!;
            lock (seen) seen.Add(m);
            if (m.Amt is not { } id) continue;
            _ = Task.Run(async () =>
            {
                var (rs, rc) = await Pair();
                var attached = hub.Claim(Main, id)!.Attach(rs);
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(System.Net.IPAddress.Loopback, mePort);
                await Relay.Splice(new WebSocketChannel(rc), tcp.GetStream(), CancellationToken.None);
                await attached;
            }, ct);
        }
    }

    [TestMethod]
    public async Task 中からの_WS_Man_はエージェントの中継を通って_Digest_のまま届く()
    {
        var logs = new List<string>();
        var hub = new AgentHub(n => n == "main" ? Main : null, m => { lock (logs) logs.Add(m); });
        var (s, c) = await Pair();
        using var stop = new CancellationTokenSource();
        var control = hub.RunControl(Main, s, stop.Token, amt: true);
        Assert.IsTrue(hub.HasAmt("main"));
        using var amt = new FakeAmtHttp();
        var seen = new List<AgentMessage>();
        var agent = FakeAgent(hub, c, amt.Port, seen, stop.Token);

        using var wsman = new AmtWsman(hub.OpenAmt);
        var body = "<Envelope/>"u8.ToArray();
        var first = await wsman.Send(Z440, AmtRoute.Inside, null, null, body, TestContext.CancellationToken);
        Assert.AreEqual(401, first.Status);
        var ok = await wsman.Send(Z440, AmtRoute.Inside, Authorization(amt.Nonce, Pass), null, body, TestContext.CancellationToken);
        Assert.AreEqual(200, ok.Status);
        Assert.IsTrue(amt.Paths.All(p => p == "/wsman"));
        // 依頼は {"amt":"<id>"} だけで、宛先は入っていない(エージェントが決める)
        lock (seen) Assert.IsTrue(seen.All(m => m is { Amt: not null, Relay: null, Rtc: null }));
        lock (logs) Assert.Contains(l => l.Contains("amt relay to main"), logs);

        wsman.Dispose();
        await stop.CancelAsync();
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await agent.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 中からの要求が重なっても_1_本ずつ順に通る()
    {
        var hub = new AgentHub(n => n == "main" ? Main : null, _ => { });
        var (s, c) = await Pair();
        using var stop = new CancellationTokenSource();
        var control = hub.RunControl(Main, s, stop.Token, amt: true);
        using var amt = new FakeAmtHttp();
        var seen = new List<AgentMessage>();
        var agent = FakeAgent(hub, c, amt.Port, seen, stop.Token);
        using var wsman = new AmtWsman(hub.OpenAmt);
        // 2 つのブラウザが同時に開いたとき。口は 1 本なので、後の要求は前が終わるのを待って同じように通る
        var body = "<Envelope/>"u8.ToArray();
        var all = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => wsman.Send(Z440, AmtRoute.Inside, null, null, body, TestContext.CancellationToken)));
        Assert.IsTrue(all.All(r => r.Status == 401));
        wsman.Dispose();
        await stop.CancelAsync();
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await agent.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 中からはエージェントが_amt_を付けていなければ_503()
    {
        var hub = new AgentHub(n => n == "main" ? Main : null, _ => { });
        var e = await Assert.ThrowsExactlyAsync<AgentUnavailable>(() => hub.OpenAmt("main", TestContext.CancellationToken));
        Assert.AreEqual(503, e.Status);

        var (s, _) = await Pair();
        using var stop = new CancellationTokenSource();
        var control = hub.RunControl(Main, s, stop.Token);
        Assert.IsFalse(hub.HasAmt("main"));
        e = await Assert.ThrowsExactlyAsync<AgentUnavailable>(() => hub.OpenAmt("main", TestContext.CancellationToken));
        Assert.AreEqual(503, e.Status);
        await stop.CancelAsync();
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 中継を張りに来なければ_504()
    {
        var hub = new AgentHub(n => n == "main" ? Main : null, _ => { }, relayWait: TimeSpan.FromMilliseconds(200));
        var (s, _) = await Pair();
        using var stop = new CancellationTokenSource();
        var control = hub.RunControl(Main, s, stop.Token, amt: true);
        var e = await Assert.ThrowsExactlyAsync<AgentUnavailable>(() => hub.OpenAmt("main", TestContext.CancellationToken));
        Assert.AreEqual(504, e.Status);
        await stop.CancelAsync();
        await control.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }
}
