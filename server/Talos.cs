using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Mado.Slices;
using RazorSlices;

namespace Mado;

/// <summary>
/// Talos のダッシュボードの先の設定(mado.json の type が talos の先)。
/// Talosconfig は talosconfig の場所(os:operator の役割のもの。設定は変えられない)。Windows では DPAPI で保護したもの、Linux では平文のファイル
/// </summary>
internal sealed partial record TalosOptions(string Talosconfig, string Node, IReadOnlyList<string> Endpoints)
{
    /// <summary>node と endpoints に書けるもの。IPv4 / IPv6 のアドレスかホスト名で、- で始まらない</summary>
    public static bool IsHost(string s) => HostRe().IsMatch(s);

    [GeneratedRegex(@"^(?:[A-Za-z0-9][A-Za-z0-9.\-]*|[0-9A-Fa-f:.]*:[0-9A-Fa-f:.]*)$")]
    private static partial Regex HostRe();
}

/// <summary>Talos につなげなかった。Reason は WebSocket を閉じる理由や API の返事に使う短い英語(画面が日本語にする)</summary>
internal sealed class TalosException(string reason, string? detail = null) : Exception(detail is null ? reason : $"{reason} ({detail})")
{
    public string Reason { get; } = reason;
    public string? Detail { get; } = detail;
}

/// <summary>
/// talosconfig を開く。Windows では DPAPI で保護したもので、鍵は LocalMachine の範囲で保護してあり、
/// ファイルの ACL(SYSTEM と Administrators だけ)で読める人を絞る。ほか(Linux のコンテナ)では平文のファイル(Kubernetes の Secret を読み取りだけで置いたもの)。
/// どちらも mado は中身をディスクに書かない(Windows では SChannel のために、鍵だけ Windows のキーコンテナに置き、閉じるときに消す。TalosTls.cs の ManagedTls)
/// </summary>
internal static partial class TalosSecret
{
    /// <summary>talosconfig の中身。Windows では DPAPI を外したもの</summary>
    public static byte[] Read(string path)
    {
        if (!OperatingSystem.IsWindows()) return File.ReadAllBytes(path);
        var blob = File.ReadAllBytes(path);
        try { return Dpapi.Unprotect(blob); }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    /// <summary>
    /// 使う context(先頭の `context:`)の段 [Start, End)。段は contexts: の下だけで探し(ca や crt のような名前の context でも、ほかの項目に当たらない)、
    /// その段より字下げの浅い行で終わる(次の context の項目を拾わない)。その名前の段が見つからなければ全体(最初の段の項目を読む)
    /// </summary>
    static (int Start, int End) Section(ReadOnlySpan<char> text)
    {
        string? current = null;
        foreach (var m in CurrentRe().EnumerateMatches(text))
        {
            // context: <名前>(引用符があれば外す)。名前は秘密でない
            current = text.Slice(m.Index, m.Length)["context:".Length..].Trim().Trim("\"'").ToString();
            break;
        }
        var contexts = -1;
        foreach (var m in ContextsRe().EnumerateMatches(text))
        {
            contexts = m.Index + m.Length;
            break;
        }
        if (current is null || contexts < 0) return (0, text.Length);
        foreach (var m in new Regex($@"(?m)^[ \t]+{Regex.Escape(current)}:[ \t]*\r?$").EnumerateMatches(text, contexts))
        {
            var header = text.Slice(m.Index, m.Length);
            var indent = header.Length - header.TrimStart(" \t").Length;
            var start = m.Index + m.Length;
            for (var pos = start; pos < text.Length;)
            {
                var nl = text[pos..].IndexOf('\n');
                var end = nl < 0 ? text.Length : pos + nl;
                var line = text[pos..end].TrimEnd('\r');
                if (!line.IsWhiteSpace() && line.Length - line.TrimStart(" \t").Length <= indent) return (start, pos);
                pos = end + 1;
            }
            return (start, text.Length);
        }
        return (0, text.Length);
    }

    /// <summary>段の中の項目(ca・crt・key。値は PEM の base64)を外した PEM のバイト。無ければ null。文字列にはしない(key のため)</summary>
    static byte[]? Item(ReadOnlySpan<char> section, string name)
    {
        foreach (var m in new Regex($@"(?m)^[ \t]*{name}:[ \t]*[""']?[A-Za-z0-9+/=]+[""']?[ \t]*\r?$").EnumerateMatches(section))
        {
            var value = section.Slice(m.Index, m.Length).TrimStart(" \t")[(name.Length + 1)..].Trim(" \t\r\"'");
            var buf = new byte[value.Length / 4 * 3 + 3];
            try
            {
                if (!Convert.TryFromBase64Chars(value, buf, out var n)) return null;
                return buf[..n];
            }
            finally { CryptographicOperations.ZeroMemory(buf); }
        }
        return null;
    }

    /// <summary>talosconfig を文字にして渡し、終わったら 0 で消す(文字列にしない)</summary>
    static T WithText<T>(ReadOnlySpan<byte> talosconfig, Func<char[], int, T> use)
    {
        var chars = new char[Encoding.UTF8.GetCharCount(talosconfig)];
        try { return use(chars, Encoding.UTF8.GetChars(talosconfig, chars)); }
        finally { Array.Clear(chars); }
    }

    /// <summary>
    /// talosconfig のクライアント証明書の期限。使う context の crt を読み、その名前の段が見つからなければ最初の crt。
    /// talosctl config new が書くのは context が 1 つの形。読めなければ null
    /// </summary>
    public static DateTimeOffset? NotAfter(ReadOnlySpan<byte> talosconfig) => WithText<DateTimeOffset?>(talosconfig, (chars, n) =>
    {
        var text = chars.AsSpan(0, n);
        var (start, end) = Section(text);
        if (Item(text[start..end], "crt") is not { } bytes) return null;
        var pem = Encoding.ASCII.GetString(bytes);
        try
        {
            var found = PemEncoding.Find(pem);
            if (pem[found.Label] != "CERTIFICATE") return null;
            using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(pem[found.Base64Data]));
            return new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException) { return null; }
    });

