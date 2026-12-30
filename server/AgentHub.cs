using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mado;

/// <summary>
/// エージェントの先(type が agent)への中継。docs/agent.md の「mado の中継」。
///
/// 1. エージェントは /agent に WebSocket を張りっぱなしにする(RunControl)。同じ名前の 2 本目が来たら古いほうを閉じる
/// 2. ブラウザの /ws・/wt がエージェントの先のトークンを通すと、Relay.Run が Divert を呼ぶ。
///    でたらめな id を作って /agent で送り、エージェントが /agent/relay/&lt;id&gt; を張るのを待つ(RelayWait)。
///    id は 1 度だけ使え、待ち終えたら消す。エージェントがいなければ 503、来なければ 504 を RDCleanPath で返す
/// 3. 受けた RDCleanPath の要求をそのままエージェントに送り、あとは両側をつなぐ。RDP との X.224 と TLS はエージェントがする
///
/// 鍵は SHA-256 だけを設定に書き、比べるときも時間が中身に左右されないようにする。鍵はログに出さない
///
/// WebRTC(docs/agent.md の「流れ」)は Offer。ブラウザの offer を /agent で送り、同じ /agent で answer が返るのを待つ。
/// answer の id は、その offer を送ったエージェントからのものだけを受ける。SDP(ICE の pwd が入る)はログに出さない。
/// Wake-on-LAN(docs/ping-wol.md)は Wake。依頼と返事は offer と同じ形で運ぶ
/// </summary>
internal sealed class AgentHub(Func<string?, Target?> agentOf, Action<string> log, TimeSpan? relayWait = null, TimeSpan? answerWait = null)
{
    public static readonly TimeSpan RelayWait = TimeSpan.FromSeconds(10);

    readonly TimeSpan wait = relayWait ?? RelayWait;
    readonly TimeSpan answerTimeout = answerWait ?? AgentProtocol.AnswerWait;
    readonly ConcurrentDictionary<string, Control> controls = new();
    readonly ConcurrentDictionary<string, PendingRelay> pending = new();
    readonly ConcurrentDictionary<string, (string Agent, TaskCompletionSource<RtcAnswer> Answer)> asked = new();

    /// <summary>名乗りを確かめる。name は X-Mado-Agent、authorization は "Bearer &lt;鍵の base64&gt;"。だめなら null</summary>
    public Target? Authenticate(string? name, string? authorization)
    {
        if (agentOf(name) is not { KeySha256: { } want } target) return null;
        const string Bearer = "Bearer ";
        if (authorization is null || !authorization.StartsWith(Bearer, StringComparison.Ordinal)) return null;
        byte[] key;
        try { key = Convert.FromBase64String(authorization[Bearer.Length..].Trim()); }
        catch (FormatException) { return null; }
        var got = SHA256.HashData(key);
        CryptographicOperations.ZeroMemory(key);
        return CryptographicOperations.FixedTimeEquals(got, Convert.FromHexString(want)) ? target : null;
    }

    public bool IsOnline(string name) => controls.ContainsKey(name);

    /// <summary>そのエージェントがつながっていて、自分の機械の ME に届くと言っている(docs/amt-local.md)</summary>
    public bool HasAmt(string name) => controls.TryGetValue(name, out var c) && c.Amt;

    /// <summary>
    /// /agent の 1 本。閉じるまで返らない。同じ名前で前からつながっている 1 本は閉じる。
    /// rtc はエージェントが WebRTC に答えられるとき(AgentProtocol.FeaturesHeader に rtc がある)
    /// </summary>
    public async Task RunControl(Target agent, WebSocket ws, CancellationToken ct, bool rtc = false, bool amt = false, bool wol = false)
    {
        using var me = new Control(ws, rtc, amt, wol, ct);
        Control? old = null;
        controls.AddOrUpdate(agent.Name, me, (_, prev) =>
        {
            old = prev;
            return me;
        });
        log(old is null ? $"agent open: {agent.Name}" : $"agent open: {agent.Name}(前の接続を閉じる)");
        old?.Stop();
        try
        {
            // エージェントから来るのは offer と wake への answer だけ(ping は WebSocket が答える)
            var buf = new byte[4096];
            var msg = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, me.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                msg.Write(buf, 0, r.Count);
                if (msg.Length > AgentProtocol.MaxMessage) throw new IOException("エージェントからのメッセージが大きすぎる");
                if (!r.EndOfMessage) continue;
                if (r.MessageType == WebSocketMessageType.Text) Answered(agent, msg.GetBuffer().AsSpan(0, (int)msg.Length));
                msg.SetLength(0);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            if (e is IOException) log($"agent {agent.Name}: {e.Message}");
        }
        finally
        {
            controls.TryRemove(KeyValuePair.Create(agent.Name, me));
            if (ws.State == WebSocketState.CloseReceived)
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
            ws.Abort();
            log($"agent close: {agent.Name}");
        }
    }

