namespace Mado;

/// <summary>
/// 画面(HTML)と JSON を圧縮して返す。家の中と VPN からは Cloudflare を通らないので、ここでする。
/// /assets/ はビルドで縮めてあるもの(WebAssets.cs)、中継(/ws・/wt)は HTTP の応答ではないので、どちらも触らない
/// </summary>
internal static class Compression
{
    public static void Add(IServiceCollection services) => services.AddResponseCompression(o => o.EnableForHttps = true);

    /// <summary>よそのサイトから始まった要求には圧縮しない(BREACH)</summary>
    public static void Use(IApplicationBuilder app) =>
        app.UseWhen(ctx => ctx.Request.Headers["Sec-Fetch-Site"].ToString() is not ("cross-site" or "same-site"), b => b.UseResponseCompression());
}