    /// <summary>Talos API につなぐ鍵(使う context の ca・crt・key)。そろっていなければ TalosException("talosconfig unreadable")</summary>
    public static TalosCredentials Credentials(ReadOnlySpan<byte> talosconfig) => WithText(talosconfig, (chars, n) =>
    {
        var text = chars.AsSpan(0, n);
        var (start, end) = Section(text);
        var section = text[start..end];
        var ca = Item(section, "ca");
        var crt = Item(section, "crt");
        var key = Item(section, "key");
        var keyChars = key is null ? null : new char[key.Length];
        try
        {
            if (ca is null || crt is null || key is null)
                throw new TalosException("talosconfig unreadable",
                    string.Join('・', new[] { ("ca", ca), ("crt", crt), ("key", key) }.Where(x => x.Item2 is null).Select(x => x.Item1)) + " が読めない");
            Encoding.ASCII.GetChars(key, keyChars);
            try { return new TalosCredentials(Encoding.ASCII.GetString(ca), Encoding.ASCII.GetString(crt), keyChars); }
            catch (Exception e) when (e is ArgumentException or FormatException) { throw new TalosException("talosconfig unreadable", "key が PEM でない"); }
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (keyChars is not null) Array.Clear(keyChars);
        }
    });

    // ファイルが変わったとき(鍵を作り直したとき)だけ読み直す
    static readonly Lock Gate = new();
    static readonly Dictionary<string, (DateTime Written, DateTimeOffset? NotAfter)> Cache = [];

