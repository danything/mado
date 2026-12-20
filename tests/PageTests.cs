using System.Text;
using Mado.Slices;

namespace Mado.Tests;

/// <summary>画面の HTML(server/Slices/)と、Talos のダッシュボードの文と数の書き方(TalosText)</summary>
[TestClass]
public class PageTests
{
    static readonly TargetLink[] Links =
    [
        new("書斎の PC", "/rdp/%E6%9B%B8%E6%96%8E%E3%81%AE%20PC", "RDP", false),
        new("z440-amt", "/amt/z440-amt", "AMT・電源と SOL", true),
        new("z440-talos", "/talos/z440-talos", "Talos・ダッシュボード", false),
    ];

    static HomePage Home(string? type, string? name = "z440-amt", bool agent = false, string? wt = null) =>
        new("e2e", "v1.2.3", Links, type, name, agent, "wss://md.example.com/ws", wt, null, """[["amt","z440-amt"]]""");

    [TestMethod]
    public async Task 一覧はつなぐ先のページへのリンクで_いまの先に印()
    {
        var html = await Markup.Render(Mado.Slices.Home.Create(Home(null, null)));
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains("<title>mado</title>", html);
        // 日本語は &#x…; にしない。名前は URL の中では % で
        Assert.Contains("""<a class="target" href="/rdp/%E6%9B%B8%E6%96%8E%E3%81%AE%20PC"><span class="name">書斎の PC</span><span class="kind">RDP</span></a>""", html);
        Assert.Contains("""href="/amt/z440-amt" aria-current="page">""", html);
        Assert.Contains("<p id=\"who\">e2e でログイン中</p>", html);
        // 一覧だけのページに欄は無く、スクリプトは home.js
        Assert.DoesNotContain("id=\"login\"", html);
        Assert.Contains("""<script type="module" src="/assets/home.js"></script>""", html);
        // 無いものは data-* を書かない(Razor は null でも data-x="" と書く)
        Assert.DoesNotContain("data-wt", html);
        Assert.DoesNotContain("data-agent", html);
        Assert.DoesNotContain("data-target", html);
    }

    [TestMethod]
    public async Task 先が_1_つなら一覧を出さない()
    {
        var html = await Markup.Render(Mado.Slices.Home.Create(Home("rdp") with { Targets = [Links[0]] }));
        Assert.DoesNotContain("target-field", html);
    }

    [TestMethod]
    public async Task AMT_の先は欄の名前とボタンが_AMT_のもの()
    {
        var html = await Markup.Render(Mado.Slices.Home.Create(Home("amt")));
        Assert.Contains("<span>AMT のユーザー名</span>", html);
        Assert.Contains("<span>AMT のパスワード</span>", html);
        Assert.Contains("<button type=\"submit\">開く</button>", html);
        // 欄はスクリプトが送るのを受けられるようになってから出す(先に送るとパスワードが URL に入る)
        Assert.Contains("<form id=\"login\" hidden>", html);
        Assert.Contains("<section id=\"amt\" hidden>", html);
        Assert.Contains("<dialog id=\"confirm\"", html);
        Assert.DoesNotContain("id=\"toolbar\"", html);
        Assert.Contains("<title>z440-amt - mado</title>", html);
        Assert.Contains("""data-target="z440-amt" data-logins="[[&quot;amt&quot;,&quot;z440-amt&quot;]]">""", html);
        Assert.Contains("""src="/assets/amt.js""", html);
        // このページのモジュール(入口と共有の chunk)を先に取らせる(Worker と、開くときに読む xterm.js は入れない)
        Assert.Contains("""<link rel="modulepreload" href="/assets/amt.js" />""", html);
        Assert.Contains("""<link rel="modulepreload" href="/assets/chunk-""", html);
        Assert.DoesNotContain("xterm.mjs\" />", html);
    }

