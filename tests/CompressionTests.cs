using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Mado.Tests;

/// <summary>圧縮(server/Compression.cs)。本物の Kestrel を空いているポートで立てて叩く</summary>
[TestClass]
public class CompressionTests
{
    public required TestContext TestContext { get; set; }

    static async Task<WebApplication> Start(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        Compression.Add(builder.Services);
        var app = builder.Build();
        app.UseWebSockets();
        Compression.Use(app);
        app.MapGet("/", () => Results.Text(new string('a', 2000), "text/html; charset=utf-8"));
        app.MapGet(WebAssets.Prefix + "/{**path}", async (HttpContext ctx) => { await WebAssets.TryServe(ctx); });
        app.Map("/ws", async (HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await ws.SendAsync("ok"u8.ToArray(), WebSocketMessageType.Text, true, ctx.RequestAborted);
        });
        await app.StartAsync(ct);
        return app;
    }

    [TestMethod]
    [DataRow("/", "same-origin", "gzip")]
    [DataRow("/", "cross-site", "")]
    [DataRow("/", "same-site", "")]
    // ビルドで縮めたものを 1 回だけ
    [DataRow("/assets/home.js", "same-origin", "gzip")]
    public async Task 圧縮して返す(string path, string site, string encoding)
    {
        var ct = TestContext.CancellationToken;
        await using var app = await Start(ct);
        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, app.Urls.First() + path);
        req.Headers.AcceptEncoding.ParseAdd("gzip");
        req.Headers.Add("Sec-Fetch-Site", site);
        using var res = await http.SendAsync(req, ct);
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        Assert.AreEqual(encoding, res.Content.Headers.ContentEncoding.ToString());
    }

    [TestMethod]
    public async Task WebSocket_はそのまま通る()
    {
        var ct = TestContext.CancellationToken;
        await using var app = await Start(ct);
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Accept-Encoding", "gzip");
        await ws.ConnectAsync(new Uri(app.Urls.First().Replace("http", "ws") + "/ws"), ct);
        var buf = new byte[16];
        var r = await ws.ReceiveAsync(buf.AsMemory(), ct);
        Assert.AreEqual("ok", Encoding.UTF8.GetString(buf, 0, r.Count));
    }
}
