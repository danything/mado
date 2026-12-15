using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Mado.Tests;

[TestClass]
public class WebAssetsTests
{
    static readonly byte[] Script = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("export const a = 1;\n", 200)));
    static readonly Dictionary<string, WebAssets.Asset> Files = new()
    {
        ["/index.html"] = WebAssets.Make("/index.html", Encoding.UTF8.GetBytes("<!doctype html><title>mado</title>")),
        ["/rdp/client.js"] = WebAssets.Make("/rdp/client.js", Script, Pack(Script, s => new BrotliStream(s, CompressionLevel.SmallestSize)), Pack(Script, s => new GZipStream(s, CompressionLevel.SmallestSize))),
        ["/x.bin"] = WebAssets.Make("/x.bin", new byte[4096]),
    };

    static byte[] Pack(byte[] body, Func<Stream, Stream> wrap)
    {
        var ms = new MemoryStream();
        using (var z = wrap(ms)) z.Write(body);
        return ms.ToArray();
    }

    static async Task<(bool Found, HttpResponse Response, byte[] Body)> Get(string path, string? acceptEncoding = null, string? ifNoneMatch = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        if (acceptEncoding is not null) ctx.Request.Headers.AcceptEncoding = acceptEncoding;
        if (ifNoneMatch is not null) ctx.Request.Headers.IfNoneMatch = ifNoneMatch;
        var body = new MemoryStream();
        ctx.Response.Body = body;
        var found = await WebAssets.TryServe(ctx, Files);
        return (found, ctx.Response, body.ToArray());
    }

    [TestMethod]
    public async Task 無いものは返さない()
    {
        Assert.IsFalse((await Get("/nope.js")).Found);
    }

    [TestMethod]
    public async Task 根は_index_html_で毎回確かめさせる()
    {
        var (found, res, body) = await Get("/");
        Assert.IsTrue(found);
        Assert.AreEqual("text/html; charset=utf-8", res.ContentType);
        Assert.AreEqual("no-cache", res.Headers.CacheControl.ToString());
        Assert.AreEqual("<!doctype html><title>mado</title>", Encoding.UTF8.GetString(body));
    }

    [TestMethod]
    public async Task ETag_が同じなら_304_で本文を送らない()
    {
        var first = await Get("/rdp/client.js");
        var etag = first.Response.Headers.ETag.ToString();
        Assert.StartsWith("\"", etag);
        var again = await Get("/rdp/client.js", ifNoneMatch: $"\"other\", W/{etag}");
        Assert.AreEqual(304, again.Response.StatusCode);
        Assert.IsEmpty(again.Body);
        var changed = await Get("/rdp/client.js", ifNoneMatch: "\"other\"");
        Assert.AreEqual(200, changed.Response.StatusCode);
        Assert.AreSequenceEqual(Script, changed.Body);
    }

    [TestMethod]
    public async Task Brotli_を受けるなら縮めたものを返し_ETag_を分ける()
    {
        var plain = await Get("/rdp/client.js");
        var br = await Get("/rdp/client.js", "gzip, deflate, br");
        Assert.AreEqual("br", br.Response.Headers.ContentEncoding.ToString());
        Assert.AreEqual("Accept-Encoding", br.Response.Headers.Vary.ToString());
        Assert.IsLessThan(Script.Length, br.Body.Length);
        Assert.AreSequenceEqual(Script, new BrotliStream(new MemoryStream(br.Body), CompressionMode.Decompress).ReadAllBytes());
        Assert.AreNotEqual(plain.Response.Headers.ETag.ToString(), br.Response.Headers.ETag.ToString());
        // 縮めたものの ETag で、縮めていないものは 304 にしない
        var other = await Get("/rdp/client.js", ifNoneMatch: br.Response.Headers.ETag.ToString());
        Assert.AreEqual(200, other.Response.StatusCode);
    }

    [TestMethod]
    public async Task br_が_q0_なら_gzip()
    {
        var gz = await Get("/rdp/client.js", "br;q=0, gzip");
        Assert.AreEqual("gzip", gz.Response.Headers.ContentEncoding.ToString());
        Assert.AreSequenceEqual(Script, new GZipStream(new MemoryStream(gz.Body), CompressionMode.Decompress).ReadAllBytes());
    }

    [TestMethod]
    public async Task exe_に画面が入っている()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var files = WebAssets.Files;
        Console.WriteLine($"{files.Count} 個、{files.Values.Sum(f => f.Body.Length) / 1024} KB(Brotli {files.Values.Sum(f => (f.Brotli ?? f.Body).Length) / 1024} KB)を {sw.ElapsedMilliseconds} ms で読んだ");
        foreach (var path in new[] { "/index.html", "/style.css", "/app.js", "/rdp/rfxpool.js", "/rdp/rfx.worker.js", "/vendor/xterm.mjs", "/vendor/addon-fit.mjs", "/vendor/xterm.css", "/vendor/blades.min.css" })
            Assert.IsTrue(files.ContainsKey(path), path);
        // 試験は入れない
        // 書き出したモジュールは index.html で先に読ませる(Worker のものは入れない)
        var index = Encoding.UTF8.GetString(files["/index.html"].Body);
        Assert.Contains("<link rel=\"modulepreload\" href=\"./rdp/rfxpool.js\" />", index);
        Assert.DoesNotContain("rfx.worker.js", index);
        Assert.DoesNotContain("<!-- modulepreload -->", index);
        Assert.DoesNotContain(k => k.Contains(".test.") || k.Contains(".fixture."), files.Keys);
        // 文字のものはビルドで縮めたものも入っている
        var app = files["/app.js"];
        Assert.IsNotNull(app.Brotli);
        Assert.AreSequenceEqual(app.Body, new BrotliStream(new MemoryStream(app.Brotli!), CompressionMode.Decompress).ReadAllBytes());
        Assert.AreSequenceEqual(app.Body, new GZipStream(new MemoryStream(app.Gzip!), CompressionMode.Decompress).ReadAllBytes());
    }

    [TestMethod]
    public async Task 縮めたものが無ければそのまま返す()
    {
        var bin = await Get("/x.bin", "br, gzip");
        Assert.AreEqual("", bin.Response.Headers.ContentEncoding.ToString());
        Assert.HasCount(4096, bin.Body);
    }
}

static class StreamExtensions
{
    public static byte[] ReadAllBytes(this Stream s)
    {
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
