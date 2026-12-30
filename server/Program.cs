// mado: OIDC でログインして、ブラウザから RDP する小さなゲートウェイ。Windows のサービスか、Linux のコンテナ(リバースプロキシの後ろ)で動く。
//
//   https://<host>/             つなぐ先の一覧。画面の HTML は Slices/(RazorSlices)が書く。つなぐ先が 1 つで mac も無ければその先へ回す
//   https://<host>/rdp/<name>   RDP の先(ユーザー名とパスワードの欄と、つないだ画面)。/amt/<name> は AMT、/talos/<name> は Talos のダッシュボード
//   https://<host>/assets/*     画面のスクリプトと CSS。web/ を tsc で書き出して exe に埋め込んである(WebAssets.cs)
//   https://<host>/login        OIDC のログインへ
//   https://<host>/callback     OIDC から戻ってくる口
//   https://<host>/logout       ログアウト
//   https://<host>/api/session  ログイン中の名前・版・つなぐ先
//   https://<host>/api/token    ?target=<name>。つなぐ直前に取る使い捨ての中継のトークン
//   wss://<host>/ws             RDCleanPath の中継。Relay.cs。先がエージェントなら AgentHub.cs がエージェントへ回す
//   wss://<host>/agent          エージェントが張りっぱなしにする口。/agent/relay/<id> は中継のたびに張る口(AgentHub.cs)
//   https://<host>/api/rtc/<name>  エージェントの先の WebRTC。POST で offer を受け、エージェントの answer を返す(AgentHub.Offer)
//   https://<host>/wt (UDP)     同じ中継を WebTransport(HTTP/3)で。WebTransportRelay.cs と Quic/
//   https://<host>/api/amt/<name>/wsman  Intel AMT の WS-Man(電源)の中継。Amt.cs
//   wss://<host>/ws/amt         Intel AMT のリダイレクト(SOL)の中継。Amt.cs
//   wss://<host>/ws/talos       Talos のダッシュボード(Talos API を読んで、画面の HTML を流す)。Talos.cs・TalosApi.cs・TalosTls.cs
//   https://<host>/api/talos/<name>/shutdown|reboot  Talos の電源の操作(Talos API の Shutdown / Reboot)
//   https://<host>/api/reach    全部の先の生死の確認。Reach.cs
//   https://<host>/api/wake/<name>  Wake-on-LAN。mado か、設定の wake_via のエージェントが送る。WakeOnLan.cs
//   http://<host>/.well-known/acme-challenge/*  Let's Encrypt の確認。80 番のほかの道は https へ回す
//   http://127.0.0.1:8788/status  この PC の中からだけ見られる状態。POST /update で更新をすぐ確かめる

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Reflection;
using Mado;
using Mado.Quic;
using Mado.Slices;
using Microsoft.AspNetCore.Server.Kestrel.Https;

Config config;
try
{
    config = Config.Load(args);
}
catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

var logDir = Path.Combine(Path.GetDirectoryName(config.File)!, "logs");
// ファイルにも書くのは Windows だけ(サービスの標準出力はどこにも出ない)。Linux(コンテナ)は標準出力だけ
var log = new FileLog(OperatingSystem.IsWindows() ? Path.Combine(logDir, "mado.log") : null);
var version = "v" + (typeof(Config).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    .Split('+')[0] ?? "0.0.0");
log.Write($"mado {version}: {config.File} を読んだ({config.Host}、機械 {config.Machine}、つなぐ先 {string.Join(' ', config.Targets.Select(t => t.Kind == TargetKind.Agent ? $"{t.Name}=agent" : $"{t.Name}={t.Type}:{t.Host}:{t.Port}{(t.Machine is null ? "" : $"@{t.Machine}")}"))})");

foreach (var w in config.Warnings ?? [])
    log.Write($"注意: {w}");
foreach (var t in config.Targets.Where(t => t is { Kind: TargetKind.Amt, Tls: true, CertSha256: null }))
    log.Write($"注意: {t.Name} は tls だが cert_sha256 が無いので、AMT の証明書を確かめない(docs/amt.md)");

// Talos のダッシュボードの talosconfig の期限。中身はログに出さない
foreach (var t in config.Targets.Where(t => t.Talos is not null))
    log.Write(TalosSecret.NotAfterOf(t.Talos!.Talosconfig) is { } until
        ? $"talos: {t.Name} の talosconfig は {until:yyyy-MM-dd} まで(残り {(int)(until - DateTimeOffset.UtcNow).TotalDays} 日)"
        : $"talos: {t.Name} の talosconfig を開けないか、証明書の期限が読めない({t.Talos!.Talosconfig})。ダッシュボードは使えない(docs/talos.md)");