    [TestMethod]
    public async Task RDP_の先は_Windows_の欄と_RDP_の画面()
    {
        var html = await Markup.Render(Mado.Slices.Home.Create(Home("rdp", "書斎の PC", agent: true, wt: "https://md.example.com/wt")));
        Assert.Contains("<span>Windows のユーザー名</span>", html);
        Assert.Contains("<span>パスワード</span>", html);
        Assert.Contains("<button type=\"submit\">接続</button>", html);
        Assert.Contains("<nav id=\"toolbar\" class=\"bar overlay\" hidden>", html);
        Assert.Contains("<strong id=\"current\" class=\"live\">書斎の PC</strong>", html);
        Assert.Contains("<dialog id=\"cert\"", html);
        Assert.DoesNotContain("id=\"amt\"", html);
        Assert.Contains("data-wt=\"https://md.example.com/wt\"", html);
        Assert.Contains("""data-target="書斎の PC" data-agent="" data-logins""", html);
        Assert.Contains("""<link rel="modulepreload" href="/assets/rdp.js" />""", html);
        Assert.DoesNotContain("rfx.worker.js\" />", html);
    }

    [TestMethod]
    public async Task 名前は_HTML_として読ませない()
    {
        var html = await Markup.Render(Mado.Slices.Home.Create(Home("rdp", "<b>x</b>\"")));
        Assert.Contains("data-target=\"&lt;b&gt;x&lt;/b&gt;&quot;\"", html);
        Assert.DoesNotContain("<b>x</b>", html);
    }

    [TestMethod]
    public async Task Talos_のページは枠と読む前の中身()
    {
        var html = await Markup.Render(Mado.Slices.Talos.Create(new TalosPage("z440-talos", "wss://md.example.com/ws", new("Talos の証明書はあと 3 日で切れます。talosconfig を作り直してください", "warn"))));
        Assert.Contains("""<section id="talos" data-ws="wss://md.example.com/ws" data-target="z440-talos">""", html);
        Assert.Contains("""<span id="talos-status" class="note" role="status" data-kind="warn">Talos の証明書はあと 3 日""", html);
        Assert.Contains("""<a href="/" role="button" class="secondary" id="talos-close">閉じる</a>""", html);
        Assert.Contains("""<div id="talos-stat" data-state="loading">""", html);
        Assert.Contains("""<pre id="talos-log-kernel" tabindex="0"></pre>""", html);
        Assert.Contains("""src="/assets/talos.js""", html);
        // 知らせが無ければ印も付けない(頭のアイコンが出る)
        var plain = await Markup.Render(Mado.Slices.Talos.Create(new TalosPage("z", "ws://x/ws", null)));
        Assert.Contains("""<span id="talos-status" class="note" role="status"></span>""", plain);
    }

    static readonly TalosStat Stat = new("z440", "v1.15.0", 1_700_000_000, 1_700_000_000 + 3 * 86_400 + 4 * 3600, new(12.34, 10, 2, 0.3, 8),
        new(32UL << 30, 8UL << 30, 24UL << 30, 4UL << 30, 1UL << 20), [0.5, 0.25, 0.1], new(120, 2, 0),
        [new(1, "init", 50, 4096UL << 20, 1, "S"), new(2, "<script>", null, 512UL << 20, 8, "S")],
        [new("kubelet", "Running", "ok", null), new("apid", "Running", "ok", null), new("etcd", "Running", "fail", "<i>down</i>"), new("udevd", "Failed", "unknown", null), new("cri", "Running", "unknown", null)],
        ["processes: unreachable"]);

