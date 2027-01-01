using System.Net.WebSockets;

namespace Mado;

/// <summary>mado の側だけで使う中継の入口。Relay.cs はエージェントも使うので、分けて置く</summary>
internal static partial class Relay
{
    /// <summary>
    /// 1 本の中継を最後まで動かす。開け閉めと思わぬ誤りをログに残す。
    /// divert は先がエージェントのときに回す先(AgentHub.Divert)
    /// </summary>
    public static async Task Serve(string user, IRelayChannel client, Func<string?, Target?> authorize,
        Action<string> log, CancellationToken ct, Divert? divert = null)
    {
        log($"ws open: {user}");
        try
        {
            await Run(client, authorize, m => log($"{user}: {m}"), ct, divert: divert);
        }
        // 相手が切れただけ
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e)
        {
            log($"{user}: relay error: {e.Message}");
        }
        finally
        {
            log($"ws close: {user}");
        }
    }
}