    /// <summary>画面に出す期限。ファイルの更新時刻が同じあいだは覚えておく。開けなければ null</summary>
    public static DateTimeOffset? NotAfterOf(string path)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        lock (Gate)
            if (Cache.TryGetValue(path, out var c) && c.Written == written) return c.NotAfter;
        DateTimeOffset? notAfter = null;
        try
        {
            var plain = Read(path);
            try { notAfter = NotAfter(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { }
        lock (Gate) Cache[path] = (written, notAfter);
        return notAfter;
    }

    /// <summary>
    /// 本物の Talos API のクライアント。開くたびに talosconfig を読む(作り直しても mado の再起動は要らない)。
    /// 鍵は TLS の道具(OpenSSL の SSL_CTX か X509Certificate2)にだけ残し、読んだ中身は 0 で消す
    /// </summary>
    public static ITalosMachine Open(TalosOptions o)
    {
        byte[] plain;
        try { plain = Read(o.Talosconfig); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new TalosException("talosconfig unreadable", $"{o.Talosconfig}: {e.Message}");
        }
        try
        {
            using var cred = Credentials(plain);
            return TalosClient.Open(o, cred);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    [GeneratedRegex(@"(?m)^context:\s*[""']?([^\s""']+)[""']?\s*$")]
    private static partial Regex CurrentRe();

    [GeneratedRegex(@"(?m)^contexts:\s*$")]
    private static partial Regex ContextsRe();
}

/// <summary>Talos API を開く。試験では偽物を返す。開けなければ TalosException</summary>
internal delegate ITalosMachine TalosOpener(TalosOptions talos);

/// <summary>失敗を短い英語の理由(画面が日本語にする)と、ログと画面に添える詳しい文にする</summary>
internal static class TalosFailure
{
    public static (string Reason, string? Detail) Of(Exception e)
    {
        switch (e)
        {
            case TalosException t: return (t.Reason, t.Detail);
            case TalosApiException { Code: TalosApiException.PermissionDenied } a: return ("permission denied", a.Message);
            case TalosApiException { Code: TalosApiException.Unauthenticated } a: return ("unauthenticated", a.Message);
            case TalosApiException { Code: TalosApiException.Unavailable } a: return ("unreachable", a.Message);
            case TalosApiException a: return ("api error", a.Message);
            case OperationCanceledException or TimeoutException: return ("timeout", null);
        }
        // HttpClient は接続の失敗を HttpRequestException で包む。中の一番具体的なものを見る
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is TalosTlsException tls) return ("tls failed", tls.Message);
            if (inner is TalosException t) return (t.Reason, t.Detail);
            if (inner is SocketException s) return ("unreachable", s.Message);
        }
        return e is HttpRequestException or IOException ? ("unreachable", e.Message) : ("api error", e.Message);
    }
}

/// <summary>
/// Talos のダッシュボードの中身を作る。2 秒ごとに Talos API(Version・Hostname・Memory・SystemStat・LoadAvg・Processes・ServiceList)を読み、
/// CPU とプロセスの CPU は前の回との差から割合にする(talosctl dashboard の Summary と Monitor にあたる)
/// </summary>
internal sealed class TalosDashboard(Func<DateTimeOffset>? clock = null)
{
    /// <summary>プロセスの上位の数</summary>
    public const int TopProcesses = 10;
    readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    TalosCpu? _cpu;
    Dictionary<int, double> _procCpu = [];
    DateTimeOffset _procAt;

    /// <summary>1 回分を読む。全部失敗したら TalosError(つながらない・鍵が通らないなど)、一部だけなら errors に書いた TalosStat</summary>
    public async Task<object> Poll(ITalosMachine m, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(10));
        var t = wait.Token;
        var version = m.Version(t);
        var hostname = m.Hostname(t);
        var memory = m.Memory(t);
        var stat = m.SystemStat(t);
        var load = m.LoadAvg(t);
        var procs = m.Processes(t);
        var services = m.ServiceList(t);
        Task[] all = [version, hostname, memory, stat, load, procs, services];
        try { await Task.WhenAll(all); }
        catch when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        if (all.All(x => !x.IsCompletedSuccessfully))
        {
            var (reason, detail) = TalosFailure.Of(all.Select(x => x.Exception?.InnerException).FirstOrDefault(x => x is not null) ?? new TimeoutException());
            // つながらなかったら、次に読めたときの差は前の回からにしない
            _cpu = null;
            _procCpu = [];
            return new TalosError(reason, detail);
        }
        var now = _now();
        var errors = all.Select((x, i) => x.IsCompletedSuccessfully ? null : $"{Names[i]}: {TalosFailure.Of(x.Exception?.InnerException ?? new TimeoutException()).Reason}")
            .OfType<string>().ToArray();

        TalosCpuJson? cpu = null;
        TalosProcsJson? procCount = null;
        long? boot = null;
        if (stat.IsCompletedSuccessfully)
        {
            var s = stat.Result;
            boot = s.BootTime == 0 ? null : (long)s.BootTime;
            if (s.CpuTotal is { } c)
            {
                if (_cpu is { } p && c.Total - p.Total is var total and > 0)
                    cpu = new TalosCpuJson(
                        Percent(c.Busy - p.Busy, total), Percent(c.User + c.Nice - p.User - p.Nice, total),
                        Percent(c.System + c.Irq + c.SoftIrq - p.System - p.Irq - p.SoftIrq, total), Percent(c.Iowait - p.Iowait, total), s.Cores);
                else cpu = new TalosCpuJson(null, null, null, null, s.Cores);
                _cpu = c;
            }
            procCount = new TalosProcsJson(procs.IsCompletedSuccessfully ? procs.Result.Count : null, s.ProcsRunning, s.ProcsBlocked);
        }

        TalosTopJson[]? top = null;
        if (procs.IsCompletedSuccessfully)
        {
            var list = procs.Result;
            var seconds = (now - _procAt).TotalSeconds;
            var prev = _procCpu;
            top = [.. list
                .Select(p => new TalosTopJson(p.Pid, p.Command.Length > 0 ? p.Command : Path.GetFileName(p.Executable),
                    prev.TryGetValue(p.Pid, out var before) && seconds > 0 ? Math.Round(Math.Max(0, p.CpuTime - before) / seconds * 100, 1) : null,
                    p.Rss, p.Threads, p.State))
                .OrderByDescending(p => p.Cpu ?? -1).ThenByDescending(p => p.Rss).ThenBy(p => p.Pid)
                .Take(TopProcesses)];
            _procCpu = list.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().CpuTime);
            _procAt = now;
        }

        return new TalosStat(
            hostname.IsCompletedSuccessfully ? hostname.Result : null,
            version.IsCompletedSuccessfully ? version.Result.Tag : null,
            boot, now.ToUnixTimeSeconds(), cpu,
            memory.IsCompletedSuccessfully && memory.Result is { Total: > 0 } mem
                ? new TalosMemoryJson(mem.Total, mem.Total - Math.Min(mem.Total, mem.Available), mem.Available, mem.Cached, mem.Buffers)
                : null,
            load.IsCompletedSuccessfully ? [Math.Round(load.Result.Load1, 2), Math.Round(load.Result.Load5, 2), Math.Round(load.Result.Load15, 2)] : null,
            procCount, top,
            services.IsCompletedSuccessfully
                ? [.. services.Result.Select(s => new TalosServiceJson(s.Id, s.State,
                    s.HealthUnknown ? "unknown" : s.Healthy ? "ok" : "fail", s.HealthMessage.Length > 0 ? s.HealthMessage : null))]
                : null,
            errors.Length > 0 ? errors : null);
    }

