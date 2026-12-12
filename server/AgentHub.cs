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
/// </summary>
internal sealed class AgentHub(Func<string?, Target?> agentOf, Action<string> log, TimeSpan? relayWait = null)
{
    public static readonly TimeSpan RelayWait = TimeSpan.FromSeconds(10);

    readonly TimeSpan wait = relayWait ?? RelayWait;
    readonly ConcurrentDictionary<string, Control> controls = new();
    readonly ConcurrentDictionary<string, PendingRelay> pending = new();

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

    /// <summary>/agent の 1 本。閉じるまで返らない。同じ名前で前からつながっている 1 本は閉じる</summary>
    public async Task RunControl(Target agent, WebSocket ws, CancellationToken ct)
    {
        using var me = new Control(ws, ct);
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
            // エージェントからは何も送られてこない(ping は WebSocket が答える)。閉じるまで読み捨てる
            var buf = new byte[1024];
            while ((await ws.ReceiveAsync(buf, me.Token)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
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

    /// <summary>Relay.Divert。先がエージェントなら、エージェントの中継の WebSocket につなぐ</summary>
    public async Task<bool> Divert(Target target, IRelayChannel client, byte[] request, Action<string> log, CancellationToken ct)
    {
        if (target.Kind != TargetKind.Agent) return false;
        if (!controls.TryGetValue(target.Name, out var control))
        {
            await Relay.Fail(client, 503, $"agent {target.Name} is offline", log, ct);
            return true;
        }
        var id = Oidc.RandomToken(16);
        var p = new PendingRelay(target.Name);
        pending[id] = p;
        WebSocket ws;
        try
        {
            var message = JsonSerializer.Serialize(new AgentMessage(id), AgentJson.Default.AgentMessage);
            try { await control.Send(message, ct); }
            // ちょうどつなぎ直したところなら、新しい 1 本で送り直す
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException
                && controls.TryGetValue(target.Name, out var now) && now != control)
            {
                await now.Send(message, ct);
            }
            ws = await p.Opened.Task.WaitAsync(wait, ct);
        }
        catch (Exception e) when (e is TimeoutException or WebSocketException or IOException or ObjectDisposedException)
        {
            pending.TryRemove(id, out _);
            // 待ち終わるのと同時に来たものは使う
            if (p.Opened.TrySetCanceled() || !p.Opened.Task.IsCompletedSuccessfully)
            {
                p.Done.TrySetResult();
                await Relay.Fail(client, 504, $"agent {target.Name} did not open the relay", log, ct);
                return true;
            }
            ws = p.Opened.Task.Result;
        }
        catch
        {
            pending.TryRemove(id, out _);
            p.Opened.TrySetCanceled();
            p.Done.TrySetResult();
            throw;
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

    /// <summary>/agent の 1 本。送るのは 1 つずつ(WebSocket は同時に送れない)</summary>
    sealed class Control(WebSocket ws, CancellationToken ct) : IDisposable
    {
        readonly CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readonly SemaphoreSlim gate = new(1, 1);

        public CancellationToken Token => cts.Token;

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
