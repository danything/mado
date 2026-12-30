using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Mado.Agent;

/// <summary>
/// mado の /agent に WebSocket を張りっぱなしにし、mado からの依頼に答える(docs/agent.md)。
///   - 中継の依頼({"relay":"&lt;id&gt;"}): /agent/relay/&lt;id&gt; を張って、その上で Relay.Run を動かす
///   - WebRTC の offer({"rtc":…}): libdatachannel で answer を作って /agent で返し、DataChannel `rdp` が開いたらその上で Relay.Run を動かす
///   - AMT の中継の依頼({"amt":"&lt;id&gt;"}): /agent/relay/&lt;id&gt; を張り、自分の機械の ME の WS-Man(16992)とつなぐ(docs/amt-local.md)。
///     LMS の 127.0.0.1:16992 に届けばそこへ、届かなければ Linux では /dev/mei* の APF で。どちらもだめなら中継を理由つきで閉じる
///   - Wake-on-LAN の依頼({"wake":…}): 自分の LAN にマジックパケットを送る(docs/ping-wol.md)
/// つなぐ先は 127.0.0.1 の RDP に決まっている。proxy_auth はここでは見ない(中継はトークンを mado が確かめてから回してくる。
/// DataChannel は DTLS の指紋で offer を作ったブラウザに結びつき、offer はログインした人のものだけを mado が回してくる)。
/// 切れたら 1 秒から倍々に、60 秒まで空けて張り直す。1 分より長くつながっていたら 1 秒に戻す
/// </summary>
internal sealed class AgentService(AgentConfig config, byte[] key, string version, Action<string> log) : BackgroundService
{
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    /// <summary>候補を集めるのを待つ時間。mado は answer を AgentProtocol.AnswerWait(15 秒)まで待つ</summary>
    static readonly TimeSpan GatherTimeout = TimeSpan.FromSeconds(5);
    /// <summary>answer を返してから DataChannel が開くまで待つ時間。ブラウザは 5 秒で諦めて mado の中継に移る</summary>
    static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);
    /// <summary>同時に持つ PeerConnection の数。1 つごとに UDP の口とスレッドを使う</summary>
    const int MaxPeers = 8;
    /// <summary>LMS の 127.0.0.1:16992 につなぐのを待つ時間</summary>
    static readonly TimeSpan LmsConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>ME の LME のクライアントには 1 本ずつつなぐ(ME はチャンネルを閉じると APF の手順を捨てる)</summary>
    readonly SemaphoreSlim meGate = new(1, 1);

    readonly Target rdp = new("rdp", "127.0.0.1", config.RdpPort);
    readonly string auth = "Bearer " + Convert.ToBase64String(key);
    /// <summary>libdatachannel を読めたか。読めなければ WebRTC は知らせず、mado の中継だけで動く</summary>
    bool rtc;
    int peers;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var error = Rtc.Init(log);
        rtc = error is null;
        log(rtc ? "WebRTC: libdatachannel を読んだ" : $"WebRTC は使えない(mado の中継だけ): {error}");
        var delay = TimeSpan.FromSeconds(1);
        while (!stop.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try
            {
                await RunControl(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            // どんな失敗でも止まらずに張り直す
            catch (Exception e)
            {
                log($"mado との接続: {e.Message}");
            }
            if (DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromSeconds(1);
            log($"{delay.TotalSeconds:0} 秒後に張り直す");
            try { await Task.Delay(delay + TimeSpan.FromMilliseconds(Random.Shared.Next(500)), stop); }
            catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>mado の https の URL を wss にしてパスを付ける</summary>
    Uri Url(string path) => new UriBuilder(new Uri(config.Server, path)) { Scheme = "wss" }.Uri;

    ClientWebSocket Socket()
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", auth);
        ws.Options.SetRequestHeader(AgentProtocol.NameHeader, config.Name);
        ws.Options.SetRequestHeader("User-Agent", $"mado-agent/{version}");
        ws.Options.KeepAliveInterval = AgentProtocol.KeepAlive;
        return ws;
    }

    async Task RunControl(CancellationToken stop)
    {
        using var ws = Socket();
        // できることを知らせる。rtc が無ければ mado は offer を送らない。amt はこの版が AMT の中継をできること(ME に届くかは中継のたびに見る)
        ws.Options.SetRequestHeader(AgentProtocol.FeaturesHeader, rtc ? "rtc,amt,wol" : "amt,wol");
        // 死んだ接続に気づけるよう、pong を待つ
        ws.Options.KeepAliveTimeout = AgentProtocol.KeepAlive;
        await ws.ConnectAsync(Url(AgentProtocol.Path), stop);
        log($"mado につながった({config.Server.Host}、{config.Name})");
        // answer を返すのは offer ごとのタスクから。WebSocket は同時に送れないので 1 つずつ
        using var gate = new SemaphoreSlim(1, 1);
        async Task Reply(RtcAnswer answer)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new AgentReply(answer), AgentJson.Default.AgentReply);
            await gate.WaitAsync(stop);
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, stop); }
            finally { gate.Release(); }
        }
        var buf = new byte[4096];
        var msg = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, stop);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                log($"mado が閉じた({ws.CloseStatusDescription})");
                return;
            }
            msg.Write(buf, 0, r.Count);
            // 依頼は offer でも数 KB。大きすぎるものは捨てて切る
            if (msg.Length > AgentProtocol.MaxMessage) throw new IOException("mado からのメッセージが大きすぎる");
            if (!r.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(msg.GetBuffer(), 0, (int)msg.Length);
            msg.SetLength(0);
            if (r.MessageType != WebSocketMessageType.Text) continue;
            var m = JsonSerializer.Deserialize(text, AgentJson.Default.AgentMessage);
            if (m?.Relay is { Length: > 0 } id)
                _ = Task.Run(() => Relay(id, stop), stop);
            else if (m?.Rtc is { Id.Length: > 0 } offer)
                _ = Task.Run(() => Answer(offer, Reply, stop), stop);
            else if (m?.Amt is { Length: > 0 } amtId)
                _ = Task.Run(() => AmtRelay(amtId, stop), stop);
            else if (m?.Wake is { Id.Length: > 0 } wake)
                _ = Task.Run(() => Wake(wake, Reply, stop), stop);
        }
    }

    /// <summary>1 本の中継。mado が送ってくる RDCleanPath の要求を受け、127.0.0.1 の RDP へつなぐ</summary>
    async Task Relay(string id, CancellationToken stop)
    {
        log("relay open");
        try
        {
            using var ws = Socket();
            await ws.ConnectAsync(Url(AgentProtocol.RelayPath + Uri.EscapeDataString(id)), stop);
            await Mado.Relay.Run(new WebSocketChannel(ws), _ => rdp, log, stop);
        }
        // 相手が切れただけ
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            log($"relay ended: {e.Message}");
        }
        catch (Exception e)
        {
            log($"relay error: {e.Message}");
        }
        finally
        {
            log("relay close");
        }
    }

    /// <summary>自分の LAN にマジックパケットを送り、送れたかを返す</summary>
    async Task Wake(WakeRequest wake, Func<RtcAnswer, Task> reply, CancellationToken stop)
    {
        string? error = null;
        try
        {
            await WakeOnLan.Send(WakeOnLan.Normalize(wake.Mac) ?? throw new IOException("MAC アドレスの形が違います"), stop);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            error = e.Message;
        }
        log($"wake: {error ?? "送った"}");
        try { await reply(new RtcAnswer(wake.Id, Error: error)); }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    /// <summary>1 本の AMT の中継。宛先は自分の機械の ME の 16992 に決まっていて、mado からは選べない</summary>
    async Task AmtRelay(string id, CancellationToken stop)
    {
        log("amt relay open");
        try
        {
            using var ws = Socket();
            await ws.ConnectAsync(Url(AgentProtocol.RelayPath + Uri.EscapeDataString(id)), stop);
            Stream me;
            bool gated;
            try
            {
                (me, gated) = await OpenMe(stop);
            }
            catch (IOException e)
            {
                log($"amt: ME に届かない: {e.Message}");
                // NormalClosure 以外で閉じる(mado は理由を 502 の文に出す)
                await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, CloseReason($"cannot reach AMT: {e.Message}"), stop);
                return;
            }
            try
            {
                await using (me) await Mado.Relay.Splice(new WebSocketChannel(ws), me, stop);
            }
            finally
            {
                if (gated) meGate.Release();
            }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", stop);
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            log($"amt relay ended: {e.Message}");
        }
        catch (Exception e)
        {
            log($"amt relay error: {e.Message}");
        }
        finally
        {
            log("amt relay close");
        }
    }

    /// <summary>
    /// ME の WS-Man への口。LMS(Windows はふつうこれ)、無ければ Linux では MEI の APF。
    /// MEI のときだけ LME に 1 本ずつにする(gated が true なら、使い終えたら meGate を返す)
    /// </summary>
    async Task<(Stream, bool)> OpenMe(CancellationToken stop)
    {
        string lms;
        var tcp = new System.Net.Sockets.TcpClient { NoDelay = true };
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            wait.CancelAfter(LmsConnectTimeout);
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, AgentProtocol.AmtPort, wait.Token);
            // TcpClient の NetworkStream は socket を持つ(閉じると socket も閉じる)
            return (tcp.GetStream(), false);
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException && !stop.IsCancellationRequested)
        {
            tcp.Dispose();
            lms = e is OperationCanceledException ? "LMS が答えない" : "LMS が無い";
        }
        if (!OperatingSystem.IsLinux()) throw new IOException($"{lms}(127.0.0.1:{AgentProtocol.AmtPort})");
        await meGate.WaitAsync(stop);
        try
        {
            Mei mei;
            try { mei = Mei.Open(); }
            catch (IOException e) { throw new IOException($"{lms}、{e.Message}"); }
            return (await ApfStream.Open(mei, AgentProtocol.AmtPort, stop), true);
        }
        catch
        {
            meGate.Release();
            throw;
        }
    }

    /// <summary>WebSocket の閉じる理由は 123 バイトまで。UTF-8 の文字の途中で切らない</summary>
    internal static string CloseReason(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        if (bytes.Length <= 123) return s;
        var n = 123;
        while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--;
        return Encoding.UTF8.GetString(bytes, 0, n);
    }

    /// <summary>
    /// offer 1 つ。answer を返し、DataChannel `rdp` が開いたら、その上で RDCleanPath を受けて 127.0.0.1 の RDP へつなぐ。
    /// 作れなければ理由を返す(ブラウザは mado の中継に移る)。SDP はログに出さない(ICE の pwd が入る)
    /// </summary>
    async Task Answer(RtcOffer offer, Func<RtcAnswer, Task> reply, CancellationToken stop)
    {
        RtcPeer? peer = null;
        try
        {
            try
            {
                if (Interlocked.Increment(ref peers) > MaxPeers) throw new IOException($"WebRTC の接続が {MaxPeers} を超える");
                if (!rtc) throw new IOException("libdatachannel を読めない");
                peer = RtcPeer.Create(offer.Stun, log);
                var sdp = await peer.Answer(offer.Sdp, GatherTimeout, stop);
                await reply(new RtcAnswer(offer.Id, Sdp: sdp));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log($"rtc: answer を作れない: {e.Message}");
                try { await reply(new RtcAnswer(offer.Id, Error: e.Message)); }
                catch (Exception e2) when (e2 is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
                return;
            }
            try
            {
                await peer.WaitOpen(OpenTimeout, stop);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                log("rtc: DataChannel が開かない(ブラウザは mado の中継に移る)");
                return;
            }
            log("rtc open");
            await Mado.Relay.Run(peer, _ => rdp, log, stop);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            log($"rtc ended: {e.Message}");
        }
        catch (Exception e)
        {
            log($"rtc error: {e.Message}");
        }
        finally
        {
            if (peer is not null)
            {
                peer.Dispose();
                log("rtc close");
            }
            Interlocked.Decrement(ref peers);
        }
    }
}