    [TestMethod]
    public async Task ダッシュボードの中身()
    {
        var view = new DashStatView(Stat, "live", 5, null);
        var html = await Markup.Render(DashStat.Create(view));
        Assert.Contains("""<div id="talos-stat" data-state="live">""", html);
        Assert.Contains("""<h2 id="talos-host">z440</h2>""", html);
        Assert.Contains("""<span id="talos-version">Talos v1.15.0</span><span id="talos-uptime">稼働 3 日 4 時間</span>""", html);
        Assert.Contains("""<strong class="value">12.3%</strong>""", html);
        Assert.Contains("8 コア・ユーザー 10.0%・システム 2.0%・I/O 待ち 0.3%", html);
        Assert.Contains("""<strong class="value">8.0 GiB / 32.0 GiB</strong>""", html);
        Assert.Contains("空き 24.0 GiB・キャッシュ 4.0 GiB", html);
        // メーターは前に送った値から今の値へ(前が無ければ 0 から)
        Assert.Contains("""style="--from: 0.05; --to: 0.123""", html);
        Assert.Contains("""style="--from: 0; --to: 0.25""", html);
        Assert.Contains("<dd id=\"talos-load\">0.50  0.25  0.10</dd>", html);
        Assert.Contains("<dd id=\"talos-procs\">120(実行中 2)</dd>", html);
        Assert.Contains("読めなかったもの: processes: unreachable", html);
        // 困っているサービスが上、あとは名前の順
        var ids = System.Text.RegularExpressions.Regex.Matches(html, "<span class=\"id\">([^<]+)</span>").Select(m => m.Groups[1].Value);
        Assert.AreSequenceEqual(["etcd", "udevd", "apid", "cri", "kubelet"], ids);
        Assert.Contains("""<li data-health="trouble"><span class="id">etcd</span><span class="state">Running</span><span class="message">&lt;i&gt;down&lt;/i&gt;</span></li>""", html);
        Assert.Contains("""<li data-health="ok"><span class="id">apid</span>""", html);
        Assert.Contains("""<tr><td>&lt;script&gt;</td><td class="num">2</td><td class="num">—</td><td class="num">512 MiB</td></tr>""", html);
    }

    [TestMethod]
    public async Task 読む前と読めない間()
    {
        var loading = await Markup.Render(DashStat.Create(new DashStatView(null, "loading")));
        Assert.Contains("""<h2 id="talos-host"></h2>""", loading);
        Assert.Contains("""<strong class="value">—</strong>""", loading);
        Assert.Contains("""<p id="talos-errors" class="note" data-kind="warn"></p>""", loading);
        // 読めない間は最後の値のまま薄くし、メーターは動かさない
        var view = new DashStatView(Stat, "live");
        var stale = await Markup.Render(DashStat.Create(new DashStatView(Stat, "stale", view.Cpu, view.Mem)));
        Assert.Contains("""data-state="stale""", stale);
        Assert.Contains("""style="--from: 0.123; --to: 0.123""", stale);
    }

    [TestMethod]
    public async Task ログとバーの文()
    {
        Assert.AreEqual("""<pre id="talos-log-machined" data-append><span>a &amp; b</span><span>c</span></pre>""",
            (await Markup.Render(DashLog.Create(new DashLogView("machined", ["a & b", "c"], false)))).Trim());
        Assert.AreEqual("""<p id="talos-status" data-note data-kind="error">届きません &lt;x&gt;</p>""",
            (await Markup.Render(DashNote.Create(new TalosNote("届きません <x>", "error")))).Trim());
    }

    [TestMethod]
    public void 閉じた理由と読めない理由を_次にすることが分かる文にする()
    {
        Assert.Contains("talosconfig の場所", TalosText.Closed("talosconfig unreadable"));
        Assert.Contains("Linux", TalosText.Closed("key not supported"));
        Assert.Contains("mado.json", TalosText.Closed("token rejected"));
        Assert.Contains("多すぎます", TalosText.Closed("busy"));
        Assert.Contains("届きません", TalosText.Failure("unreachable"));
        Assert.AreEqual("Talos の証明書を確かめられません(certificate has expired)。talosconfig と node のアドレスを確かめてください",
            TalosText.Failure("tls failed", "certificate has expired"));
        Assert.Contains("os:operator", TalosText.Failure("permission denied"));
        Assert.AreEqual("something: x", TalosText.Failure("something", "x"));
    }