    static readonly string[] Names = ["version", "hostname", "memory", "systemstat", "loadavg", "processes", "servicelist"];

    static double Percent(double part, double total) => Math.Round(Math.Clamp(part / total * 100, 0, 100), 1);
}

/// <summary>ログを行にする。塊が行の途中で切れていたら、残りは次の塊とつなぐ(1 行は 8 KiB まで)。whole は塊が行で終わる(Dmesg は 1 行ずつ、改行なしで来る)</summary>
internal sealed class TalosLines
{
    const int MaxLine = 8 * 1024;
    readonly StringBuilder _carry = new();
    // 塊の境目で切れた UTF-8 の文字を次の塊とつなぐ
    readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();

    public string[] Push(byte[] chunk, bool whole = false)
    {
        var chars = new char[_utf8.GetCharCount(chunk, flush: whole)];
        _carry.Append(chars, 0, _utf8.GetChars(chunk, chars, flush: whole));
        if (whole && (_carry.Length == 0 || _carry[^1] != '\n')) _carry.Append('\n');
        var text = _carry.ToString();
        var last = text.LastIndexOf('\n');
        string done;
        if (last < 0)
        {
            if (text.Length < MaxLine) return [];
            done = text;
            _carry.Clear();
        }
        else
        {
            done = text[..last];
            _carry.Clear().Append(text, last + 1, text.Length - last - 1);
        }
        return [.. done.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).Select(l => l.Length > MaxLine ? l[..MaxLine] : l)];
    }
}

