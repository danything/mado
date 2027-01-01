using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mado.E2E;

/// <summary>
/// RDP の中継(/ws・エージェント・WebRTC)を headless の Chromium で試す。tools/relay-e2e/run.sh の mado(名前 mado.test)と xrdp(名前 xrdp)が
/// 同じ wslc network にいて、run.sh が書いた CA を Chromium(NSS)に信頼させてあること(tools/relay-e2e/e2e.sh)。
/// 動かし方は docs/rdp-client.md の「試験」。MADO_E2E=relay のときだけ動く
/// </summary>
[TestClass]
public class RelayTests
{
    public TestContext TestContext { get; set; } = null!;

    const string Origin = "https://mado.test";

    static string RelayToken(string target = "xrdp") => E2E.Sign(new()
    {
        ["sub"] = "u1",
        ["target"] = target,
        ["jti"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
        ["name"] = "e2e",
    }, 60);

    // 本物のクライアント(web/rdp の openTransport と RDCleanPath)。試験も入れて書き出した web/ を /__e2e/ に route で置いて読む(mado が配るものは束ねてある)。
    // xrdp は NLA が無いので、TLS も選べる要求にする
    const string ClientScript = """
        async ({ token }) => {
          const { openTransport } = await import("/__e2e/rdp/connect.js");
          const cleanpath = await import("/__e2e/rdp/rdcleanpath.js");
          const x224 = await import("/__e2e/rdp/x224.js");
          const logs = [];
          const { stream, kind } = await openTransport({ url: "wss://mado.test/ws", onLog: (l) => logs.push(l) });
          stream.write(cleanpath.request(x224.connectionRequest(x224.PROTOCOL.SSL | x224.PROTOCOL.HYBRID), token, "xrdp"));
          const resp = await cleanpath.readResponse(stream);
          stream.close();
          return JSON.stringify({ kind, certs: resp.certChain.length, cc: resp.x224.length, logs });
        }
        """;

    /// <summary>Chromium を開き、ログインの Cookie を入れて mado.test/e2e(と evil.test/e2e)を出せるページにする</summary>
    static async Task<(IBrowser Browser, IPage Page)> Open(IPlaywright pw)
    {
        var browser = await pw.Chromium.LaunchAsync(new()
        {
            // ふだんの Chrome と同じ新しい headless で動かす
            Channel = "chromium",
            // route で返したページ(/e2e と evil.test)は「公開の網」の扱いになり、内側の網の mado.test へ出るのを Chromium が断る。
            // ほかの origin を断るのが mado であることを見たいので、この確かめは切る
            // WebRTC の host の候補を mDNS の名前(.local)で隠さない。エージェントのコンテナは .local を引けないので、同じ網の中ではつながらなくなる。
            // 本番は STUN の候補(外から見た住所)でつながる
            Args = ["--disable-features=LocalNetworkAccessChecks,WebRtcHideLocalIpsWithMdns"],
        });
        Console.WriteLine($"browser {browser.Version}");
        var context = await browser.NewContextAsync();
        await context.AddCookiesAsync([new Cookie
        {
            Name = "mado",
            Value = E2E.Sign(new() { ["sub"] = "u1", ["name"] = "e2e" }, 3600),
            Domain = "mado.test",
            Path = "/",
            Secure = true,
            HttpOnly = true,
        }]);
        var page = await context.NewPageAsync();
        page.Console += (_, m) => Console.WriteLine($"[console] {m.Text}");
        await page.RouteAsync($"{Origin}/e2e", r => r.FulfillAsync(new() { ContentType = "text/html", Body = "<!doctype html><title>e2e</title>" }));
        await page.RouteAsync($"{Origin}/__e2e/**", E2E.ServeWeb("/__e2e"));
        await page.RouteAsync("https://evil.test/e2e", r => r.FulfillAsync(new() { ContentType = "text/html", Body = "<!doctype html><title>evil</title>" }));
        await page.GotoAsync($"{Origin}/e2e");
        return (browser, page);
    }

    [TestMethod]
    public async Task Direct()
    {
        E2E.Require("relay");
        var checks = new Checks();
        using var pw = await E2E.Playwright();
        var (browser, page) = await Open(pw);
        await using var _ = browser;
        var token = RelayToken();
        var good = await Client(page, token);
        checks.Check(good.Contains("\"kind\":\"WebSocket\"") && !good.Contains("\"certs\":0"), $"/ws で RDCleanPath の応答(x224 と証明書)まで通る  {good}");
        var replay = await Client(page, token);
        checks.Check(!replay.Contains("\"certs\""), $"使ったトークンは断る  {replay}");
        await page.GotoAsync("https://evil.test/e2e");
        var evil = await page.EvaluateAsync<string>("""
            () => new Promise((r) => {
              const ws = new WebSocket("wss://mado.test/ws");
              ws.onopen = () => r("開いた");
              ws.onerror = () => r("断られた");
            })
            """);
        checks.Check(evil == "断られた", $"ほかの origin からは開かない  {evil}");
        checks.ThrowIfFailed();
    }

    static async Task<string> Client(IPage page, string token)
    {
        try { return await page.EvaluateAsync<string>(ClientScript, new { token }); }
        catch (PlaywrightException e) { return e.Message; }
    }

    /// <summary>
    /// エージェントの先(xrdp-agent)。tools/relay-e2e/agent.sh のエージェントが mado につながっていること。
    /// ブラウザ → mado(/ws)→ エージェント → 127.0.0.1(socat)→ xrdp で RDCleanPath の応答が返り、
    /// エージェントのいない先(offline)は分かる言葉で断られる
    /// </summary>
    [TestMethod]
    public async Task Agent()
    {
        E2E.Require("relay");
        var checks = new Checks();
        using var pw = await E2E.Playwright();
        var (browser, page) = await Open(pw);
        await using var _ = browser;
        // エージェントが張りに来るまで待つ
        var ws = "";
        for (var i = 0; i < 30; i++)
        {
            ws = await Client(page, RelayToken("xrdp-agent"));
            if (!ws.Contains("エージェントが mado につながっていない")) break;
            await Task.Delay(2000, TestContext.CancellationToken);
        }
        checks.Check(ws.Contains("\"kind\":\"WebSocket\"") && !ws.Contains("\"certs\":0"), $"/ws でエージェントの先の RDP まで通る  {ws}");
        var offline = await Client(page, RelayToken("offline"));
        checks.Check(offline.Contains("エージェントが mado につながっていない"), $"エージェントのいない先は断る  {offline}");

        checks.ThrowIfFailed();
    }

    // エージェントの先へ、本物のクライアント(openTransport)で WebRTC を試す。RDCleanPath の応答の後、MCS の Connect Initial を送って
    // xrdp の Connect Response(TPKT)が返るまで見る(DataChannel の上を RDP のバイトが両方向に流れる)。
    // strip なら /api/rtc の offer と answer から候補を消し、DataChannel が開かないようにする(P2P が通らない回線の代わり)
    const string RtcClientScript = """
        async ({ token, target, strip }) => {
          const { openTransport } = await import("/__e2e/rdp/connect.js");
          const cleanpath = await import("/__e2e/rdp/rdcleanpath.js");
          const x224 = await import("/__e2e/rdp/x224.js");
          const mcs = await import("/__e2e/rdp/mcs.js");
          const info = await (await fetch("/api/session")).json();
          const orig = window.fetch;
          if (strip) {
            const drop = (s) => s.split("\r\n").filter((l) => !l.startsWith("a=candidate:")).join("\r\n");
            window.fetch = async (url, init) => {
              if (!String(url).startsWith("/api/rtc/")) return orig(url, init);
              const res = await orig(url, { ...init, body: JSON.stringify({ sdp: drop(JSON.parse(init.body).sdp) }) });
              if (!res.ok) return res;
              return new Response(JSON.stringify({ sdp: drop((await res.json()).sdp) }), { headers: { "content-type": "application/json" } });
            };
          }
          const logs = [];
          const t0 = performance.now();
          try {
            const { stream, kind } = await openTransport({
              url: "wss://mado.test/ws",
              rtc: { url: `/api/rtc/${target}`, stun: info.stun ?? [] },
              onLog: (l) => logs.push(l),
            });
            const opened = Math.round(performance.now() - t0);
            stream.write(cleanpath.request(x224.connectionRequest(x224.PROTOCOL.SSL | x224.PROTOCOL.HYBRID), token, target));
            const resp = await cleanpath.readResponse(stream);
            const cc = x224.parseConnectionConfirm(resp.x224);
            stream.write(x224.data(mcs.connectInitial(mcs.gccCreateRequest(
              { width: 1024, height: 768, selectedProtocol: cc.selectedProtocol, clientName: "e2e", keyboardLayout: mcs.DEFAULT_KEYBOARD_LAYOUT },
              [mcs.DRDYNVC]))));
            const head = await stream.read(4);
            const body = await stream.read(((head[2] << 8) | head[3]) - 4);
            stream.close();
            return JSON.stringify({ kind, opened, certs: resp.certChain.length, mcs: head[0] === 3 ? body.length + 4 : 0, stun: info.stun, logs });
          } catch (e) {
            return JSON.stringify({ error: String(e), logs });
          } finally {
            window.fetch = orig;
          }
        }
        """;

    /// <summary>
    /// エージェントの先の WebRTC(docs/agent.md の 2 段目)。tools/relay-e2e/agent.sh のエージェント(libdatachannel をソースから作ったもの)が
    /// mado につながっていること。DataChannel が開いてエージェントの先の RDP まで通ることと、開かなければ mado の中継に移ること、
    /// エージェントのいない先は WebRTC も中継も分かる言葉で断られることを見る
    /// </summary>
    [TestMethod]
    public async Task AgentRtc()
    {
        E2E.Require("relay");
        var checks = new Checks();
        using var pw = await E2E.Playwright();
        var (browser, page) = await Open(pw);
        await using var _ = browser;
        async Task<JsonElement> Client(string target, bool strip = false) =>
            JsonDocument.Parse(await page.EvaluateAsync<string>(RtcClientScript, new { token = RelayToken(target), target, strip })).RootElement;

        // エージェントが張りに来るまで待つ
        var p2p = await Client("xrdp-agent");
        for (var i = 0; i < 30 && p2p.TryGetProperty("error", out var err) && err.GetString()!.Contains("エージェントが mado につながっていない"); i++)
        {
            await Task.Delay(2000, TestContext.CancellationToken);
            p2p = await Client("xrdp-agent");
        }
        checks.Check(p2p.TryGetProperty("kind", out var k) && k.GetString() == "WebRTC"
            && p2p.GetProperty("certs").GetInt32() > 0 && p2p.GetProperty("mcs").GetInt32() > 7,
            $"DataChannel が開き、エージェントの先の RDP と両方向に流れる  {p2p}");

        var fallback = await Client("xrdp-agent", strip: true);
        checks.Check(fallback.TryGetProperty("kind", out var fk) && fk.GetString() == "WebSocket"
            && fallback.GetProperty("certs").GetInt32() > 0 && fallback.GetProperty("mcs").GetInt32() > 7
            && fallback.GetProperty("logs")[0].GetString()!.Contains("開かない"),
            $"DataChannel が開かなければ mado の中継に移って RDP まで通る  {fallback}");

        var offline = await Client("offline");
        checks.Check(offline.GetProperty("error").GetString()!.Contains("エージェントが mado につながっていない")
            && offline.GetProperty("logs")[0].GetString()!.Contains("503"),
            $"エージェントのいない先は、WebRTC(503)も中継も断る  {offline}");

        checks.ThrowIfFailed();
    }
}
