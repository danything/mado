using System.Net.WebSockets;

namespace Mado;

/// <summary>mado の側だけで使う中継の入口。Relay.cs はエージェントも使うので、QUIC の型に頼るものはここに置く</summary>
internal static partial class Relay
{
    /// <summary>
    /// 1 本の中継を最後まで動かす。/ws と /wt で同じ。接続の数を数え、開け閉めと思わぬ誤りをログに残す。
    /// kind はログに出す道の名前(ws / wt)。divert は先がエージェントのときに回す先(AgentHub.Divert)
    /// </summary>
    public static async Task Serve(string kind, string user, IRelayChannel client, Func<string?, Target?> authorize,
        Action<string> log, Action<int> sessions, CancellationToken ct, Divert? divert = null)
    {
        sessions(+1);
        log($"{kind} open: {user}");
        try
        {
            await Run(client, authorize, m => log($"{user}: {m}"), ct, divert: divert);
        }
        // 相手が切れただけ
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException or Quic.QuicNativeException) { }
        catch (Exception e)
        {
            log($"{user}: relay error: {e.Message}");
        }
        finally
        {
            sessions(-1);
            log($"{kind} close: {user}");
        }
    }
}
