using System.Reflection;
using System.Security.Cryptography;

namespace Mado;

/// <summary>
/// web/ を tsc で書き出した画面(web/web.targets)を、exe の中から配る。名前に内容のハッシュが入らないので、
/// どれも「使う前に確かめる」(Cache-Control: no-cache)にして、中身の SHA-256 から作った ETag で 304 を返す。
/// 束ねも縮めもしていないので、文字のものはビルドで Brotli と gzip で縮めたもの(x.js.br と x.js.gz)も入れてある。
/// </summary>
internal static class WebAssets
{
    /// <summary>1 つのファイル。縮めたものは、ビルドで縮めて小さくなったときだけある</summary>
    internal sealed record Asset(byte[] Body, byte[]? Brotli, byte[]? Gzip, string Type, string ETag);

    static readonly Dictionary<string, Asset> files = Load();

    /// <summary>exe に入っているもの(試験で見る)</summary>
    internal static IReadOnlyDictionary<string, Asset> Files => files;

    static Dictionary<string, Asset> Load()
    {
        var asm = Assembly.GetExecutingAssembly();
        var raw = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith("web/", StringComparison.Ordinal)) continue;
            using var s = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            raw["/" + name["web/".Length..]] = ms.ToArray();
        }
        var map = new Dictionary<string, Asset>(StringComparer.Ordinal);
        foreach (var (path, body) in raw)
        {
            if (path.EndsWith(".br", StringComparison.Ordinal) || path.EndsWith(".gz", StringComparison.Ordinal)) continue;
            map[path] = Make(path, body, raw.GetValueOrDefault(path + ".br"), raw.GetValueOrDefault(path + ".gz"));
        }
        return map;
    }

    internal static Asset Make(string path, byte[] body, byte[]? brotli = null, byte[]? gzip = null) =>
        new(body, brotli, gzip, TypeOf(path), $"\"{Convert.ToHexStringLower(SHA256.HashData(body).AsSpan(0, 16))}\"");

    static string TypeOf(string path) => Path.GetExtension(path) switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    /// <summary>あれば返して true。無ければ何もせず false</summary>
    public static Task<bool> TryServe(HttpContext ctx) => TryServe(ctx, files);

    internal static async Task<bool> TryServe(HttpContext ctx, IReadOnlyDictionary<string, Asset> files)
    {
        var path = ctx.Request.Path.Value is "/" or null ? "/index.html" : ctx.Request.Path.Value;
        if (!files.TryGetValue(path, out var file)) return false;

        // 縮めたものは中身が違うので、ETag も分ける(同じ ETag で中身の違うものを返さない)
        var accept = ctx.Request.Headers.AcceptEncoding.ToString();
        var (body, encoding) = file.Brotli is { } br && Accepts(accept, "br") ? (br, "br")
            : file.Gzip is { } gz && Accepts(accept, "gzip") ? (gz, "gzip")
            : (file.Body, null);
        var etag = encoding is null ? file.ETag : $"{file.ETag[..^1]}-{encoding}\"";

        var res = ctx.Response;
        res.ContentType = file.Type;
        // 名前は変わらないので、毎回 ETag で確かめさせる(変わっていなければ 304 で本文は送らない)
        res.Headers.CacheControl = "no-cache";
        res.Headers.ETag = etag;
        if (file.Brotli is not null || file.Gzip is not null) res.Headers.Vary = "Accept-Encoding";
        if (encoding is not null) res.Headers.ContentEncoding = encoding;
        if (Matches(ctx.Request.Headers.IfNoneMatch.ToString(), etag))
        {
            res.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }
        res.ContentLength = body.Length;
        await res.Body.WriteAsync(body);
        return true;
    }

    /// <summary>Accept-Encoding に name があり、q=0 でない</summary>
    internal static bool Accepts(string header, string name)
    {
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = part.Split(';', StringSplitOptions.TrimEntries);
            if (!fields[0].Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var f in fields.AsSpan(1))
                if (f.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(f.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out var q) && q <= 0)
                    return false;
            return true;
        }
        return false;
    }

    /// <summary>If-None-Match のどれかが etag と同じ(弱い比較。W/ は外して比べる)か、* なら true</summary>
    internal static bool Matches(string header, string etag)
    {
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "*") return true;
            var tag = part.StartsWith("W/", StringComparison.Ordinal) ? part[2..] : part;
            if (tag == etag) return true;
        }
        return false;
    }
}
