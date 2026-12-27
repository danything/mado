using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mado.E2E;

/// <summary>
/// 偽の Intel AMT。WS-Man を 16992(HTTP、Digest)で、リダイレクト(SOL・IDE-R)を 16994(TCP)で待つ。
/// 中身は web/amt/amt.fixture.ts(単体の試験と同じもの)で、Chromium のページの中で動かす。ここは待ち受けとページの間をつなぐだけ:
/// HTTP は 1 回ずつ FakeWsman.handle に渡し、TCP は届いたバイトを BufferedTransport に push し、serveAny が書いたものを返す。
/// 本物の AMT と同じく、WWW-Authenticate の付いた 401 を返す。
/// </summary>
sealed class FakeAmt : IAsyncDisposable
{
    const string Origin = "https://fixture.test";
    readonly IBrowserContext context;
    readonly IPage page;
    readonly HttpListener http = new();
    readonly TcpListener tcp = new(IPAddress.Any, 16994);
    readonly CancellationTokenSource stop = new();
    readonly ConcurrentDictionary<int, Conn> conns = new();
    int nextId;

    /// <summary>今つながっているリダイレクト(SOL・IDE-R)の数</summary>
    public int Open => conns.Count;

    /// <summary>1 つの TCP の口。ページから来る書き込みと閉じるのは番号つきで、届いた順でなく番号の順に流す</summary>
    sealed class Conn(TcpClient client)
    {
        public readonly TcpClient Client = client;
        readonly SortedDictionary<int, byte[]?> pending = [];
        int next;

        public void Put(int seq, byte[]? data)
        {
            lock (pending)
            {
                pending[seq] = data;
                while (pending.Remove(next, out var d))
                {
                    next++;
                    try
                    {
                        if (d is null) Client.Client.Shutdown(SocketShutdown.Both);
                        else Client.GetStream().Write(d);
                    }
                    catch (Exception) { }
                }
            }
        }
    }

    FakeAmt(IBrowserContext context, IPage page)
    {
        this.context = context;
        this.page = page;
    }

    public static async Task<FakeAmt> Start(IBrowser browser)
    {
        // crypto.randomUUID を使うので https(安全な文脈)のページにする。中身は route で返し、通信はしない
        var context = await browser.NewContextAsync();
        await context.RouteAsync($"{Origin}/**", E2E.ServeWeb(""));
        var page = await context.NewPageAsync();
        page.Console += (_, m) => Console.WriteLine($"fake-amt: {m.Text}");
        var amt = new FakeAmt(context, page);
        await page.ExposeFunctionAsync("amtSend", (Func<int, int, string, bool>)((id, seq, b64) =>
        {
            if (amt.conns.TryGetValue(id, out var c)) c.Put(seq, Convert.FromBase64String(b64));
            return true;
        }));
        await page.ExposeFunctionAsync("amtEnd", (Func<int, int, bool>)((id, seq) =>
        {
            if (amt.conns.TryGetValue(id, out var c)) c.Put(seq, null);
            return true;
        }));
        await page.GotoAsync($"{Origin}/");
        await page.EvaluateAsync("""
            async () => {
              const f = await import("/amt/amt.fixture.js");
              const wsman = new f.FakeWsman();
              const conns = new Map();
              const b64 = (u) => {
                let s = "";
                for (const x of u) s += String.fromCharCode(x);
                return btoa(s);
              };
              window.amt = {
                wsman(authorization, body) {
                  const r = wsman.handle({ authorization: authorization ?? undefined, body });
                  const power = r.status === 200 && r.body.includes("RequestPowerStateChange_OUTPUT") ? wsman.requests.at(-1) : null;
                  return JSON.stringify({ ...r, power });
                },
                open(id) {
                  let seq = 0;
                  const end = () => window.amtEnd(id, seq++);
                  const io = new f.BufferedTransport((b) => window.amtSend(id, seq++, b64(b)), end);
                  conns.set(id, io);
                  f.serveAny(io, { banner: "Talos (fake AMT SOL)\r\n" }).then(
                    (r) => console.log(`redirect: ${r}`),
                    (e) => {
                      console.log(`redirect error: ${e}`);
                      end();
                    },
                  );
                },
                push(id, data) {
                  conns.get(id)?.push(Uint8Array.from(atob(data), (c) => c.charCodeAt(0)));
                },
                end(id) {
                  conns.get(id)?.end();
                  conns.delete(id);
                },
              };
            }
            """);
        amt.http.Prefixes.Add("http://+:16992/");
        amt.http.Start();
        amt.tcp.Start();
        _ = amt.ServeHttp();
        _ = amt.ServeTcp();
        Console.WriteLine("fake-amt: 16992(WS-Man)と 16994(リダイレクト)で待つ");
        return amt;
    }

    sealed record Reply(int Status, string? Authenticate, string Body, int? Power);

    async Task ServeHttp()
    {
        while (!stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync(); }
            catch (Exception) { return; }
            try
            {
                var res = ctx.Response;
                if (ctx.Request.HttpMethod != "POST" || ctx.Request.Url?.AbsolutePath != "/wsman")
                {
                    res.StatusCode = 404;
                    res.Close(Encoding.UTF8.GetBytes("not found"), false);
                    continue;
                }
                var body = await new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
                var json = await page.EvaluateAsync<string>("([a, b]) => window.amt.wsman(a, b)",
                    new object?[] { ctx.Request.Headers["Authorization"], body });
                var r = JsonSerializer.Deserialize<Reply>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                if (r.Power is { } p) Console.WriteLine($"fake-amt: power: {p}");
                res.StatusCode = r.Status;
                res.ContentType = "application/soap+xml; charset=UTF-8";
                if (r.Authenticate is not null) res.Headers["WWW-Authenticate"] = r.Authenticate;
                res.Close(Encoding.UTF8.GetBytes(r.Body), false);
            }
            catch (Exception e)
            {
                Console.WriteLine($"fake-amt: wsman error: {e.Message}");
                try { ctx.Response.Abort(); } catch (Exception) { }
            }
        }
    }

    async Task ServeTcp()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await tcp.AcceptTcpClientAsync(stop.Token); }
            catch (Exception) { return; }
            _ = Pump(client);
        }
    }

    /// <summary>届いたバイトをページの BufferedTransport に順に渡す。切れたら end</summary>
    async Task Pump(TcpClient client)
    {
        var id = Interlocked.Increment(ref nextId);
        conns[id] = new Conn(client);
        var buf = new byte[64 * 1024];
        try
        {
            await page.EvaluateAsync("id => window.amt.open(id)", id);
            var s = client.GetStream();
            for (int n; (n = await s.ReadAsync(buf, stop.Token)) > 0;)
                await page.EvaluateAsync("([id, data]) => window.amt.push(id, data)", new object[] { id, Convert.ToBase64String(buf, 0, n) });
        }
        catch (Exception) { }
        try { await page.EvaluateAsync("id => window.amt.end(id)", id); } catch (Exception) { }
        conns.TryRemove(id, out _);
        client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        http.Close();
        tcp.Stop();
        foreach (var c in conns.Values) c.Client.Dispose();
        await context.CloseAsync();
    }
}