/// <summary>
/// Talos のダッシュボードの中継。ブラウザは WebSocket(/ws/talos)で来る。
///
/// 1. 最初にテキストで {"token": "..."} を送る。token は /api/token の使い捨てのもの。
///    トークンの中の先が Talos の先(mado.json の type が talos)のときだけ続ける
/// 2. mado が Talos API(mTLS、talosconfig の鍵)を読み、画面の HTML(Slices/Dash*.cshtml)をテキストで流す。
///    画面は同じ id の要素と差し替えるだけ(pages/talos.ts)。ブラウザからは何も足せない(読むだけ)
///    - #talos-stat: 2 秒ごとの中身。読めない間(ノードが止まっているなど)は最後の中身を薄くして送り、5 秒ごとに読み直す
///    - #talos-log-kernel・#talos-log-machined: ログの行(足す。data-reset はつなぎ直したので前の行を消す)
///    - #talos-status: バーの状態の文。読めなくなったとき・理由が変わったとき・戻ったとき(期限の知らせ)だけ
/// 3. 閉じるのはブラウザ。mado が閉じるのは始められないとき(理由の文を送ってから。WebSocket の理由は短い英語)
/// </summary>
internal static class TalosRelay
{
    public const string Path = "/ws/talos";
    /// <summary>同時に開くダッシュボードの数。ログインしている人でも、Talos API への接続をいくらでも増やさせない</summary>
    public const int MaxSessions = 4;
    const int MaxMessage = 4 * 1024;
    static int _active;
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(2), Retry = TimeSpan.FromSeconds(5);
    /// <summary>ログを送るまで溜める時間(Dmesg は最初に何千行も 1 行ずつ届く)</summary>
    static readonly TimeSpan LogFlush = TimeSpan.FromMilliseconds(100);
    /// <summary>machined のログを、つないだときに遡る行数</summary>
    const int TailLines = 200;
    /// <summary>画面に残すログの行数(ログごと)。1 度に送るのもここまで</summary>
    public const int LogLines = 500;

