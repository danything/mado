using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using TUnit.Core.Enums;

namespace Mado.Tests;

/// <summary>
/// Talos のダッシュボード。設定の読み込み、talosconfig の期限、ダッシュボードの中身(CPU とプロセスの割合)、/ws/talos の中継と電源の操作(偽の Talos API)。
/// DPAPI は Windows でだけ試す。Talos API と TLS は TalosApiTests
/// </summary>
[NotInParallel("talos-relay")] // 中継の同時の数(TalosRelay の静的な数)を数える試験があるため
public class TalosTests
{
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

    [Test]
    public async Task talos_の先を書ける()
    {
        var (c, dir) = Load("""{ "name": "z", "type": "talos", "talosconfig": "talosconfig.dpapi", "node": "10.10.0.4", "endpoints": ["10.10.0.4", "10.0.0.2"] }""");
        var target = c.Talos("z")!;
        await Assert.That(target.Type).IsEqualTo("talos");
        await Assert.That(target.Host).IsEqualTo("10.10.0.4");
        await Assert.That(c.Amt("z")).IsNull();
        await Assert.That(c.Rdp("z")).IsNull();
        var t = target.Talos!;
        await Assert.That(t.Talosconfig).IsEqualTo(Path.Combine(dir, "talosconfig.dpapi"));
        await Assert.That(t.Node).IsEqualTo("10.10.0.4");
        await Assert.That(t.Endpoints).IsEquivalentTo(["10.10.0.4", "10.0.0.2"]);
        await Assert.That(c.Warnings!).IsEmpty();
    }

    [Test]
    public async Task endpoints_の既定は_node()
    {
        var (c, _) = Load("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "fd00::4" }""");
        var t = c.Talos("z")!.Talos!;
        await Assert.That(t.Endpoints).IsEquivalentTo(["fd00::4"]);
    }

    [Test]
    public async Task AMT_の先の中の古い_talos_は別の_talos_の先として読む()
    {
        // v0.13 の形。gitops の mado.json を書き直す前に新しい mado が動いても落ちないように、読んで知らせる
        var (c, dir) = Load("""{ "name": "z", "type": "amt", "host": "10.10.0.3", "talos": { "talosconfig": "talosconfig.dpapi", "node": "10.10.0.4" } }""");
        await Assert.That(c.Amt("z")).IsEqualTo(new Target("z", "10.10.0.3", Target.AmtHttp, TargetKind.Amt));
        var t = c.Talos("z のダッシュボード")!.Talos!;
        await Assert.That(t.Talosconfig).IsEqualTo(Path.Combine(dir, "talosconfig.dpapi"));
        await Assert.That(t.Endpoints).IsEquivalentTo(["10.10.0.4"]);
        await Assert.That(c.Targets.Select(x => x.Name)).IsEquivalentTo(["z", "z のダッシュボード"]);
        await Assert.That(c.Warnings!.Single()).Contains("古い形");
    }