    /// <summary>/agent/relay/&lt;id&gt; で来た id を使う。そのエージェントに出した、待っている id だけ。2 度目は null</summary>
    public PendingRelay? Claim(Target agent, string id) =>
        pending.TryGetValue(id, out var p) && p.Agent == agent.Name && pending.TryRemove(KeyValuePair.Create(id, p)) ? p : null;

    /// <summary>
    /// エージェントに中継を 1 本張らせ、張られた WebSocket を返す。message は id から依頼を作る。
    /// 返した PendingRelay の Done を終えるまで /agent/relay/&lt;id&gt; は開いたまま。いなければ 503、来なければ 504 の AgentUnavailable
    /// </summary>
    async Task<(WebSocket Ws, PendingRelay Pending)> Open(string name, Func<string, AgentMessage> message, CancellationToken ct)
    {
        if (!controls.TryGetValue(name, out var control)) throw new AgentUnavailable(503, $"agent {name} is offline");
        var id = Oidc.RandomToken(16);
        var p = new PendingRelay(name);
        pending[id] = p;
        try
        {
            await SendTo(name, control, JsonSerializer.Serialize(message(id), AgentJson.Default.AgentMessage), ct);
            return (await p.Opened.Task.WaitAsync(wait, ct), p);
        }
        catch (Exception e) when (e is TimeoutException or WebSocketException or IOException or ObjectDisposedException)
        {
            pending.TryRemove(id, out _);
            // 待ち終わるのと同時に来たものは使う
            if (p.Opened.TrySetCanceled() || !p.Opened.Task.IsCompletedSuccessfully)
            {
                p.Done.TrySetResult();
                throw new AgentUnavailable(504, $"agent {name} did not open the relay");
            }
            return (p.Opened.Task.Result, p);
        }
        catch
        {
            pending.TryRemove(id, out _);
            p.Opened.TrySetCanceled();
            p.Done.TrySetResult();
            throw;
        }
    }

    /// <summary>
    /// 中からの道(docs/amt-local.md)。machine のエージェントに {"amt":"&lt;id&gt;"} を送り、エージェントが ME の WS-Man(16992)とつないだ
    /// 中継をバイトの流れで返す。宛先はエージェントが決める。閉じると中継も閉じる
    /// </summary>
    public async Task<Stream> OpenAmt(string machine, CancellationToken ct)
    {
        if (!HasAmt(machine)) throw new AgentUnavailable(503, $"agent {machine} cannot reach AMT");
        var (ws, p) = await Open(machine, id => new AgentMessage(Amt: id), ct);
        log($"amt relay to {machine} (agent)");
        return new RelayStream(ws, p);
    }

