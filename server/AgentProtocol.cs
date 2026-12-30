using System.Text.Json.Serialization;

namespace Mado;

/// <summary>
/// mado とエージェント(agent/)のあいだの決まり。このファイルはエージェントも使う。
/// エージェントは /agent に WebSocket を張りっぱなしにし、mado からの依頼(AgentMessage のテキスト)を待つ。
///   - 中継の依頼 {"relay":"&lt;id&gt;"}: /agent/relay/&lt;id&gt; にもう 1 本張り、その上で RDCleanPath の中継(Relay.Run)をする
///   - WebRTC の offer {"rtc":{"id","sdp","stun"}}: answer を作り、同じ /agent で {"answer":{"id","sdp"}}(作れなければ "error")を返す
///   - AMT の中継の依頼 {"amt":"&lt;id&gt;"}: /agent/relay/&lt;id&gt; にもう 1 本張り、自分の機械の ME の WS-Man(16992)とつなぐ(docs/amt-local.md)
///   - Wake-on-LAN の依頼 {"wake":{"id","mac"}}: 自分の LAN にマジックパケットを送り、{"answer":{"id"}}(送れなければ "error")を返す(docs/ping-wol.md)
/// どちらも X-Mado-Agent に名前、Authorization に "Bearer &lt;鍵の base64&gt;" を付けて名乗る(AgentHub.Authenticate)
/// </summary>
internal static class AgentProtocol
{
    public const string Path = "/agent";
    public const string RelayPath = "/agent/relay/";
    public const string NameHeader = "X-Mado-Agent";
    /// <summary>
    /// エージェントができることを知らせるヘッダー(カンマ区切り)。rtc は WebRTC に答えられる(無ければ mado は offer を送らずに 501 で断る)。
    /// amt は自分の機械の ME に届く(無ければ mado は中からの道を使わない)。wol は Wake-on-LAN を送れる(無ければ mado は 501 で断る)
    /// </summary>
    public const string FeaturesHeader = "X-Mado-Agent-Features";
    /// <summary>鍵の長さ(バイト)</summary>
    public const int KeyBytes = 32;
    /// <summary>
    /// ping の間と、pong を待つ時間。md.doany.io は Cloudflare を通り、黙った WebSocket は 100 秒で切られる。
    /// 死んだ接続も 1 分ほどで見つけて張り直す
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
    /// <summary>/agent の 1 つのメッセージの上限(バイト)。offer と answer の SDP は候補を入れても数 KB</summary>
    public const int MaxMessage = 64 * 1024;
    /// <summary>中からの道でエージェントがつなぐ ME の WS-Man の port(LMS の 127.0.0.1、または APF の宛先)</summary>
    public const int AmtPort = 16992;
    /// <summary>mado が answer を待つ時間。エージェントは候補を集めるのをこれより短く切る(AgentRtc.GatherTimeout)</summary>
    public static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(15);
    /// <summary>DataChannel の名前。ブラウザはこの名前で 1 本だけ作る</summary>
    public const string RtcLabel = "rdp";
}

/// <summary>/agent で mado からエージェントへ送るもの。relay・rtc・amt・wake のどれか 1 つ</summary>
internal sealed record AgentMessage(
    [property: JsonPropertyName("relay")] string? Relay = null,
    [property: JsonPropertyName("rtc")] RtcOffer? Rtc = null,
    [property: JsonPropertyName("amt")] string? Amt = null,
    [property: JsonPropertyName("wake")] WakeRequest? Wake = null);

/// <summary>起こす相手の MAC(16 進 12 文字)。送る先のネットワークはエージェントが決める</summary>
internal sealed record WakeRequest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("mac")] string Mac);

/// <summary>ブラウザの offer(候補を全部入れたもの)と、エージェントも使う STUN</summary>
internal sealed record RtcOffer(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sdp")] string Sdp,
    [property: JsonPropertyName("stun")] string[] Stun);

/// <summary>/agent でエージェントから mado へ返すもの</summary>
internal sealed record AgentReply([property: JsonPropertyName("answer")] RtcAnswer? Answer = null);

/// <summary>offer への answer(候補を全部入れたもの)。作れなければ sdp は無く error に理由。wake への返事では sdp はいつも無い</summary>
internal sealed record RtcAnswer(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sdp")] string? Sdp = null,
    [property: JsonPropertyName("error")] string? Error = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentMessage))]
[JsonSerializable(typeof(AgentReply))]
internal sealed partial class AgentJson : JsonSerializerContext;
