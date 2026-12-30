using System.Globalization;

namespace Mado.Slices;

/// <summary>枠(Layout.cshtml)。Script はこのページのモジュール(書き出した web/ の中の道。pages/rdp.js など)</summary>
public sealed record LayoutModel(string Title, string Script);

/// <summary>一覧の 1 行。Kind は種類の控えた字。Wake は Wake-on-LAN で起こせるとき(設定に mac がある)</summary>
public sealed record TargetLink(string Name, string Href, string Kind, bool Current, bool Wake = false);

/// <summary>
/// つなぐ前の画面(/ と、RDP・AMT の先の /rdp/&lt;名前&gt;・/amt/&lt;名前&gt;)。Type と Name は選んでいる先で、/ では無い。
/// Logins は保存を残してよい先(一覧に無い先の保存は画面が消す。saved-login.ts)の JSON。
/// Inside は AMT の先を中からの道(エージェント経由。SOL・IDE-R は無い)で扱うとき(docs/amt-local.md)
/// </summary>
public sealed record HomePage(string User, string Version, TargetLink[] Targets, string? Type, string? Name, bool Agent,
    string Ws, string? Wt, string? Stun, string Logins, bool Inside = false);

/// <summary>Talos のダッシュボード(/talos/&lt;名前&gt;)。中身の値は /ws/talos で mado が送る(DashMessage)</summary>
public sealed record TalosPage(string Name, string Ws, TalosNote? Note);

/// <summary>/ws/talos で送る 1 つ(どれか 1 つが入る)。値だけで、画面は Talos.cshtml の data-text・data-set・&lt;template&gt; に入れる(pages/talos.ts)</summary>
public sealed record DashMessage(TalosNote? Note = null, DashStat? Stat = null, DashLog? Log = null);

/// <summary>
/// ダッシュボードの中身。文は mado が書く(TalosText)。State は live・stale(読めない間。最後に読めた値を薄く残す)・loading。
/// CpuFill と MemFill はメーターの線の長さ(0〜1)。画面は前の長さからそこへ CSS で動かす
/// </summary>
public sealed record DashStat(string State, string Host, string Version, string Uptime,
    string Cpu, string CpuSub, double CpuFill, string Mem, string MemSub, double MemFill,
    string Load, string Procs, string Errors, DashService[] Services, DashTop[] Top)
{
    /// <summary>読んだ値から書く。s が無ければ(読む前)空と「—」</summary>
    public static DashStat Of(TalosStat? s, string state)
    {
        var cpu = s?.Cpu;
        var mem = s?.Memory;
        return new(state,
            s is null ? "" : s.Hostname ?? "—",
            s?.Version is { } v ? $"Talos {v}" : "",
            s?.Boot is { } boot ? $"稼働 {TalosText.Uptime(s.Now - boot)}" : "",
            TalosText.Percent(cpu?.Usage),
            cpu is null ? "" : $"{cpu.Cores} コア・ユーザー {TalosText.Percent(cpu.User)}・システム {TalosText.Percent(cpu.System)}・I/O 待ち {TalosText.Percent(cpu.Iowait)}",
            Scale(cpu?.Usage),
            mem is null ? "—" : $"{TalosText.Bytes(mem.Used)} / {TalosText.Bytes(mem.Total)}",
            mem is null ? "" : $"空き {TalosText.Bytes(mem.Available)}・キャッシュ {TalosText.Bytes(mem.Cached)}",
            Scale(mem is { Total: > 0 } ? (double)mem.Used / mem.Total * 100 : null),
            s is null ? "" : s.Load is { } load ? string.Join("  ", load.Select(x => x.ToString("F2", CultureInfo.InvariantCulture))) : "—",
            s is null ? "" : s.Procs is { } p ? $"{p.Total?.ToString(CultureInfo.InvariantCulture) ?? "—"}(実行中 {p.Running})" : "—",
            s?.Errors is { Length: > 0 } errors ? $"読めなかったもの: {string.Join("、", errors)}" : "",
            [.. TalosText.Rank(s?.Services ?? []).Select(sv => new DashService(sv.Id, sv.State, sv.Message ?? "", TalosText.Trouble(sv) ? "trouble" : sv.Health))],
            [.. (s?.Top ?? []).Select(t => new DashTop(t.Name, t.Pid.ToString(CultureInfo.InvariantCulture), TalosText.Percent(t.Cpu), TalosText.Bytes(t.Rss)))]);
    }

    static double Scale(double? percent) => Math.Round(Math.Clamp(percent ?? 0, 0, 100) / 100, 3);
}

/// <summary>サービスの 1 行。Health は ok・trouble などで、頭の点の色(style.css)</summary>
public sealed record DashService(string Id, string State, string Message, string Health);

/// <summary>プロセスの 1 行(CPU の多い順)</summary>
public sealed record DashTop(string Name, string Pid, string Cpu, string Mem);

/// <summary>ログの行。Source は kernel か machined。Reset はつなぎ直したので前の行を消させる</summary>
public sealed record DashLog(string Source, string[] Lines, bool Reset);

/// <summary>バーの状態の文。Kind は error・ok・warn(頭のアイコン。style.css の .note)</summary>
public sealed record TalosNote(string Text, string? Kind = null);
