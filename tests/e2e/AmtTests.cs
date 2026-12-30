using System.Text;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mado.E2E;

/// <summary>
/// AMT と Talos の先の e2e。tools/amt-e2e/run.sh の mado(mado.test:8080、tls は off)と、ここで立てる偽の AMT(amt.test)を amtnet に置く。
/// Api は mado を通して偽の AMT の電源・SOL・IDE-R を本物の web/amt のクライアントで試し、Talos の入口と API の確かめを見る。
/// Ui は画面を headless の Chromium で操作し、画面を out/ に PNG で残す。
/// 動かし方は docs/amt.md の「試験」。MADO_E2E=amt のときだけ動く
/// </summary>
[TestClass]
public class AmtTests
{
    public TestContext TestContext { get; set; } = null!;

    const string Origin = "http://mado.test:8080";
    const string Password = "P@ssw0rd!";
    /// <summary>一覧のつなぐ先のリンク(先ごとのページへ)</summary>
    static string Link(string name) => $"a.target[href=\"/{(name.StartsWith("z440-talos") ? "talos" : name == "pc" ? "rdp" : "amt")}/{name}\"]";

    static readonly SemaphoreSlim gate = new(1);
    static IPlaywright? playwright;
    static FakeAmt? fake;
    static FakeTalos? fakeTalos;

    /// <summary>偽の Talos API の talosconfig。mado のコンテナとはリポジトリ(/src)を分けているので、そこに書く(tools/amt-e2e/run.sh)</summary>
    const string TalosconfigPath = "obj/amt-e2e/talosconfig";

    /// <summary>偽の AMT と偽の Talos API を 1 度だけ立てる(Api と Ui で同じものを使う)</summary>
    static async Task<IPlaywright> Setup()
    {
        await gate.WaitAsync();
        try
        {
            if (playwright is null)
            {
                playwright = await E2E.Playwright();
                var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chromium" });
                fake = await FakeAmt.Start(browser);
                fakeTalos = await FakeTalos.Start(Path.Combine(E2E.RepoRoot, TalosconfigPath));
            }
            return playwright;
        }
        finally
        {
            gate.Release();
        }
    }

    [ClassCleanup]
    public static async Task Teardown()
    {
        if (fake is not null) await fake.DisposeAsync();
        if (fakeTalos is not null) await fakeTalos.DisposeAsync();
        playwright?.Dispose();
    }

    static HttpClient Http() => new(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(Origin) };

    static HttpRequestMessage Request(HttpMethod method, string url, string? cookie, string? origin, HttpContent? content = null)
    {
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (cookie is not null) r.Headers.Add("Cookie", cookie);
        if (origin is not null) r.Headers.Add("Origin", origin);
        return r;
    }

    [TestMethod]
    public async Task Api()
    {
        E2E.Require("amt");
        var pw = await Setup();
        var checks = new Checks();
        var cookie = $"mado={E2E.LoginCookie()}";
        using var http = Http();

        // 1. 一覧に AMT の先と Talos の先が種類つきで出る
        var session = JsonDocument.Parse(await (await http.SendAsync(Request(HttpMethod.Get, "/api/session", cookie, Origin), TestContext.CancellationToken)).Content.ReadAsStringAsync(TestContext.CancellationToken)).RootElement;
        var targets = session.GetProperty("targets").EnumerateArray().Select(t => (Name: t.GetProperty("name").GetString(), Type: t.GetProperty("type").GetString())).ToList();
        checks.Check(targets.Contains(("z440-amt", "amt")) && targets.Contains(("pc", "rdp")) && targets.Contains(("z440-talos", "talos")),
            $"/api/session の targets: {session.GetProperty("targets")}");

        // 2・3・5〜7 は本物の web/amt のクライアントをページの中で動かす。8 はページの中から /ws/talos につなぐ。
        // 試験も入れて書き出した web/ を mado の origin の /__e2e/ に route で置き、そこから読む(Cookie と Origin はブラウザが付ける)。
        // 本番の /amt/client.js を使わないのは、偽の AMT の部品と同じ木から読まないと instanceof が合わないため
        await using var browser = await pw.Chromium.LaunchAsync();
        var context = await browser.NewContextAsync();
        await context.AddCookiesAsync([new Cookie { Name = "mado", Value = E2E.LoginCookie(), Url = Origin }]);
        await context.RouteAsync($"{Origin}/__e2e/**", E2E.ServeWeb("/__e2e"));
        var page = await context.NewPageAsync();
        page.Console += (_, m) => Console.WriteLine($"console: {m.Text}");
        // ページは mado のものを開く。route で返したページは「公開の網」の扱いになり、http の mado.test(内側の網)への fetch を Chromium が断る
        await page.GotoAsync(Origin);
        var r = JsonDocument.Parse(await page.EvaluateAsync<string>(ClientScript)).RootElement;
        string S(string name) => r.GetProperty(name).ToString();

        // 2. WS-Man: 電源の状態を読み、切って、入れる
        checks.Check(r.GetProperty("p1").GetProperty("state").GetInt32() == 2, $"電源の状態 {S("p1")}");
        checks.Check(S("off") == "0", "電源を切る(8)");
        checks.Check(S("p2") == "8", "切れた");
        checks.Check(S("on") == "0", "電源を入れる(2)");
        checks.Check(S("p3") == "2", "入った");
        // 3. パスワードが違えば AmtAuthError
        checks.Check(S("wrong") == "AmtAuthError", $"違うパスワードは断られる ({S("wrong")})");

        // 2b. 中からの道: host の無い先を、エージェントの中継で同じ偽の AMT に届ける(Digest もそのまま)
        checks.Check(S("i1") == "2" && S("i2") == "0" && S("i3") == "8" && S("i4") == "0",
            $"中から電源の状態を読んで切って入れる ({S("i1")} {S("i2")} {S("i3")} {S("i4")} {(r.TryGetProperty("inside", out var ie) ? ie : "")})");
        // 2c. IP の設定を、中からと外からの両方の道で変える
        checks.Check(r.TryGetProperty("ip", out var ip) && ip.GetString() == "10.0.0.3 true 10.0.1.3 true 10.0.0.3", $"IP の設定を変えて読み直す ({ip})");
        // 6b. 中からは SOL・IDE-R の中継をしない
        checks.Check(S("insideToken") == "token rejected", $"中からの先のトークンは /ws/amt で断る ({S("insideToken")})");
        var insidePage = await (await http.SendAsync(Request(HttpMethod.Get, "/amt/z440-inside", cookie, null), TestContext.CancellationToken)).Content.ReadAsStringAsync(TestContext.CancellationToken);
        checks.Check(insidePage.Contains("data-inside") && insidePage.Contains("AMT・中から")
            && System.Text.RegularExpressions.Regex.IsMatch(insidePage, "id=\"amt-sol\"[^>]*hidden") && System.Text.RegularExpressions.Regex.IsMatch(insidePage, "id=\"ider-boot\"[^>]*hidden"),
            "中からの先のページは印を付け、SOL と ISO のボタンを隠す");
        var outsidePage = await (await http.SendAsync(Request(HttpMethod.Get, "/amt/z440-amt", cookie, null), TestContext.CancellationToken)).Content.ReadAsStringAsync(TestContext.CancellationToken);
        checks.Check(!outsidePage.Contains("data-inside") && !System.Text.RegularExpressions.Regex.IsMatch(outsidePage, "id=\"amt-sol\"[^>]*hidden"), "外からの先のページはそのまま");

        // 4. 宛先の制限: RDP の先、無い先、Origin の違い、ログインなし
        Task<HttpResponseMessage> Post(string name, string? c, string? o, string body = "<x/>") =>
            http.SendAsync(Request(HttpMethod.Post, $"/api/amt/{Uri.EscapeDataString(name)}/wsman", c, o,
                new StringContent(body, Encoding.UTF8, "application/soap+xml")), TestContext.CancellationToken);
        checks.Check((int)(await Post("pc", cookie, Origin)).StatusCode == 404, "RDP の先には WS-Man を送らない (404)");
        checks.Check((int)(await Post("10.10.0.3", cookie, Origin)).StatusCode == 404, "アドレスでは送れない (404)");
        checks.Check((int)(await Post("z440-amt", cookie, "https://evil.example")).StatusCode == 403, "Origin が違えば 403");
        checks.Check((int)(await Post("z440-amt", null, Origin)).StatusCode == 401, "ログインなしは 401");
        var big = await Post("z440-amt", cookie, Origin, new string('x', 70 * 1024));
        checks.Check((int)big.StatusCode == 413, $"大きすぎる本文は 413 ({(int)big.StatusCode})");

        // 4b. 生死の確認と Wake-on-LAN(docs/ping-wol.md)。このコンテナの UDP 9 番で、mado とエージェントの送ったものを受ける
        var states = JsonDocument.Parse(await (await http.SendAsync(Request(HttpMethod.Get, "/api/reach", cookie, null), TestContext.CancellationToken)).Content.ReadAsStringAsync(TestContext.CancellationToken)).RootElement;
        string? State(string name) => states.GetProperty(name).GetString();
        checks.Check(State("pc") == "host" && State("z440-amt") == "open" && State("z440-inside") == "open" && State("z440-talos") == "open", $"/api/reach: {states}");
        checks.Check((int)(await http.SendAsync(Request(HttpMethod.Get, "/api/reach", null, null), TestContext.CancellationToken)).StatusCode == 401, "/api/reach もログインが要る");
        using var udp = new System.Net.Sockets.UdpClient(9);
        var addresses = new Dictionary<string, string[]>();
        foreach (var h in new[] { "mado.test", "amt.test" })
            addresses[h] = [.. (await System.Net.Dns.GetHostAddressesAsync(h, TestContext.CancellationToken)).Select(a => a.ToString())];
        async Task<int> Wake(string name, string? c, string? o) => (int)(await http.SendAsync(Request(HttpMethod.Post, $"/api/wake/{name}", c, o), TestContext.CancellationToken)).StatusCode;
        async Task Woken(string name, string mac, string from)
        {
            var status = await Wake(name, cookie, Origin);
            var (hex, sender) = ("", "");
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var got = await udp.ReceiveAsync(wait.Token);
                (hex, sender) = (Convert.ToHexString(got.Buffer), got.RemoteEndPoint.Address.ToString());
            }
            catch (OperationCanceledException) { }
            checks.Check(status == 204 && hex == "FFFFFFFFFFFF" + string.Concat(Enumerable.Repeat(mac, 16)) && addresses[from].Contains(sender), $"{name} の WoL が {from} から届いた ({status} {sender} {hex})");
        }
        checks.Check(await Wake("pc", cookie, "https://evil.example") == 403 && await Wake("pc", null, Origin) == 401, "WoL も Origin とログインを確かめる");
        checks.Check(await Wake("z440-amt", cookie, Origin) == 404, "mac の無い先は起こせない (404)");
        // wake_via の無い先は mado が、ある先はこのコンテナのエージェントが送る
        await Woken("pc", "00005E005301", "mado.test");
        await Woken("z440-talos", "00005E005302", "amt.test");
        checks.Check(await Wake("pc", cookie, Origin) == 429, "続けては送れない (429)");

