using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Mado.Agent;

/// <summary>
/// mado の /agent に WebSocket を張りっぱなしにし、中継の依頼({"relay":"&lt;id&gt;"})が来たら /agent/relay/&lt;id&gt; を張って、
/// その上で Relay.Run を動かす(つなぐ先は 127.0.0.1 の RDP に決まっている)。
/// proxy_auth はここでは見ない。トークンは mado が確かめてから回してくる。
/// 切れたら 1 秒から倍々に、60 秒まで空けて張り直す。1 分より長くつながっていたら 1 秒に戻す
/// </summary>
internal sealed class AgentService(AgentConfig config, byte[] key, string version, Action<string> log) : BackgroundService
{
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    readonly Target rdp = new("rdp", "127.0.0.1", config.RdpPort);
    readonly string auth = "Bearer " + Convert.ToBase64String(key);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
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
        // 死んだ接続に気づけるよう、pong を待つ
        ws.Options.KeepAliveTimeout = AgentProtocol.KeepAlive;
        await ws.ConnectAsync(Url(AgentProtocol.Path), stop);
        log($"mado につながった({config.Server.Host}、{config.Name})");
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
            // 依頼は小さい。大きすぎるものは捨てて切る
            if (msg.Length > buf.Length) throw new IOException("mado からのメッセージが大きすぎる");
            if (!r.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(msg.GetBuffer(), 0, (int)msg.Length);
            msg.SetLength(0);
            if (r.MessageType != WebSocketMessageType.Text) continue;
            if (JsonSerializer.Deserialize(text, AgentJson.Default.AgentMessage)?.Relay is { Length: > 0 } id)
                _ = Task.Run(() => Relay(id, stop), stop);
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
}
