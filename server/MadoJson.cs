using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mado;

// AOT では反射で JSON を読み書きできないので、使う型をここに並べてソース生成させる

/// <summary>設定ファイル(snake_case)</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(Config.Raw))]
internal sealed partial class MadoJson : JsonSerializerContext;

/// <summary>API の返事、署名付きの値、OIDC と GitHub の API。名前は変換しない。camelCase か snake_case かは型の側で書く。ACME は JsonNode で読み書きする</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SessionInfo))]
[JsonSerializable(typeof(TokenInfo))]
[JsonSerializable(typeof(RtcSdp))]
[JsonSerializable(typeof(LoginRequired))]
[JsonSerializable(typeof(Status))]
[JsonSerializable(typeof(Release))]
[JsonSerializable(typeof(UpdateResult))]
[JsonSerializable(typeof(User))]
[JsonSerializable(typeof(Pending))]
[JsonSerializable(typeof(RelayToken))]
[JsonSerializable(typeof(TalosHello))]
[JsonSerializable(typeof(string[][]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(TalosPowerResult))]
[JsonSerializable(typeof(OidcDiscovery))]
[JsonSerializable(typeof(OidcToken))]
[JsonSerializable(typeof(Jwks))]
[JsonSerializable(typeof(JwtHeader))]
[JsonSerializable(typeof(JwtClaims))]
internal sealed partial class ApiJson : JsonSerializerContext;

/// <summary>/ws/talos で送る値(Slices/Pages.cs の DashMessage)。名前は camelCase で、画面の data-text などのキーと同じ</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Mado.Slices.DashMessage))]
internal sealed partial class DashJson : JsonSerializerContext;

internal sealed record SessionInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    // つなぐ先の名前と種類(rdp / amt / talos)
    [property: JsonPropertyName("targets")] TargetInfo[] Targets,
    [property: JsonPropertyName("ws")] string Ws,
    // WebTransport の URL。待ち受けていないときは無い
    [property: JsonPropertyName("wt")] string? Wt = null,
    // エージェントの先の WebRTC に使う STUN(設定の stun)。エージェントの先が無いときは無い
    [property: JsonPropertyName("stun")] string[]? Stun = null);

internal sealed record TargetInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    // talos の先だけにある
    [property: JsonPropertyName("talos")] TalosInfo? Talos = null,
    // エージェントの先だけ true。type は rdp のまま(中継は同じ /ws・/wt)で、先に WebRTC を試す(POST /api/rtc/<先>)
    [property: JsonPropertyName("agent")] bool? Agent = null);

/// <summary>POST /api/rtc/&lt;先&gt; の本文(ブラウザの offer)と応答(エージェントの answer)。どちらも候補を全部入れた SDP</summary>
internal sealed record RtcSdp([property: JsonPropertyName("sdp")] string Sdp);

/// <summary>Talos のダッシュボード。notAfter は talosconfig の証明書の期限(ISO 8601)。読めなければ無い</summary>
internal sealed record TalosInfo([property: JsonPropertyName("notAfter")] string? NotAfter);

internal sealed record TokenInfo([property: JsonPropertyName("token")] string Token);

internal sealed record LoginRequired([property: JsonPropertyName("login")] string Login);

internal sealed record Status(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("startedAt")] string StartedAt,
    [property: JsonPropertyName("sessions")] int Sessions,
    [property: JsonPropertyName("certDaysLeft")] int? CertDaysLeft,
    [property: JsonPropertyName("update")] UpdateState Update);

internal sealed record UpdateResult(
    [property: JsonPropertyName("started")] bool Started,
    [property: JsonPropertyName("state")] UpdateState State);