        // 5. SOL: /ws/amt にトークンの行を送り、リダイレクトを話す
        checks.Check(r.GetProperty("solBanner").GetBoolean(), "SOL の出力が届く");
        checks.Check(r.GetProperty("solEcho").GetBoolean(), "SOL のキー入力が届いて返る");
        // 6. RDP の先のトークンでは SOL の中継は閉じる
        checks.Check(S("rdpToken") == "token rejected", $"RDP の先のトークンは断る ({S("rdpToken")})");
        // 7. IDE-R: ISO を CD として見せ、偽の AMT(BIOS の代わり)の読み出しに答える。起動の設定と電源の操作も通す
        var stats = r.GetProperty("ider").GetProperty("stats");
        checks.Check(stats.GetProperty("bytesRead").GetInt32() == 5 * 2048 && stats.GetProperty("lastLba").GetInt32() == 20,
            $"IDE-R の読み出しに答えた ({stats}、{r.GetProperty("ider").GetProperty("reason")})");
        checks.Check(r.GetProperty("boot").TryGetProperty("result", out var br) && br.GetInt32() == 0, $"IDE-R から起動の設定と電源の操作 ({S("boot")})");
        // 8. Talos のダッシュボード: /ws/talos は talos の先のトークンだけを受ける。
        // mado が偽の Talos API(FakeTalos.cs)を mTLS で読み、ホスト名とサービスの入った中身と、カーネルと machined のログを JSON の値で流す
        checks.Check(S("dashTalos") == $"{FakeTalos.Hostname}/14", $"Talos の先のトークンで Talos API を読んで流す ({S("dashTalos")})");
        checks.Check(S("dashAmt") == "token rejected", $"AMT の先のトークンではダッシュボードを動かさない ({S("dashAmt")})");

        // 9. Talos の電源の操作: Origin・ログイン・先の種類・操作の名前を確かめる。偽の Talos API は受け付ける
        Task<HttpResponseMessage> Power(string name, string action, string? c, string? o) =>
            http.SendAsync(Request(HttpMethod.Post, $"/api/talos/{Uri.EscapeDataString(name)}/{action}", c, o), TestContext.CancellationToken);
        checks.Check((int)(await Power("z440-talos", "reboot", cookie, "https://evil.example")).StatusCode == 403, "Talos の電源: Origin が違えば 403");
        checks.Check((int)(await Power("z440-talos", "reboot", null, Origin)).StatusCode == 401, "Talos の電源: ログインなしは 401");
        checks.Check((int)(await Power("z440-amt", "reboot", cookie, Origin)).StatusCode == 404, "Talos の電源: AMT の先には動かさない (404)");
        checks.Check((int)(await Power("z440-talos", "upgrade", cookie, Origin)).StatusCode == 404, "Talos の電源: 決まった操作のほかは 404");
        var shutdown = await Power("z440-talos", "shutdown", cookie, Origin);
        var sbody = await shutdown.Content.ReadAsStringAsync(TestContext.CancellationToken);
        var sj = JsonDocument.Parse(sbody).RootElement;
        checks.Check((int)shutdown.StatusCode == 200 && sj.GetProperty("ok").GetBoolean(),
            $"Talos の電源: talos の先なら Talos API に頼む ({(int)shutdown.StatusCode} {sbody})");
        checks.Check(fakeTalos!.Calls.Contains("Shutdown"), "Talos の電源: 偽の Talos API に Shutdown が届く");

