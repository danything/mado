using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mado.E2E;

/// <summary>e2e の共通の部品</summary>
static class E2E
{
    /// <summary>MADO_E2E が name でなければ試験を飛ばす(コンテナの外で dotnet run しても落ちないように)</summary>
    public static void Require(string name)
    {
        if (Environment.GetEnvironmentVariable("MADO_E2E") != name) Assert.Inconclusive($"MADO_E2E={name} のときだけ動かす");
    }

    // run.sh の session.key(0x01 が 32 バイト)。形は server/Signer.cs と同じ: base64url(JSON).base64url(HMAC-SHA256)
    static readonly byte[] Key = Enumerable.Repeat((byte)1, 32).ToArray();

    public static string Sign(Dictionary<string, object> value, int ttl = 600)
    {
        var v = new Dictionary<string, object>(value) { ["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ttl };
        var body = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(v)));
        return $"{body}.{Base64Url(HMACSHA256.HashData(Key, Encoding.ASCII.GetBytes(body)))}";
    }

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>ログインの Cookie(mado)の値</summary>
    public static string LoginCookie() => Sign(new() { ["sub"] = "u1", ["name"] = "e2e" });

    /// <summary>試験の出力(画面)。リポジトリの直下の out/</summary>
    public static string Out(string name)
    {
        var dir = Path.Combine(RepoRoot, "out");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    public static string RepoRoot
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(Path.Combine(d.FullName, "tsconfig.json"))) d = d.Parent;
            return d?.FullName ?? Directory.GetCurrentDirectory();
        }
    }

    /// <summary>試験も入れて書き出した web/(amt.fixture.js などは exe に入っていないので、ここから配る)</summary>
    public static readonly string Web = Path.Combine(AppContext.BaseDirectory, "web");

    /// <summary>prefix の下を、書き出した web/ のファイルで返す route(通信はしない)</summary>
    public static Func<IRoute, Task> ServeWeb(string prefix) => async route =>
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        var rel = Uri.UnescapeDataString(path)[prefix.Length..].TrimStart('/');
        var full = Path.GetFullPath(Path.Combine(Web, rel));
        if (rel == "")
            await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = "<!doctype html><meta charset=utf-8><title>e2e</title>" });
        else if (full.StartsWith(Web, StringComparison.Ordinal) && File.Exists(full))
            await route.FulfillAsync(new() { ContentType = "text/javascript; charset=utf-8", BodyBytes = await File.ReadAllBytesAsync(full) });
        else
            await route.FulfillAsync(new() { Status = 404, Body = "not found" });
    };

    public static async Task<IPlaywright> Playwright() => await Microsoft.Playwright.Playwright.CreateAsync();
}

/// <summary>確かめたことを 1 行ずつ出し、落ちたものを最後にまとめて投げる(元の e2e のスクリプトと同じく、途中で止めずに全部見る)</summary>
sealed class Checks
{
    readonly List<string> failed = [];

    public void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) failed.Add(what);
    }

    public void ThrowIfFailed()
    {
        if (failed.Count > 0) throw new Exception($"{failed.Count} 件が失敗:\n{string.Join("\n", failed)}");
    }
}