var signer = Signer.Open(config.DataDir);
var origin = config.Origin;
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
http.DefaultRequestHeaders.UserAgent.ParseAdd($"mado/{version}");
var oidc = new Oidc(config.Oidc, $"{origin}/callback", http);
// useAcme は自分で https を受ける。proxy は前のリバースプロキシが https を受け、ここは http だけ(Cookie は Secure のまま)
var useAcme = config.Tls == "acme";
var secure = config.Tls != "off";

const string SessionCookie = "mado";
const string PendingCookie = "mado_login";
// ログインしていられる時間。切れたら OIDC に行き直す。Entra 側にセッションが残っていればすぐ戻ってくる
const int SessionSeconds = 8 * 60 * 60;
// /api/token が出す中継のトークンの寿命。ページが受け取ってすぐ使う
const int RelayTokenSeconds = 60;

var challenges = new ConcurrentDictionary<string, string>();
var acme = new Acme(config.Host, config.Acme.Email, config.Acme.Staging, config.DataDir, challenges, http, log.Write);
SslStreamCertificateContext? current = null;
int? certDaysLeft = null;
var sessions = 0;
void CountSession(int d) => Interlocked.Add(ref sessions, d);
var startedAt = DateTimeOffset.UtcNow.ToString("o");
var updater = new Updater(config.Update.Repo, version, config.DataDir, logDir, http, log.Write);
// 自分で版を上げるのはサービスとして動いているときだけ。手元の dotnet run には入れる MSI が無い
var canUpdate = config.Update.Enabled && OperatingSystem.IsWindows()
    && Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Host.UseWindowsService(o => o.ServiceName = "mado");
builder.Logging.ClearProviders();
// 画面(Slices/)の日本語を &#x…; にしない
builder.Services.AddSingleton(Markup.Encoder);
Compression.Add(builder.Services);
// 待ち受けるアドレス。null は全部。WebTransport も同じ
var listenIp = config.Listen.Hostname is "::" or "0.0.0.0" or "" ? null : IPAddress.Parse(config.Listen.Hostname);
builder.WebHost.ConfigureKestrel(k =>
{
    void Listen(int port, Action<Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions>? configure = null)
    {
        // IPv6Any はデュアルスタックなので IPv4 も受ける
        if (listenIp is null) k.ListenAnyIP(port, configure ?? (_ => { }));
        else k.Listen(listenIp, port, configure ?? (_ => { }));
    }
    Listen(config.Listen.Http);
    if (useAcme)
        Listen(config.Listen.Https, lo => lo.UseHttps(new TlsHandshakeCallbackOptions
        {
            // 証明書を取り直したら差し替える。新しい証明書は次の接続から使われ、つながっている RDP は切れない
            OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = current ?? throw new InvalidOperationException("証明書がまだ無い"),
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }),
        }));
    if (config.StatusPort != 0) k.Listen(IPAddress.Loopback, config.StatusPort);
});

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

IResult Text(int status, string body) => Results.Text(body, "text/plain; charset=utf-8", statusCode: status);
User? SessionOf(HttpContext ctx) => signer.Verify(ctx.Request.Cookies[SessionCookie], ApiJson.Default.User);
IResult NeedLogin() => Results.Json(new LoginRequired("/login?to=/"), ApiJson.Default.LoginRequired, statusCode: 401);
CookieOptions Cookie(int maxAge) => new()
{
    HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromSeconds(maxAge),
};
// RDP の中継(/ws、/wt)は RDP とエージェントの先だけ、AMT の中継は AMT の先だけ、/ws/talos は Talos の先だけにつなぐ
Target? RdpOf(string? name) => config.Rdp(name);
// エージェントの先は、中継をエージェントへ回す。WebRTC の offer もエージェントへ回す(STUN は両側に同じものを渡す)
var agents = new AgentHub(config.AgentIdentity, log.Write);
string[] stun = [.. config.Stun ?? [Config.DefaultStun]];
var wsman = new AmtWsman(agents.OpenAmt);
// AMT の先に使う道(docs/amt-local.md の「担当」)。開くたびに、この mado の機械とエージェントの今で決める
AmtRoute RouteOf(Target amt) => config.RouteOf(amt, agents.HasAmt);
app.Lifetime.ApplicationStopping.Register(wsman.Dispose);

// 画面に出すつなぐ先。Talos のダッシュボードの先には、talosconfig の期限も付ける。
// エージェントの先は画面からは RDP の先と同じ(同じ /ws・/wt を使い、エージェントへ回すのは mado)。agent の印があれば先に WebRTC を試す
TargetInfo TargetInfoOf(Target t) => new(t.Name, t.Kind == TargetKind.Agent ? "rdp" : t.Type,
    t.Talos is null ? null : new TalosInfo(TalosSecret.NotAfterOf(t.Talos.Talosconfig)?.ToString("yyyy-MM-ddTHH:mm:ssZ")),
    t.Kind == TargetKind.Agent ? true : null);

