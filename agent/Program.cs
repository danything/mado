// mado-agent: mado から TCP で届かない PC(CGNAT の回線の先など)に入れるエージェント。docs/agent.md。
// 受けの口は開けず、mado の /agent に外へ向けて張りっぱなしにして、mado から回された中継を自分の 127.0.0.1 の RDP へつなぐ。
//
//   mado-agent install [--server <URL> --name <名前>]      Windows のサービスとして入れる・版を上げる(Installer.cs)。設定と鍵が無ければ作る
//   mado-agent uninstall                                   サービスとプログラムを消す(設定と鍵は残す)
//   mado-agent [--config <agent.json>] [--name <名前>]      動かす。--name は agent.json の name より先(DaemonSet)
//   mado-agent keygen [--force] [--config <agent.json>]    鍵を作って key_file に置き、mado.json に書く key_sha256 を出す

using System.Reflection;
using System.Security.Cryptography;
using Mado;
using Mado.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.FirstOrDefault() is "install" or "uninstall")
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("install と uninstall は Windows だけ");
        return 1;
    }
    string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
    try
    {
        if (args[0] == "install") Installer.Install(Option("--server"), Option("--name"));
        else Installer.Uninstall();
        return 0;
    }
    // 何で失敗しても、スタックではなく理由を出す
    catch (Exception e)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}

AgentConfig config;
try
{
    config = AgentConfig.Load(args);
}
catch (Exception e) when (e is AgentConfigException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

if (args.FirstOrDefault() == "keygen")
{
    try
    {
        AgentKey.Generate(config.KeyFile, args.Contains("--force"));
        Console.WriteLine($"{config.KeyFile} に鍵を置いた。mado.json の targets に足す:");
        Console.WriteLine(AgentKey.TargetLine(config));
        return 0;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}

// ファイルにも書くのは Windows だけ(サービスの標準出力はどこにも出ない)
var log = new FileLog(OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(config.File)!, "logs", "mado-agent.log") : null);
var version = "v" + (typeof(AgentConfig).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    .Split('+')[0] ?? "0.0.0");
byte[] key;
try
{
    key = AgentKey.Read(config.KeyFile);
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
{
    log.Write($"鍵を読めない: {e.Message}(mado-agent keygen で作る)");
    return 1;
}
log.Write($"mado-agent {version}: {config.File} を読んだ({config.Server}、名前 {config.Name}、RDP 127.0.0.1:{config.RdpPort})");

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Services.AddWindowsService(o => o.ServiceName = "mado-agent");
builder.Logging.ClearProviders();
builder.Services.AddHostedService(_ => new AgentService(config, key, version, log.Write));
await builder.Build().RunAsync();
return 0;

namespace Mado
{
    /// <summary>Relay.Run が受けるつなぐ先。エージェントでは 127.0.0.1 の RDP だけ(server の Target は設定の種類ごとのものを持つので使わない)</summary>
    internal sealed record Target(string Name, string Host, int Port);
}
