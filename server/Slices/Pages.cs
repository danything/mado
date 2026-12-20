namespace Mado.Slices;

/// <summary>枠(Layout.cshtml)。Script はこのページのモジュール(書き出した web/ の中の道。pages/rdp.js など)</summary>
public sealed record LayoutModel(string Title, string Script);

/// <summary>一覧の 1 行。Kind は種類の控えた字</summary>
public sealed record TargetLink(string Name, string Href, string Kind, bool Current);

/// <summary>
/// つなぐ前の画面(/ と、RDP・AMT の先の /rdp/&lt;名前&gt;・/amt/&lt;名前&gt;)。Type と Name は選んでいる先で、/ では無い。
/// Logins は保存を残してよい先(一覧に無い先の保存は画面が消す。saved-login.ts)の JSON
/// </summary>
public sealed record HomePage(string User, string Version, TargetLink[] Targets, string? Type, string? Name, bool Agent,
    string Ws, string? Wt, string? Stun, string Logins);

/// <summary>Talos のダッシュボード(/talos/&lt;名前&gt;)。中身は /ws/talos で mado が書いて送る(TalosStat.cshtml)</summary>
public sealed record TalosPage(string Name, string Ws, TalosNote? Note);

/// <summary>
/// ダッシュボードの中身(DashStat.cshtml)。State は live・stale(読めない間。最後に読めた値を薄く残す)・loading。
/// CpuFrom と MemFrom は前に送った割合で、メーターの線はそこから今の値へ CSS で動く
/// </summary>
public sealed record DashStatView(TalosStat? Stat, string State, double? CpuFrom = null, double? MemFrom = null)
{
    public double? Cpu => Stat?.Cpu?.Usage;
    public double? Mem => Stat?.Memory is { Total: > 0 } m ? (double)m.Used / m.Total * 100 : null;

    /// <summary>メーターの線の長さ(0〜1)。style.css の .meter .fill が --from から --to へ transform で動かす</summary>
    public string Fill(double? now, double? from) => FormattableString.Invariant($"--from: {Scale(from):0.###}; --to: {Scale(now):0.###}");

    static double Scale(double? percent) => Math.Clamp(percent ?? 0, 0, 100) / 100;
}

/// <summary>ログの行(DashLog.cshtml)。Source は kernel か machined</summary>
public sealed record DashLogView(string Source, IReadOnlyList<string> Lines, bool Reset);

/// <summary>バーの状態の文。Kind は error・ok・warn(頭のアイコン。style.css の .note)</summary>
public sealed record TalosNote(string Text, string? Kind = null);