// 中継の使い捨てのトークン。使い回しを弾く
var tokens = new RelayTokens(signer, RelayTokenSeconds);

// WebTransport。UDP で、証明書が取れたら待ち受けを始める。msquic が無ければ WebSocket だけで動く
WebTransportServer? wt = null;
if (config.WebTransportPort != 0)
{
    // CONNECT でトークンを使う。Cookie が無いので sub は見ない(WebTransportRelay.cs)
    var handler = new WebTransportRelay(origin, token =>
        tokens.Consume(token, null) is { } t && RdpOf(t.Target) is { } target ? (target, t.Name ?? t.Sub) : null,
        log.Write, CountSession, app.Lifetime.ApplicationStopping, agents.Divert);
    wt = WebTransportServer.TryCreate(handler, listenIp, (ushort)config.WebTransportPort, log.Write);
    app.Lifetime.ApplicationStopping.Register(() => wt?.Dispose());
}
var wtUrl = $"https://{config.Host}{(config.WebTransportPort == 443 ? "" : $":{config.WebTransportPort}")}{WebTransportRelay.Path}";

// 来たポートで分ける。80 番は ACME と https への転送、状態のポートは状態だけ、それ以外は本体
app.Use(async (ctx, next) =>
{
    var port = ctx.Connection.LocalPort;
    if (config.StatusPort != 0 && port == config.StatusPort)
    {
        // Host を確かめる。DNS リバインディングで、よその名前のまま 127.0.0.1 に来るのを弾く
        var host = ctx.Request.Host.Value;
        if (host != $"127.0.0.1:{port}" && host != $"localhost:{port}") { await Text(403, "host が違います").ExecuteAsync(ctx); return; }
        if (ctx.Request.Path == "/status" && HttpMethods.IsGet(ctx.Request.Method))
        {
            await Results.Json(new Status(version, origin, startedAt, sessions, certDaysLeft, updater.State), ApiJson.Default.Status).ExecuteAsync(ctx);
            return;
        }
        // タスクトレイから呼ぶ。新しい版をすぐ確かめて、あれば入れる。
        // `x-mado: 1` のヘッダーを求める。このヘッダーを付けると CORS の事前確認が要り、それには答えないので、ほかのサイトのページからは呼べない
        if (ctx.Request.Path == "/update" && HttpMethods.IsPost(ctx.Request.Method))
        {
            if (ctx.Request.Headers["x-mado"] != "1") { await Text(403, "x-mado: 1 が必要です").ExecuteAsync(ctx); return; }
            var started = canUpdate && (await updater.Check()).Available && await updater.Apply(() => sessions == 0);
            await Results.Json(new UpdateResult(started, updater.State), ApiJson.Default.UpdateResult).ExecuteAsync(ctx);
            return;
        }
        await Text(404, "not found").ExecuteAsync(ctx);
        return;
    }
    if (useAcme && port == config.Listen.Http)
    {
        var path = ctx.Request.Path.Value ?? "/";
        const string prefix = "/.well-known/acme-challenge/";
        if (path.StartsWith(prefix, StringComparison.Ordinal))
        {
            await (challenges.TryGetValue(path[prefix.Length..], out var answer) ? Text(200, answer) : Text(404, "not found")).ExecuteAsync(ctx);
            return;
        }
        ctx.Response.Redirect(Config.SameOrigin(origin, ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString.ToUriComponent()), permanent: true);
        return;
    }
    await next(ctx);
});

Compression.Use(app);

// 生きているかの確認(k8s の probe)。`/` はログインへ転送し、その先で IdP に問い合わせるので使わない
app.MapGet("/healthz", () => Text(200, "ok"));

app.MapGet("/login", async (HttpContext ctx) =>
{
    var (url, pending) = await oidc.Start(Oidc.SafeReturn(ctx.Request.Query["to"]));
    ctx.Response.Cookies.Append(PendingCookie, signer.Sign(pending, ApiJson.Default.Pending, 600), Cookie(600));
    return Results.Redirect(url);
});

