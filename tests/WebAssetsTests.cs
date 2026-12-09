using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Mado.Tests;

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

    [Test]
    public async Task 無いものは返さない()
    {
        await Assert.That((await Get("/nope.js")).Found).IsFalse();
    }

    [Test]
    public async Task 根は_index_html_で毎回確かめさせる()
    {
        var (found, res, body) = await Get("/");
        await Assert.That(found).IsTrue();
        await Assert.That(res.ContentType).IsEqualTo("text/html; charset=utf-8");
        await Assert.That(res.Headers.CacheControl.ToString()).IsEqualTo("no-cache");
        await Assert.That(Encoding.UTF8.GetString(body)).IsEqualTo("<!doctype html><title>mado</title>");
    }

    [Test]
    public async Task ETag_が同じなら_304_で本文を送らない()
    {
        var first = await Get("/rdp/client.js");
        var etag = first.Response.Headers.ETag.ToString();
        await Assert.That(etag).StartsWith("\"");
        var again = await Get("/rdp/client.js", ifNoneMatch: $"\"other\", W/{etag}");
        await Assert.That(again.Response.StatusCode).IsEqualTo(304);
        await Assert.That(again.Body.Length).IsEqualTo(0);
        var changed = await Get("/rdp/client.js", ifNoneMatch: "\"other\"");
        await Assert.That(changed.Response.StatusCode).IsEqualTo(200);
        await Assert.That(changed.Body).IsEquivalentTo(Script);
    }

    [Test]
    public async Task Brotli_を受けるなら縮めたものを返し_ETag_を分ける()
    {
        var plain = await Get("/rdp/client.js");
        var br = await Get("/rdp/client.js", "gzip, deflate, br");
        await Assert.That(br.Response.Headers.ContentEncoding.ToString()).IsEqualTo("br");
        await Assert.That(br.Response.Headers.Vary.ToString()).IsEqualTo("Accept-Encoding");
        await Assert.That(br.Body.Length).IsLessThan(Script.Length);
        await Assert.That(new BrotliStream(new MemoryStream(br.Body), CompressionMode.Decompress).ReadAllBytes()).IsEquivalentTo(Script);
        await Assert.That(br.Response.Headers.ETag.ToString()).IsNotEqualTo(plain.Response.Headers.ETag.ToString());
        // 縮めたものの ETag で、縮めていないものは 304 にしない
        var other = await Get("/rdp/client.js", ifNoneMatch: br.Response.Headers.ETag.ToString());
        await Assert.That(other.Response.StatusCode).IsEqualTo(200);
    }

    [Test]
    public async Task br_が_q0_なら_gzip()
    {
        var gz = await Get("/rdp/client.js", "br;q=0, gzip");
        await Assert.That(gz.Response.Headers.ContentEncoding.ToString()).IsEqualTo("gzip");
        await Assert.That(new GZipStream(new MemoryStream(gz.Body), CompressionMode.Decompress).ReadAllBytes()).IsEquivalentTo(Script);
    }

    [Test]
    public async Task exe_に画面が入っている()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var files = WebAssets.Files;
        Console.WriteLine($"{files.Count} 個、{files.Values.Sum(f => f.Body.Length) / 1024} KB(Brotli {files.Values.Sum(f => (f.Brotli ?? f.Body).Length) / 1024} KB)を {sw.ElapsedMilliseconds} ms で読んだ");
        foreach (var path in new[] { "/index.html", "/style.css", "/app.js", "/rdp/rfxpool.js", "/rdp/rfx.worker.js", "/vendor/xterm.mjs", "/vendor/addon-fit.mjs", "/vendor/xterm.css", "/vendor/blades.min.css" })
            await Assert.That(files.ContainsKey(path)).IsTrue().Because(path);
        // 試験は入れない
        // 書き出したモジュールは index.html で先に読ませる(Worker のものは入れない)
        var index = Encoding.UTF8.GetString(files["/index.html"].Body);
        await Assert.That(index).Contains("<link rel=\"modulepreload\" href=\"./rdp/rfxpool.js\" />");
        await Assert.That(index).DoesNotContain("rfx.worker.js");
        await Assert.That(index).DoesNotContain("<!-- modulepreload -->");
        await Assert.That(files.Keys.Any(k => k.Contains(".test.") || k.Contains(".fixture."))).IsFalse();
        // 文字のものはビルドで縮めたものも入っている
        var app = files["/app.js"];
        await Assert.That(app.Brotli).IsNotNull();
        await Assert.That(new BrotliStream(new MemoryStream(app.Brotli!), CompressionMode.Decompress).ReadAllBytes()).IsEquivalentTo(app.Body);
        await Assert.That(new GZipStream(new MemoryStream(app.Gzip!), CompressionMode.Decompress).ReadAllBytes()).IsEquivalentTo(app.Body);
    }

    [Test]
    public async Task 縮めたものが無ければそのまま返す()
    {
        var bin = await Get("/x.bin", "br, gzip");
        await Assert.That(bin.Response.Headers.ContentEncoding.ToString()).IsEqualTo("");
        await Assert.That(bin.Body.Length).IsEqualTo(4096);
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
