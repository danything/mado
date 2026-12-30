using System.Text.Json;

namespace Mado;

/// <summary>つなぐ先の種類。RDP の PC、Intel AMT(電源と SOL)、Talos のダッシュボード(Talos API)、エージェントを入れた PC の RDP(docs/agent.md)</summary>
internal enum TargetKind { Rdp, Amt, Talos, Agent }

/// <summary>AMT にどの道でつなぐか(docs/amt-local.md)。Outside は LAN で AMT の port に、Inside はその機械のエージェント経由で、None は届かない</summary>
internal enum AmtRoute { None, Outside, Inside }

/// <summary>
/// つなぐ先。画面で名前を選ぶ。RDP は Port が RDP の port。
/// AMT は Port が WS-Man(16992、TLS なら 16993)で、SOL などのリダイレクトは RedirectPort(16994、TLS なら 16995)。
/// CertSha256 は AMT に TLS でつなぐとき、証明書(leaf の DER)の SHA-256 で確かめる指紋。無ければ確かめない。
/// Talos の先は Host が node、Port が Talos API(50000)で、Talos にダッシュボードの設定が入る(Talos.cs)。
/// エージェントの先は Host と Port を持たず(つなぐのはエージェント)、KeySha256 がエージェントの鍵の SHA-256(AgentHub.cs)。
/// AMT の Machine は AMT が載っている機械の名前で、中のエージェントの名前(docs/amt-local.md)。Host が空なら外からの道は無い。
/// AMT の KeySha256 は中のエージェントの鍵(同じ名前の agent の先が無いとき)。
/// Mac は Wake-on-LAN で起こす MAC(16 進 12 文字)で、WakeVia はそれを送るエージェントの名前。無ければ mado が送る(docs/ping-wol.md)
/// </summary>
internal sealed record Target(string Name, string Host, int Port, TargetKind Kind = TargetKind.Rdp, bool Tls = false, string? CertSha256 = null,
    TalosOptions? Talos = null, string? KeySha256 = null, string? Machine = null, string? Mac = null, string? WakeVia = null)
{
    public const int AmtHttp = 16992, AmtHttps = 16993, AmtRedirect = 16994, AmtRedirectTls = 16995, TalosApi = 50000;

    public int RedirectPort => Tls ? AmtRedirectTls : AmtRedirect;

    /// <summary>ログに出す種類の名前</summary>
    public string Type => Kind switch { TargetKind.Amt => "amt", TargetKind.Talos => "talos", TargetKind.Agent => "agent", _ => "rdp" };
}