        checks.ThrowIfFailed();
    }

    /// <summary>ページの中で動かす、AMT と Talos のクライアントの試験(結果は JSON の文字にして返す)</summary>
    const string ClientScript = """
        async () => {
          const { AmtAuthError, WsmanClient } = await import("/__e2e/amt/client.js");
          const { BufferedTransport, FAKE, fakeIso } = await import("/__e2e/amt/amt.fixture.js");
          const { IderSession } = await import("/__e2e/amt/ider.js");
          const { SolSession } = await import("/__e2e/amt/redirect.js");
          const sleep = (ms, v) => new Promise((r) => setTimeout(() => r(v), ms));
          const session = await (await fetch("/api/session")).json();
          const out = {};

          const amt = new WsmanClient("z440-amt", FAKE.username, FAKE.password);
          out.p1 = await amt.power();
          out.off = await amt.changePower(8);
          out.p2 = (await amt.power()).state;
          out.on = await amt.changePower(2);
          out.p3 = (await amt.power()).state;
          try {
            await new WsmanClient("z440-amt", FAKE.username, "wrong").power();
            out.wrong = "違うパスワードで通ってしまった";
          } catch (e) {
            out.wrong = e instanceof AmtAuthError ? "AmtAuthError" : String(e);
          }
          // 中からの道(host の無い先。エージェント amt-agent の中継を通る)
          const inside = new WsmanClient("z440-inside", FAKE.username, FAKE.password);
          try {
            out.i1 = (await inside.power()).state;
            out.i2 = await inside.changePower(8);
            out.i3 = (await inside.power()).state;
            out.i4 = await inside.changePower(2);
            // IP の設定(docs/amt-ip.md): 中から固定で変え、外から元に戻す。どちらも読み直した結果
            const { changeIp, getIp, parseIp } = await import("/__e2e/amt/ip.js");
            const before = parseIp(await inside.call(getIp()));
            const want = { ...before, ip: "10.0.1.3", gateway: "10.0.1.1" };
            const i = await changeIp(inside, want);
            const o = await changeIp(amt, before);
            out.ip = [before.ip, i.done, i.state?.ip, o.done, o.state?.ip].join(" ");
          } catch (e) {
            out.inside = String(e);
          }

          const token = async (target) =>
            (await (await fetch(`/api/token?target=${encodeURIComponent(target)}`)).json()).token;
          async function openWs() {
            const ws = new WebSocket(`${session.ws}/amt`);
            ws.binaryType = "arraybuffer";
            let onClose = () => {};
            const closed = new Promise((r) => { onClose = r; });
            const io = new BufferedTransport((b) => ws.send(b), () => ws.close());
            ws.addEventListener("message", (e) => io.push(new Uint8Array(e.data)));
            ws.addEventListener("close", (e) => { io.end(); onClose(e.reason); });
            await new Promise((r, j) => {
              ws.addEventListener("open", r, { once: true });
              ws.addEventListener("error", j, { once: true });
            });
            return { io, closed };
          }

          {
            const { io } = await openWs();
            io.write(new TextEncoder().encode(`${await token("z440-amt")}\n`));
            const sol = await SolSession.start(io, { username: FAKE.username, password: FAKE.password });
            let text = "";
            const got = new Promise((resolve) => {
              sol.onData = (b) => {
                text += new TextDecoder().decode(b);
                if (text.includes("HELLO TALOS")) resolve();
              };
            });
            sol.send(new TextEncoder().encode("hello talos"));
            await Promise.race([got, sleep(5000)]);
            out.solBanner = text.includes("Talos (fake AMT SOL)");
            out.solEcho = text.includes("HELLO TALOS");
            sol.close();
          }
          {
            const { io, closed } = await openWs();
            io.write(new TextEncoder().encode(`${await token("pc")}\n`));
            out.rdpToken = await Promise.race([closed, sleep(5000, "timeout")]);
          }
          {
            const { io, closed } = await openWs();
            io.write(new TextEncoder().encode(`${await token("z440-inside")}\n`));
            out.insideToken = await Promise.race([closed, sleep(5000, "timeout")]);
          }
          {
            const { io } = await openWs();
            io.write(new TextEncoder().encode(`${await token("z440-amt")}\n`));
            const ider = await IderSession.start(io, {
              username: FAKE.username,
              password: FAKE.password,
              cd: new Blob([fakeIso(64)]),
            });
            const reason = await Promise.race([ider.done, sleep(10000, "timeout")]);
            out.ider = { stats: ider.stats, reason };
            out.boot = await amt.bootFromIder();
          }
          // mado が送る値(server/Slices/Pages.cs の DashMessage)を受ける
          const dash = async (target) => {
            const ws = new WebSocket(`${session.ws}/talos`);
            const seen = { stat: "", kernel: false, machined: false };
            const got = new Promise((resolve) => {
              ws.addEventListener("message", (e) => {
                const m = JSON.parse(e.data);
                if (m.stat?.state === "live") seen.stat = `${m.stat.host}/${m.stat.services.length}`;
                if (m.log?.source === "kernel") seen.kernel = true;
                if (m.log?.source === "machined") seen.machined = true;
                if (seen.stat && seen.kernel && seen.machined) resolve(seen.stat);
              });
              ws.addEventListener("close", (e) => resolve(e.reason));
            });
            await new Promise((r) => ws.addEventListener("open", r, { once: true }));
            ws.send(JSON.stringify({ token: await token(target) }));
            const r = await Promise.race([got, sleep(15000, "timeout")]);
            ws.close();
            return r;
          };
          out.dashTalos = await dash("z440-talos");
          out.dashAmt = await dash("z440-amt");
          return JSON.stringify(out);
        }
        """;

    // ---- 画面 ----

    static async Task<IPage> NewPage(IBrowser browser)
    {
        var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1100, Height = 760 } });
        await context.AddCookiesAsync([new Cookie { Name = "mado", Value = E2E.LoginCookie(), Url = Origin }]);
        var page = await context.NewPageAsync();
        page.Console += (_, m) => Console.WriteLine($"console: {m.Text}");
        // トップは一覧だけ。先を押すとその先のページ(/amt/<名前> など)に移る
        await page.GotoAsync(Origin);
        await page.WaitForSelectorAsync("#target-field");
        return page;
    }

    /// <summary>一覧から先のページに移り、欄が出る(スクリプトが送るのを受けられるようになる)まで待つ</summary>
    static async Task Choose(IPage page, string name)
    {
        await page.ClickAsync(Link(name));
        await page.WaitForSelectorAsync("#login:not([hidden])");
    }

    /// <summary>「開く」を押して、AMT の画面が出るまで待つ</summary>
    static async Task OpenAmt(IPage page)
    {
        await page.ClickAsync("button[type=submit]");
        try
        {
            await page.WaitForSelectorAsync("#amt:not([hidden])", new() { Timeout = 10000 });
        }
        catch (Exception)
        {
            Console.WriteLine($"status: {await page.TextContentAsync("#status")}");
            throw;
        }
    }

    /// <summary>「IP の設定」の窓で IP アドレスを変え、確認の窓と結果の文を見て、最後の番号を元に戻す(docs/amt-ip.md)</summary>
    static async Task ChangeIp(IPage page, bool inside)
    {
        var tag = inside ? "-inside" : "";
        async Task Change(string ip, string from)
        {
            await page.ClickAsync("#amt-ip");
            await page.WaitForSelectorAsync("#ip-dialog[open]");
            if (await page.InputValueAsync("#ip-form [name=ip]") != from) Fail("今の IP アドレスが欄に入っていない");
            // 間違いは、その欄に戻して理由を出す
            await page.FillAsync("#ip-form [name=ip]", "10.0.0.255");
            await page.Keyboard.PressAsync("Enter");
            await page.WaitForFunctionAsync("() => document.querySelector(\"#ip-form .note\")?.textContent !== \"\" && document.activeElement?.name === \"ip\"");
            await page.FillAsync("#ip-form [name=ip]", ip);
            await page.WaitForTimeoutAsync(400);
            await page.ScreenshotAsync(new() { Path = E2E.Out($"amt-ip{tag}.png") });
            await page.ClickAsync("#ip-form button[value=ok]");
            await page.WaitForSelectorAsync("#confirm[open]");
            var lead = await page.TextContentAsync("#confirm-lead") ?? "";
            if (!lead.Contains($"IP アドレス: {from} → {ip}") || lead.Contains("mado.json") == inside) Fail($"確認の窓: {lead}");
            await page.WaitForTimeoutAsync(400);
            await page.ScreenshotAsync(new() { Path = E2E.Out($"amt-ip-confirm{tag}.png") });
            await page.ClickAsync("#confirm button[value=ok]");
            if (!await page.IsDisabledAsync("#amt-ip") || !await page.IsDisabledAsync("#ider-boot")) Fail("変えている間も押せる");
            await page.WaitForFunctionAsync("(ip) => document.querySelector(\"#amt-status\")?.textContent?.startsWith(`変更しました(固定・${ip})`)", ip, new() { Timeout = 30000 });
            Console.WriteLine($"IP の設定: {await page.TextContentAsync("#amt-status")}");
            await page.ScreenshotAsync(new() { Path = E2E.Out($"amt-ip-done{tag}.png") });
        }
        await Change("10.0.0.4", "10.0.0.3");
        await Change("10.0.0.3", "10.0.0.4");
    }

    static async Task CloseAmt(IPage page)
    {
        await page.ClickAsync("#amt button[data-amt=\"close\"]");
        await page.WaitForSelectorAsync("#login:not([hidden])");
    }

    static void Fail(string message) => throw new Exception(message);

    /// <summary>
    /// Talos のダッシュボードの段(頭・メーター・サービス・プロセス・2 つのログ)の矩形が互いに重ならず、
    /// 中の行(サービスの行・表の行・ログの枠)がその段からはみ出さないことを見る。見つけたものを文で返す(空なら良い)
    /// </summary>
    const string TalosOverlaps = """
        () => {
          const box = (e) => e.getBoundingClientRect();
          const name = (e) => e.id || e.getAttribute("aria-labelledby") || e.className || e.tagName;
          const shown = (e) => { const r = box(e); return r.width > 0 && r.height > 0; };
          const blocks = [
            ...document.querySelectorAll("#talos-stat > .talos-head, #talos-stat > .talos-meters, #talos-stat > #talos-errors, .talos-lists > section, .talos-logs > section"),
          ].filter(shown);
          const out = [];
          // 0.5px は小数の丸め
          const cross = (a, b) => a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5;
          for (let i = 0; i < blocks.length; i++)
            for (let j = i + 1; j < blocks.length; j++)
              if (cross(box(blocks[i]), box(blocks[j]))) out.push(`${name(blocks[i])} と ${name(blocks[j])}`);
          const inside = (child, parent) => {
            const c = box(child), p = box(parent);
            return c.top >= p.top - 0.5 && c.bottom <= p.bottom + 0.5;
          };
          for (const sel of ["#talos-services li", "#talos-top tr", ".talos-logs pre", "#talos-dash h3"])
            for (const e of document.querySelectorAll(sel)) {
              const section = e.closest("section, header, .talos-meters");
              if (section && !inside(e, section)) out.push(`${sel}「${e.textContent.trim().slice(0, 20)}」が ${name(section)} からはみ出す`);
            }
          // 長いログの行は折り返す(横にはみ出さない)
          for (const pre of document.querySelectorAll(".talos-logs pre"))
            if (pre.scrollWidth > pre.clientWidth + 1) out.push(`${pre.id} が横にはみ出す`);
          return out;
        }
        """;

    const string SaveStateScript = """
        () => JSON.stringify({
          shown: !document.querySelector("#save-field").hidden,
          checked: document.querySelector("input[name=save]").checked,
          forget: !document.querySelector("#forget").hidden,
          password: document.querySelector("input[name=password]").value,
          note: document.querySelector("#save-note").textContent,
        })
        """;

    /// <summary>保存の欄がその様子になるまで待つ(保存は IndexedDB から読むので、少し遅れて映る)</summary>
    static async Task WaitSave(IPage page, object want)
    {
        try
        {
            await page.WaitForFunctionAsync("""
                (w) => {
                  const now = {
                    shown: !document.querySelector("#save-field").hidden,
                    checked: document.querySelector("input[name=save]").checked,
                    forget: !document.querySelector("#forget").hidden,
                    password: document.querySelector("input[name=password]").value,
                  };
                  return Object.entries(w).every(([k, v]) => now[k] === v);
                }
                """, want, new() { Timeout = 5000 });
        }
        catch (TimeoutException)
        {
            Fail($"保存の欄: {await page.EvaluateAsync<string>(SaveStateScript)}(期待 {JsonSerializer.Serialize(want)})");
        }
    }

    sealed record Stored(string[] Ids, int Keys, bool? Extractable, string? Exported, string Text);

    /// <summary>IndexedDB に置いてあるものをそのまま読む。鍵は取り出せるかも試す</summary>
    static async Task<Stored> ReadStored(IPage page) => JsonSerializer.Deserialize<Stored>(await page.EvaluateAsync<string>("""
        async () => {
          const db = await new Promise((resolve, reject) => {
            const r = indexedDB.open("mado-logins");
            r.onsuccess = () => resolve(r.result);
            r.onerror = () => reject(r.error);
          });
          const all = (store, keys) =>
            new Promise((resolve, reject) => {
              const s = db.transaction(store).objectStore(store);
              const r = keys ? s.getAllKeys() : s.getAll();
              r.onsuccess = () => resolve(r.result);
              r.onerror = () => reject(r.error);
            });
          try {
            const names = [...db.objectStoreNames];
            if (!names.includes("logins")) return JSON.stringify({ ids: [], keys: 0, text: "" });
            const keys = await all("keys");
            const logins = await all("logins");
            let exported = "取り出せない";
            if (keys[0])
              await crypto.subtle.exportKey("raw", keys[0]).then(() => (exported = "取り出せた"), () => {});
            return JSON.stringify({
              ids: await all("logins", true),
              keys: keys.length,
              extractable: keys[0]?.extractable,
              exported,
              // 置いてあるバイトを字として読んだもの(平文が混じっていないかを見る)
              text: logins.map((l) => Object.keys(l).join() + String.fromCharCode(...new Uint8Array(l.data))).join("|"),
            });
          } finally {
            db.close();
          }
        }
        """), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    /// <summary>
    /// 保存が使えないブラウザ。http の mado.test は安全な文脈ではないので、そのままの Chromium には WebCrypto(crypto.subtle)が無い。
    /// 保存のチェックは出ず、つなぐのは今までどおりできる
    /// </summary>
    static async Task WithoutStorage(IPlaywright pw)
    {
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await NewPage(browser);
        await Choose(page, "z440-amt");
        await page.WaitForTimeoutAsync(300);
        if (JsonDocument.Parse(await page.EvaluateAsync<string>(SaveStateScript)).RootElement.GetProperty("shown").GetBoolean())
            Fail("保存が使えないのにチェックが出ている");
        await page.FillAsync("input[name=password]", Password);
        await OpenAmt(page);
        await CloseAmt(page);
        if (await page.InputValueAsync("input[name=password]") != "")
            Fail("保存が使えないのにパスワードが残っている");
        Console.WriteLine("保存が使えないブラウザ: チェックは出ず、AMT は開ける");
    }

    /// <summary>
    /// ページの移動(htmx)で、前のページの接続が相手の側でも閉じること。普通の移動になっていないこと(window に置いた印が残る)と、
    /// リンクを先に読んだだけではつながらないことも見る
    /// </summary>
    [TestMethod]
    [DependsOn(nameof(Ui))]
    public async Task Move()
    {
        E2E.Require("amt");
        var pw = await Setup();
        using var rdp = new FakeRdp();
        await using var browser = await pw.Chromium.LaunchAsync(new()
        {
            Channel = "chromium",
            Args = [$"--unsafely-treat-insecure-origin-as-secure={Origin}"],
        });
        var page = await NewPage(browser);
        await page.EvaluateAsync("() => { window.stay = true; }");
        async Task Until(string what, Func<bool> ok)
        {
            for (var i = 0; i < 100; i++)
            {
                if (ok()) return;
                await Task.Delay(50, TestContext.CancellationToken);
            }
            Fail(what);
        }
        async Task Same(string where)
        {
            if (!await page.EvaluateAsync<bool>("() => window.stay === true")) Fail($"{where}: 普通の移動になった");
        }
        async Task Back()
        {
            await page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit });
            await page.WaitForURLAsync($"{Origin}/", new() { WaitUntil = WaitUntilState.Commit });
        }

        // 入れ替えの要求は、スクリプトの版が同じときだけページを返す。違う・ログインしていないなら、開き直させる
        async Task<string?> Reopen(IBrowserContext context, string version)
        {
            var res = await context.APIRequest.GetAsync($"{Origin}/", new() { Headers = new Dictionary<string, string> { ["HX-Request"] = "true", ["HX-Version"] = version } });
            return res.Headers.GetValueOrDefault("hx-redirect");
        }
        var version = await page.EvaluateAsync<string>("() => JSON.parse(document.body.getAttribute('hx-config:inherited')).headers['HX-Version']");
        if (await Reopen(page.Context, version) is not null) Fail("版が同じなのに開き直させた");
        if (await Reopen(page.Context, "old") != $"{Origin}/") Fail("版が違うのに開き直させない");
        await using (var guest = await browser.NewContextAsync())
            if (await Reopen(guest, version) != $"{Origin}/") Fail("ログインしていないのに開き直させない");

        // 先に読むだけではつながらない
        int calls;
        lock (fakeTalos!.Calls) calls = fakeTalos.Calls.Count;
        foreach (var name in new[] { "z440-talos", "z440-amt", "pc" })
        {
            await page.HoverAsync(Link(name));
            await page.WaitForTimeoutAsync(300);
        }
        lock (fakeTalos.Calls)
            if (fakeTalos.Calls.Count != calls) Fail("先に読んだだけで Talos につながった");
        if (fake!.Open + rdp.Total > 0) Fail("先に読んだだけで AMT か RDP につながった");

        // Talos: 「閉じる」で一覧に戻る。2 回目も同じように始まる(同じ URL の module)
        for (var i = 0; i < 2; i++)
        {
            await page.ClickAsync(Link("z440-talos"));
            await page.WaitForFunctionAsync("(h) => document.querySelector('#talos-host')?.textContent === h", FakeTalos.Hostname);
            await Until("Talos のログが流れない", () => fakeTalos.Streaming == 2);
            await page.ClickAsync("#talos-close");
            await page.WaitForSelectorAsync("#home");
            await Until("Talos から離れてもログが流れたまま", () => fakeTalos.Streaming == 0);
            await Same("Talos");
        }

        // AMT: SOL がつながったまま戻る。もう一度来ると空の欄から始まり、1 つだけつながる
        for (var i = 0; i < 2; i++)
        {
            await page.ClickAsync(Link("z440-amt"));
            await page.WaitForSelectorAsync("#login:not([hidden])");
            if (await page.InputValueAsync("input[name=password]") != "") Fail("戻ったらパスワードが残っている");
            await page.FillAsync("input[name=password]", Password);
            await OpenAmt(page);
            await page.WaitForFunctionAsync("() => document.querySelector('#sol')?.textContent?.includes('Talos')");
            await Until("SOL が 1 つでない", () => fake.Open == 1);
            await Back();
            await Until("AMT から離れても SOL がつながったまま", () => fake.Open == 0);
            await Same("AMT");
        }

        // RDP: 証明書を見せている途中と、信頼して認証を待っている途中
        for (var i = 0; i < 2; i++)
        {
            await page.ClickAsync(Link("pc"));
            await page.WaitForSelectorAsync("#login:not([hidden])");
            await page.FillAsync("input[name=username]", "u");
            await page.FillAsync("input[name=password]", Password);
            await page.ClickAsync("button[type=submit]");
            await page.WaitForSelectorAsync("#cert[open]");
            if (i == 1)
            {
                await page.ClickAsync("#cert button[value=trust]");
                await page.WaitForSelectorAsync("#cert:not([open])", new() { State = WaitForSelectorState.Attached });
            }
            await Until("RDP が 1 つでない", () => rdp.Open == 1);
            await Back();
            await Until("RDP から離れてもつながったまま", () => rdp.Open == 0);
            await Same("RDP");
        }
        if (rdp.Total != 2) Fail($"RDP に {rdp.Total} 回つながった");
        Console.WriteLine("移動: Talos・AMT・RDP とも、離れると相手の側でも閉じる");
    }

    [TestMethod]
    [DependsOn(nameof(Api))]
    public async Task Ui()
    {
        E2E.Require("amt");
        var pw = await Setup();
        await WithoutStorage(pw);
        // ここからは保存が使えるブラウザ(本番は https。試験の http の先を安全な文脈として扱わせる)。
        // 既定の headless shell はこの指定を聞かないので、ふつうの Chromium(新しい headless)で動かす
        await using var browser = await pw.Chromium.LaunchAsync(new()
        {
            Channel = "chromium",
            Args = [$"--unsafely-treat-insecure-origin-as-secure={Origin}"],
        });
        var page = await NewPage(browser);
        await Choose(page, "z440-amt");
        Console.WriteLine($"欄: {await page.TextContentAsync("#login label span")} / {await page.InputValueAsync("input[name=username]")}");
        // 保存のチェックは出ていて、既定はオフ。保存が無いので「保存を消去」は出ない
        await WaitSave(page, new { shown = true, @checked = false, forget = false });
        // 枠の色が変わり終わるのを待つ
        await page.WaitForTimeoutAsync(300);
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-home.png") });
        // 違うパスワードは、チェックを入れていても保存しない(保存はつながったあと)
        await page.FillAsync("input[name=password]", "wrong");
        await page.CheckAsync("input[name=save]");
        await page.ClickAsync("button[type=submit]");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#status\")?.textContent?.includes(\"違います\")");
        await page.WaitForSelectorAsync("button[type=submit]:not([aria-busy])");
        if ((await ReadStored(page)).Ids.Length > 0) Fail("違うパスワードを保存した");
        await WaitSave(page, new { forget = false, password = "" });
        Console.WriteLine("違うパスワード: 保存しない");
        // チェックを入れてつながると保存する
        await page.FillAsync("input[name=password]", Password);
        await page.CheckAsync("input[name=save]");
        await OpenAmt(page);
        Console.WriteLine($"電源: {await page.TextContentAsync("#amt-state")}");
        // Talos のダッシュボードはトップの一覧から開く。AMT の画面には出さない
        if (await page.QuerySelectorAsync("#amt-dash, #amt [data-amt=dash]") is not null)
            Fail("AMT の画面にダッシュボードのボタンが残っている");
        // 開くとすぐ SOL につなぐ。バーは常に出ている
        await page.WaitForFunctionAsync("() => document.querySelector(\"#sol\")?.textContent?.includes(\"Talos\")", null, new() { Timeout = 10000 });
        await page.Keyboard.TypeAsync("hello");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#sol\")?.textContent?.includes(\"HELLO\")", null, new() { Timeout = 10000 });
        // 触らなくてもバーは引っ込まない
        await page.WaitForTimeoutAsync(6000);
        if (!await page.IsVisibleAsync("#amt-bar[data-shown] #amt-actions button")) Fail("SOL のバーが引っ込んだ");
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-sol.png") });
        // 電源の操作はいま使えるものだけバーに並ぶ。入っていれば電源オンは出ない
        var on = (await page.TextContentAsync("#amt-state"))!.Contains("オン");
        var shown = await Buttons(page, "#amt-actions button");
        Console.WriteLine($"電源のボタン: {string.Join(" / ", shown)}");
        if (on == shown.Contains("電源オン")) Fail("電源の状態と出ているボタンが合わない");

        // 「電源オン」は 1 回押しで実行する(動いている PC に影響しないので、聞き返さない)。
        // 1 度押しただけで受け付けられ、電源が入って、ボタンが入れ替わる
        async Task PowerOn()
        {
            await page.ClickAsync("#amt-actions button[data-power=\"2\"]");
            await page.WaitForFunctionAsync("() => document.querySelector(\"#amt-status\")?.textContent === \"電源オン: 受け付けました\"", null, new() { Timeout = 2500 });
            if (await page.QuerySelectorAsync("#amt-actions button[data-armed]") is not null) Fail("電源オンが 2 回目を待っている");
            await page.WaitForFunctionAsync("""
                () =>
                  document.querySelector("#amt-state")?.textContent?.includes("オン") &&
                  ![...document.querySelectorAll("#amt-actions button")].some((b) => b.textContent === "電源オン")
                """, null, new() { Timeout = 10000 });
            Console.WriteLine($"電源オン: 1 回押しで {await page.TextContentAsync("#amt-status")}");
        }
        // 前の試験で切れたままなら、先に入れる
        if (!on) await PowerOn();
        // 動いている PC に影響する操作は 2 回押しのまま
        const string power = "#amt-actions button[data-power=\"8\"]";
        const string powerLabel = "強制電源オフ";
        // 1 回目で文が変わり、3 秒押さなければ元に戻る
        await page.ClickAsync(power);
        await page.WaitForFunctionAsync("(want) => document.querySelector(\"#amt-status\")?.textContent === `もう一度押すと${want}します`", powerLabel);
        if (await page.TextContentAsync(power) != $"もう一度押すと{powerLabel}") Fail("1 回目でボタンの文が変わらない");
        // 乗せていなくても、待っている間は赤い字(色の移り変わりを待つ)
        await page.Mouse.MoveAsync(0, 400);
        await page.WaitForTimeoutAsync(300);
        var color = await page.EvalOnSelectorAsync<string>(power, "(b) => getComputedStyle(b).color");
        Console.WriteLine($"1 回目: {await page.TextContentAsync(power)}(字の色 {color})");
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-power-armed.png") });
        await page.WaitForTimeoutAsync(3300);
        if (await page.TextContentAsync(power) != powerLabel) Fail("3 秒たってもボタンの文が戻らない");
        // 別のボタンを押すと待ちは取り消す(キーボードで 1 回目、SOL のボタンを押す)
        await page.FocusAsync(power);
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForSelectorAsync($"{power}[data-armed]");
        await page.ClickAsync("#amt-sol");
        if (await page.QuerySelectorAsync($"{power}[data-armed]") is not null) Fail("別のボタンを押しても待ちが残る");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#amt-sol\")?.textContent?.includes(\"接続\")");
        // SOL を切ったなら、つなぎ直す
        if ((await page.TextContentAsync("#amt-sol"))!.Contains("SOL に接続")) await page.ClickAsync("#amt-sol");
        // つなぎ終わると焦点が端末へ移るので、それを待ってからボタンに戻す
        await page.WaitForFunctionAsync("() => document.querySelector(\"#amt-sol\")?.textContent?.includes(\"切断\")", null, new() { Timeout = 10000 });
        await page.WaitForTimeoutAsync(300);
        // キーボードで 2 回押すと実行する
        await page.FocusAsync(power);
        await page.Keyboard.PressAsync("Enter");
        // すぐの 2 回目(ダブルクリック)は受けない
        await page.Keyboard.PressAsync("Space");
        await page.WaitForTimeoutAsync(300);
        if (await page.QuerySelectorAsync($"{power}[data-armed]") is null) Fail("すぐの 2 回目で実行された");
        await page.WaitForTimeoutAsync(300);
        await page.Keyboard.PressAsync("Space");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#amt-status\")?.textContent?.includes(\"受け付けました\")", null, new() { Timeout = 10000 });
        // 操作の 3 秒あとに読み直し、ボタンが入れ替わる
        await page.WaitForFunctionAsync("() => document.querySelector(\"#amt-state\")?.textContent?.includes(\"オフ\")", null, new() { Timeout = 10000 });
        await page.WaitForFunctionAsync("() => [...document.querySelectorAll(\"#amt-actions button\")].some((b) => b.textContent === \"電源オン\")");
        Console.WriteLine($"操作のあとの電源: {await page.TextContentAsync("#amt-state")}・ボタン: {string.Join(" / ", await Buttons(page, "#amt-actions button"))}");
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-view.png") });
        // 切れているので「電源オン」だけが出ている。1 回押しで入る
        await PowerOn();
        await ChangeIp(page, inside: false);

        // IDE-R: 「ISO から起動」で ISO を選ぶと、確認の窓のあと、受け付けたと出る
        var iso = new byte[64 * 2048];
        for (var i = 0; i < iso.Length; i++) iso[i] = (byte)(((i >> 11) + i) % 251);
        await page.SetInputFilesAsync("#ider-file", new FilePayload { Name = "talos-metal-amd64.iso", MimeType = "application/octet-stream", Buffer = iso });
        await page.WaitForSelectorAsync("#confirm[open]");
        await page.WaitForTimeoutAsync(400);
        await page.ScreenshotAsync(new() { Path = E2E.Out("ider-confirm.png") });
        await page.ClickAsync("#confirm button[value=\"ok\"]");
        await page.WaitForFunctionAsync("() => /リセットを受け付け|電源オンを受け付け|IDE-R [0-9.]+ MB|IDE-R を終了/.test(document.querySelector(\"#amt-status\")?.textContent ?? \"\")", null, new() { Timeout = 15000 });
        Console.WriteLine($"IDE-R: {await page.TextContentAsync("#amt-status")}");
        await page.ScreenshotAsync(new() { Path = E2E.Out("ider.png") });
        await CloseAmt(page);

        // 中からの道(host の無い先)の画面でも、IP の設定を変えられる
        var insidePage = await NewPage(browser);
        await Choose(insidePage, "z440-inside");
        await insidePage.FillAsync("input[name=password]", Password);
        await OpenAmt(insidePage);
        await ChangeIp(insidePage, inside: true);
        await insidePage.Context.CloseAsync();

        // ---- ユーザー名とパスワードの保存 ----
        // つながったので保存してある。戻ると欄に入っていて、チェックが入り、「保存を消去」が出る
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        // 欄の名前が上に寄り終わるのを待つ
        await page.WaitForTimeoutAsync(300);
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-home-saved.png") });
        // 置いてあるのは暗号化したものと、取り出せない鍵。平文は無い
        var db = await ReadStored(page);
        Console.WriteLine($"保存: {string.Join(",", db.Ids)}・鍵 {db.Keys} 本(extractable={db.Extractable}、{db.Exported})");
        if (string.Join(",", db.Ids) != "amt:z440-amt") Fail("保存した先が違う");
        if (db.Extractable != false || db.Exported != "取り出せない") Fail("鍵を取り出せる");
        if (db.Text.Contains(Password) || db.Text.Contains("admin")) Fail("平文のまま置いてある");
        // ほかの先には持ち越さない。RDP の先は空のまま(Talos の先のページには欄が無い)
        await Choose(page, "pc");
        await WaitSave(page, new { shown = true, @checked = false, forget = false, password = "" });
        await Choose(page, "z440-amt");
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        // 開き直しても入っている。自動ではつながず、「開く」を押すとそのままつながる
        await page.ReloadAsync();
        await page.WaitForSelectorAsync("#login:not([hidden])");
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        if (!await page.IsHiddenAsync("#amt")) Fail("保存があると自動でつないだ");
        await OpenAmt(page);
        await CloseAmt(page);
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        Console.WriteLine("保存: 開き直しても欄に入り、押すとつながる");
        // 保存したパスワードが合わなくなったとき(AMT のパスワードを変えたあと)。
        // このページの中のスクリプトは鍵を使えるので、違うパスワードを同じ鍵で暗号化して置き換えて作る
        await page.EvaluateAsync("""
            async () => {
              const db = await new Promise((resolve, reject) => {
                const r = indexedDB.open("mado-logins");
                r.onsuccess = () => resolve(r.result);
                r.onerror = () => reject(r.error);
              });
              const key = await new Promise((resolve, reject) => {
                const r = db.transaction("keys").objectStore("keys").get("logins");
                r.onsuccess = () => resolve(r.result);
                r.onerror = () => reject(r.error);
              });
              const enc = new TextEncoder();
              const iv = crypto.getRandomValues(new Uint8Array(12));
              const data = await crypto.subtle.encrypt(
                { name: "AES-GCM", iv, additionalData: enc.encode("amt:z440-amt") },
                key,
                enc.encode(JSON.stringify({ username: "admin", password: "stale" })),
              );
              await new Promise((resolve, reject) => {
                const t = db.transaction("logins", "readwrite");
                t.objectStore("logins").put({ iv, data }, "amt:z440-amt");
                t.oncomplete = resolve;
                t.onerror = () => reject(t.error);
              });
              db.close();
            }
            """);
        await page.ReloadAsync();
        await page.WaitForSelectorAsync("#login:not([hidden])");
        await WaitSave(page, new { @checked = true, forget = true, password = "stale" });
        // 断られたら 1 度でやめ、欄には入れ直さない(同じものをもう一度送らせない)。保存は残り、消すか上書きできる
        var wsman = 0;
        page.Request += (_, r) =>
        {
            if (r.Method == "POST" && r.Url.Contains("/wsman")) Interlocked.Increment(ref wsman);
        };
        await page.ClickAsync("button[type=submit]");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#status\")?.textContent?.includes(\"違います\")");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#save-note\")?.textContent?.includes(\"保存したパスワードでは認証できませんでした\")");
        await WaitSave(page, new { @checked = true, forget = true, password = "" });
        await page.WaitForTimeoutAsync(1000);
        // Digest は 1 度目に nonce をもらい、2 度目に応答を送る。断られたあとは送らない
        if (wsman > 2) Fail($"断られたあとも試した({wsman} 回)");
        Console.WriteLine($"保存したもので断られた: {await page.TextContentAsync("#save-note")}(AMT へ {wsman} 回)");
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-home-rejected.png") });
        // 入力し直してつながると、上書きする
        await page.FillAsync("input[name=password]", Password);
        await OpenAmt(page);
        await CloseAmt(page);
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        Console.WriteLine("保存: 入力し直してつながると上書きする");
        // 「保存を消去」で、その先の保存を消す
        await page.ClickAsync("#forget");
        await WaitSave(page, new { @checked = false, forget = false, password = "" });
        if (await page.TextContentAsync("#save-note") != "保存を消去しました") Fail("消したことが出ない");
        if ((await ReadStored(page)).Ids.Length > 0) Fail("保存が残っている");
        Console.WriteLine($"保存を消去: {await page.TextContentAsync("#save-note")}");
        // チェックを外してつなぐと、前の保存を消す
        await page.FillAsync("input[name=password]", Password);
        await page.CheckAsync("input[name=save]");
        await OpenAmt(page);
        await CloseAmt(page);
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        await page.UncheckAsync("input[name=save]");
        await OpenAmt(page);
        await CloseAmt(page);
        await WaitSave(page, new { @checked = false, forget = false, password = "" });
        if ((await ReadStored(page)).Ids.Length > 0) Fail("チェックを外してつないでも保存が残っている");
        Console.WriteLine("保存: チェックを外してつなぐと消える");
        // あとでログアウトを試すので、もう一度保存しておく
        await page.FillAsync("input[name=password]", Password);
        await page.CheckAsync("input[name=save]");
        await OpenAmt(page);
        await CloseAmt(page);
        await WaitSave(page, new { @checked = true, forget = true, password = Password });

        // Talos のダッシュボード: 一覧の先を押すと、そのページ(/talos/<名前>)が画面いっぱいのダッシュボード。欄も「開く」も無く、すぐ /ws/talos につなぐ。
        // mado が偽の Talos API(FakeTalos.cs)を読み、ホスト名・サービス・ログの値を送り、画面がページに入れる
        var talosSockets = 0;
        page.WebSocket += (_, ws) =>
        {
            if (new Uri(ws.Url).AbsolutePath == "/ws/talos") Interlocked.Increment(ref talosSockets);
        };
        await page.ClickAsync("a.target[href=\"/talos/z440-talos\"]");
        await page.WaitForURLAsync($"{Origin}/talos/z440-talos");
        if (await page.QuerySelectorAsync("#home, input[name=password]") is not null) Fail("Talos のページに一覧か欄がある");
        await page.WaitForFunctionAsync($"() => document.querySelector(\"#talos-host\")?.textContent === \"{FakeTalos.Hostname}\"", null, new() { Timeout = 15000 });
        await page.WaitForSelectorAsync("#talos-stat[data-state=\"live\"]");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#talos-log-kernel\")?.textContent?.includes(\"e2e: kernel hello\") && document.querySelector(\"#talos-log-machined\")?.textContent?.includes(\"e2e: machined hello\")", null, new() { Timeout = 10000 });
        // 困っているサービス(健康の確かめに落ちた kubelet)が上
        var services = await page.EvalOnSelectorAllAsync<string[]>("#talos-services li", "(ls) => ls.map((l) => l.textContent.trim())");
        Console.WriteLine($"Talos のサービス: {string.Join(" / ", services)}");
        if (services.Length != 14 || !services[0].Contains("kubelet")) Fail($"Talos のサービスの並び: {string.Join(" / ", services)}");
        // CPU は 2 回目の読みから(前の回との差)
        await page.WaitForFunctionAsync("() => /%$/.test(document.querySelector(\"#talos-cpu .value\")?.textContent ?? \"\")", null, new() { Timeout = 10000 });
        Console.WriteLine($"Talos: {await page.TextContentAsync("#talos-version")}・CPU {await page.TextContentAsync("#talos-cpu .value")}・メモリ {await page.TextContentAsync("#talos-mem .value")}");
        if (talosSockets != 1) Fail($"/ws/talos につないだ数が {talosSockets}");
        if (!await page.IsHiddenAsync("#talos-reopen")) Fail("読めているのに「もう一度開く」が出ている");
        await page.WaitForTimeoutAsync(600);
        await page.ScreenshotAsync(new() { Path = E2E.Out("talos.png") });
        // 本物と同じ量(サービス 14 個・プロセス 10 行・長いログの行)で、どの幅でも段が重ならない
        await page.WaitForFunctionAsync("() => document.querySelectorAll(\"#talos-top tbody tr\").length === 10 && document.querySelectorAll(\"#talos-log-machined > span\").length > 10", null, new() { Timeout = 10000 });
        foreach (var (w, h) in new[] { (1850, 813), (1280, 720), (390, 844) })
        {
            await page.SetViewportSizeAsync(w, h);
            await page.WaitForTimeoutAsync(300);
            var overlaps = await page.EvaluateAsync<string[]>(TalosOverlaps);
            Console.WriteLine($"Talos の段の重なり({w}×{h}): {(overlaps.Length == 0 ? "なし" : string.Join(" / ", overlaps))}");
            if (overlaps.Length > 0) Fail($"Talos の段が重なる({w}×{h}): {string.Join(" / ", overlaps)}");
            await page.ScreenshotAsync(new() { Path = E2E.Out($"talos-{w}.png") });
            if (w < 600)
            {
                // 狭い幅では段が縦に並び、ダッシュボードごとスクロールしてログまで行ける
                await page.EvalOnSelectorAsync("#talos-dash", "(d) => { d.scrollTop = d.scrollHeight; }");
                await page.WaitForTimeoutAsync(100);
                await page.ScreenshotAsync(new() { Path = E2E.Out($"talos-{w}-logs.png") });
                await page.EvalOnSelectorAsync("#talos-dash", "(d) => { d.scrollTop = 0; }");
            }
        }
        await page.SetViewportSizeAsync(1100, 760);

        // 電源の操作: バーにシャットダウンと再起動。AMT と同じ 2 回押しで確定する
        var talosPower = await page.EvalOnSelectorAllAsync<string[]>("#talos-actions button", "(bs) => bs.map((b) => `${b.textContent}(${b.title})`)");
        Console.WriteLine($"Talos の電源のボタン: {string.Join(" / ", talosPower)}");
        if (talosPower.Length != 2) Fail("Talos の電源のボタンが 2 つでない");
        var powerPosts = new List<string>();
        page.Request += (_, r) =>
        {
            if (r.Method == "POST" && r.Url.Contains("/api/talos/"))
                lock (powerPosts) powerPosts.Add(new Uri(r.Url).AbsolutePath);
        };
        const string rebootButton = "#talos-actions button[data-power=\"reboot\"]";
        await page.ClickAsync(rebootButton);
        await page.WaitForFunctionAsync("() => document.querySelector(\"#talos-status\")?.textContent === \"もう一度押すと再起動します\"");
        if (await page.TextContentAsync(rebootButton) != "もう一度押すと再起動") Fail("Talos: 1 回目でボタンの文が変わらない");
        await page.Mouse.MoveAsync(0, 400);
        await page.WaitForTimeoutAsync(300);
        Console.WriteLine($"Talos の 1 回目: 字の色 {await page.EvalOnSelectorAsync<string>(rebootButton, "(b) => getComputedStyle(b).color")}");
        await page.ScreenshotAsync(new() { Path = E2E.Out("talos-power-armed.png") });
        // 3 秒たつと戻る(ダブルクリックとキーの押しっぱなしは AMT と同じ部品で、上の AMT の試験で見る)
        await page.WaitForTimeoutAsync(3300);
        if (powerPosts.Count > 0) Fail("Talos: 1 回目で頼んだ");
        if (await page.TextContentAsync(rebootButton) != "再起動") Fail("Talos: 3 秒たってもボタンの文が戻らない");
        // キーボードで 2 回押すと頼む。偽の Talos API は受け付けるので、受け付けたとバーに出る
        await page.FocusAsync(rebootButton);
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForTimeoutAsync(500);
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForFunctionAsync("() => document.querySelector(\"#talos-status\")?.textContent?.startsWith(\"再起動を受け付けました\")", null, new() { Timeout = 10000 });
        if (string.Join(",", powerPosts) != "/api/talos/z440-talos/reboot") Fail($"Talos: 頼んだもの {string.Join(",", powerPosts)}");
        Console.WriteLine($"Talos の電源: {await page.TextContentAsync("#talos-status")}");
        await page.ScreenshotAsync(new() { Path = E2E.Out("talos-power.png") });
        // 「閉じる」は一覧(/)へのリンク
        await page.ClickAsync("#talos-close");
        await page.WaitForSelectorAsync("#target-field");
        if (await page.QuerySelectorAsync("#talos") is not null) Fail("閉じてもダッシュボードの画面が残っている");
        if (!fakeTalos!.Calls.Contains("Reboot")) Fail("偽の Talos API に Reboot が届いていない");

        // 鍵の読めない先(z440-talos-nokey)は mado が理由を付けて閉じ、「もう一度開く」が出る
        await page.ClickAsync(Link("z440-talos-nokey"));
        await page.WaitForSelectorAsync("#talos-reopen:not([hidden])", new() { Timeout = 10000 });
        // 終わった直後(0.5 秒)は押せず、そのあと「もう一度開く」に焦点を置く(Enter で開き直せる)
        if (!await page.IsDisabledAsync("#talos-reopen")) Fail("終わった直後から「もう一度開く」を押せる");
        await page.WaitForSelectorAsync("#talos-reopen:not([disabled])");
        await page.WaitForTimeoutAsync(50);
        if (!await page.EvalOnSelectorAsync<bool>("#talos-reopen", "(b) => b === document.activeElement")) Fail("「もう一度開く」に焦点が無い");
        Console.WriteLine($"Talos(鍵なし): {await page.TextContentAsync("#talos-name")}・{await page.TextContentAsync("#talos-status")}");
        await page.ScreenshotAsync(new() { Path = E2E.Out("talos-closed.png") });
        // 開き直すのはページの読み直し
        var before = talosSockets;
        await page.Keyboard.PressAsync("Enter");
        for (var i = 0; i < 50 && talosSockets == before; i++) await page.WaitForTimeoutAsync(100);
        if (talosSockets != before + 1) Fail("「もう一度開く」で /ws/talos につなぎ直さない");
        await page.WaitForSelectorAsync("#talos-reopen:not([hidden])");
        await page.ClickAsync("#talos-close");
        await page.WaitForSelectorAsync("#target-field");
        // 暗いテーマのつなぐ前の画面
        await Choose(page, "z440-amt");
        await WaitSave(page, new { @checked = true, forget = true, password = Password });
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.ScreenshotAsync(new() { Path = E2E.Out("amt-home-dark.png") });
        // ログアウトすると、保存したものと鍵をこの端末から消してから /logout に移る
        db = await ReadStored(page);
        if (string.Join(",", db.Ids) != "amt:z440-amt" || db.Keys != 1) Fail("ログアウトの前の保存が無い");
        await page.ClickAsync("#logout");
        await page.WaitForURLAsync($"{Origin}/logout");
        db = await ReadStored(page);
        if (db.Ids.Length > 0 || db.Keys > 0) Fail("ログアウトしても保存が残っている");
        Console.WriteLine($"ログアウト: {await page.TextContentAsync("body")}・保存は空");
        Console.WriteLine("ui: すべて通った");
    }

    static Task<string[]> Buttons(IPage page, string selector) =>
        page.EvalOnSelectorAllAsync<string[]>(selector, "(bs) => bs.map((b) => b.textContent)");
}
