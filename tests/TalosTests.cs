using System.Text.Json.Nodes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace Mado.Tests;

/// <summary>
/// Talos のダッシュボード。設定の読み込み、talosconfig の期限、ダッシュボードの中身(CPU とプロセスの割合)、/ws/talos の中継と電源の操作(偽の Talos API)。
/// DPAPI は Windows でだけ試す。Talos API と TLS は TalosApiTests
/// </summary>
[TestClass]
[DoNotParallelize] // 中継の同時の数(TalosRelay の静的な数)を数える試験があるため
public class TalosTests
{
    public TestContext TestContext { get; set; } = null!;

    const string Base = """
        "host": "md.example.com",
        "acme": { "email": "a@example.com" },
        "oidc": { "issuer": "https://idp.example.com", "client_id": "id", "client_secret": "s" }
        """;

    static (Config Config, string Dir) Load(string targets)
    {
        var dir = Directory.CreateTempSubdirectory("mado-talos-").FullName;
        var file = Path.Combine(dir, "mado.json");
        File.WriteAllText(file, $"{{ {Base}, \"targets\": [{targets}] }}");
        return (Config.Load(["--config", file]), dir);
    }

    // ---- 設定 ----

    [TestMethod]
    public async Task talos_の先を書ける()
    {
        var (c, dir) = Load("""{ "name": "z", "type": "talos", "talosconfig": "talosconfig.dpapi", "node": "10.10.0.4", "endpoints": ["10.10.0.4", "10.0.0.2"] }""");
        var target = c.Talos("z")!;
        Assert.AreEqual("talos", target.Type);
        Assert.AreEqual("10.10.0.4", target.Host);
        Assert.IsNull(c.Amt("z"));
        Assert.IsNull(c.Rdp("z"));
        var t = target.Talos!;
        Assert.AreEqual(Path.Combine(dir, "talosconfig.dpapi"), t.Talosconfig);
        Assert.AreEqual("10.10.0.4", t.Node);
        Assert.AreSequenceEqual(["10.10.0.4", "10.0.0.2"], t.Endpoints);
        Assert.IsEmpty(c.Warnings!);
    }

    [TestMethod]
    public async Task endpoints_の既定は_node()
    {
        var (c, _) = Load("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "fd00::4" }""");
        var t = c.Talos("z")!.Talos!;
        Assert.AreSequenceEqual(["fd00::4"], t.Endpoints);
    }

    [TestMethod]
    public async Task AMT_の先の中の古い_talos_は別の_talos_の先として読む()
    {
        // v0.13 の形。gitops の mado.json を書き直す前に新しい mado が動いても落ちないように、読んで知らせる
        var (c, dir) = Load("""{ "name": "z", "type": "amt", "host": "10.10.0.3", "talos": { "talosconfig": "talosconfig.dpapi", "node": "10.10.0.4" } }""");
        Assert.AreEqual(new Target("z", "10.10.0.3", Target.AmtHttp, TargetKind.Amt), c.Amt("z"));
        var t = c.Talos("z のダッシュボード")!.Talos!;
        Assert.AreEqual(Path.Combine(dir, "talosconfig.dpapi"), t.Talosconfig);
        Assert.AreSequenceEqual(["10.10.0.4"], t.Endpoints);
        Assert.AreSequenceEqual(["z", "z のダッシュボード"], c.Targets.Select(x => x.Name));
        Assert.Contains("古い形", c.Warnings!.Single());
    }

