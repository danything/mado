using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mado.Agent;

/// <summary>
/// エージェントの設定。`--config &lt;path&gt;` で場所を指定する。無ければ Windows は %ProgramData%\mado-agent\agent.json、ほかは /etc/mado-agent/agent.json。
///   { "server": "https://md.doany.io", "name": "OD00", "key_file": "agent.key.dpapi", "rdp_port": 3389 }
/// `--name &lt;名前&gt;` があれば name より先に使う。
/// name は mado.json のエージェントの先の名前。key_file は設定ファイルの場所から(Windows は DPAPI で保護したもの、ほかは平文の 32 バイト)。
/// つなぐ RDP は 127.0.0.1 に決まっていて、変えられるのは port だけ
/// </summary>
internal sealed record AgentConfig(string File, Uri Server, string Name, string KeyFile, int RdpPort)
{
    public static string DefaultPath => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "mado-agent", "agent.json")
        : "/etc/mado-agent/agent.json";

    public static AgentConfig Load(string[] args)
    {
        var i = Array.IndexOf(args, "--config");
        var file = Path.GetFullPath(i >= 0 && i + 1 < args.Length ? args[i + 1] : DefaultPath);
        Raw raw;
        try
        {
            raw = JsonSerializer.Deserialize(System.IO.File.ReadAllText(file), AgentConfigJson.Default.Raw)
                ?? throw new AgentConfigException($"{file}: 空");
        }
        catch (JsonException e)
        {
            throw new AgentConfigException($"{file}: JSON として読めない ({e.Message})");
        }
        // 鍵をヘッダーに載せて送るので、https だけ
        if (!Uri.TryCreate(raw.Server, UriKind.Absolute, out var server) || server.Scheme != "https")
            throw new AgentConfigException($"{file}: server は mado の https:// の URL");
        // --name があればそちら(DaemonSet でノードの名前を渡す。docs/amt-local.md)
        var n = Array.IndexOf(args, "--name");
        var name = n >= 0 && n + 1 < args.Length ? args[n + 1] : raw.Name;
        if (string.IsNullOrEmpty(name)) throw new AgentConfigException($"{file}: name が要る(mado.json のエージェントの先の名前か、AMT の先の machine。--name でも渡せる)");
        var port = raw.RdpPort ?? 3389;
        if (port is < 1 or > 65535) throw new AgentConfigException($"{file}: rdp_port は 1〜65535 の整数");
        var keyFile = raw.KeyFile ?? (OperatingSystem.IsWindows() ? "agent.key.dpapi" : "agent.key");
        return new AgentConfig(file, server, name, Path.GetFullPath(keyFile, Path.GetDirectoryName(file)!), port);
    }

    internal sealed class Raw
    {
        public string? Server { get; set; }
        public string? Name { get; set; }
        public string? KeyFile { get; set; }
        public int? RdpPort { get; set; }
    }
}

internal sealed class AgentConfigException(string message) : Exception(message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    ReadCommentHandling = JsonCommentHandling.Skip,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AgentConfig.Raw))]
internal sealed partial class AgentConfigJson : JsonSerializerContext;
