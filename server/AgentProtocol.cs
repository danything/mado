using System.Text.Json.Serialization;

namespace Mado;

/// <summary>
/// mado とエージェント(agent/)のあいだの決まり。このファイルはエージェントも使う。
/// エージェントは /agent に WebSocket を張りっぱなしにし、中継の依頼({"relay":"&lt;id&gt;"} のテキスト)を待つ。
/// 依頼が来たら /agent/relay/&lt;id&gt; にもう 1 本張り、その上で RDCleanPath の中継(Relay.Run)をする。
/// どちらも X-Mado-Agent に名前、Authorization に "Bearer &lt;鍵の base64&gt;" を付けて名乗る(AgentHub.Authenticate)
/// </summary>
internal static class AgentProtocol
{
    public const string Path = "/agent";
    public const string RelayPath = "/agent/relay/";
    public const string NameHeader = "X-Mado-Agent";
    /// <summary>鍵の長さ(バイト)</summary>
    public const int KeyBytes = 32;
    /// <summary>
    /// ping の間と、pong を待つ時間。md.doany.io は Cloudflare を通り、黙った WebSocket は 100 秒で切られる。
    /// 死んだ接続も 1 分ほどで見つけて張り直す
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
}

/// <summary>/agent で mado からエージェントへ送るもの</summary>
internal sealed record AgentMessage([property: JsonPropertyName("relay")] string? Relay = null);

[JsonSerializable(typeof(AgentMessage))]
internal sealed partial class AgentJson : JsonSerializerContext;