    public static async Task Serve(string user, WebSocket ws, Func<string?, Target?> authorize, TalosOpener open,
        Action<string> log, Action<int> sessions, CancellationToken ct)
    {
        sessions(+1);
        log($"talos open: {user}");
        try
        {
            await Run(ws, authorize, open, m => log($"{user}: {m}"), ct);
        }
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e)
        {
            log($"{user}: talos relay error: {e.Message}");
        }
        finally
        {
            sessions(-1);
            log($"talos close: {user}");
        }
    }

    public static async Task Run(WebSocket ws, Func<string?, Target?> authorize, TalosOpener open, Action<string> log,
        CancellationToken ct, TimeSpan? helloTimeout = null, TimeSpan? interval = null)
    {
        var buf = new byte[MaxMessage];
        TalosHello? hello;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wait.CancelAfter(helloTimeout ?? Relay.RequestTimeout);
            (WebSocketMessageType Type, int Count)? first;
            try { first = await Receive(ws, buf, wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 受信を取り消した WebSocket は閉じる手順を踏めないので、理由は送れない
                log("talos relay failed: hello timeout");
                ws.Abort();
                return;
            }
            if (first is not { } m) return;
            if (m.Type != WebSocketMessageType.Text || m.Count < 0)
            {
                await Fail(ws, m.Count < 0 ? "message too large" : "hello must be text", log);
                return;
            }
            try { hello = JsonSerializer.Deserialize(buf.AsSpan(0, m.Count), ApiJson.Default.TalosHello); }
            catch (JsonException) { hello = null; }
        }
        if (hello is null)
        {
            await Fail(ws, "bad hello", log);
            return;
        }
        if (authorize(hello.Token) is not { Kind: TargetKind.Talos, Talos: { } talos } target)
        {
            await Fail(ws, "token rejected", log);
            return;
        }
        if (Interlocked.Increment(ref _active) > MaxSessions)
        {
            Interlocked.Decrement(ref _active);
            await Fail(ws, "busy", log);
            return;
        }
        try
        {
            ITalosMachine machine;
            try { machine = open(talos); }
            catch (TalosException e)
            {
                await Fail(ws, e.Reason, log, e.Message);
                return;
            }
            log($"talos dashboard {target.Name} (node {talos.Node})");
            using (machine)
                await Pump(ws, machine, buf, interval ?? Interval, () => TalosText.Expiry(TalosSecret.NotAfterOf(talos.Talosconfig), DateTimeOffset.UtcNow), log, ct);
            log($"talos dashboard {target.Name}: closed");
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    /// <summary>読んだものを流す。ブラウザが閉じたら(か、大きすぎるメッセージ)全部止める</summary>
    static async Task Pump(WebSocket ws, ITalosMachine machine, byte[] buf, TimeSpan interval, Func<TalosNote?> expiry, Action<string> log, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        // 送るのは 1 本のタスクだけ(WebSocket は同時に送れない)。遅いブラウザには作る側が待つ
        var outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { SingleReader = true });
        async Task Send(RazorSlice part) => await outbox.Writer.WriteAsync(await Markup.Render(part), token);
        var sender = Task.Run(async () =>
        {
            await foreach (var html in outbox.Reader.ReadAllAsync(token))
                await ws.SendAsync(Encoding.UTF8.GetBytes(html), WebSocketMessageType.Text, true, token);
        }, CancellationToken.None);
        var poll = Task.Run(async () =>
        {
            var dash = new TalosDashboard();
            TalosStat? last = null;
            double? cpu = null, mem = null;
            // live になったか(バーの文を期限の知らせに戻す)、読めない理由の文(同じ文を 5 秒ごとに送り直さない)
            var live = false;
            string? error = null;
            while (true)
            {
                var r = await dash.Poll(machine, token);
                if (r is TalosError e)
                {
                    var text = TalosText.Failure(e.Reason, e.Detail);
                    if (text != error)
                    {
                        log($"talos: {e.Reason}{(e.Detail is null ? "" : $" ({e.Detail})")}");
                        await Send(DashNote.Create(new TalosNote(text, "error")));
                    }
                    // 最後に読めた値を薄く残す(メーターは動かさない)
                    if (live || error is null) await Send(DashStat.Create(new DashStatView(last, "stale", cpu, mem)));
                    (live, error) = (false, text);
                    await Task.Delay(Retry, token);
                    continue;
                }
                var stat = (TalosStat)r;
                if (!live) await Send(DashNote.Create(expiry() ?? new TalosNote("")));
                var view = new DashStatView(stat, "live", cpu, mem);
                await Send(DashStat.Create(view));
                (last, cpu, mem, live, error) = (stat, view.Cpu, view.Mem, true, null);
                await Task.Delay(interval, token);
            }
        }, CancellationToken.None);
        var kernel = Task.Run(() => Logs("kernel", machine.Dmesg, whole: true, Send, token), CancellationToken.None);
        var machined = Task.Run(() => Logs("machined", t => machine.ServiceLogs("machined", TailLines, t), whole: false, Send, token), CancellationToken.None);
        var up = Task.Run(async () =>
        {
            // ブラウザからは閉じるほかに送るものは無い。届いたものは読み捨てる
            while (await Receive(ws, buf, ct) is { Count: >= 0 }) { }
        }, CancellationToken.None);
        // ブラウザが閉じるか、送れなくなったら終わり。poll とログは止められるまで続く(思わぬ失敗で止まったら、それも終わり)
        var first = await Task.WhenAny(up, sender, poll, kernel, machined);
        if (first.IsFaulted && first != up && first != sender) log($"talos: 読むのが止まった ({first.Exception?.InnerException?.Message})");
        await stop.CancelAsync();
        await CloseOutput(ws, "");
        foreach (var t in new[] { sender, poll, kernel, machined })
            // 思わぬ失敗で止まったものは上でログに書いたので、ここでは投げ直さない
            if (t != first || !t.IsFaulted) await Quiet(t);
        if (await Task.WhenAny(up, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)) != up) ws.Abort();
        await Quiet(up);
    }

    /// <summary>
    /// ログを流し続ける。届いた行は LogFlush の間まとめてから送る。切れたら 5 秒あとにつなぎ直し、前の行を消させる(Dmesg は今ある分を全部送り直すため)
    /// </summary>
    static async Task Logs(string source, Func<CancellationToken, IAsyncEnumerable<byte[]>> open, bool whole, Func<RazorSlice, Task> send, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            var read = Task.Run(async () =>
            {
                var split = new TalosLines();
                try
                {
                    await foreach (var chunk in open(ct))
                        foreach (var l in split.Push(chunk, whole))
                            lines.Writer.TryWrite(l);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // つながらないことは stat の側(#talos-status)で知らせる
                }
                finally
                {
                    lines.Writer.TryComplete();
                }
            }, CancellationToken.None);
            var reset = true;
            while (await lines.Reader.WaitToReadAsync(ct))
            {
                await Task.Delay(LogFlush, ct);
                var batch = new Queue<string>();
                while (lines.Reader.TryRead(out var l))
                {
                    batch.Enqueue(l);
                    if (batch.Count > LogLines) batch.Dequeue();
                }
                // 画面に残すより多ければ、前の行は要らない
                await send(DashLog.Create(new DashLogView(source, [.. batch], reset || batch.Count == LogLines)));
                reset = false;
            }
            await read;
            await Task.Delay(Retry, ct);
        }
    }

    static async Task Quiet(Task t)
    {
        try { await t; }
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException or TimeoutException
            or ChannelClosedException or HttpRequestException or TalosApiException) { }
    }

    /// <summary>1 つのメッセージを buf に読む。閉じたら null。buf に入らなければ大きすぎるとして閉じ、Count を -1 にする</summary>
    static async Task<(WebSocketMessageType Type, int Count)?> Receive(WebSocket ws, byte[] buf, CancellationToken ct)
    {
        var have = 0;
        while (true)
        {
            if (have == buf.Length)
            {
                await CloseOutput(ws, "message too large");
                return (WebSocketMessageType.Binary, -1);
            }
            var r = await ws.ReceiveAsync(buf.AsMemory(have), ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            have += r.Count;
            if (r.EndOfMessage) return (r.MessageType, have);
        }
    }

    static async Task CloseOutput(WebSocket ws, string reason)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
    }

    /// <summary>始められなかった。理由の文をバーに出させてから閉じる</summary>
    static async Task Fail(WebSocket ws, string reason, Action<string> log, string? detail = null)
    {
        log($"talos relay failed: {detail ?? reason}");
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(Encoding.UTF8.GetBytes(await Markup.Render(DashNote.Create(new TalosNote(TalosText.Closed(reason), "error")))),
                    WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or WebSocketException or ObjectDisposedException) { }
        await CloseOutput(ws, reason);
    }
}

