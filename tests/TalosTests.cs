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
/// Talos のダッシュボード。設定の読み込み、talosctl に渡すコマンドが固定であること、/ws/talos の中継(偽の端末)、
/// talosconfig の期限。ConPTY・DPAPI・名前付きパイプは Windows でだけ試す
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
        var (c, dir) = Load("""{ "name": "z", "type": "talos", "talosconfig": "talosconfig.dpapi", "node": "10.10.0.4", "endpoints": ["10.10.0.4", "10.0.0.2"], "talosctl": "bin/talosctl.exe" }""");
        var target = c.Talos("z")!;
        await Assert.That(target.Type).IsEqualTo("talos");
        await Assert.That(target.Host).IsEqualTo("10.10.0.4");
        await Assert.That(c.Amt("z")).IsNull();
        await Assert.That(c.Rdp("z")).IsNull();
        var t = target.Talos!;
        await Assert.That(t.Talosconfig).IsEqualTo(Path.Combine(dir, "talosconfig.dpapi"));
        await Assert.That(t.Node).IsEqualTo("10.10.0.4");
        await Assert.That(t.Endpoints).IsEquivalentTo(["10.10.0.4", "10.0.0.2"]);
        await Assert.That(t.Talosctl).IsEqualTo(Path.GetFullPath("bin/talosctl.exe", dir));
        await Assert.That(c.Warnings!).IsEmpty();
    }

    [Test]
    public async Task endpoints_の既定は_node_で_talosctl_の既定は_PATH()
    {
        var (c, _) = Load("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "fd00::4" }""");
        var t = c.Talos("z")!.Talos!;
        await Assert.That(t.Endpoints).IsEquivalentTo(["fd00::4"]);
        await Assert.That(t.Talosctl).IsNull();
    }

    [Test]
    public async Task AMT_の先の中の古い_talos_は別の_talos_の先として読む()
    {
        // v0.13 の形。gitops の mado.json を書き直す前に新しい mado が動いても落ちないように、読んで知らせる
        var (c, dir) = Load("""{ "name": "z", "type": "amt", "host": "10.10.0.3", "talos": { "talosconfig": "talosconfig.dpapi", "node": "10.10.0.4", "talosctl": "bin/talosctl.exe" } }""");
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
    [Arguments("""{ "name": "z", "type": "talos", "talosconfig": "t", "node": "n", "talosctl": "" }""", "talosctl は空でない")]
    [Arguments("""{ "type": "amt", "host": "h", "talos": { "talosconfig": "t" } }""", "talos.node が要る")]
    [Arguments("""{ "name": "z", "type": "amt", "host": "h", "talos": { "talosconfig": "t", "node": "n" } }, { "name": "z のダッシュボード", "type": "talos", "talosconfig": "t", "node": "n" }""", "name が重なっている")]
    [Arguments("""{ "type": "vnc", "host": "h" }""", "rdp・amt・talos")]
    public async Task talos_の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load(target));
        await Assert.That(e.Message).Contains(message);
    }

    [Test]
    public async Task 知らない項目は読み飛ばす()
    {
        // 古い mado に新しい mado.json を渡しても落ちない(System.Text.Json の既定)。talos を知らない版でも同じ
        var (c, _) = Load("""{ "name": "z", "type": "amt", "host": "10.10.0.3", "someday": { "x": 1 } }""");
        await Assert.That(c.Amt("z")).IsNotNull();
    }

    // ---- コマンド ----

    [Test]
    public async Task コマンドはいつも同じ形()
    {
        var o = new TalosOptions(@"C:\ProgramData\mado\talosconfig.dpapi", "10.10.0.4", ["10.10.0.4", "10.0.0.2"]);
        var args = TalosCommand.Arguments(o, @"\\.\pipe\mado-talos-0123");
        await Assert.That(args).IsEquivalentTo(
            ["--talosconfig", @"\\.\pipe\mado-talos-0123", "--nodes", "10.10.0.4", "--endpoints", "10.10.0.4,10.0.0.2", "dashboard"]);
        await Assert.That(TalosCommand.CommandLine(@"C:\Program Files\talos\talosctl.exe", args)).IsEqualTo(
            @"""C:\Program Files\talos\talosctl.exe"" --talosconfig \\.\pipe\mado-talos-0123 --nodes 10.10.0.4 --endpoints 10.10.0.4,10.0.0.2 dashboard");
    }

    [Test]
    [Arguments("a", "a")]
    [Arguments("", "\"\"")]
    [Arguments("a b", "\"a b\"")]
    [Arguments("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [Arguments(@"C:\dir with space\", @"""C:\dir with space\\""")]
    [Arguments(@"a\\""b", @"""a\\\\\""b""")]
    public async Task 引数は_CommandLineToArgvW_で戻る形に囲む(string arg, string quoted)
    {
        await Assert.That(TalosCommand.Quote(arg)).IsEqualTo(quoted);
    }

    [Test]
    public async Task 電源の操作のコマンドも決まった形()
    {
        var o = new TalosOptions(@"C:\ProgramData\mado\talosconfig.dpapi", "10.10.0.4", ["10.10.0.4", "10.0.0.2"]);
        await Assert.That(TalosCommand.PowerArguments(o, @"\\.\pipe\p", TalosPower.Shutdown)).IsEquivalentTo(
            ["--talosconfig", @"\\.\pipe\p", "--nodes", "10.10.0.4", "--endpoints", "10.10.0.4,10.0.0.2", "shutdown", "--wait=false"]);
        await Assert.That(TalosCommand.PowerArguments(o, @"\\.\pipe\p", TalosPower.Reboot)).IsEquivalentTo(
            ["--talosconfig", @"\\.\pipe\p", "--nodes", "10.10.0.4", "--endpoints", "10.10.0.4,10.0.0.2", "reboot", "--wait=false"]);
    }

    [Test]
    public async Task 電源の操作の失敗は端末の出力の最後の行を理由にする()
    {
        var output = "\x1b[?25l\x1b[2J\x1b[1;1Herror executing reboot: 1 error occurred:\x1b[2;1H\t* 10.10.0.4: rpc error: code = PermissionDenied desc = not authorized\x1b[K\r\n\x1b]0;talosctl\x07\r\n"u8;
        await Assert.That(TalosPowerCommand.LastLine(output.ToArray())).IsEqualTo("* 10.10.0.4: rpc error: code = PermissionDenied desc = not authorized");
        await Assert.That(TalosPowerCommand.LastLine("\x1b[2J\r\n"u8.ToArray())).IsNull();
        await Assert.That(TalosPowerCommand.LastLine(Encoding.UTF8.GetBytes(new string('x', 500)))!.Length).IsEqualTo(300);
    }

    [Test]
    public async Task talosctl_は設定の場所か_PATH_から探す()
    {
        var name = OperatingSystem.IsWindows() ? "talosctl.exe" : "talosctl";
        var bin = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "bin"));
        var have = Path.Combine(bin, name);
        var path = string.Join(Path.PathSeparator, ".", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "none")), bin);
        var o = new TalosOptions("t", "n", ["n"]);
        await Assert.That(TalosCommand.FindTalosctl(o, path, p => p == have)).IsEqualTo(have);
        // 相対の PATH は見ない
        await Assert.That(TalosCommand.FindTalosctl(o, ".", p => true)).IsNull();
        await Assert.That(TalosCommand.FindTalosctl(o, null, p => true)).IsNull();
        // 設定に書いてあれば PATH は見ない
        var set = o with { Talosctl = Path.Combine(bin, "x.exe") };
        await Assert.That(TalosCommand.FindTalosctl(set, path, p => p == have)).IsNull();
        await Assert.That(TalosCommand.FindTalosctl(set, path, p => true)).IsEqualTo(set.Talosctl);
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

    // ---- 中継 ----

    sealed class FakeTerminal : ITerminal
    {
        public readonly Channel<byte[]> Output = Channel.CreateUnbounded<byte[]>();
        public readonly Channel<byte[]> Input = Channel.CreateUnbounded<byte[]>();
        public readonly Channel<(int, int)> Sizes = Channel.CreateUnbounded<(int, int)>();
        public bool Disposed;
        public int? ExitCode { get; set; }

        public async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
        {
            if (!await Output.Reader.WaitToReadAsync(ct)) return 0;
            var b = await Output.Reader.ReadAsync(ct);
            b.CopyTo(buf);
            return b.Length;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Input.Writer.TryWrite(data.ToArray());
            return ValueTask.CompletedTask;
        }

        public void Resize(int cols, int rows) => Sizes.Writer.TryWrite((cols, rows));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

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

    /// <summary>閉じるまで読み、届いたバイナリと閉じた理由を返す</summary>
    static async Task<(string Data, string? Reason)> ReadAll(WebSocket ws)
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
                return (Encoding.UTF8.GetString(data.ToArray()), ws.CloseStatusDescription);
            }
            data.Write(buf, 0, r.Count);
        }
    }

    static readonly TalosOptions Opts = new("t", "10.10.0.4", ["10.10.0.4"]);
    static readonly Target WithTalos = new("z", "10.10.0.4", Target.TalosApi, TargetKind.Talos, Talos: Opts);

    [Test]
    public async Task トークンの先が_Talos_の先なら端末を動かして流す()
    {
        var (server, client) = await WebSocketPair();
        var term = new FakeTerminal();
        (TalosOptions, int, int)? started = null;
        string? seen = null;
        var run = TalosRelay.Run(server, t => { seen = t; return WithTalos; }, (o, c, r, _) =>
        {
            started = (o, c, r);
            return Task.FromResult<ITerminal>(term);
        }, _ => { }, CancellationToken.None);

        await SendText(client, """{"token":"tok","cols":120,"rows":40}""");
        await client.SendAsync("ls\r"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
        await SendText(client, """{"cols":100,"rows":30}""");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(Encoding.ASCII.GetString(await term.Input.Reader.ReadAsync(cts.Token))).IsEqualTo("ls\r");
        await Assert.That(await term.Sizes.Reader.ReadAsync(cts.Token)).IsEqualTo((100, 30));
        await Assert.That(seen).IsEqualTo("tok");
        await Assert.That(started).IsEqualTo((Opts, 120, 40));

        term.Output.Writer.TryWrite("dashboard"u8.ToArray());
        term.ExitCode = 0;
        term.Output.Writer.TryComplete();
        var (data, reason) = await ReadAll(client);
        await run.WaitAsync(cts.Token);
        await Assert.That(data).IsEqualTo("dashboard");
        await Assert.That(reason).IsEqualTo("exited 0");
        await Assert.That(term.Disposed).IsTrue();
    }

    [Test]
    public async Task ブラウザが閉じたら端末を閉じる()
    {
        var (server, client) = await WebSocketPair();
        var term = new FakeTerminal();
        var run = TalosRelay.Run(server, _ => WithTalos, (_, _, _, _) => Task.FromResult<ITerminal>(term), _ => { }, CancellationToken.None);
        await SendText(client, """{"token":"tok","cols":80,"rows":24}""");
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(term.Disposed).IsTrue();
    }

    [Test]
    [Arguments("rdp")]
    [Arguments("amt")]
    [Arguments("none")]
    public async Task Talos_の先でないトークンでは動かさない(string kind)
    {
        var (server, client) = await WebSocketPair();
        // 設定を読んだあとは talos の先にしか Talos は入らないが、種類で弾くことを確かめるため、ほかの種類にも入れておく
        Target? target = kind switch
        {
            "rdp" => new Target("pc", "10.0.0.1", 3389, Talos: Opts),
            "amt" => new Target("z", "10.10.0.3", Target.AmtHttp, TargetKind.Amt, Talos: Opts),
            _ => null,
        };
        var started = false;
        var run = TalosRelay.Run(server, _ => target, (_, _, _, _) =>
        {
            started = true;
            return Task.FromResult<ITerminal>(new FakeTerminal());
        }, _ => { }, CancellationToken.None);
        await SendText(client, """{"token":"tok","cols":80,"rows":24}""");
        var (_, reason) = await ReadAll(client);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(reason).IsEqualTo("token rejected");
        await Assert.That(started).IsFalse();
    }

    [Test]
    [Arguments("not json", "bad hello")]
    [Arguments("null", "bad hello")]
    public async Task 最初のメッセージが読めなければ閉じる(string hello, string expected)
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, (_, _, _, _) => Task.FromResult<ITerminal>(new FakeTerminal()), _ => { }, CancellationToken.None);
        await SendText(client, hello);
        var (_, reason) = await ReadAll(client);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(reason).IsEqualTo(expected);
    }

    [Test]
    public async Task 最初のメッセージはテキスト()
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos, (_, _, _, _) => Task.FromResult<ITerminal>(new FakeTerminal()), _ => { }, CancellationToken.None);
        await client.SendAsync("tok\n"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
        var (_, reason) = await ReadAll(client);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(reason).IsEqualTo("hello must be text");
    }

    [Test]
    public async Task 同時に動かすのは上限まで()
    {
        var open = new List<(WebSocket Client, FakeTerminal Term, Task Run)>();
        for (var i = 0; i < TalosRelay.MaxSessions; i++)
        {
            var (server, client) = await WebSocketPair();
            var term = new FakeTerminal();
            var started = new TaskCompletionSource();
            var run = TalosRelay.Run(server, _ => WithTalos, (_, _, _, _) =>
            {
                started.SetResult();
                return Task.FromResult<ITerminal>(term);
            }, _ => { }, CancellationToken.None);
            await SendText(client, """{"token":"tok","cols":80,"rows":24}""");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            open.Add((client, term, run));
        }
        var (s5, c5) = await WebSocketPair();
        var run5 = TalosRelay.Run(s5, _ => WithTalos, (_, _, _, _) => Task.FromResult<ITerminal>(new FakeTerminal()), _ => { }, CancellationToken.None);
        await SendText(c5, """{"token":"tok","cols":80,"rows":24}""");
        await Assert.That((await ReadAll(c5)).Reason).IsEqualTo("busy");
        await run5.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var (client, term, run) in open)
        {
            term.Output.Writer.TryComplete();
            await ReadAll(client);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task 動かせなければ理由を返す()
    {
        var (server, client) = await WebSocketPair();
        var run = TalosRelay.Run(server, _ => WithTalos,
            (_, _, _, _) => throw new TalosStartException("talosctl not found", "PATH"), _ => { }, CancellationToken.None);
        await SendText(client, """{"token":"tok","cols":80,"rows":24}""");
        var (_, reason) = await ReadAll(client);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(reason).IsEqualTo("talosctl not found");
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

    [Test]
    [RunOn(OS.Windows)]
    public async Task ConPTY_で動かしたプロセスの出力が届き_終了コードが取れる()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var pty = ConPty.Start("cmd.exe /d /c echo mado-conpty& exit 3", 80, 24);
        var text = await ReadToEnd(pty);
        await Assert.That(text).Contains("mado-conpty");
        await Assert.That(pty.ExitCode).IsEqualTo(3);
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task talosconfig_は名前付きパイプで動かしたプロセスにだけ渡す()
    {
        if (!OperatingSystem.IsWindows()) return;
        var secret = "context: mado-pipe-test\n"u8.ToArray();
        var pipe = ConfigPipe.Start([.. secret], _ => { });
        // ほかのプロセス(ここでは試験自身)が先に開いても渡さず、切って同じ口で待ち直す
        // type は様子見と読み出しで 2 回開くので、口は 2 つ動かすプロセスに残す(1 つだと、切られた口が空く前に 2 回目が来ると開けない)
        var others = new List<System.IO.Pipes.NamedPipeClientStream>();
        for (var i = 0; i < 2; i++)
        {
            var o = new System.IO.Pipes.NamedPipeClientStream(".", pipe.Path[@"\.\pipe\".Length..], System.IO.Pipes.PipeDirection.In);
            await o.ConnectAsync(5000);
            others.Add(o);
        }
        // 動かしたプロセス(cmd の type)は読める
        await using var pty = ConPty.Start($"cmd.exe /d /c type {pipe.Path}", 200, 24, pipe);
        pipe.Allow(pty.ProcessId);
        foreach (var o in others)
        {
            await Assert.That(await o.ReadAsync(new byte[64]).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(0);
            o.Dispose();
        }
        await Assert.That(await ReadToEnd(pty)).Contains("mado-pipe-test");
    }

    // ---- Linux だけ(コンテナで動かすとき)----

    [Test]
    [RunOn(OS.Linux)]
    public async Task pty_で動かしたプロセスは端末につながり_出力と終了コードが届く()
    {
        if (!OperatingSystem.IsLinux()) return;
        // 標準入力が端末で、制御端末(/dev/tty)も開けること(talosctl dashboard は /dev/tty を開く)。大きさと TERM も渡る
        await using var pty = PosixPty.Start("/bin/sh", ["-c", "test -t 0 && echo tty-ok; : < /dev/tty && echo ctty-ok; stty size; echo \"$TERM\"; exit 3"], 100, 30);
        var text = await ReadToEnd(pty);
        await Assert.That(text).Contains("tty-ok");
        await Assert.That(text).Contains("ctty-ok");
        await Assert.That(text).Contains("30 100");
        await Assert.That(text).Contains("xterm-256color");
        await Assert.That(pty.ExitCode).IsEqualTo(3);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task pty_はキー入力と大きさの変更を渡し_閉じたらプロセスを止める()
    {
        if (!OperatingSystem.IsLinux()) return;
        var pty = PosixPty.Start("/bin/sh", ["-c", "read line; echo \"got:$line\"; read again; stty size; sleep 60"], 80, 24);
        await pty.WriteAsync("hello\r"u8.ToArray(), CancellationToken.None);
        await ReadUntil(pty, "got:hello");
        pty.Resize(120, 40);
        await pty.WriteAsync("\r"u8.ToArray(), CancellationToken.None);
        await ReadUntil(pty, "40 120");
        // sleep の途中で閉じる。プロセスグループごと止まり、終了コードは SIGKILL(128 + 9)
        await pty.DisposeAsync();
        await Assert.That(pty.ExitCode).IsEqualTo(137);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task pty_の子には_mado_の環境変数を渡さない()
    {
        if (!OperatingSystem.IsLinux()) return;
        Environment.SetEnvironmentVariable("MADO_PTY_TEST_SECRET", "leak");
        try
        {
            await using var pty = PosixPty.Start("/bin/sh", ["-c", "echo \"secret:[$MADO_PTY_TEST_SECRET] path:[$PATH]\""], 80, 24);
            var text = await ReadToEnd(pty);
            await Assert.That(text).Contains("secret:[]");
            await Assert.That(text).DoesNotContain("path:[]");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MADO_PTY_TEST_SECRET", null);
        }
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task pty_は子が入力を読まなくても書き込みで止まらず_取り消せる()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var pty = PosixPty.Start("/bin/sh", ["-c", "sleep 60"], 80, 24);
        // 端末の入力の溜め(4KB ほど)より大きく書く。Linux は溢れた分を捨てて返すことが多いが、溜めが埋まって待つときも
        // ct で 1 秒で抜ける。どちらでも 1 秒ほどで戻る(塞がって戻らないのは失敗)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var big = new byte[256 * 1024];
        Array.Fill(big, (byte)'a');
        var write = Task.Run(async () =>
        {
            try { await pty.WriteAsync(big, cts.Token); }
            catch (OperationCanceledException) { }
        });
        await Assert.That(await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(5)))).IsSameReferenceAs(write);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Linux_では平文の_talosconfig_の場所をそのまま_talosctl_に渡す()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("mado-talos-").FullName;
        var config = Path.Combine(dir, "talosconfig");
        File.WriteAllBytes(config, Talosconfig(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero)));
        await Assert.That(TalosSecret.NotAfterOf(config)).IsEqualTo(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));
        // 偽の talosctl。受け取った引数を書いて終わる
        var exe = Path.Combine(dir, "talosctl");
        File.WriteAllText(exe, "#!/bin/sh\necho \"args: $*\"\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var o = new TalosOptions(config, "10.10.0.4", ["10.10.0.4"], exe);
        await using (var term = await TalosTerminal.Start(o, 80, 24, _ => { }))
        {
            var text = await ReadToEnd(term);
            await Assert.That(text).Contains($"args: --talosconfig {config} --nodes 10.10.0.4 --endpoints 10.10.0.4 dashboard");
            await Assert.That(term.ExitCode).IsEqualTo(0);
        }
        var r = await TalosPowerCommand.Run(o, TalosPower.Reboot, _ => { }, CancellationToken.None);
        await Assert.That(r.Ok).IsTrue();
        // 読めない talosconfig は動かす前に理由を返す
        var e = Assert.Throws<TalosStartException>(() => TalosTerminal.Spawn(o with { Talosconfig = Path.Combine(dir, "none") }, _ => [], 80, 24, _ => { }));
        await Assert.That(e.Reason).IsEqualTo("talosconfig unreadable");
    }

    static async Task ReadUntil(ITerminal t, string want)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var all = new StringBuilder();
        var b = new byte[4096];
        while (!all.ToString().Contains(want, StringComparison.Ordinal))
        {
            var n = await t.ReadAsync(b, cts.Token);
            if (n == 0) throw new InvalidOperationException($"{want} の前に終わった: {all}");
            all.Append(Encoding.UTF8.GetString(b, 0, n));
        }
    }

    static async Task<string> ReadToEnd(ITerminal t)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var all = new MemoryStream();
        var b = new byte[4096];
        int n;
        while ((n = await t.ReadAsync(b, cts.Token)) > 0) all.Write(b, 0, n);
        return Encoding.UTF8.GetString(all.ToArray());
    }
}