app.MapGet("/callback", async (HttpContext ctx) =>
{
    var q = ctx.Request.Query;
    var pending = signer.Verify(ctx.Request.Cookies[PendingCookie], ApiJson.Default.Pending);
    ctx.Response.Cookies.Delete(PendingCookie, new CookieOptions { Path = "/" });
    if (!string.IsNullOrEmpty(q["error"])) return Text(403, $"ログインできませんでした: {(string.IsNullOrEmpty(q["error_description"]) ? q["error"] : q["error_description"])}");
    string? code = q["code"];
    if (pending is null || string.IsNullOrEmpty(code) || q["state"] != pending.State)
        return Text(400, "ログインの途中の情報が合いません。最初からやり直してください(/login)");
    try
    {
        var user = await oidc.Finish(code, pending);
        ctx.Response.Cookies.Append(SessionCookie, signer.Sign(user, ApiJson.Default.User, SessionSeconds), Cookie(SessionSeconds));
        log.Write($"login: {user.Name} ({user.Sub})");
        return Results.Redirect(pending.To);
    }
    // 何で失敗しても理由をログに残して返す。ログの無い 500 にはしない
    catch (Exception e)
    {
        log.Write($"login failed: {e.Message}");
        return Text(e is Forbidden ? 403 : 502, $"ログインできませんでした: {e.Message}");
    }
});

app.MapGet("/logout", (HttpContext ctx) =>
{
    ctx.Response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/" });
    return Text(200, "ログアウトしました");
});

var wsUrl = (origin.StartsWith("https") ? "wss" : "ws") + origin[(origin.IndexOf(':'))..] + "/ws";
string? WtUrl() => wt is { IsListening: true } ? wtUrl : null;
string[]? StunOf() => config.Targets.Any(t => t.Kind == TargetKind.Agent) ? stun : null;
app.MapGet("/api/session", (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (SessionOf(ctx) is not { } s) return NeedLogin();
    return Results.Json(new SessionInfo(s.Name, version, [.. config.Targets.Select(TargetInfoOf)], wsUrl, WtUrl(), StunOf()), ApiJson.Default.SessionInfo);
});

// 中からの道の失敗は、HttpClient の包みの中の理由(エージェントが閉じた理由など)を出す
static string Innermost(Exception e) => e.InnerException is { } inner ? Innermost(inner) : e.Message;
// 画面(Slices/)。つなぐ先ごとに URL を分ける。ログインしていなければ OIDC へ行き、戻ったら同じ URL を開く
static string PageOf(Target t) => $"/{(t.Kind == TargetKind.Agent ? "rdp" : t.Type)}/{Uri.EscapeDataString(t.Name)}";
// 名前の / は %2F のまま届く(Kestrel は道の %2F を戻さない)
static string NameOf(string segment) => segment.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
IResult Page(HttpContext ctx, Func<User, IResult> page)
{
    ctx.Response.Headers.CacheControl = "no-store";
    var user = SessionOf(ctx);
    // 入れ替え(htmx)では、ログインが要るときと、開いているページのスクリプトが古いときに、ブラウザで開き直させる
    if (ctx.Request.Headers["HX-Request"] == "true" && (user is null || ctx.Request.Headers["HX-Version"] != WebAssets.Version))
    {
        ctx.Response.Headers["HX-Redirect"] = Config.SameOrigin(origin, ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString.ToUriComponent());
        return Results.Ok();
    }
    return user is not null ? page(user) : Results.Redirect($"/login?to={Uri.EscapeDataString(ctx.Request.Path.ToUriComponent())}");
}
IResult HomeOf(User u, Target? t) => Mado.Slices.Home.Create(new HomePage(u.Name, version,
    [.. config.Targets.Select(x => new TargetLink(x.Name, PageOf(x), x.Kind switch
    {
        TargetKind.Amt => "AMT・電源と SOL",
        TargetKind.Talos => "Talos・ダッシュボード",
        _ => "RDP",
    }, x == t, x.Mac is not null))],
    t is null ? null : t.Kind == TargetKind.Amt ? "amt" : "rdp", t?.Name, t?.Kind == TargetKind.Agent, wsUrl, WtUrl(),
    StunOf() is { } s ? string.Join(' ', s) : null,
    // 保存を残してよい先(一覧に無くなった先の保存は画面が消す)
    System.Text.Json.JsonSerializer.Serialize(config.Targets.Where(x => x.Kind != TargetKind.Talos)
        .Select(x => new[] { x.Kind == TargetKind.Amt ? "amt" : "rdp", x.Name }).ToArray(), ApiJson.Default.StringArrayArray),
    // 画面の道は設定だけで決める(外からに当たらなければ中から)。エージェントがつながっているかは要求のたびに見る
    t is { Kind: TargetKind.Amt } && config.RouteOf(t, _ => true) == AmtRoute.Inside));
