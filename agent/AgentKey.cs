using System.Security.Cryptography;

namespace Mado.Agent;

/// <summary>
/// エージェントの鍵(32 バイトのでたらめ)。mado の設定には SHA-256 だけを書く(docs/agent.md の「エージェントの鍵」)。
/// Windows では DPAPI の LocalMachine の範囲で保護して置き(talosconfig と同じ扱い)、読める人はフォルダの ACL(SYSTEM と Administrators)で絞る。
/// ほか(e2e の Linux)では平文のファイル(0600)
/// </summary>
internal static class AgentKey
{
    public static byte[] Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var key = OperatingSystem.IsWindows() ? Dpapi.Unprotect(bytes) : bytes;
        if (key.Length != AgentProtocol.KeyBytes) throw new CryptographicException($"{path}: 鍵の長さが {AgentProtocol.KeyBytes} バイトでない");
        return key;
    }

    /// <summary>鍵を作って path に置き、SHA-256(16 進)を返す。鍵そのものは出さない。前の鍵は force のときだけ上書きする</summary>
    public static string Generate(string path, bool force)
    {
        if (File.Exists(path) && !force) throw new IOException($"{path} がもうある。作り直すなら --force(mado.json の key_sha256 も替える)");
        var key = RandomNumberGenerator.GetBytes(AgentProtocol.KeyBytes);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var data = OperatingSystem.IsWindows() ? Dpapi.Protect(key) : key;
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var f = new FileStream(path, options)) f.Write(data);
            return Convert.ToHexStringLower(SHA256.HashData(key));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