/// <summary>
/// JSON の設定ファイル。`--config &lt;path&gt;` で場所を指定する。指定が無ければ %ProgramData%\mado\mado.json を読む。
/// MSI で入れるとここに置かれ、サービスもここを読む。書き方は bun 版の v0.2 / v0.3 と同じ。
/// </summary>
internal sealed record Config(
    string File,
    string Host,
    string DataDir,
    Config.ListenOptions Listen,
    string Tls,
    Config.AcmeOptions Acme,
    Config.OidcOptions Oidc,
    IReadOnlyList<Target> Targets,
    int StatusPort,
    Config.UpdateOptions Update,
    int WebTransportPort = 0,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<string>? Stun = null,
    string Machine = "")
{
    /// <summary>この mado が動いている機械の名前。環境変数 MADO_MACHINE、無ければ OS のホスト名(docs/amt-local.md の「担当」)</summary>
    public static string MachineOf(string? env) => string.IsNullOrEmpty(env) ? Environment.MachineName : env;

    /// <summary>エージェントの先の WebRTC で、ブラウザとエージェントの両方に渡す STUN(docs/agent.md)。設定に stun が無いときの値</summary>
    public const string DefaultStun = "stun:stun.cloudflare.com:3478";

    /// <summary>自動更新。CheckHours ごとに GitHub のリリースを見る。中身は Updater.cs</summary>
    public sealed record UpdateOptions(bool Enabled, int CheckHours, string Repo);
    public sealed record ListenOptions(int Https, int Http, string Hostname);
    public sealed record AcmeOptions(string Email, bool Staging);
    public sealed record OidcOptions(string Issuer, string ClientId, string ClientSecret, string RequiredRole);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "mado", "mado.json");

    public static Config Load(string[] args)
    {
        var i = Array.IndexOf(args, "--config");
        var file = Path.GetFullPath(i >= 0 && i + 1 < args.Length ? args[i + 1] : DefaultPath);
        if (file.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            throw new ConfigException($"{file}: 設定は v0.2 から JSON(mado.json)。README の「使い方」の形に書き直して");
        Raw raw;
        try
        {
            raw = JsonSerializer.Deserialize(System.IO.File.ReadAllText(file), MadoJson.Default.Raw)
                ?? throw new ConfigException($"{file}: 空");
        }
        catch (JsonException e)
        {
            throw new ConfigException($"{file}: JSON として読めない ({e.Message})");
        }
        var dir = Path.GetDirectoryName(file)!;
        string Need(string? v, string name) =>
            string.IsNullOrEmpty(v) ? throw new ConfigException($"{file}: {name} が要る") : v;

        var o = raw.Oidc ?? new RawOidc();
        var secret = o.ClientSecret;
        if (string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(o.ClientSecretFile))
            secret = System.IO.File.ReadLines(Path.GetFullPath(o.ClientSecretFile, dir)).FirstOrDefault();
        var tls = raw.Tls ?? "acme";
        if (tls is not ("acme" or "proxy" or "off")) throw new ConfigException($"{file}: tls は acme・proxy・off のどれか");

        var warnings = new List<string>();
        var config = new Config(
            file,
            Need(raw.Host, "host"),
            Path.GetFullPath(raw.DataDir ?? "data", dir),
            new ListenOptions(raw.Listen?.Https ?? 443, raw.Listen?.Http ?? 80, raw.Listen?.Hostname ?? "::"),
            tls,
            new AcmeOptions(raw.Acme?.Email ?? "", raw.Acme?.Staging ?? false),
            new OidcOptions(
                Need(o.Issuer, "oidc.issuer"),
                Need(o.ClientId, "oidc.client_id"),
                Need(secret, "oidc.client_secret または oidc.client_secret_file"),
                o.RequiredRole ?? ""),
            ReadTargets(raw, file, warnings),
            raw.Status?.Port ?? 8788,
            new UpdateOptions(raw.Update?.Enabled ?? true, raw.Update?.CheckHours ?? 6, raw.Update?.Repo ?? "danything/mado"));
        if (config.Tls == "acme" && config.Acme.Email == "") throw new ConfigException($"{file}: acme.email が要る");
        CheckAgentNames(config.Targets, file);
        foreach (var t in config.Targets)
            if (t.WakeVia is { } via && (config.AgentIdentity(via) is null || (t.Kind == TargetKind.Agent && t.Name == via)))
                throw new ConfigException($"{file}: {t.Name} の wake_via は、ほかの PC のエージェントの名前({via})。agent の先か、key_sha256 を書いた AMT の先の machine(docs/ping-wol.md)");
        return config with
        {
            WebTransportPort = ReadWebTransport(raw, config, file),
            Warnings = warnings,
            Stun = ReadStun(raw, file),
            Machine = MachineOf(Environment.GetEnvironmentVariable("MADO_MACHINE")),
        };
    }

    /// <summary>
    /// STUN の URL。"stun:host:port" の文字列か、その配列。空の文字列か空の配列で使わない(同じ網の中の候補だけになる)。
    /// TURN は使わない(P2P が通らなければ mado が中継する)
    /// </summary>
    static string[] ReadStun(Raw raw, string file)
    {
        var at = $"{file}: stun";
        string[] urls = raw.Stun switch
        {
            null or { ValueKind: JsonValueKind.Null } => [DefaultStun],
            { ValueKind: JsonValueKind.String } s => s.GetString() is { Length: > 0 } one ? [one] : [],
            { ValueKind: JsonValueKind.Array } a => [.. a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String
                ? e.GetString()! : throw new ConfigException($"{at} は文字列か文字列の配列"))],
            _ => throw new ConfigException($"{at} は文字列か文字列の配列"),
        };
        foreach (var u in urls)
            if (!IsStun(u)) throw new ConfigException($"{at} は stun:host か stun:host:port ({u})。TURN は使わない");
        return urls;
    }

    /// <summary>stun:host か stun:host:port。host は名前か IPv4 か [IPv6]</summary>
    internal static bool IsStun(string url)
    {
        if (!url.StartsWith("stun:", StringComparison.Ordinal) || url.Length > 255) return false;
        var rest = url[5..];
        string? port = null;
        if (rest.StartsWith('['))
        {
            var end = rest.IndexOf(']');
            if (end < 0) return false;
            if (!System.Net.IPAddress.TryParse(rest[1..end], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return false;
            if (end + 1 < rest.Length)
            {
                if (rest[end + 1] != ':') return false;
                port = rest[(end + 2)..];
            }
        }
        else
        {
            var colon = rest.IndexOf(':');
            var host = colon < 0 ? rest : rest[..colon];
            if (colon >= 0) port = rest[(colon + 1)..];
            if (host.Length == 0 || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) return false;
        }
        return port is null || (int.TryParse(port, System.Globalization.NumberStyles.None, null, out var p) && p is >= 1 and <= 65535);
    }

    /// <summary>
    /// WebTransport の UDP の port。0 は使わない。書いていなければ、tls が acme のとき https と同じ port を使う。
    /// false か port 0 で止める。証明書が要るので、tls が off のときは使えない
    /// </summary>
    static int ReadWebTransport(Raw raw, Config config, string file)
    {
        var at = $"{file}: webtransport";
        int port;
        switch (raw.Webtransport)
        {
            case null:
            case { ValueKind: JsonValueKind.Null }:
                return config.Tls == "acme" ? config.Listen.Https : 0;
            case { ValueKind: JsonValueKind.False }:
                return 0;
            case { ValueKind: JsonValueKind.True }:
                port = config.Listen.Https;
                break;
            case { ValueKind: JsonValueKind.Object } o:
                if (!o.TryGetProperty("port", out var p)) port = config.Listen.Https;
                else if (!p.TryGetInt32(out port) || port is < 0 or > 65535) throw new ConfigException($"{at}.port は 0〜65535 の整数");
                break;
            default:
                throw new ConfigException($"{at} は true / false か {{ \"port\": 443 }}");
        }
        if (port != 0 && config.Tls != "acme") throw new ConfigException($"{at} は tls が acme のときだけ使える(証明書が要る)");
        return port;
    }

    static List<Target> ReadTargets(Raw raw, string file, List<string> warnings)
    {
        var dir = Path.GetDirectoryName(file)!;
        if (raw.Targets is null) return [new Target("localhost", "127.0.0.1", 3389)];
        if (raw.Targets.Count == 0) throw new ConfigException($"{file}: targets は 1 つ以上の配列");
        var seen = new HashSet<string>();
        var targets = new List<Target>();
        void Add(Target target, string at)
        {
            if (!seen.Add(target.Name)) throw new ConfigException($"{at}.name が重なっている ({target.Name})");
            targets.Add(target);
        }
        for (var i = 0; i < raw.Targets.Count; i++)
        {
            var t = raw.Targets[i];
            var at = $"{file}: targets[{i}]";
            var type = t.Type ?? "rdp";
            var mac = ReadMac(t, type, at);
            if (type == "agent")
            {
                Add(ReadAgentTarget(t, at) with { Mac = mac, WakeVia = t.WakeVia }, at);
                continue;
            }
            if (t.KeySha256 is not null && type != "amt") throw new ConfigException($"{at}.key_sha256 は type が agent か amt のときだけ");
            if (t.Machine is not null && type != "amt") throw new ConfigException($"{at}.machine は type が amt のときだけ");
            if (type == "talos")
            {
                Add(ReadTalosTarget(t, at, dir, warnings) with { Mac = mac, WakeVia = t.WakeVia }, at);
                continue;
            }
            if (t.Talosconfig is not null || t.Node is not null || t.Endpoints is not null || t.Talosctl is not null)
                throw new ConfigException($"{at}: talosconfig・node・endpoints は type が talos のときだけ");
            if (type == "amt")
            {
                var amt = ReadAmtTarget(t, at);
                Add(amt, at);
                // v0.13 の形(AMT の先の中の talos)。AMT の認証は要らないので、別の talos の先として一覧に出す
                if (t.Talos is { } old)
                {
                    var talosName = $"{amt.Name} のダッシュボード";
                    Add(TalosTarget(talosName, ReadTalos(old.Talosconfig, old.Node, old.Endpoints, old.Talosctl, $"{at}.talos", dir, warnings)), at);
                    warnings.Add($"{at}.talos は古い形。「{talosName}」(type が talos の先)として読んだ。" +
                        "{ \"type\": \"talos\", \"talosconfig\": …, \"node\": … } の先に書き直して(docs/talos.md)");
                }
                continue;
            }
            if (string.IsNullOrEmpty(t.Host)) throw new ConfigException($"{at}.host が要る");
            var name = t.Name ?? t.Host;
            if (name == "") throw new ConfigException($"{at}.name は空でない文字列");
            switch (type)
            {
                case "rdp":
                    if (t.Tls is not null || t.CertSha256 is not null || t.Talos is not null)
                        throw new ConfigException($"{at}: tls・cert_sha256・talos は type が amt のときだけ");
                    var port = t.Port ?? 3389;
                    if (port is < 1 or > 65535) throw new ConfigException($"{at}.port は 1〜65535 の整数");
                    Add(new Target(name, t.Host, port, Mac: mac, WakeVia: t.WakeVia), at);
                    break;
                default:
                    throw new ConfigException($"{at}.type は rdp・amt・talos・agent のどれか");
            }
        }
        return targets;
    }

    /// <summary>Wake-on-LAN で起こす MAC(docs/ping-wol.md)。書いていなければ null。wake_via の名前は、先を全部読んでから Load が確かめる</summary>
    static string? ReadMac(RawTarget t, string type, string at)
    {
        if (type == "amt" && (t.Mac ?? t.WakeVia) is not null) throw new ConfigException($"{at}: mac・wake_via は type が amt の先には書かない(AMT の「電源オン」を使う)");
        if (t.WakeVia is not null && t.Mac is null) throw new ConfigException($"{at}.wake_via は mac と一緒に書く");
        return t.Mac is null ? null : WakeOnLan.Normalize(t.Mac) ?? throw new ConfigException($"{at}.mac は 00:00:5E:00:53:01 の形の MAC アドレス");
    }

    /// <summary>
    /// type が amt の先。host は外からの道(無ければ中からだけ)、machine は中のエージェントの名前。どちらかは要る。
    /// key_sha256 は中のエージェントの鍵で、machine と一緒に書く(docs/amt-local.md)
    /// </summary>
    static Target ReadAmtTarget(RawTarget t, string at)
    {
        // AMT の port は決まっている(WS-Man とリダイレクトの 2 つ)。tls で選ぶ
        if (t.Port is not null) throw new ConfigException($"{at}.port は書かない(AMT は tls で 16992 / 16993 を選ぶ)");
        if (t.Machine == "") throw new ConfigException($"{at}.machine は空でない文字列");
        if (string.IsNullOrEmpty(t.Host) && t.Machine is null) throw new ConfigException($"{at}: host か machine が要る(docs/amt-local.md)");
        var name = t.Name ?? (string.IsNullOrEmpty(t.Host) ? t.Machine! : t.Host);
        if (name == "") throw new ConfigException($"{at}.name は空でない文字列");
        var tls = t.Tls ?? false;
        var pin = t.CertSha256 is null ? null : NormalizeFingerprint(t.CertSha256)
            ?? throw new ConfigException($"{at}.cert_sha256 は SHA-256 の 16 進(64 文字。: や空白は無視する)");
        if (pin is not null && !tls) throw new ConfigException($"{at}.cert_sha256 は tls が true のときだけ");
        string? key = null;
        if (t.KeySha256 is not null)
        {
            if (t.Machine is null) throw new ConfigException($"{at}.key_sha256 は machine と一緒に書く(中のエージェントの鍵)");
            key = NormalizeFingerprint(t.KeySha256) ?? throw new ConfigException($"{at}.key_sha256 は SHA-256 の 16 進 64 文字");
        }
        return new Target(name, t.Host ?? "", tls ? Target.AmtHttps : Target.AmtHttp, TargetKind.Amt, tls, pin, KeySha256: key, Machine: t.Machine);
    }

    /// <summary>
    /// エージェントの名乗りは agent の先の名前か、AMT の先の machine(鍵を書いたもの)。同じ名前に鍵が 2 つあると止める
    /// (agent の先があれば AMT の先には書かない)
    /// </summary>
    static void CheckAgentNames(IReadOnlyList<Target> targets, string file)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in targets)
        {
            var name = t.Kind == TargetKind.Agent ? t.Name : t is { Kind: TargetKind.Amt, KeySha256: not null } ? t.Machine! : null;
            if (name is null) continue;
            if (!keys.TryAdd(name, t.KeySha256!))
                throw new ConfigException($"{file}: エージェント {name} の key_sha256 が 2 か所にある。agent の先があれば AMT の先には書かない(docs/amt-local.md)");
        }
        // host の無い AMT の先は中からだけなので、中のエージェントの鍵が無ければどこからも届かない
        foreach (var t in targets)
            if (t is { Kind: TargetKind.Amt, Host: "" } && !keys.ContainsKey(t.Machine!))
                throw new ConfigException($"{file}: AMT の先 {t.Name} は host が無いので、key_sha256 か同じ名前の agent の先が要る(docs/amt-local.md)");
    }

    /// <summary>type が agent の先。name と key_sha256(エージェントの鍵の SHA-256)と、起こすなら mac と wake_via。つなぐ先はエージェントの 127.0.0.1 で決まる</summary>
    static Target ReadAgentTarget(RawTarget t, string at)
    {
        if (t.Host is not null || t.Port is not null || t.Tls is not null || t.CertSha256 is not null || t.Talos is not null
            || t.Talosconfig is not null || t.Node is not null || t.Endpoints is not null || t.Talosctl is not null || t.Machine is not null)
            throw new ConfigException($"{at}: type が agent の先には name と key_sha256 だけを書く(起こすなら mac と wake_via も。port はエージェントの agent.json)");
        if (string.IsNullOrEmpty(t.Name)) throw new ConfigException($"{at}.name が要る");
        var key = t.KeySha256 is null ? null : NormalizeFingerprint(t.KeySha256);
        if (key is null) throw new ConfigException($"{at}.key_sha256 が要る(mado-agent keygen が出す SHA-256 の 16 進 64 文字)");
        return new Target(t.Name, "", 0, TargetKind.Agent, KeySha256: key);
    }

    static Target TalosTarget(string name, TalosOptions o) => new(name, o.Node, Target.TalosApi, TargetKind.Talos, Talos: o);

    /// <summary>type が talos の先。host・port・tls・cert_sha256 は書かない(行き先は node と endpoints)</summary>
    static Target ReadTalosTarget(RawTarget t, string at, string dir, List<string> warnings)
    {
        if (t.Host is not null || t.Port is not null || t.Tls is not null || t.CertSha256 is not null || t.Talos is not null)
            throw new ConfigException($"{at}: type が talos の先には host・port・tls・cert_sha256・talos を書かない(node と endpoints に書く)");
        if (string.IsNullOrEmpty(t.Name)) throw new ConfigException($"{at}.name が要る");
        return TalosTarget(t.Name, ReadTalos(t.Talosconfig, t.Node, t.Endpoints, t.Talosctl, at, dir, warnings));
    }

    /// <summary>
    /// talos の先の設定。Talos API に頼むのはこの値だけで、ブラウザからは何も足せない。
    /// node と endpoints はアドレスかホスト名だけ。endpoints の既定は node。
    /// talosctl は v0.18 まで(talosctl を動かしていたころ)の項目で、今は読み飛ばして知らせる
    /// </summary>
    static TalosOptions ReadTalos(string? talosconfig, string? node, List<string>? endpointList, string? talosctl, string at, string dir, List<string> warnings)
    {
        if (talosctl is not null)
            warnings.Add($"{at}.talosctl は使わなくなった(Talos API を直接読む)。消してよい(docs/talos.md)");
        if (string.IsNullOrEmpty(talosconfig)) throw new ConfigException($"{at}.talosconfig が要る(talosconfig の場所。Windows では DPAPI で保護したもの)");
        if (string.IsNullOrEmpty(node)) throw new ConfigException($"{at}.node が要る");
        if (!TalosOptions.IsHost(node)) throw new ConfigException($"{at}.node はアドレスかホスト名 ({node})");
        List<string> endpoints = endpointList is null ? [node] : [.. endpointList];
        if (endpoints.Count == 0) throw new ConfigException($"{at}.endpoints は 1 つ以上の配列");
        foreach (var e in endpoints)
            if (!TalosOptions.IsHost(e)) throw new ConfigException($"{at}.endpoints はアドレスかホスト名の配列 ({e})");
        return new TalosOptions(Path.GetFullPath(talosconfig, dir), node, endpoints);
    }

    /// <summary>指紋を大文字の 16 進 64 文字にする。: や空白は無視する。形が違えば null</summary>
    internal static string? NormalizeFingerprint(string s)
    {
        var hex = new string([.. s.Where(c => c is not (':' or ' ' or '-'))]).ToUpperInvariant();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
    }

    /// <summary>名前で RDP のつなぐ先を探す。エージェントの先も RDP の中継(/ws・/wt)を通る。ほかの種類や無い名前は null</summary>
    public Target? Rdp(string? name) => Targets.FirstOrDefault(t => t.Name == name && t.Kind is TargetKind.Rdp or TargetKind.Agent);

    /// <summary>名前でエージェントの先を探す</summary>
    public Target? Agent(string? name) => Targets.FirstOrDefault(t => t.Name == name && t.Kind == TargetKind.Agent);

    /// <summary>
    /// /agent で名乗ってよいエージェント。agent の先か、AMT の先の machine(鍵を書いたもの)。
    /// AMT の中だけのエージェントは、名前が machine で種類が agent の Target として返す(一覧には出さない)
    /// </summary>
    public Target? AgentIdentity(string? name) => Agent(name)
        ?? (Targets.FirstOrDefault(t => t is { Kind: TargetKind.Amt, KeySha256: not null } && t.Machine == name) is { } amt
            ? new Target(amt.Machine!, "", 0, TargetKind.Agent, KeySha256: amt.KeySha256)
            : null);

    /// <summary>AMT の先に使う道(docs/amt-local.md の「担当」)。hasAmt は machine のエージェントが ME に届くと言ってつながっているか</summary>
    public AmtRoute RouteOf(Target amt, Func<string, bool> hasAmt) =>
        amt.Host != "" && !string.Equals(amt.Machine, Machine, StringComparison.OrdinalIgnoreCase) ? AmtRoute.Outside
        : amt.Machine is { } m && hasAmt(m) ? AmtRoute.Inside
        : AmtRoute.None;

    /// <summary>名前で AMT のつなぐ先を探す。RDP の先や無い名前は null</summary>
    public Target? Amt(string? name) => Targets.FirstOrDefault(t => t.Name == name && t.Kind == TargetKind.Amt);

    /// <summary>名前で Talos のダッシュボードの先を探す。ほかの種類や無い名前は null</summary>
    public Target? Talos(string? name) => Targets.FirstOrDefault(t => t.Name == name && t.Kind == TargetKind.Talos);

    /// <summary>
    /// 外から見た URL の起点。普段は https で、tls が off なら http とポート。
    /// proxy(前に置いたリバースプロキシが https を受ける)は https://host で、待ち受けの port は入れない。
    /// 起点は設定だけで決まり、X-Forwarded-Host などの要求のヘッダーは見ない(OIDC の戻り先と Origin の確かめを、来た要求に左右させない)
    /// </summary>
    public string Origin => Tls switch
    {
        "off" => $"http://{Host}{(Listen.Http == 80 ? "" : $":{Listen.Http}")}",
        "proxy" => $"https://{Host}",
        _ => $"https://{Host}{(Listen.Https == 443 ? "" : $":{Listen.Https}")}",
    };

    /// <summary>
    /// http で来た要求を送り直す先。origin に要求のパスとクエリ(エンコードしたもの)を付ける。
    /// パスとクエリは要求から来るので、組み立てた URL のスキーム・ホスト・ポートが origin と同じかを確かめ、
    /// 違えば(`//evil.example` のようなパスで外を指したら)origin の `/` にする
    /// </summary>
    public static string SameOrigin(string origin, string pathAndQuery)
    {
        var home = new Uri(origin);
        if (Uri.TryCreate(home, pathAndQuery, out var target)
            && target.Scheme == home.Scheme && target.Host == home.Host && target.Port == home.Port)
            return target.AbsoluteUri;
        return new Uri(home, "/").AbsoluteUri;
    }

    // ファイルの形。キーは snake_case で、MadoJson で読む
    internal sealed class Raw
    {
        public string? Host { get; set; }
        public string? DataDir { get; set; }
        public string? Tls { get; set; }
        public RawListen? Listen { get; set; }
        public RawAcme? Acme { get; set; }
        public RawOidc? Oidc { get; set; }
        public List<RawTarget>? Targets { get; set; }
        public RawStatus? Status { get; set; }
        public RawUpdate? Update { get; set; }
        /// <summary>true / false か { "port": 443 }</summary>
        public JsonElement? Webtransport { get; set; }
        /// <summary>"stun:host:port" か、その配列</summary>
        public JsonElement? Stun { get; set; }
    }
    internal sealed class RawUpdate { public bool? Enabled { get; set; } public int? CheckHours { get; set; } public string? Repo { get; set; } }
    internal sealed class RawListen { public int? Https { get; set; } public int? Http { get; set; } public string? Hostname { get; set; } }
    internal sealed class RawAcme { public string? Email { get; set; } public bool? Staging { get; set; } }
    internal sealed class RawOidc
    {
        public string? Issuer { get; set; }
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
        /// <summary>client_secret をこのファイルの 1 行目から読む</summary>
        public string? ClientSecretFile { get; set; }
        public string? RequiredRole { get; set; }
    }
    internal sealed class RawTarget
    {
        public string? Name { get; set; }
        /// <summary>rdp(既定)・amt・talos</summary>
        public string? Type { get; set; }
        public string? Host { get; set; }
        public int? Port { get; set; }
        /// <summary>AMT だけ。true で 16993 / 16995(TLS)</summary>
        public bool? Tls { get; set; }
        public string? CertSha256 { get; set; }
        /// <summary>v0.13 の形(AMT の先の中の Talos のダッシュボード)。読むときに talos の先にする</summary>
        public RawTalos? Talos { get; set; }
        /// <summary>talos だけ。talosconfig(Windows では DPAPI で保護したもの、ほかは平文)。相対なら設定ファイルの場所から</summary>
        public string? Talosconfig { get; set; }
        /// <summary>talos だけ</summary>
        public string? Node { get; set; }
        /// <summary>talos だけ。既定は node</summary>
        public List<string>? Endpoints { get; set; }
        /// <summary>v0.18 までの talosctl の場所。今は使わず、書いてあれば知らせる</summary>
        public string? Talosctl { get; set; }
        /// <summary>agent と amt。エージェントの鍵の SHA-256(16 進)。amt では中のエージェントのもの</summary>
        public string? KeySha256 { get; set; }
        /// <summary>amt だけ。AMT が載っている機械の名前(中のエージェントの名前)</summary>
        public string? Machine { get; set; }
        /// <summary>amt のほか。Wake-on-LAN で起こす MAC</summary>
        public string? Mac { get; set; }
        /// <summary>Wake-on-LAN を送るエージェントの名前。無ければ mado が送る</summary>
        public string? WakeVia { get; set; }
    }
    /// <summary>v0.13 の targets[].talos</summary>
    internal sealed class RawTalos
    {
        public string? Talosconfig { get; set; }
        public string? Node { get; set; }
        public List<string>? Endpoints { get; set; }
        /// <summary>v0.18 までの talosctl.exe の場所。今は使わず、書いてあれば知らせる</summary>
        public string? Talosctl { get; set; }
    }
    internal sealed class RawStatus { public int? Port { get; set; } }
}

internal sealed class ConfigException(string message) : Exception(message);
