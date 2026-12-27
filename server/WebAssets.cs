using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mado;

/// <summary>
/// web/ を bun で束ねて縮めたスクリプトと CSS(web/web.targets)を、exe の中から /assets/ の下に配る(HTML は Slices/ が書く)。
/// ページの入口の名前にはハッシュが入らないので、どれも「使う前に確かめる」(Cache-Control: no-cache)にして、中身の SHA-256 から作った ETag で 304 を返す。
/// 文字のものはビルドで Brotli と gzip で縮めたもの(x.js.br と x.js.gz)も入れてある。
/// </summary>
internal static partial class WebAssets
{
    /// <summary>1 つのファイル。縮めたものは、ビルドで縮めて小さくなったときだけある</summary>
    internal sealed record Asset(byte[] Body, byte[]? Brotli, byte[]? Gzip, string Type, string ETag);

    static readonly Dictionary<string, Asset> files = Load();

    /// <summary>exe に入っているもの(試験で見る)</summary>
    internal static IReadOnlyDictionary<string, Asset> Files => files;

    /// <summary>画面のファイル全体の版。どれか 1 つでも変わると変わる</summary>
    public static readonly string Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Concat(files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + f.Value.ETag)))).AsSpan(0, 6));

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

    /// <summary>配る道の頭。ページ(/rdp/&lt;名前&gt; など)と分ける</summary>
    public const string Prefix = "/assets";

    /// <summary>あれば返して true。無ければ何もせず false</summary>
    public static Task<bool> TryServe(HttpContext ctx) => TryServe(ctx, files);

    internal static async Task<bool> TryServe(HttpContext ctx, IReadOnlyDictionary<string, Asset> files)
    {
        var path = ctx.Request.Path.Value ?? "";
        if (!path.StartsWith(Prefix + "/", StringComparison.Ordinal) || !files.TryGetValue(path[Prefix.Length..], out var file)) return false;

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

    static readonly ConcurrentDictionary<string, string[]> preloads = new(StringComparer.Ordinal);

    /// <summary>
    /// entry(rdp.js など)から import でたどれるモジュール(entry を含む。道は頭の / なし)。共有の chunk はページが modulepreload で先に取らせる。
    /// import() で後から読むもの(xterm.js)と Worker は入らない
    /// </summary>
    public static string[] Preloads(string entry) => preloads.GetOrAdd(entry, e => Imports(e, files));

    internal static string[] Imports(string entry, IReadOnlyDictionary<string, Asset> files)
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var todo = new Stack<string>([entry]);
        while (todo.TryPop(out var path))
        {
            if (!files.TryGetValue("/" + path, out var file) || !seen.Add(path)) continue;
            foreach (Match m in ImportRe().Matches(Encoding.UTF8.GetString(file.Body)))
                todo.Push(new Uri(new Uri("https://x/" + path), m.Groups[1].Value).AbsolutePath[1..]);
        }
        return [.. seen];
    }

    /// <summary>bun build が書き出す静的な import と export … from(縮めたものは空白が無い。道は ./ か ../ で始まる)</summary>
    [GeneratedRegex("""(?<=^|[;}\s])(?:import|export)(?:\s*[^;"'(]*?from)?\s*"(\.\.?/[^"]+)";?""", RegexOptions.Multiline)]
    private static partial Regex ImportRe();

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