/// <summary>/ws/talos の最初のメッセージ</summary>
internal sealed record TalosHello([property: JsonPropertyName("token")] string? Token);

/// <summary>2 秒ごとの中身。読めなかったものは無い(Errors にその名前と理由)。Boot と Now は Unix 秒(稼働時間は差)</summary>
public sealed record TalosStat(string? Hostname, string? Version, long? Boot, long Now, TalosCpuJson? Cpu, TalosMemoryJson? Memory,
    double[]? Load, TalosProcsJson? Procs, TalosTopJson[]? Top, TalosServiceJson[]? Services, string[]? Errors);

/// <summary>CPU の割合(%)。最初の回は差が無いので Usage などは無い</summary>
public sealed record TalosCpuJson(double? Usage, double? User, double? System, double? Iowait, int Cores);

/// <summary>メモリ(バイト)。Used は Total − Available</summary>
public sealed record TalosMemoryJson(ulong Total, ulong Used, ulong Available, ulong Cached, ulong Buffers);

public sealed record TalosProcsJson(int? Total, ulong Running, ulong Blocked);

/// <summary>CPU の上位のプロセス。Cpu は前の回からの割合(%。1 コアで 100)、Rss はバイト</summary>
public sealed record TalosTopJson(int Pid, string Name, double? Cpu, ulong Rss, int Threads, string State);

