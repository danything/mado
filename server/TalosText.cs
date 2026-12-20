using System.Globalization;
using Mado.Slices;

namespace Mado;

/// <summary>Talos のダッシュボードの文と数の書き方、並べ方(文は mado が書いて /ws/talos で送る。Slices/Pages.cs の DashStat.Of)</summary>
internal static class TalosText
{
    /// <summary>talosconfig の期限がこの日数を切ったら、バーで知らせる</summary>
    public const int ExpiryWarnDays = 14;

    /// <summary>talosconfig の期限の知らせ。まだ先か、読めなければ null</summary>
    public static TalosNote? Expiry(DateTimeOffset? notAfter, DateTimeOffset now)
    {
        if (notAfter is not { } until) return null;
        if (until <= now) return new("Talos の証明書の期限が切れています。talosconfig を作り直してください", "error");
        var days = (int)Math.Floor((until - now).TotalDays);
        return days < ExpiryWarnDays ? new($"Talos の証明書はあと {days} 日で切れます。talosconfig を作り直してください", "warn") : null;
    }

    /// <summary>mado がダッシュボードを始められなかった理由(短い英語)を、次にすることが分かる文にする</summary>
    public static string Closed(string reason) => reason switch
    {
        "token rejected" => "この先ではダッシュボードを使えません。mado.json の先の type が talos か確かめてください",
        "talosconfig unreadable" => "talosconfig を開けません。mado.json の talos の先の talosconfig の場所と中身を確かめてください",
        "key not supported" => "この talosconfig の鍵の形(Ed25519)は Windows の mado では使えません。Linux のコンテナの mado で開いてください",
        "busy" => "開いているダッシュボードが多すぎます。ほかを閉じてから開いてください",
        _ => Failure(reason),
    };

    /// <summary>Talos API を読めなかった理由を文にする(ダッシュボードと電源の操作で共通)</summary>
    public static string Failure(string reason, string? detail = null)
    {
        var more = detail is null ? "" : $"({detail})";
        return reason switch
        {
            "unreachable" => $"Talos のノードに届きません{more}。止まっているか、起動の途中かもしれません",
            "tls failed" => $"Talos の証明書を確かめられません{more}。talosconfig と node のアドレスを確かめてください",
            "permission denied" => "鍵に権限がありません(os:operator が要ります)。talosconfig を作り直してください",
            "unauthenticated" => "Talos が鍵を受け付けません。証明書の期限が切れていないか確かめ、talosconfig を作り直してください",
            "timeout" => "Talos が返事をしません。時間をおいて開き直してください",
            "api error" => $"Talos API が失敗を返しました{more}",
            _ => detail is null ? reason : $"{reason}: {detail}",
        };
    }

    /// <summary>電源の操作の結果をバーに出す文</summary>
    public static string Power(TalosPower action, TalosPowerResult r)
    {
        var label = action == TalosPower.Shutdown ? "シャットダウン" : "再起動";
        if (r.Ok) return $"{label}を受け付けました。Talos が止める準備をしています";
        var why = r.Reason switch
        {
            "busy" => "ほかの電源の操作が動いています。終わってから押してください",
            "timeout" => "Talos が 60 秒たっても返りません",
            "api error" when r.Detail is not null => r.Detail,
            _ => Closed(r.Reason ?? ""),
        };
        return $"{label}できませんでした: {why}";
    }

    /// <summary>バイトを GiB / MiB で(1 桁の小数)</summary>
    public static string Bytes(ulong n) => n >= 1UL << 30
        ? $"{(n / (double)(1UL << 30)).ToString("F1", CultureInfo.InvariantCulture)} GiB"
        : $"{(n / (double)(1UL << 20)).ToString("F0", CultureInfo.InvariantCulture)} MiB";

    /// <summary>稼働時間。日があれば日と時間、なければ時間と分</summary>
    public static string Uptime(long seconds)
    {
        var s = Math.Max(0, seconds);
        var (d, h, m) = (s / 86_400, s % 86_400 / 3600, s % 3600 / 60);
        return d > 0 ? $"{d} 日 {h} 時間" : h > 0 ? $"{h} 時間 {m} 分" : $"{m} 分";
    }

    /// <summary>割合(%)。無ければ「—」</summary>
    public static string Percent(double? v) => v is { } x ? $"{x.ToString("F1", CultureInfo.InvariantCulture)}%" : "—";

    /// <summary>サービスが困っているか。健康の確かめに落ちたか、止まるはずでないのに Failed</summary>
    public static bool Trouble(TalosServiceJson s) => s.Health == "fail" || s.State == "Failed";

    /// <summary>サービスは困っているものを上に、あとは名前の順</summary>
    public static IEnumerable<TalosServiceJson> Rank(IEnumerable<TalosServiceJson> services) =>
        services.OrderByDescending(Trouble).ThenBy(s => s.Id, StringComparer.Ordinal);
}