IResult NoTarget() => Text(404, "その接続先はありません");
app.MapGet("/", (HttpContext ctx) => Page(ctx, u => config.Targets is [{ Mac: null } only] ? Results.Redirect(PageOf(only)) : HomeOf(u, null)));
app.MapGet("/rdp/{name}", (HttpContext ctx, string name) => Page(ctx, u => RdpOf(NameOf(name)) is { } t ? HomeOf(u, t) : NoTarget()));
app.MapGet("/amt/{name}", (HttpContext ctx, string name) => Page(ctx, u => config.Amt(NameOf(name)) is { } t ? HomeOf(u, t) : NoTarget()));
app.MapGet("/talos/{name}", (HttpContext ctx, string name) => Page(ctx, _ => config.Talos(NameOf(name)) is { Talos: { } talos } t
    ? Mado.Slices.Talos.Create(new TalosPage(t.Name, wsUrl, TalosText.Expiry(TalosSecret.NotAfterOf(talos.Talosconfig), DateTimeOffset.UtcNow)))
    : NoTarget()));

// エージェントの先の WebRTC(docs/agent.md の「流れ」)。ブラウザの offer をエージェントへ回し、answer を返す。
// 返すのは SDP だけで、RDP のバイトは DataChannel を通る(mado は通らない)。だめならブラウザは /wt・/ws の中継に移る
const int MaxRtcBody = AgentProtocol.MaxMessage / 2;
app.MapPost("/api/rtc/{name}", async (HttpContext ctx, string name) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    // Cookie で動く POST なので、別のサイトのページからは受けない
    if (ctx.Request.Headers.Origin != origin) return Text(403, "origin が違います");
    if (SessionOf(ctx) is not { } user) return NeedLogin();
    if (config.Agent(name) is not { } target) return Text(404, "その接続先はありません");
    if (ctx.Request.ContentLength > MaxRtcBody) return Text(413, "本文が大きすぎます");
    RtcSdp? offer;
    try
    {
        using var body = new MemoryStream();
        var buf = new byte[8 * 1024];
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
        {
            if (body.Length + n > MaxRtcBody) return Text(413, "本文が大きすぎます");
            body.Write(buf, 0, n);
        }
        offer = System.Text.Json.JsonSerializer.Deserialize(body.GetBuffer().AsSpan(0, (int)body.Length), ApiJson.Default.RtcSdp);
    }
    catch (System.Text.Json.JsonException)
    {
        offer = null;
    }
    if (offer is not { Sdp.Length: > 0 }) return Text(400, "offer の SDP がありません");
    var r = await agents.Offer(target, RtcCandidates.Filter(offer.Sdp), stun, ctx.RequestAborted);
    log.Write($"{user.Name}: rtc {target.Name} → {r.Status}{(r.Error is null ? "" : $"({r.Error})")}");
    return r.Sdp is { } answer ? Results.Json(new RtcSdp(answer), ApiJson.Default.RtcSdp) : Text(r.Status, r.Error ?? "");
});

app.MapGet("/api/token", (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (SessionOf(ctx) is not { } s) return NeedLogin();
    // どの種類の先でも出す。使う側(/ws、/wt は RDP、/ws/amt と WS-Man は AMT、/ws/talos は Talos)が種類を確かめる
    if (config.Targets.FirstOrDefault(t => t.Name == ctx.Request.Query["target"]) is not { } target) return Text(404, "その接続先はありません");
    var token = tokens.Issue(new RelayToken(s.Sub, target.Name, Oidc.RandomToken(16), s.Name));
    return Results.Json(new TokenInfo(token), ApiJson.Default.TokenInfo);
});