    /// <summary>Relay.Divert。先がエージェントなら、エージェントの中継の WebSocket につなぐ</summary>
    public async Task<bool> Divert(Target target, IRelayChannel client, byte[] request, Action<string> log, CancellationToken ct)
    {
        if (target.Kind != TargetKind.Agent) return false;
        WebSocket ws;
        PendingRelay p;
        try
        {
            (ws, p) = await Open(target.Name, id => new AgentMessage(id), ct);
        }
        catch (AgentUnavailable e)
        {
            await Relay.Fail(client, (ulong)e.Status, e.Message, log, ct);
            return true;
        }

        log($"relay to {target.Name} (agent)");
        var agentSide = new WebSocketChannel(ws);
        try
        {
            await agentSide.SendAsync(request, ct);
            await Relay.Splice(client, agentSide, ct);
        }
        finally
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
            p.Done.TrySetResult();
        }
        await client.CloseAsync("", CancellationToken.None);
        return true;
    }

    /// <summary>
    /// ブラウザの offer をエージェントに送り、answer を待つ(POST /api/rtc/&lt;先&gt;)。
    /// エージェントがいなければ 503、WebRTC に答えられない古いエージェントなら 501、answer が来なければ 504、作れなければ 502
    /// </summary>
    public async Task<RtcResult> Offer(Target target, string sdp, IReadOnlyList<string> stun, CancellationToken ct)
    {
        if (target.Kind != TargetKind.Agent) return new(404, Error: "エージェントの先ではない");
        if (!controls.TryGetValue(target.Name, out var control)) return new(503, Error: "エージェントが mado につながっていない");
        if (!control.Rtc) return new(501, Error: "エージェントが古く、WebRTC に答えられない");
        try
        {
            var a = await Ask(target.Name, control, id => new AgentMessage(Rtc: new RtcOffer(id, sdp, [.. stun])), ct);
            return a.Sdp is { Length: > 0 } s ? new(200, s) : new(502, Error: a.Error ?? "エージェントが answer を作れない");
        }
        catch (AgentUnavailable e)
        {
            return new(e.Status, Error: e.Message);
        }
    }

    /// <summary>
    /// 名前のエージェントに、その LAN へ Wake-on-LAN を送らせる。送れたら何も返らない。
    /// いなければ 503、送れない古いエージェントなら 501、返事が来なければ 504、送れなかったら 502 の AgentUnavailable(文は画面に出す)
    /// </summary>
    public async Task Wake(string name, string mac, CancellationToken ct)
    {
        if (!controls.TryGetValue(name, out var control)) throw new AgentUnavailable(503, $"エージェント {name} が mado につながっていません");
        if (!control.Wol) throw new AgentUnavailable(501, $"エージェント {name} の更新が必要です");
        var a = await Ask(name, control, id => new AgentMessage(Wake: new WakeRequest(id, mac)), ct);
        if (a.Error is { } error) throw new AgentUnavailable(502, $"エージェント {name}: {error}");
    }

    /// <summary>/agent で依頼を送り、同じ /agent で返る answer を待つ。message は id から依頼を作る。返事が来なければ 504、送れなければ 503 の AgentUnavailable</summary>
    async Task<RtcAnswer> Ask(string name, Control control, Func<string, AgentMessage> message, CancellationToken ct)
    {
        var id = Oidc.RandomToken(16);
        var answer = new TaskCompletionSource<RtcAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        asked[id] = (name, answer);
        try
        {
            await SendTo(name, control, JsonSerializer.Serialize(message(id), AgentJson.Default.AgentMessage), ct);
            return await answer.Task.WaitAsync(answerTimeout, ct);
        }
        catch (TimeoutException)
        {
            throw new AgentUnavailable(504, "エージェントが返事をしません");
        }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException)
        {
            throw new AgentUnavailable(503, "エージェントに依頼を送れません");
        }
        finally
        {
            asked.TryRemove(id, out _);
        }
    }

    /// <summary>/agent で来た answer を、待っている依頼(offer か wake)に渡す。ほかのエージェントに出した id や、待ち終えた id は捨てる</summary>
    void Answered(Target agent, ReadOnlySpan<byte> json)
    {
        AgentReply? reply;
        try { reply = JsonSerializer.Deserialize(json, AgentJson.Default.AgentReply); }
        catch (JsonException)
        {
            log($"agent {agent.Name}: 読めないメッセージ");
            return;
        }
        if (reply?.Answer is { Id: { } id } a && asked.TryGetValue(id, out var o) && o.Agent == agent.Name)
            o.Answer.TrySetResult(a);
    }

    /// <summary>/agent で送る。ちょうどつなぎ直したところなら、新しい 1 本で送り直す</summary>
    async Task SendTo(string name, Control control, string message, CancellationToken ct)
    {
        try { await control.Send(message, ct); }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException
            && controls.TryGetValue(name, out var now) && now != control)
        {
            await now.Send(message, ct);
        }
    }

    /// <summary>/agent の 1 本。送るのは 1 つずつ(WebSocket は同時に送れない)。rtc は WebRTC に答えられるか</summary>
    sealed class Control(WebSocket ws, bool rtc, bool amt, bool wol, CancellationToken ct) : IDisposable
    {
        readonly CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readonly SemaphoreSlim gate = new(1, 1);

        public CancellationToken Token => cts.Token;
        public bool Rtc => rtc;
        /// <summary>自分の機械の ME に届くか(AgentProtocol.FeaturesHeader に amt)</summary>
        public bool Amt => amt;
        /// <summary>Wake-on-LAN を送れるか(同じく wol)</summary>
        public bool Wol => wol;

        public async Task Send(string text, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try { await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct); }
            finally { gate.Release(); }
        }

        /// <summary>新しい 1 本に替わった。読んでいるところを止めて閉じさせる</summary>
        public void Stop()
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            cts.Dispose();
            gate.Dispose();
        }
    }
}