    [Test]
    [Arguments("""{ "host": "10.0.0.1", "talos": { "talosconfig": "t", "node": "n" } }""", "type が amt のときだけ")]
    [Arguments("""{ "host": "10.0.0.1", "talosconfig": "t" }""", "type が talos のときだけ")]
    [Arguments("""{ "type": "amt", "host": "h", "node": "n" }""", "type が talos のときだけ")]
    [Arguments("""{ "type": "talos", "node": "n", "talosconfig": "t" }""", "name が要る")]
    [Arguments("""{ "name": "z", "type": "talos", "host": "h", "node": "n", "talosconfig": "t" }""", "host・port")]
    [Arguments("""{ "name": "z", "type": "talos", "node": "n", "talosconfig": "t", "talos": { } }""", "host・port")]
    [Arguments("""{ "name": "z", "type": "talos", "node": "n" }""", "talosconfig が要る")]
    [Arguments("""{ "name": "z", "type": "talos", "talosconfig": "t" }""", "node が要る")]
    [Arguments("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "--help" }""", "アドレスかホスト名")]
    [Arguments("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "a b" }""", "アドレスかホスト名")]
    [Arguments("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "n", "endpoints": [] }""", "1 つ以上")]
    [Arguments("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "n", "endpoints": ["-e"] }""", "アドレスかホスト名の配列")]
    [Arguments("""{ "type": "amt", "host": "h", "talos": { "talosconfig": "t" } }""", "talos.node が要る")]
    [Arguments("""{ "name": "z", "type": "amt", "host": "h", "talos": { "talosconfig": "t", "node": "n" } }, { "name": "z のダッシュボード", "type": "talos", "talosconfig": "t", "node": "n" }""", "name が重なっている")]
    [Arguments("""{ "type": "vnc", "host": "h" }""", "rdp・amt・talos")]
    public async Task talos_の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load(target));
        await Assert.That(e.Message).Contains(message);
    }

    [Test]
    public async Task v0_18_までの_talosctl_は読み飛ばして知らせる()
    {
        // gitops の mado.json を書き直す前に新しい mado が動いても落ちない
        var (c, _) = Load("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "10.0.0.2", "talosctl": "/usr/local/bin/talosctl" }""");
        await Assert.That(c.Talos("z")).IsNotNull();
        await Assert.That(c.Warnings!.Single()).Contains("talosctl は使わなくなった");
    }

    [Test]
    public async Task 知らない項目は読み飛ばす()
    {
        // 古い mado に新しい mado.json を渡しても落ちない(System.Text.Json の既定)。talos を知らない版でも同じ
        var (c, _) = Load("""{ "name": "z", "type": "amt", "host": "10.10.0.3", "someday": { "x": 1 } }""");
        await Assert.That(c.Amt("z")).IsNotNull();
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

    [Test]
    public async Task 期限は_crt_の_NotAfter()
    {
        var until = new DateTimeOffset(2027, 1, 31, 12, 0, 0, TimeSpan.Zero);
        await Assert.That(TalosSecret.NotAfter(Talosconfig(until))).IsEqualTo(until);
        await Assert.That(TalosSecret.NotAfter("context: x\n"u8)).IsNull();
        await Assert.That(TalosSecret.NotAfter("crt: bm90IGEgY2VydA==\n"u8)).IsNull();
    }

    [Test]
    public async Task 期限は使う_context_の_crt()
    {
        var first = Encoding.UTF8.GetString(Talosconfig(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var second = Encoding.UTF8.GetString(Talosconfig(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero)));
        string Section(string yaml, string name) =>
            yaml[(yaml.IndexOf("    doany:\n", StringComparison.Ordinal) + "    doany:\n".Length)..].Insert(0, $"    {name}:\n");
        var both = $"context: other\ncontexts:\n{Section(first, "doany")}{Section(second, "other")}";
        await Assert.That(TalosSecret.NotAfter(Encoding.UTF8.GetBytes(both))).IsEqualTo(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero));
        // 項目と同じ名前(ca)の context でも、contexts: の下の段を読む
        var named = $"context: ca\ncontexts:\n{Section(first, "doany")}{Section(second, "ca")}";
        await Assert.That(TalosSecret.NotAfter(Encoding.UTF8.GetBytes(named))).IsEqualTo(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero));
        // 名前の段が無ければ最初の crt
        await Assert.That(TalosSecret.NotAfter(Encoding.UTF8.GetBytes(both.Replace("context: other", "context: none"))))
            .IsEqualTo(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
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

    [Test]
    public async Task CPU_とプロセスの割合は前の回との差()
    {
        var now = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var dash = new TalosDashboard(() => now);
        var m = new FakeMachine();
        var first = (TalosStat)await dash.Poll(m, default);
        await Assert.That(first.Hostname).IsEqualTo("z440");
        await Assert.That(first.Version).IsEqualTo("v1.15.0");
        await Assert.That(first.Boot).IsEqualTo(1_700_000_000L);
        await Assert.That(first.Now).IsEqualTo(now.ToUnixTimeSeconds());
        // 最初の回は差が無い
        await Assert.That(first.Cpu).IsEqualTo(new TalosCpuJson(null, null, null, null, 8));
        await Assert.That(first.Top!.Select(p => (p.Name, p.Cpu))).IsEquivalentTo([("containerd", (double?)null), ("init", (double?)null)]);
        await Assert.That(first.Memory).IsEqualTo(new TalosMemoryJson(32UL << 30, 8UL << 30, 24UL << 30, 4UL << 30, 1UL << 20));
        await Assert.That(first.Load).IsEquivalentTo([0.5, 0.25, 0.1]);
        await Assert.That(first.Procs).IsEqualTo(new TalosProcsJson(2, 2, 0));
        await Assert.That(first.Services!.Select(s => s.Health)).IsEquivalentTo(["ok", "fail", "unknown"]);
        await Assert.That(first.Errors).IsNull();

        // 2 秒あと。CPU は全体が 900 進み、うち busy が 250(user と nice で 200、system 50、iowait 50)。init は 1 秒、containerd は 0.5 秒使った
        now = now.AddSeconds(2);
        m.Cpu = new(250, 50, 100, 1400, 100, 0, 0, 0);
        m.Procs = [new(1, "S", 1, 11, 4096, "init", "/sbin/init"), new(2, "S", 8, 20.5, 8192, "", "/usr/bin/containerd"), new(3, "R", 1, 0, 1, "new", "")];
        var second = (TalosStat)await dash.Poll(m, default);
        await Assert.That(second.Cpu).IsEqualTo(new TalosCpuJson(27.8, 22.2, 5.6, 5.6, 8));
        await Assert.That(second.Top!.Select(p => (p.Name, p.Cpu))).IsEquivalentTo([("init", (double?)50.0), ("containerd", (double?)25.0), ("new", (double?)null)]);
    }

    [Test]
    public async Task 一部だけ読めなければ_errors_に書き_全部なら_error()
    {
        var dash = new TalosDashboard();
        var m = new FakeMachine();
        m.Fail.Add("processes");
        var partial = (TalosStat)await dash.Poll(m, default);
        await Assert.That(partial.Top).IsNull();
        await Assert.That(partial.Errors).IsEquivalentTo(["processes: unreachable"]);
        foreach (var n in new[] { "version", "hostname", "memory", "systemstat", "loadavg", "servicelist" }) m.Fail.Add(n);
        var error = (TalosError)await dash.Poll(m, default);
        await Assert.That(error.Reason).IsEqualTo("unreachable");
        await Assert.That(error.Detail).IsNotNull();
    }

    [Test]
    public async Task 失敗を短い理由にする()
    {
        await Assert.That(TalosFailure.Of(new TalosApiException(7, "x")).Reason).IsEqualTo("permission denied");
        await Assert.That(TalosFailure.Of(new TalosApiException(16, "x")).Reason).IsEqualTo("unauthenticated");
        await Assert.That(TalosFailure.Of(new TalosApiException(14, "x")).Reason).IsEqualTo("unreachable");
        await Assert.That(TalosFailure.Of(new TalosApiException(2, "boom"))).IsEqualTo(("api error", (string?)"boom"));
        await Assert.That(TalosFailure.Of(new HttpRequestException("x", new TalosTlsException("相手の証明書: certificate has expired"))))
            .IsEqualTo(("tls failed", (string?)"相手の証明書: certificate has expired"));
        await Assert.That(TalosFailure.Of(new HttpRequestException("x", new TalosException("key not supported", "Ed25519"))).Reason).IsEqualTo("key not supported");
        await Assert.That(TalosFailure.Of(new TaskCanceledException()).Reason).IsEqualTo("timeout");
    }

    [Test]
    public async Task ログは行にし_途中で切れた行は次とつなぐ()
    {
        var l = new TalosLines();
        await Assert.That(l.Push("a\nb"u8.ToArray())).IsEquivalentTo(["a"]);
        await Assert.That(l.Push("c\r\n\n  \nd\n"u8.ToArray())).IsEquivalentTo(["bc", "d"]);
        await Assert.That(l.Push(Encoding.UTF8.GetBytes(new string('x', 9000)))).IsEquivalentTo([new string('x', 8192)]);
        // 塊の境目で切れた UTF-8 の文字(「あ」は 3 バイト)
        var u = new TalosLines();
        var a = Encoding.UTF8.GetBytes("あ\n");
        await Assert.That(u.Push(a[..1])).IsEmpty();
        await Assert.That(u.Push(a[1..])).IsEquivalentTo(["あ"]);
        // Dmesg は 1 行ずつ改行なしで来る
        await Assert.That(new TalosLines().Push("kern: a"u8.ToArray(), whole: true)).IsEquivalentTo(["kern: a"]);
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

    /// <summary>t がその値のメッセージが来るまで読む</summary>
    static async Task<System.Text.Json.JsonElement> NextOf(WebSocket ws, string t)
    {
        for (var i = 0; ; i++)
        {
            var (text, reason) = await Next(ws);
            if (text is null) throw new InvalidOperationException($"閉じた: {reason}");
            if (i > 500) throw new TimeoutException($"{t} が来ない");
            var e = System.Text.Json.JsonDocument.Parse(text).RootElement;
            if (e.GetProperty("t").GetString() == t) return e;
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

    [Test]
    public async Task トークンの先が_Talos_の先なら読んだものを流す()
    {
        var (server, client) = await WebSocketPair();
        var m = new FakeMachine();
        TalosOptions? opened = null;
        string? seen = null;
        var run = TalosRelay.Run(server, t => { seen = t; return WithTalos; }, o => { opened = o; return m; }, _ => { }, CancellationToken.None,
            interval: TimeSpan.FromMilliseconds(50));

        await SendText(client, """{"token":"tok"}""");
        var stat = await NextOf(client, "stat");
        await Assert.That(stat.GetProperty("hostname").GetString()).IsEqualTo("z440");
        await Assert.That(seen).IsEqualTo("tok");
        await Assert.That(opened).IsEqualTo(Opts);
        // CPU が進めば、次の回から割合が入る
        m.Cpu = new(200, 0, 100, 1600, 100, 0, 0, 0);
        var again = await NextOf(client, "stat");
        for (var i = 0; i < 5 && !again.GetProperty("cpu").TryGetProperty("usage", out _); i++) again = await NextOf(client, "stat");
        await Assert.That(again.GetProperty("cpu").TryGetProperty("usage", out _)).IsTrue();

        m.Kernel.Writer.TryWrite("kern: hello"u8.ToArray());
        var log = await NextOf(client, "log");
        await Assert.That(log.GetProperty("source").GetString()).IsEqualTo("kernel");
        await Assert.That(log.GetProperty("lines")[0].GetString()).IsEqualTo("kern: hello");
        await Assert.That(log.GetProperty("reset").GetBoolean()).IsTrue();
        m.Machined.Writer.TryWrite("one\ntwo\n"u8.ToArray());
        var machined = await NextOf(client, "log");
        await Assert.That(machined.GetProperty("source").GetString()).IsEqualTo("machined");
        await Assert.That(machined.GetProperty("lines").GetArrayLength()).IsEqualTo(2);

        // ブラウザが閉じたら止める
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(m.Disposed).IsTrue();
    }

    [Test]
    public async Task 読めない間は_error_を流し_読めたら戻る()
    {
        var (server, client) = await WebSocketPair();
        var m = new FakeMachine();
        foreach (var n in new[] { "version", "hostname", "memory", "systemstat", "loadavg", "processes", "servicelist" }) m.Fail.Add(n);
        var run = TalosRelay.Run(server, _ => WithTalos, _ => m, _ => { }, CancellationToken.None, interval: TimeSpan.FromMilliseconds(50));
        await SendText(client, """{"token":"tok"}""");
        var error = await NextOf(client, "error");
        await Assert.That(error.GetProperty("reason").GetString()).IsEqualTo("unreachable");
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task 読むのが思わぬ失敗で止まったら閉じる()
    {
        var (server, client) = await WebSocketPair();
        var m = new FakeMachine { Broken = true };
        var logs = new List<string>();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => m, s => { lock (logs) logs.Add(s); }, CancellationToken.None, interval: TimeSpan.FromMilliseconds(50));
        await SendText(client, """{"token":"tok"}""");
        await ClosedReason(client);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(logs.Any(l => l.Contains("読むのが止まった (broken)"))).IsTrue();
        await Assert.That(m.Disposed).IsTrue();
    }

    [Test]
    [Arguments("rdp")]
    [Arguments("amt")]
    [Arguments("none")]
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
        await Assert.That(await ClosedReason(client)).IsEqualTo("token rejected");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(opened).IsFalse();
    }

    [Test]
    [Arguments("not json", "bad hello")]
    [Arguments("null", "bad hello")]
    public async Task 最初のメッセージが読めなければ閉じる(string hello, string expected)
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => new FakeMachine(), _ => { }, CancellationToken.None);
        await SendText(client, hello);
        await Assert.That(await ClosedReason(client)).IsEqualTo(expected);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task 最初のメッセージはテキスト()
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => new FakeMachine(), _ => { }, CancellationToken.None);
        await client.SendAsync("tok\n"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
        await Assert.That(await ClosedReason(client)).IsEqualTo("hello must be text");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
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
        await Assert.That(await ClosedReason(c5)).IsEqualTo("busy");
        await run5.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var (client, run) in open)
        {
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task 開けなければ理由を返す()
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, _ => throw new TalosException("talosconfig unreadable", "t"), _ => { }, CancellationToken.None);
        await SendText(client, """{"token":"tok"}""");
        await Assert.That(await ClosedReason(client)).IsEqualTo("talosconfig unreadable");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ---- 電源の操作 ----

    [Test]
    public async Task 電源の操作は_Shutdown_か_Reboot_を頼む()
    {
        var m = new FakeMachine();
        await Assert.That(await TalosPowerCommand.Run(Opts, TalosPower.Shutdown, _ => m, _ => { }, default)).IsEqualTo(new TalosPowerResult(true));
        await Assert.That(await TalosPowerCommand.Run(Opts, TalosPower.Reboot, _ => m, _ => { }, default)).IsEqualTo(new TalosPowerResult(true));
        await Assert.That((m.Shutdowns, m.Reboots)).IsEqualTo((1, 1));
        await Assert.That(m.Disposed).IsTrue();

        m.Fail.Add("reboot");
        m.Error = new TalosApiException(7, "Reboot: not authorized");
        var logged = new List<string>();
        await Assert.That(await TalosPowerCommand.Run(Opts, TalosPower.Reboot, _ => m, logged.Add, default))
            .IsEqualTo(new TalosPowerResult(false, "permission denied", "Reboot: not authorized"));
        await Assert.That(logged.Single()).Contains("permission denied");
        await Assert.That(await TalosPowerCommand.Run(Opts, TalosPower.Reboot, _ => throw new TalosException("talosconfig unreadable"), _ => { }, default))
            .IsEqualTo(new TalosPowerResult(false, "talosconfig unreadable"));
    }

    // ---- Windows だけ ----

    [Test]
    [RunOn(OS.Windows)]
    public async Task DPAPI_で保護したものを開ける()
    {
        if (!OperatingSystem.IsWindows()) return;
        var plain = Talosconfig(DateTimeOffset.UtcNow.AddDays(90));
        var file = Path.Combine(Directory.CreateTempSubdirectory("mado-talos-").FullName, "talosconfig.dpapi");
        File.WriteAllBytes(file, Dpapi.Protect([.. plain]));
        await Assert.That(File.ReadAllBytes(file).AsSpan().IndexOf("crt:"u8)).IsEqualTo(-1);
        await Assert.That(TalosSecret.Read(file)).IsEquivalentTo(plain);
        await Assert.That(TalosSecret.NotAfterOf(file)).IsNotNull();
    }
}