    [TestMethod]
    public void 電源の操作の結果を文にする()
    {
        Assert.AreEqual("再起動を受け付けました。Talos が止める準備をしています", TalosText.Power(TalosPower.Reboot, new(true)));
        Assert.Contains("os:operator", TalosText.Power(TalosPower.Shutdown, new(false, "permission denied", "Shutdown: not authorized")));
        Assert.AreEqual("再起動できませんでした: Reboot: something", TalosText.Power(TalosPower.Reboot, new(false, "api error", "Reboot: something")));
        Assert.Contains("届きません", TalosText.Power(TalosPower.Reboot, new(false, "unreachable")));
        Assert.Contains("ほかの電源の操作", TalosText.Power(TalosPower.Reboot, new(false, "busy")));
        Assert.Contains("60 秒", TalosText.Power(TalosPower.Reboot, new(false, "timeout")));
    }

    [TestMethod]
    public void 期限が近いか切れていれば知らせる()
    {
        var now = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        Assert.IsNull(TalosText.Expiry(null, now));
        Assert.IsNull(TalosText.Expiry(now.AddDays(90), now));
        Assert.IsNull(TalosText.Expiry(now.AddDays(TalosText.ExpiryWarnDays), now));
        Assert.AreEqual(new TalosNote("Talos の証明書はあと 5 日で切れます。talosconfig を作り直してください", "warn"), TalosText.Expiry(now.AddDays(5.5), now));
        Assert.AreEqual("error", TalosText.Expiry(now.AddDays(-1), now)?.Kind);
    }

    [TestMethod]
    public void 数の書き方()
    {
        Assert.AreEqual("32.0 GiB", TalosText.Bytes(32UL << 30));
        Assert.AreEqual("512 MiB", TalosText.Bytes(512UL << 20));
        Assert.AreEqual("3 日 4 時間", TalosText.Uptime(3 * 86_400 + 4 * 3600 + 59));
        Assert.AreEqual("2 時間 5 分", TalosText.Uptime(2 * 3600 + 5 * 60));
        Assert.AreEqual("0 分", TalosText.Uptime(59));
        Assert.AreEqual("—", TalosText.Percent(null));
        Assert.AreEqual("12.3%", TalosText.Percent(12.34));
    }

    [TestMethod]
    public void import_をたどって先に取らせるものを決める()
    {
        WebAssets.Asset Js(string body) => WebAssets.Make("/x.js", Encoding.UTF8.GetBytes(body));
        var files = new Dictionary<string, WebAssets.Asset>
        {
            // bun build --minify の形(空白が無い)と、縮めない形
            ["/pages/a.js"] = Js("import{b as x}from\"../b.js\";import\"./side.js\";export{c}from\"../lib/c.js\";await x();\n"),
            ["/b.js"] = Js("import {\n  c,\n} from \"./lib/c.js\";\nconst w = new Worker(new URL(\"./w.js\", import.meta.url));\nconst x = await import(\"./lazy.js\");\nconst y = await import(\"@xterm/xterm\");\n"),
            ["/lib/c.js"] = Js("import * as b from \"../b.js\";\nexport const c = 1;\n"),
            ["/pages/side.js"] = Js(""),
            ["/w.js"] = Js(""),
            ["/lazy.js"] = Js(""),
        };
        Assert.AreSequenceEqual(["b.js", "lib/c.js", "pages/a.js", "pages/side.js"], WebAssets.Imports("pages/a.js", files));
    }

    [TestMethod]
    public void exe_の画面のページはどれもモジュールをたどれる()
    {
        foreach (var page in new[] { "home.js", "rdp.js", "amt.js", "talos.js" })
        {
            var modules = WebAssets.Preloads(page);
            Assert.Contains(page, modules);
            Assert.DoesNotContain("rfx.worker.js", modules);
        }
        // 共有の部分(page.ts・login.ts など)は chunk に分かれている
        Assert.Contains(m => m.StartsWith("chunk-"), WebAssets.Preloads("rdp.js"));
        Assert.DoesNotContain("talos.js", WebAssets.Preloads("rdp.js"));
    }
}