/// <summary>サービス。Health は ok・fail・unknown</summary>
public sealed record TalosServiceJson(string Id, string State, string Health, string? Message);

/// <summary>読めなかった(Reason は短い英語、Detail は詳しい文)</summary>
internal sealed record TalosError(string Reason, string? Detail);

/// <summary>Talos の電源の操作。ブラウザが選べるのはこの 2 つだけ</summary>
internal enum TalosPower { Shutdown, Reboot }

/// <summary>電源の操作の結果。Reason は失敗の短い英語、Detail は Talos API か接続の失敗の文、Message はバーに出す文(TalosText.Power。/api/talos が付ける)</summary>
internal sealed record TalosPowerResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("detail")] string? Detail = null,
    [property: JsonPropertyName("message")] string? Message = null);

/// <summary>電源の操作を動かす。試験では偽物を渡す</summary>
internal delegate Task<TalosPowerResult> TalosPowerRunner(TalosOptions talos, TalosPower action, CancellationToken ct);

/// <summary>
/// Talos API の Shutdown / Reboot を頼む(talosctl shutdown / reboot --wait=false と同じ)。
/// Talos がノードを止める準備(cordon・drain・サービスの停止)をしてから電源を切る・再起動する。受け付けたら返る
/// </summary>
internal static class TalosPowerCommand
{
    /// <summary>返事を待つ時間。ふつうは数秒で返る</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static async Task<TalosPowerResult> Run(TalosOptions o, TalosPower action, TalosOpener open, Action<string> log, CancellationToken ct)
    {
        try
        {
            using var machine = open(o);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(Timeout);
            try
            {
                if (action == TalosPower.Shutdown) await machine.Shutdown(wait.Token);
                else await machine.Reboot(wait.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new TalosPowerResult(false, "timeout");
            }
            return new TalosPowerResult(true);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var (reason, detail) = TalosFailure.Of(e);
            log($"talos {Name(action)} failed: {reason}{(detail is null ? "" : $" ({detail})")}");
            return new TalosPowerResult(false, reason, detail);
        }
    }

    public static string Name(TalosPower action) => action == TalosPower.Shutdown ? "shutdown" : "reboot";
}