    [TestMethod]
    [DataRow("""{ "host": "10.0.0.1", "talos": { "talosconfig": "t", "node": "n" } }""", "type が amt のときだけ")]
    [DataRow("""{ "host": "10.0.0.1", "talosconfig": "t" }""", "type が talos のときだけ")]
    [DataRow("""{ "type": "amt", "host": "h", "node": "n" }""", "type が talos のときだけ")]
    [DataRow("""{ "type": "talos", "node": "n", "talosconfig": "t" }""", "name が要る")]
    [DataRow("""{ "name": "z", "type": "talos", "host": "h", "node": "n", "talosconfig": "t" }""", "host・port")]
    [DataRow("""{ "name": "z", "type": "talos", "node": "n", "talosconfig": "t", "talos": { } }""", "host・port")]
    [DataRow("""{ "name": "z", "type": "talos", "node": "n" }""", "talosconfig が要る")]
    [DataRow("""{ "name": "z", "type": "talos", "talosconfig": "t" }""", "node が要る")]
    [DataRow("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "--help" }""", "アドレスかホスト名")]
    [DataRow("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "a b" }""", "アドレスかホスト名")]
    [DataRow("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "n", "endpoints": [] }""", "1 つ以上")]
    [DataRow("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "n", "endpoints": ["-e"] }""", "アドレスかホスト名の配列")]
    [DataRow("""{ "type": "amt", "host": "h", "talos": { "talosconfig": "t" } }""", "talos.node が要る")]
    [DataRow("""{ "name": "z", "type": "amt", "host": "h", "talos": { "talosconfig": "t", "node": "n" } }, { "name": "z のダッシュボード", "type": "talos", "talosconfig": "t", "node": "n" }""", "name が重なっている")]
    [DataRow("""{ "type": "vnc", "host": "h" }""", "rdp・amt・talos")]
    public async Task talos_の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load(target));
        Assert.Contains(message, e.Message);
    }

    [TestMethod]
    public async Task v0_18_までの_talosctl_は読み飛ばして知らせる()
    {
        // gitops の mado.json を書き直す前に新しい mado が動いても落ちない
        var (c, _) = Load("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "10.0.0.2", "talosctl": "/usr/local/bin/talosctl" }""");
        Assert.IsNotNull(c.Talos("z"));
        Assert.Contains("talosctl は使わなくなった", c.Warnings!.Single());
    }

    [TestMethod]
    public async Task 知らない項目は読み飛ばす()
    {
        // 古い mado に新しい mado.json を渡しても落ちない(System.Text.Json の既定)。talos を知らない版でも同じ
        var (c, _) = Load("""{ "name": "z", "type": "amt", "host": "10.10.0.3", "someday": { "x": 1 } }""");
        Assert.IsNotNull(c.Amt("z"));
    }
    // ---- 期限 ----

    /// <summary>talosctl config new が書く形の talosconfig(証明書は自己署名)</summary>
    static byte[] Talosconfig(DateTimeOffset notAfter)
    {
        using var key = ECDsa.Create();
        var req = new CertificateRequest("O=os:reader", key, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(notAfter.AddDays(-90), notAfter);
        string B64(string s) => Convert.ToBase64String(Encoding.ASCII.GetBytes(s));
        return Encoding.UTF8.GetBytes(
            $"context: doany\ncontexts:\n    doany:\n        endpoints:\n            - 10.10.0.4\n        nodes:\n            - 10.10.0.4\n" +
            $"        ca: {B64(cert.ExportCertificatePem())}\n        crt: {B64(cert.ExportCertificatePem())}\n        key: {B64(key.ExportPkcs8PrivateKeyPem())}\n");
    }

    [TestMethod]
    public async Task 期限は_crt_の_NotAfter()
    {
        var until = new DateTimeOffset(2027, 1, 31, 12, 0, 0, TimeSpan.Zero);
        Assert.AreEqual(until, TalosSecret.NotAfter(Talosconfig(until)));
        Assert.IsNull(TalosSecret.NotAfter("context: x\n"u8));
        Assert.IsNull(TalosSecret.NotAfter("crt: bm90IGEgY2VydA==\n"u8));
    }

    [TestMethod]
    public async Task 期限は使う_context_の_crt()
    {
        var first = Encoding.UTF8.GetString(Talosconfig(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var second = Encoding.UTF8.GetString(Talosconfig(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero)));
        string Section(string yaml, string name) =>
            yaml[(yaml.IndexOf("    doany:\n", StringComparison.Ordinal) + "    doany:\n".Length)..].Insert(0, $"    {name}:\n");
        var both = $"context: other\ncontexts:\n{Section(first, "doany")}{Section(second, "other")}";
        Assert.AreEqual(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), TalosSecret.NotAfter(Encoding.UTF8.GetBytes(both)));
        // 項目と同じ名前(ca)の context でも、contexts: の下の段を読む
        var named = $"context: ca\ncontexts:\n{Section(first, "doany")}{Section(second, "ca")}";
        Assert.AreEqual(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), TalosSecret.NotAfter(Encoding.UTF8.GetBytes(named)));
        // 名前の段が無ければ最初の crt
        Assert.AreEqual(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), TalosSecret.NotAfter(Encoding.UTF8.GetBytes(both.Replace("context: other", "context: none"))));
    }


    // ---- ダッシュボードの中身 ----

    /// <summary>偽の Talos API。値は外から入れ替え、失敗させたいものは Fail に名前を入れる</summary>
    sealed class FakeMachine : ITalosMachine
    {
        public TalosCpu Cpu = new(100, 0, 50, 800, 50, 0, 0, 0);
        public List<TalosProcess> Procs = [new(1, "S", 1, 10, 4096, "init", "/sbin/init"), new(2, "S", 8, 20, 8192, "", "/usr/bin/containerd")];
        public readonly HashSet<string> Fail = [];
        public Exception Error = new HttpRequestException("refused", new System.Net.Sockets.SocketException(111));
        public readonly System.Threading.Channels.Channel<byte[]> Kernel = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        public readonly System.Threading.Channels.Channel<byte[]> Machined = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        public bool Disposed;
        /// <summary>Version が Task を返さずに投げる(思わぬ失敗)</summary>
        public bool Broken;
        public int Shutdowns, Reboots;

        Task<T> Get<T>(string name, T value) => Fail.Contains(name) ? Task.FromException<T>(Error) : Task.FromResult(value);

        public Task<TalosVersion> Version(CancellationToken ct) => Broken ? throw new InvalidOperationException("broken") : Get("version", new TalosVersion("v1.15.0"));
        public Task<string> Hostname(CancellationToken ct) => Get("hostname", "z440");
        public Task<TalosMemory> Memory(CancellationToken ct) => Get("memory", new TalosMemory(32UL << 30, 1UL << 30, 24UL << 30, 1UL << 20, 4UL << 30));
        public Task<TalosSystemStat> SystemStat(CancellationToken ct) => Get("systemstat", new TalosSystemStat(1_700_000_000, Cpu, 8, 2, 0));
        public Task<TalosLoad> LoadAvg(CancellationToken ct) => Get("loadavg", new TalosLoad(0.5, 0.25, 0.1));
        public Task<IReadOnlyList<TalosProcess>> Processes(CancellationToken ct) => Get<IReadOnlyList<TalosProcess>>("processes", [.. Procs]);
        public Task<IReadOnlyList<TalosService>> ServiceList(CancellationToken ct) =>
            Get<IReadOnlyList<TalosService>>("servicelist", [new("etcd", "Running", false, true, ""), new("cri", "Running", false, false, "not ready"), new("udevd", "Running", true, false, "")]);
        public IAsyncEnumerable<byte[]> ServiceLogs(string id, int tailLines, CancellationToken ct) => Machined.Reader.ReadAllAsync(ct);
        public IAsyncEnumerable<byte[]> Dmesg(CancellationToken ct) => Kernel.Reader.ReadAllAsync(ct);
        public Task Shutdown(CancellationToken ct) { Shutdowns++; return Fail.Contains("shutdown") ? Task.FromException(Error) : Task.CompletedTask; }
        public Task Reboot(CancellationToken ct) { Reboots++; return Fail.Contains("reboot") ? Task.FromException(Error) : Task.CompletedTask; }
        public void Dispose() => Disposed = true;
    }

    [TestMethod]
    public async Task CPU_とプロセスの割合は前の回との差()
    {
        var now = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var dash = new TalosDashboard(() => now);
        var m = new FakeMachine();
        var first = (TalosStat)await dash.Poll(m, default);
        Assert.AreEqual("z440", first.Hostname);
        Assert.AreEqual("v1.15.0", first.Version);
        Assert.AreEqual(1_700_000_000L, first.Boot);
        Assert.AreEqual(now.ToUnixTimeSeconds(), first.Now);
        // 最初の回は差が無い
        Assert.AreEqual(new TalosCpuJson(null, null, null, null, 8), first.Cpu);
        Assert.AreSequenceEqual([("containerd", (double?)null), ("init", (double?)null)], first.Top!.Select(p => (p.Name, p.Cpu)));
        Assert.AreEqual(new TalosMemoryJson(32UL << 30, 8UL << 30, 24UL << 30, 4UL << 30, 1UL << 20), first.Memory);
        Assert.AreSequenceEqual([0.5, 0.25, 0.1], first.Load);
        Assert.AreEqual(new TalosProcsJson(2, 2, 0), first.Procs);
        Assert.AreSequenceEqual(["ok", "fail", "unknown"], first.Services!.Select(s => s.Health));
        Assert.IsNull(first.Errors);

        // 2 秒あと。CPU は全体が 900 進み、うち busy が 250(user と nice で 200、system 50、iowait 50)。init は 1 秒、containerd は 0.5 秒使った
        now = now.AddSeconds(2);
        m.Cpu = new(250, 50, 100, 1400, 100, 0, 0, 0);
        m.Procs = [new(1, "S", 1, 11, 4096, "init", "/sbin/init"), new(2, "S", 8, 20.5, 8192, "", "/usr/bin/containerd"), new(3, "R", 1, 0, 1, "new", "")];
        var second = (TalosStat)await dash.Poll(m, default);
        Assert.AreEqual(new TalosCpuJson(27.8, 22.2, 5.6, 5.6, 8), second.Cpu);
        Assert.AreSequenceEqual([("init", (double?)50.0), ("containerd", (double?)25.0), ("new", (double?)null)], second.Top!.Select(p => (p.Name, p.Cpu)));
    }

    [TestMethod]
    public async Task 一部だけ読めなければ_errors_に書き_全部なら_error()
    {
        var dash = new TalosDashboard();
        var m = new FakeMachine();
        m.Fail.Add("processes");
        var partial = (TalosStat)await dash.Poll(m, default);
        Assert.IsNull(partial.Top);
        Assert.AreSequenceEqual(["processes: unreachable"], partial.Errors);
        foreach (var n in new[] { "version", "hostname", "memory", "systemstat", "loadavg", "servicelist" }) m.Fail.Add(n);
        var error = (TalosError)await dash.Poll(m, default);
        Assert.AreEqual("unreachable", error.Reason);
        Assert.IsNotNull(error.Detail);
    }

    [TestMethod]
    public async Task 失敗を短い理由にする()
    {
        Assert.AreEqual("permission denied", TalosFailure.Of(new TalosApiException(7, "x")).Reason);
        Assert.AreEqual("unauthenticated", TalosFailure.Of(new TalosApiException(16, "x")).Reason);
        Assert.AreEqual("unreachable", TalosFailure.Of(new TalosApiException(14, "x")).Reason);
        Assert.AreEqual(("api error", (string?)"boom"), TalosFailure.Of(new TalosApiException(2, "boom")));
        Assert.AreEqual(("tls failed", (string?)"相手の証明書: certificate has expired"), TalosFailure.Of(new HttpRequestException("x", new TalosTlsException("相手の証明書: certificate has expired"))));
        Assert.AreEqual("key not supported", TalosFailure.Of(new HttpRequestException("x", new TalosException("key not supported", "Ed25519"))).Reason);
        Assert.AreEqual("timeout", TalosFailure.Of(new TaskCanceledException()).Reason);
    }

    [TestMethod]
    public async Task ログは行にし_途中で切れた行は次とつなぐ()
    {
        var l = new TalosLines();
        Assert.AreSequenceEqual(["a"], l.Push("a\nb"u8.ToArray()));
        Assert.AreSequenceEqual(["bc", "d"], l.Push("c\r\n\n  \nd\n"u8.ToArray()));
        Assert.AreSequenceEqual([new string('x', 8192)], l.Push(Encoding.UTF8.GetBytes(new string('x', 9000))));
        // 塊の境目で切れた UTF-8 の文字(「あ」は 3 バイト)
        var u = new TalosLines();
        var a = Encoding.UTF8.GetBytes("あ\n");
        Assert.IsEmpty(u.Push(a[..1]));
        Assert.AreSequenceEqual(["あ"], u.Push(a[1..]));
        // Dmesg は 1 行ずつ改行なしで来る
        Assert.AreSequenceEqual(["kern: a"], new TalosLines().Push("kern: a"u8.ToArray(), whole: true));
    }

    // ---- 中継 ----

    /// <summary>手元の TCP の上に WebSocket の両端を作る(HTTP の握手は省く)</summary>
    static async Task<(WebSocket Server, WebSocket Client)> WebSocketPair()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var client = new TcpClient();
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        var server = await l.AcceptTcpClientAsync();
        await connect;
        return (
            WebSocket.CreateFromStream(server.GetStream(), new WebSocketCreationOptions { IsServer = true }),
            WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false }));
    }

    static Task SendText(WebSocket ws, string s) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>テキストのメッセージを 1 つ読む。閉じたら null と理由</summary>
    static async Task<(string? Text, string? Reason)> Next(WebSocket ws)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var data = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                if (ws.State == WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
                return (null, ws.CloseStatusDescription);
            }
            data.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return (Encoding.UTF8.GetString(data.ToArray()), null);
        }
    }

    /// <summary>その種類(note・stat・log)の値が入ったメッセージが来るまで読む。log は source も合うもの</summary>
    static async Task<JsonNode> NextOf(WebSocket ws, string kind, string? source = null)
    {
        for (var i = 0; ; i++)
        {
            var (text, reason) = await Next(ws);
            if (text is null) throw new InvalidOperationException($"閉じた: {reason}");
            if (i > 500) throw new TimeoutException($"{kind} が来ない");
            if (JsonNode.Parse(text)?[kind] is { } v && (source is null || (string?)v["source"] == source)) return v;
        }
    }

    static async Task<string?> ClosedReason(WebSocket ws)
    {
        while (true)
        {
            var (text, reason) = await Next(ws);
            if (text is null) return reason;
        }
    }

    static readonly TalosOptions Opts = new("t", "10.10.0.4", ["10.10.0.4"]);
    static readonly Target WithTalos = new("z", "10.10.0.4", Target.TalosApi, TargetKind.Talos, Talos: Opts);

    [TestMethod]
    public async Task トークンの先が_Talos_の先なら読んだものを流す()
    {
        var (server, client) = await WebSocketPair();
        var m = new FakeMachine();
        TalosOptions? opened = null;
        string? seen = null;
        var run = TalosRelay.Run(server, t => { seen = t; return WithTalos; }, o => { opened = o; return m; }, _ => { }, CancellationToken.None,
            interval: TimeSpan.FromMilliseconds(50));

        await SendText(client, """{"token":"tok"}""");
        // 読めたら、バーの文を期限の知らせ(この talosconfig は読めないので空)にしてから中身
        Assert.AreEqual("""{"text":""}""", (await NextOf(client, "note")).ToJsonString());
        var stat = await NextOf(client, "stat");
        Assert.AreEqual("live", (string?)stat["state"]);
        Assert.AreEqual("z440", (string?)stat["host"]);
        Assert.AreEqual("tok", seen);
        Assert.AreEqual(Opts, opened);
        // CPU が進めば、次の回から割合とメーターの線の長さが入る
        m.Cpu = new(200, 0, 100, 1600, 100, 0, 0, 0);
        var again = await NextOf(client, "stat");
        for (var i = 0; i < 5 && (string?)again["cpu"] == "—"; i++) again = await NextOf(client, "stat");
        Assert.MatchesRegex("^[0-9.]+%$", again["cpu"]!.GetValue<string>());
        Assert.IsGreaterThan(0, (double)again["cpuFill"]!);

        // Talos から来た字は、そのまま字として送る(画面は textContent に入れる)
        m.Kernel.Writer.TryWrite("kern: <b>hello</b>"u8.ToArray());
        var kernel = await NextOf(client, "log", "kernel");
        Assert.AreEqual("kern: <b>hello</b>", (string?)kernel["lines"]![0]);
        Assert.IsTrue((bool)kernel["reset"]!);
        m.Machined.Writer.TryWrite("one\ntwo\n"u8.ToArray());
        var machined = await NextOf(client, "log", "machined");
        Assert.AreSequenceEqual(["one", "two"], machined["lines"]!.AsArray().Select(l => (string?)l));

        // ブラウザが閉じたら止める
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.IsTrue(m.Disposed);
    }

    [TestMethod]
    public async Task 読めない間は理由を出して薄くし_読めたら戻る()
    {
        var (server, client) = await WebSocketPair();
        var m = new FakeMachine();
        string[] all = ["version", "hostname", "memory", "systemstat", "loadavg", "processes", "servicelist"];
        foreach (var n in all) m.Fail.Add(n);
        var run = TalosRelay.Run(server, _ => WithTalos, _ => m, _ => { }, CancellationToken.None, interval: TimeSpan.FromMilliseconds(50));
        await SendText(client, """{"token":"tok"}""");
        var note = await NextOf(client, "note");
        Assert.AreEqual("error", (string?)note["kind"]);
        Assert.StartsWith("Talos のノードに届きません", note["text"]!.GetValue<string>());
        Assert.AreEqual("stale", (string?)(await NextOf(client, "stat"))["state"]);
        // 読めるようになったら(5 秒ごとに読み直す)、バーの文を戻して live
        foreach (var n in all) m.Fail.Remove(n);
        Assert.AreEqual("", (string?)(await NextOf(client, "note"))["text"]);
        Assert.AreEqual("live", (string?)(await NextOf(client, "stat"))["state"]);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 読むのが思わぬ失敗で止まったら閉じる()
    {
        var (server, client) = await WebSocketPair();
        var m = new FakeMachine { Broken = true };
        var logs = new List<string>();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => m, s => { lock (logs) logs.Add(s); }, CancellationToken.None, interval: TimeSpan.FromMilliseconds(50));
        await SendText(client, """{"token":"tok"}""");
        await ClosedReason(client);
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.Contains(l => l.Contains("読むのが止まった (broken)"), logs);
        Assert.IsTrue(m.Disposed);
    }

    [TestMethod]
    [DataRow("rdp")]
    [DataRow("amt")]
    [DataRow("none")]
    public async Task Talos_の先でないトークンでは読まない(string kind)
    {
        var (server, client) = await WebSocketPair();
        // 設定を読んだあとは talos の先にしか Talos は入らないが、種類で弾くことを確かめるため、ほかの種類にも入れておく
        Target? target = kind switch
        {
            "rdp" => new Target("pc", "10.0.0.1", 3389, Talos: Opts),
            "amt" => new Target("z", "10.10.0.3", Target.AmtHttp, TargetKind.Amt, Talos: Opts),
            _ => null,
        };
        var opened = false;
        var run = TalosRelay.Run(server, _ => target, _ => { opened = true; return new FakeMachine(); }, _ => { }, CancellationToken.None);
        await SendText(client, """{"token":"tok"}""");
        // 閉じる前に、次にすることが分かる文をバーに出させる
        Assert.Contains("この先ではダッシュボードを使えません", (await NextOf(client, "note"))["text"]!.GetValue<string>());
        Assert.AreEqual("token rejected", await ClosedReason(client));
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.IsFalse(opened);
    }

    [TestMethod]
    [DataRow("not json", "bad hello")]
    [DataRow("null", "bad hello")]
    public async Task 最初のメッセージが読めなければ閉じる(string hello, string expected)
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => new FakeMachine(), _ => { }, CancellationToken.None);
        await SendText(client, hello);
        Assert.AreEqual(expected, await ClosedReason(client));
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 最初のメッセージはテキスト()
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => new FakeMachine(), _ => { }, CancellationToken.None);
        await client.SendAsync("tok\n"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.AreEqual("hello must be text", await ClosedReason(client));
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task 同時に開くのは上限まで()
    {
        var open = new List<(WebSocket Client, Task Run)>();
        for (var i = 0; i < TalosRelay.MaxSessions; i++)
        {
            var (server, client) = await WebSocketPair();
            var run = TalosRelay.Run(server, _ => WithTalos, _ => new FakeMachine(), _ => { }, CancellationToken.None);
            await SendText(client, """{"token":"tok"}""");
            await NextOf(client, "stat");
            open.Add((client, run));
        }
        var (s5, c5) = await WebSocketPair();
        var run5 = TalosRelay.Run(s5, _ => WithTalos, _ => new FakeMachine(), _ => { }, CancellationToken.None);
        await SendText(c5, """{"token":"tok"}""");
        Assert.AreEqual("busy", await ClosedReason(c5));
        await run5.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        foreach (var (client, run) in open)
        {
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task 開けなければ理由を返す()
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => throw new TalosException("talosconfig unreadable", "t"), _ => { }, CancellationToken.None);
        await SendText(client, """{"token":"tok"}""");
        Assert.AreEqual("talosconfig unreadable", await ClosedReason(client));
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    // ---- 電源の操作 ----

    [TestMethod]
    public async Task 電源の操作は_Shutdown_か_Reboot_を頼む()
    {
        var m = new FakeMachine();
        Assert.AreEqual(new TalosPowerResult(true), await TalosPowerCommand.Run(Opts, TalosPower.Shutdown, _ => m, _ => { }, default));
        Assert.AreEqual(new TalosPowerResult(true), await TalosPowerCommand.Run(Opts, TalosPower.Reboot, _ => m, _ => { }, default));
        Assert.AreEqual((1, 1), (m.Shutdowns, m.Reboots));
        Assert.IsTrue(m.Disposed);

        m.Fail.Add("reboot");
        m.Error = new TalosApiException(7, "Reboot: not authorized");
        var logged = new List<string>();
        Assert.AreEqual(new TalosPowerResult(false, "permission denied", "Reboot: not authorized"), await TalosPowerCommand.Run(Opts, TalosPower.Reboot, _ => m, logged.Add, default));
        Assert.Contains("permission denied", logged.Single());
        Assert.AreEqual(new TalosPowerResult(false, "talosconfig unreadable"), await TalosPowerCommand.Run(Opts, TalosPower.Reboot, _ => throw new TalosException("talosconfig unreadable"), _ => { }, default));
    }

    // ---- Windows だけ ----

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task DPAPI_で保護したものを開ける()
    {
        var plain = Talosconfig(DateTimeOffset.UtcNow.AddDays(90));
        var file = Path.Combine(Directory.CreateTempSubdirectory("mado-talos-").FullName, "talosconfig.dpapi");
        File.WriteAllBytes(file, Dpapi.Protect([.. plain]));
        Assert.AreEqual(-1, File.ReadAllBytes(file).AsSpan().IndexOf("crt:"u8));
        Assert.AreSequenceEqual(plain, TalosSecret.Read(file));
        Assert.IsNotNull(TalosSecret.NotAfterOf(file));
    }
}
