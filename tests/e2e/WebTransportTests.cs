using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mado.E2E;

/// <summary>
/// mado の WebTransport を headless の Chromium で試す。tools/wt-e2e/run.sh の mado(名前 mado.test)と xrdp(名前 xrdp)が
/// 同じ wslc network にいて、run.sh が書いた CA を Chromium(NSS)に信頼させてあること(tools/wt-e2e/e2e.sh)。
/// 動かし方は docs/rdp-client.md の「試験」。MADO_E2E=wt のときだけ動く
/// </summary>
[TestClass]
public class WebTransportTests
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

    sealed record Relay(bool Ready, string? Error, int ReadyMs, int TotalMs, int Length, string[]? Tags, string? Hex)
    {
        public override string ToString() => JsonSerializer.Serialize(this with { Hex = null });
    }

    // ページの中で動かす。CONNECT の ?token= に connectToken を付けて開き、RDCleanPath の要求を送って応答の DER を読む
    static async Task<Relay> RelayOverWt(IPage page, string url, string token, string? connectToken = null)
    {
        var json = await page.EvaluateAsync<string>(RelayScript, new { url = $"{url}?token={Uri.EscapeDataString(connectToken ?? token)}", token });
        return JsonSerializer.Deserialize<Relay>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    const string RelayScript = """
        async ({ url, token }) => {
          const tlv = (tag, ...parts) => {
            const body = parts.reduce((a, p) => new Uint8Array([...a, ...p]), new Uint8Array());
            const n = body.length;
            const len = n < 128 ? [n] : n < 256 ? [0x81, n] : [0x82, n >> 8, n & 255];
            return new Uint8Array([tag, ...len, ...body]);
          };
          const utf8 = (s) => tlv(0x0c, new TextEncoder().encode(s));
          const x224 = new Uint8Array([3, 0, 0, 19, 14, 0xe0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 3, 0, 0, 0]);
          const req = tlv(
            0x30,
            tlv(0xa0, tlv(0x02, new Uint8Array([0x0d, 0x3e]))),
            tlv(0xa2, utf8("xrdp")),
            tlv(0xa3, utf8(token)),
            tlv(0xa6, tlv(0x04, x224)),
          );
          const t0 = performance.now();
          const wt = new WebTransport(url);
          wt.closed.catch(() => {});
          try {
            await wt.ready;
          } catch (e) {
            return JSON.stringify({ ready: false, error: String(e) });
          }
          const ready = performance.now() - t0;
          const s = await wt.createBidirectionalStream();
          const w = s.writable.getWriter();
          // 細かく分けて送る(サーバーは揃うまで溜める)
          for (let i = 0; i < req.length; i += 7) await w.write(req.subarray(i, i + 7));
          const r = s.readable.getReader();
          let buf = new Uint8Array();
          const want = () => {
            if (buf.length < 2) return Infinity;
            const l = buf[1];
            if (l < 128) return 2 + l;
            const k = l & 0x7f;
            if (buf.length < 2 + k) return Infinity;
            let n = 0;
            for (let i = 0; i < k; i++) n = n * 256 + buf[2 + i];
            return 2 + k + n;
          };
          try {
            while (buf.length < want()) {
              const { value, done } = await r.read();
              if (done) break;
              buf = new Uint8Array([...buf, ...value]);
            }
          } catch (e) {
            return JSON.stringify({ ready: true, error: String(e), tags: [], hex: "" });
          }
          const total = performance.now() - t0;
          // 外側の SEQUENCE の中のタグを並べる
          const tags = [];
          const head = buf[1] < 128 ? 2 : 2 + (buf[1] & 0x7f);
          for (let i = head; i < buf.length; ) {
            tags.push(buf[i].toString(16));
            const l = buf[i + 1];
            const k = l < 128 ? 0 : l & 0x7f;
            let n = l < 128 ? l : 0;
            for (let j = 0; j < k; j++) n = n * 256 + buf[i + 2 + j];
            i += 2 + k + n;
          }
          const hex = Array.from(buf, (b) => b.toString(16).padStart(2, "0")).join("");
          wt.close();
          return JSON.stringify({ ready: true, readyMs: Math.round(ready), totalMs: Math.round(total), length: buf.length, tags, hex });
        }
        """;

    // 本物のクライアント(web/rdp の openTransport と RDCleanPath)。試験も入れて書き出した web/ を /__e2e/ に route で置いて読む(mado が配るものは束ねてある)。
    // xrdp は NLA が無いので、TLS も選べる要求にする
    const string ClientScript = """
        async ({ token, wt }) => {
          const { openTransport } = await import("/__e2e/rdp/connect.js");
          const cleanpath = await import("/__e2e/rdp/rdcleanpath.js");
          const x224 = await import("/__e2e/rdp/x224.js");
          const logs = [];
          const { stream, kind } = await openTransport({ url: "wss://mado.test/ws", wt, token, onLog: (l) => logs.push(l) });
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
            // headless shell には WebTransport が無いことがある
            Channel = "chromium",
            // Chrome の QUIC は、手元で信頼させた CA の証明書を既定では断る。試験のときだけ許す
            // route で返したページ(/e2e と evil.test)は「公開の網」の扱いになり、内側の網の mado.test へ出るのを Chromium が断る。
            // ほかの origin を断るのが mado であることを見たいので、この確かめは切る
            // WebRTC の host の候補を mDNS の名前(.local)で隠さない。エージェントのコンテナは .local を引けないので、同じ網の中ではつながらなくなる。
            // 本番は STUN の候補(外から見た住所)でつながる
            Args = ["--webtransport-developer-mode", "--disable-features=LocalNetworkAccessChecks,WebRtcHideLocalIpsWithMdns"],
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
    public async Task WebTransport()
    {
        E2E.Require("wt");
        var checks = new Checks();
        using var pw = await E2E.Playwright();
        var (browser, page) = await Open(pw);
        await using var _ = browser;
        var info = await page.EvaluateAsync<string>("async () => JSON.stringify(await (await fetch(\"/api/session\")).json())");
        checks.Check(JsonDocument.Parse(info).RootElement.TryGetProperty("wt", out var wt) && wt.GetString() == $"{Origin}/wt", $"/api/session に wt がある  {info}");

        var token = RelayToken();
        var good = await RelayOverWt(page, $"{Origin}/wt", token);
        checks.Check(good.Ready && good.Tags is { } t && t.Contains("a6") && t.Contains("a7"), $"WebTransport で RDCleanPath の応答(x224 [6] と証明書 [7])  {good}");

        var real = JsonDocument.Parse(await page.EvaluateAsync<string>(ClientScript, new { token = RelayToken(), wt = "https://mado.test/wt" })).RootElement;
        checks.Check(real.GetProperty("kind").GetString() == "WebTransport" && real.GetProperty("certs").GetInt32() > 0,
            $"web/rdp のクライアントが WebTransport で RDCleanPath を通す  {real}");
        // UDP の来ない port を指す。WebTransport は時間切れになり、WebSocket に移る
        var fallback = JsonDocument.Parse(await page.EvaluateAsync<string>(ClientScript, new { token = RelayToken(), wt = "https://mado.test:4443/wt" })).RootElement;
        checks.Check(fallback.GetProperty("kind").GetString() == "WebSocket" && fallback.GetProperty("certs").GetInt32() > 0,
            $"WebTransport が開かなければ WebSocket に移る  {fallback}");

        var replay = await RelayOverWt(page, $"{Origin}/wt", token);
        checks.Check(!replay.Ready, $"使ったトークンでは CONNECT から断る  {replay.Error}");
        var bad = await RelayOverWt(page, $"{Origin}/wt", "bad");
        checks.Check(!bad.Ready, $"でたらめなトークンは CONNECT から断る  {bad.Error}");
        var other = await RelayOverWt(page, $"{Origin}/wt", RelayToken(), RelayToken());
        // http_status_code は [1] INTEGER 401 → a1 04 02 02 01 91
        checks.Check(other.Ready && other.Tags is { } ot && ot.Contains("a1") && other.Hex!.Contains("a10402020191"),
            $"CONNECT と違うトークンを RDCleanPath に入れたら 401  {other}");
        var path = await RelayOverWt(page, $"{Origin}/other", RelayToken());
        checks.Check(!path.Ready, $"/wt 以外のパスは開かない  {path.Error}");

        // 放っておいた口は閉じられる。CONNECT の後に stream を開かないとき、開いても要求を送らないとき(どちらも 10 秒)
        var idle = JsonDocument.Parse(await page.EvaluateAsync<string>("""
            async (url) => {
              const t0 = performance.now();
              const wt = new WebTransport(url);
              await wt.ready;
              const info = await Promise.race([
                wt.closed.then((i) => JSON.stringify(i), (e) => String(e)),
                new Promise((r) => setTimeout(() => r("まだ開いている"), 15000)),
              ]);
              return JSON.stringify({ info, ms: Math.round(performance.now() - t0) });
            }
            """, $"{Origin}/wt?token={Uri.EscapeDataString(RelayToken())}")).RootElement;
        checks.Check(idle.GetProperty("info").GetString() != "まだ開いている" && idle.GetProperty("ms").GetInt32() < 13000,
            $"stream を開かないセッションは 10 秒で閉じる  {idle}");
        var silent = JsonDocument.Parse(await page.EvaluateAsync<string>("""
            async (url) => {
              const t0 = performance.now();
              const wt = new WebTransport(url);
              wt.closed.catch(() => {});
              await wt.ready;
              const s = await wt.createBidirectionalStream();
              // 何か書かないと stream がサーバーに届かない。RDCleanPath の頭の 1 バイトだけ送る
              const w = s.writable.getWriter();
              await w.write(new Uint8Array([0x30]));
              const r = s.readable.getReader();
              let n = 0;
              let hex = "";
              try {
                for (;;) {
                  const { value, done } = await r.read();
                  if (done) break;
                  n += value.length;
                  hex += Array.from(value, (b) => b.toString(16).padStart(2, "0")).join("");
                }
              } catch (e) {
                hex += ` ${e}`;
              }
              return JSON.stringify({ n, hex, ms: Math.round(performance.now() - t0) });
            }
            """, $"{Origin}/wt?token={Uri.EscapeDataString(RelayToken())}")).RootElement;
        // http_status_code 408 → a1 04 02 02 01 98
        checks.Check(silent.GetProperty("hex").GetString()!.Contains("a10402020198") && silent.GetProperty("ms").GetInt32() < 13000,
            $"要求を送り切らない stream は 10 秒で 408 を返して閉じる  {silent}");

        await page.GotoAsync("https://evil.test/e2e");
        var evil = await RelayOverWt(page, $"{Origin}/wt", RelayToken());
        checks.Check(!evil.Ready, $"ほかの origin からは開かない  {evil.Error}");

        checks.ThrowIfFailed();
    }

    /// <summary>
    /// エージェントの先(xrdp-agent)。tools/wt-e2e/agent.sh のエージェントが mado につながっていること。
    /// ブラウザ → mado(/ws・/wt)→ エージェント → 127.0.0.1(socat)→ xrdp で RDCleanPath の応答が返り、
    /// エージェントのいない先(offline)は分かる言葉で断られる
    /// </summary>
    [TestMethod]
    public async Task Agent()
    {
        E2E.Require("wt");
        var checks = new Checks();
        using var pw = await E2E.Playwright();
        var (browser, page) = await Open(pw);
        await using var _ = browser;
        async Task<string> Client(string target, string wt)
        {
            try
            {
                return await page.EvaluateAsync<string>(ClientScript, new { token = RelayToken(target), wt });
            }
            catch (PlaywrightException e)
            {
                return e.Message;
            }
        }

        // エージェントが張りに来るまで待つ
        var ws = "";
        for (var i = 0; i < 30; i++)
        {
            ws = await Client("xrdp-agent", "https://mado.test:4443/wt");
            if (!ws.Contains("エージェントが mado につながっていない")) break;
            await Task.Delay(2000, TestContext.CancellationToken);
        }
        checks.Check(ws.Contains("\"kind\":\"WebSocket\"") && !ws.Contains("\"certs\":0"), $"/ws でエージェントの先の RDP まで通る  {ws}");
        var wt = await Client("xrdp-agent", $"{Origin}/wt");
        checks.Check(wt.Contains("\"kind\":\"WebTransport\"") && !wt.Contains("\"certs\":0"), $"/wt でエージェントの先の RDP まで通る  {wt}");
        var offline = await Client("offline", "https://mado.test:4443/wt");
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
              wt: "https://mado.test:4443/wt",
              rtc: { url: `/api/rtc/${target}`, stun: info.stun ?? [] },
              token,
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
    /// エージェントの先の WebRTC(docs/agent.md の 2 段目)。tools/wt-e2e/agent.sh のエージェント(libdatachannel をソースから作ったもの)が
    /// mado につながっていること。DataChannel が開いてエージェントの先の RDP まで通ることと、開かなければ mado の中継に移ること、
    /// エージェントのいない先は WebRTC も中継も分かる言葉で断られることを見る
    /// </summary>
    [TestMethod]
    public async Task AgentRtc()
    {
        E2E.Require("wt");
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
