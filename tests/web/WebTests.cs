using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Playwright;

// 試験はファイルごとに別のページで動く。同時に開くページは WebSuite.Slots で絞る
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Mado.Web.Tests;

/// <summary>web/ の試験 1 つ。File は書き出した web/ からの道(rdp/gfx.test.js)、Index は web/testing.ts の collect() の順</summary>
public sealed record WebCase(string File, int Index, string Name)
{
    public override string ToString() => $"{File} > {Name}";
}

/// <summary>
/// web/**/*.test.ts をブラウザで動かす。ファイルごとにページを開いて試験を全部動かし(web/testing.ts の run())、
/// その結果を試験 1 つずつの MSTest の結果にする。試験の名前は、見つけるとき(discovery)に同じようにページを開いて collect() で取る
/// </summary>
[TestClass]
public class WebTests
{
    // 引数は文字列と数にする(見つけるときに 1 つずつの試験に分けられるように)
    public static IEnumerable<TestDataRow<(string File, int Index, string Name)>> Cases() =>
        WebSuite.Collect().GetAwaiter().GetResult().Select(c => new TestDataRow<(string, int, string)>((c.File, c.Index, c.Name)) { DisplayName = c.ToString() });

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public async Task Run(string file, int index, string name)
    {
        var r = await WebSuite.Result(new WebCase(file, index, name));
        if (r.Error is { } error) Assert.Fail(error);
    }
}

/// <summary>Chromium で試験のファイルを開いて動かす。ページは https://mado.test/ で、中身は Playwright の route で出力の web/ から返す(通信はしない)</summary>
static class WebSuite
{
    sealed record Outcome(string Name, string? Error, double Ms);

    const string Origin = "https://mado.test";
    static readonly string Root = Path.Combine(AppContext.BaseDirectory, "web");
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    static readonly ConcurrentDictionary<string, Lazy<Task<Outcome[]>>> Runs = new();
    static readonly Lazy<Task<IBrowser>> Browser = new(Launch);
    // ページを開きすぎると時間を見る試験が遅れて落ちるので、同時に動かすファイルは CPU の数まで
    static readonly SemaphoreSlim Slots = new(Environment.ProcessorCount);

    static async Task<IBrowser> Launch()
    {
        var pw = await Playwright.CreateAsync();
        // 手元で Playwright の Chromium を入れずに試すなら MADO_BROWSER_CHANNEL=msedge などで入っているブラウザを使う
        return await pw.Chromium.LaunchAsync(new() { Channel = Environment.GetEnvironmentVariable("MADO_BROWSER_CHANNEL") });
    }

    static IEnumerable<string> Files() =>
        Directory.EnumerateFiles(Root, "*.test.js", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

    /// <summary>試験の一覧。読み込めないファイルは、それ自体を落ちる試験 1 つにする(試験が黙って消えないように)</summary>
    public static async Task<List<WebCase>> Collect()
    {
        var files = Files().ToList();
        if (files.Count == 0) throw new InvalidOperationException($"{Root} に *.test.js が無い(ビルドで web/ を書き出していない)");
        var all = await Task.WhenAll(files.Select(async file =>
        {
            try
            {
                var names = await InPage(file, "t.collect()");
                return JsonSerializer.Deserialize<string[]>(names, Json)!.Select((n, i) => new WebCase(file, i, n)).ToList();
            }
            catch (Exception e)
            {
                Runs[file] = new(Task.FromResult(new[] { new Outcome("(読み込み)", $"{file} を読み込めない: {e.Message}", 0) }));
                return [new WebCase(file, 0, "(読み込み)")];
            }
        }));
        return all.SelectMany(x => x).ToList();
    }

    public static async Task<(string Name, string? Error)> Result(WebCase c)
    {
        var results = await Runs.GetOrAdd(c.File, f => new(async () =>
            JsonSerializer.Deserialize<Outcome[]>(await InPage(f, "await t.run()"), Json)!)).Value;
        if (c.Index >= results.Length || results[c.Index].Name != c.Name)
            return (c.Name, $"見つけたときと動かしたときで試験の並びが違う({c.Index}: {c.Name})");
        return (c.Name, results[c.Index].Error);
    }

    /// <summary>新しいページで web/testing.js と試験のファイルを読み、expr(t は testing.js)を JSON にして返す</summary>
    static async Task<string> InPage(string file, string expr)
    {
        var browser = await Browser.Value;
        await Slots.WaitAsync();
        try
        {
            // ファイルごとに別のコンテキスト(IndexedDB などを持ち越さない)
            await using var context = await browser.NewContextAsync();
            await context.RouteAsync($"{Origin}/**", Serve);
            var page = await context.NewPageAsync();
            await page.GotoAsync($"{Origin}/");
            return await page.EvaluateAsync<string>(
                $"async file => {{ const t = await import('/testing.js'); await import('/' + file); return JSON.stringify({expr}); }}", file);
        }
        finally
        {
            Slots.Release();
        }
    }

    static async Task Serve(IRoute route)
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        if (path == "/")
        {
            await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = "<!doctype html><meta charset=utf-8><title>mado web tests</title>" });
            return;
        }
        var full = Path.GetFullPath(Path.Combine(Root, Uri.UnescapeDataString(path).TrimStart('/')));
        if (!full.StartsWith(Root, StringComparison.Ordinal) || !File.Exists(full))
        {
            await route.FulfillAsync(new() { Status = 404, Body = "not found" });
            return;
        }
        await route.FulfillAsync(new() { ContentType = "text/javascript; charset=utf-8", BodyBytes = await File.ReadAllBytesAsync(full) });
    }
}