app.Map("/ws", async (HttpContext ctx) =>
{
    // 別のサイトのページから、この Cookie を使ってつながせない
    if (ctx.Request.Headers.Origin != origin) { await Text(403, "origin が違います").ExecuteAsync(ctx); return; }
    if (SessionOf(ctx) is not { } user) { await Text(401, "ログインしていません").ExecuteAsync(ctx); return; }
    if (!ctx.WebSockets.IsWebSocketRequest) { await Text(400, "WebSocket で接続してください").ExecuteAsync(ctx); return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await Relay.Serve("ws", user.Name, new WebSocketChannel(ws), auth => tokens.Consume(auth, user.Sub) is { } t ? RdpOf(t.Target) : null,
        log.Write, CountSession, ctx.RequestAborted, agents.Divert);
});

// エージェント。ブラウザではないので Origin と Cookie は見ず、名前と鍵で確かめる(AgentHub.Authenticate)。
// 名乗りの違う相手には、つなぐ先があるかどうかも見せない(どれも 401)
Target? AgentOf(HttpContext ctx)
{
    string? name = ctx.Request.Headers[AgentProtocol.NameHeader];
    var agent = agents.Authenticate(name, ctx.Request.Headers.Authorization);
    // 設定にある名前なら、鍵が違うことを残す(名前は設定のものなので、ログに書いてよい)
    if (agent is null && config.AgentIdentity(name) is { } known) log.Write($"agent rejected: {known.Name}(鍵が違う)");
    return agent;
}
app.Map(AgentProtocol.Path, async (HttpContext ctx) =>
{
    if (AgentOf(ctx) is not { } agent) { await Text(401, "エージェントの名前か鍵が違います").ExecuteAsync(ctx); return; }
    if (!ctx.WebSockets.IsWebSocketRequest) { await Text(400, "WebSocket で接続してください").ExecuteAsync(ctx); return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
    {
        KeepAliveInterval = AgentProtocol.KeepAlive,
        KeepAliveTimeout = AgentProtocol.KeepAlive,
    });
    var features = ctx.Request.Headers[AgentProtocol.FeaturesHeader].ToString().Split(',', StringSplitOptions.TrimEntries);
    await agents.RunControl(agent, ws, app.Lifetime.ApplicationStopping, rtc: features.Contains("rtc"), amt: features.Contains("amt"), wol: features.Contains("wol"));
});
app.Map(AgentProtocol.RelayPath + "{id}", async (HttpContext ctx, string id) =>
{
    if (AgentOf(ctx) is not { } agent) { await Text(401, "エージェントの名前か鍵が違います").ExecuteAsync(ctx); return; }
    if (!ctx.WebSockets.IsWebSocketRequest) { await Text(400, "WebSocket で接続してください").ExecuteAsync(ctx); return; }
    // id は 1 度だけ。待ち終えたもの(10 秒)は無い
    if (agents.Claim(agent, id) is not { } relay) { await Text(404, "その中継はありません").ExecuteAsync(ctx); return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await relay.Attach(ws);
});

// AMT の WS-Man。本文の SOAP と Digest の Authorization を、設定の AMT の /wsman にそのまま送る。
// AMT の WWW-Authenticate は x-amt-authenticate に移して返す。WWW-Authenticate のまま 401 を返すと、ブラウザが自分のログインの窓を出すため
app.MapPost("/api/amt/{name}/wsman", async (HttpContext ctx, string name) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    // Cookie で動く POST なので、別のサイトのページからは受けない
    if (ctx.Request.Headers.Origin != origin) return Text(403, "origin が違います");
    if (SessionOf(ctx) is not { } user) return NeedLogin();
    if (config.Amt(name) is not { } target) return Text(404, "その AMT はありません");
    var route = RouteOf(target);
    if (route == AmtRoute.None) return Text(503, "この mado からは AMT に届きません(外からの道が無く、中のエージェントもつながっていません)");
    if (ctx.Request.ContentLength > AmtWsman.MaxRequest) return Text(413, "本文が大きすぎます");
    using var ms = new MemoryStream();
    var buf = new byte[16 * 1024];
    int n;
    while ((n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
    {
        if (ms.Length + n > AmtWsman.MaxRequest) return Text(413, "本文が大きすぎます");
        ms.Write(buf, 0, n);
    }
    var body = ms.ToArray();
    var ipChange = Amt.IsIpChange(body);
    WsmanResponse r;
    try
    {
        r = await wsman.Send(target, route, ctx.Request.Headers.Authorization, ctx.Request.ContentType, body, ctx.RequestAborted);
    }
    // ブラウザが切れて取り消されたときだけは上に投げる(返す相手がいない)。IP の設定は AMT に届いているかもしれないので残す
    catch (OperationCanceledException) when (ipChange && ctx.RequestAborted.IsCancellationRequested)
    {
        log.Write($"{user.Name}: amt ip settings {target.Name} ({route}) 返事の前にブラウザが切れた");
        throw;
    }
    catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ctx.RequestAborted.IsCancellationRequested))
    {
        log.Write($"{user.Name}: amt {(ipChange ? "ip settings" : "wsman")} {target.Name} ({route}) failed: {(route == AmtRoute.Inside ? Innermost(e) : e.Message)}");
        var where = route == AmtRoute.Inside ? $"{target.Machine} のエージェント経由" : $"{target.Host}:{target.Port}";
        return Text(502, $"AMT({where})に接続できません: {(e is OperationCanceledException ? "時間切れです" : route == AmtRoute.Inside ? Innermost(e) : e.Message)}");
    }
    // 電源の操作と IP の設定の変更は残す。Digest の 1 回目(401)は数えない
    if (r.Status != 401 && Amt.PowerRequest(body) is { } state)
        log.Write($"{user.Name}: amt power {target.Name} ({route}) PowerState={state} → {r.Status}");
    if (r.Status != 401 && ipChange) log.Write($"{user.Name}: amt ip settings {target.Name} ({route}) → {r.Status}");
    if (r.Authenticate is not null) ctx.Response.Headers["x-amt-authenticate"] = r.Authenticate;
    ctx.Response.StatusCode = r.Status;
    ctx.Response.ContentType = r.ContentType ?? "application/octet-stream";
    ctx.Response.ContentLength = r.Body.Length;
    await ctx.Response.Body.WriteAsync(r.Body, ctx.RequestAborted);
    return Results.Empty;
});

// AMT のリダイレクト(SOL)。最初の行が /api/token のトークン
app.Map(AmtRelay.Path, async (HttpContext ctx) =>
{
    if (ctx.Request.Headers.Origin != origin) { await Text(403, "origin が違います").ExecuteAsync(ctx); return; }
    if (SessionOf(ctx) is not { } user) { await Text(401, "ログインしていません").ExecuteAsync(ctx); return; }
    if (!ctx.WebSockets.IsWebSocketRequest) { await Text(400, "WebSocket で接続してください").ExecuteAsync(ctx); return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    // リダイレクトは外からの道だけ(ME は 16994 / 16995 を中に出さない。docs/amt-local.md)
    await AmtRelay.Serve(user.Name, new WebSocketChannel(ws),
        auth => tokens.Consume(auth, user.Sub) is { } t && config.Amt(t.Target) is { } a && RouteOf(a) == AmtRoute.Outside ? a : null,
        log.Write, CountSession, ctx.RequestAborted);
});

// Talos のダッシュボード。最初のテキストのメッセージが /api/token のトークン。
// 読む先と鍵は mado.json の talos だけで決まり、ブラウザからは何も渡らない(読んだものを JSON で受け取るだけ)
TalosOpener openTalos = TalosSecret.Open;
app.Map(TalosRelay.Path, async (HttpContext ctx) =>
{
    if (ctx.Request.Headers.Origin != origin) { await Text(403, "origin が違います").ExecuteAsync(ctx); return; }
    if (SessionOf(ctx) is not { } user) { await Text(401, "ログインしていません").ExecuteAsync(ctx); return; }
    if (!ctx.WebSockets.IsWebSocketRequest) { await Text(400, "WebSocket で接続してください").ExecuteAsync(ctx); return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await TalosRelay.Serve(user.Name, ws, auth => tokens.Consume(auth, user.Sub) is { } t ? config.Talos(t.Target) : null,
        openTalos,
        log.Write, CountSession, ctx.RequestAborted);
});

// Talos の電源の操作(Talos API の Shutdown / Reboot)。WS-Man と同じく Origin とログインを確かめ、talos の先だけ。
// ブラウザが選べるのは先の名前と操作の 2 つだけ。誰が頼んだかを残す
var talosPowerGate = new SemaphoreSlim(1, 1);
TalosPowerRunner runTalosPower = (talos, action, ct) => TalosPowerCommand.Run(talos, action, openTalos, log.Write, ct);
// バーに出す文も付ける(画面は message を出すだけ)
static TalosPowerResult Explained(TalosPower p, TalosPowerResult r) => r with { Message = TalosText.Power(p, r) };
app.MapPost("/api/talos/{name}/{action}", async (HttpContext ctx, string name, string action) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (ctx.Request.Headers.Origin != origin) return Text(403, "origin が違います");
    if (SessionOf(ctx) is not { } user) return NeedLogin();
    if (config.Talos(name) is not { Talos: { } talos } target) return Text(404, "その Talos の先はありません");
    TalosPower? power = action switch { "shutdown" => TalosPower.Shutdown, "reboot" => TalosPower.Reboot, _ => null };
    if (power is not { } p) return Text(404, "その操作はありません");
    // 同時には 1 つだけ(押し間違いで続けて動かさない)
    if (!await talosPowerGate.WaitAsync(0)) return Results.Json(Explained(p, new TalosPowerResult(false, "busy")), ApiJson.Default.TalosPowerResult, statusCode: 409);
    try
    {
        log.Write($"{user.Name}: talos {action} {target.Name} (node {talos.Node}) を頼んだ");
        // ブラウザが閉じても、頼んだ操作は最後まで動かす(Talos は受け付けたらすぐ返る)
        var r = await runTalosPower(talos, p, app.Lifetime.ApplicationStopping);
        log.Write($"{user.Name}: talos {action} {target.Name} → {(r.Ok ? "受け付けた" : $"{r.Reason}{(r.Detail is null ? "" : $": {r.Detail}")}")}");
        return Results.Json(Explained(p, r), ApiJson.Default.TalosPowerResult);
    }
    finally
    {
        talosPowerGate.Release();
    }
});

// 生死の確認と Wake-on-LAN(docs/ping-wol.md)。相手は設定の先だけで、ブラウザが渡すのは先の名前だけ。
// エージェントの先と、中から扱う AMT の先は、エージェントがつながっているかで決める
var reach = new Reach(config.Targets, t =>
{
    bool? online = t.Kind switch
    {
        TargetKind.Agent => agents.IsOnline(t.Name),
        TargetKind.Amt when RouteOf(t) is var route && route != AmtRoute.Outside => route == AmtRoute.Inside,
        _ => null,
    };
    return online is { } on ? Task.FromResult(on ? Reach.Open : Reach.None) : Reach.Probe(t.Host, t.Port);
});
app.MapGet("/api/reach", async (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (SessionOf(ctx) is null) return NeedLogin();
    return Results.Json(await reach.Read(), ApiJson.Default.DictionaryStringString);
});
var wakeCooldown = new Cooldown(TimeSpan.FromSeconds(5));
app.MapPost("/api/wake/{name}", async (HttpContext ctx, string name) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    // Cookie で動く POST なので、別のサイトのページからは受けない
    if (ctx.Request.Headers.Origin != origin) return Text(403, "origin が違います");
    if (SessionOf(ctx) is not { } user) return NeedLogin();
    if (config.Targets.FirstOrDefault(t => t.Name == NameOf(name)) is not { Mac: { } mac } target) return Text(404, "起動できる接続先ではありません");
    if (!wakeCooldown.Try(target.Name)) return Text(429, "続けては送れません。5 秒ほど待ってからやり直してください");
    var by = target.WakeVia is null ? "mado" : $"agent {target.WakeVia}";
    try
    {
        // ブラウザが閉じても最後まで動かし、送ったことをログに残す(Talos の電源の操作と同じ)
        var stopping = app.Lifetime.ApplicationStopping;
        await (target.WakeVia is { } via ? agents.Wake(via, mac, stopping) : WakeOnLan.Send(mac, stopping));
        log.Write($"{user.Name}: wake {target.Name} ({by}) を送った");
        return Results.NoContent();
    }
    catch (IOException e)
    {
        log.Write($"{user.Name}: wake {target.Name} ({by}) failed: {e.Message}");
        return Text((e as AgentUnavailable)?.Status ?? 502, e.Message);
    }
});

app.MapGet(WebAssets.Prefix + "/{**path}", async (HttpContext ctx) =>
{
    if (!await WebAssets.TryServe(ctx)) await Text(404, "not found").ExecuteAsync(ctx);
});

if (useAcme)
{
    // 証明書を取るには 80 番で確認に答える必要があるので、先に待ち受けを始めて、取れたら https に使う。
    // 12 時間ごとに残りの日数を見て、30 日を切ったら取り直す
    async Task Renew()
    {
        try
        {
            var (key, cert, renewed) = await acme.Ensure();
            certDaysLeft = (int)Acme.DaysLeft(cert);
            if (current is null || renewed)
            {
                current = Acme.Context(key, cert);
                // WebTransport も同じ証明書。差し替えは次の接続から
                wt?.SetCertificate(key, cert);
                log.Write($"https で待ち受け: {origin}(証明書の残り {certDaysLeft} 日)");
            }
        }
        catch (Exception e)
        {
            log.Write($"acme failed: {e.Message}");
        }
    }
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        await Renew();
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping)) await Renew();
    }));
}
else
{
    log.Write(config.Tls == "proxy" ? $"http の {config.Listen.Http} で待ち受け: {origin}(https は前のリバースプロキシが受ける)" : $"http で待ち受け: {origin}");
}

// OIDC の口の一覧を裏で先に読んで、最初にログインする人を待たせない
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try { await oidc.Prefetch(); }
    catch (Exception e) { log.Write($"OIDC の設定を先に読めなかった(ログインのときにまた読む): {e.Message}"); }
}));

if (canUpdate)
{
    updater.Cleanup();
    // 起動直後は避けて、5 分後に 1 回確かめる。あとは check_hours ごと。
    // 誰かがつないでいて入れられなかったときは 10 分ごとに試し直す
    async Task TryUpdate()
    {
        if ((await updater.Check()).Available) await updater.Apply(() => sessions == 0);
    }
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), app.Lifetime.ApplicationStopping);
            await TryUpdate();
            var last = DateTimeOffset.UtcNow;
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
            while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
            {
                var due = DateTimeOffset.UtcNow - last >= TimeSpan.FromHours(config.Update.CheckHours);
                if (!due && !updater.State.Available) continue;
                if (due) last = DateTimeOffset.UtcNow;
                await TryUpdate();
            }
        }
        catch (OperationCanceledException) { }
    }));
}

await app.RunAsync();
return 0;