/// <summary>エージェントが張りに来るのを待っている中継。Attach は中継が終わるまで返らない(/agent/relay/&lt;id&gt; の要求を開けておく)</summary>
internal sealed class PendingRelay(string agent)
{
    public string Agent { get; } = agent;
    internal readonly TaskCompletionSource<WebSocket> Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task Attach(WebSocket ws)
    {
        if (!Opened.TrySetResult(ws)) return;
        await Done.Task;
    }
}

/// <summary>エージェントに頼めなかった。Status は 503(いない・ME に届かない)・504(来ない)・501(古い)・502(できなかった)</summary>
internal sealed class AgentUnavailable(int status, string message) : IOException(message)
{
    public int Status { get; } = status;
}

/// <summary>中継の WebSocket をバイトの流れにしたもの(AgentHub.OpenAmt)。閉じたら /agent/relay/&lt;id&gt; も閉じる</summary>
internal sealed class RelayStream(WebSocket ws, PendingRelay p) : Stream
{
    readonly WebSocketStream inner = WebSocketStream.Create(ws, WebSocketMessageType.Binary, ownsWebSocket: false);
    int closed;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct);
        // エージェントが ME に届かなかったときは、中継を理由つきで閉じてくる
        if (n == 0 && ws.CloseStatus is { } status && status != WebSocketCloseStatus.NormalClosure)
            throw new IOException(ws.CloseStatusDescription is { Length: > 0 } d ? d.ReplaceLineEndings(" ") : $"agent closed the relay ({status})");
        return n;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
            p.Done.TrySetResult();
        }
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref closed, 1) == 0)
        {
            ws.Abort();
            p.Done.TrySetResult();
        }
        base.Dispose(disposing);
    }
}

/// <summary>AgentHub.Offer の結果。200 なら Sdp が answer、ほかは Error に理由(ブラウザに返す)</summary>
internal sealed record RtcResult(int Status, string? Sdp = null, string? Error = null);

/// <summary>
/// ブラウザの offer の候補を絞る。エージェントは offer の候補へ ICE の確かめ(STUN)を打つので、ログインした人が
/// エージェントの PC の中(loopback)や同じリンク(link-local・multicast)へ UDP を打たせられないようにする。
/// 家の網の住所(10/8 など)は、ブラウザとエージェントが同じ網にいるときに要るので残す。数は MaxCandidates まで
/// </summary>
internal static class RtcCandidates
{
    public const int MaxCandidates = 20;

    public static string Filter(string sdp)
    {
        var lines = sdp.Split('\n');
        var kept = new List<string>(lines.Length);
        var count = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal) && (!Allowed(line.TrimEnd('\r')) || ++count > MaxCandidates)) continue;
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    /// <summary>a=candidate:&lt;foundation&gt; &lt;component&gt; &lt;transport&gt; &lt;priority&gt; &lt;address&gt; &lt;port&gt; typ …。address は IP か mDNS の名前</summary>
    static bool Allowed(string line)
    {
        var f = line.Split(' ');
        if (f.Length < 8 || f[6] != "typ") return false;
        if (!System.Net.IPAddress.TryParse(f[4], out var ip)) return f[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase);
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return false;
        if (ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any)) return false;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // 0/8、169.254/16(link-local)、224/4(multicast)と 240/4(予約・broadcast)
            if (b[0] == 0 || (b[0] == 169 && b[1] == 254) || b[0] >= 224) return false;
        }
        return true;
    }
}
