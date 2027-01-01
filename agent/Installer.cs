using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

namespace Mado.Agent;

/// <summary>
/// Windows のサービス mado-agent として自分を入れる・外す(README の「エージェント」)。入れるものは次のとおり。
/// - C:\Program Files\mado-agent の mado-agent.exe と datachannel.dll(動かした exe の隣から写す)
/// - サービス mado-agent。LocalSystem で自動起動し、落ちたら 5 秒後に起こし直す
/// - C:\ProgramData\mado-agent。設定、鍵、ログ。SYSTEM と Administrators だけが触れる
/// 版を上げるときも、新しい exe で同じように入れる。新しいほうが起動しなければ前のものに戻す
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class Installer
{
    const string Name = "mado-agent";
    const string Exe = "mado-agent.exe";
    static readonly string[] Files = [Exe, "datachannel.dll"];
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Name);
    static string DataDir => Path.GetDirectoryName(AgentConfig.DefaultPath)!;

    public static void Install(string? server, string? name)
    {
        RequireAdmin();
        foreach (var f in Files)
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, f))) throw new InstallException($"{f} が {AppContext.BaseDirectory} に無い。zip を全部展開してから動かす");

        // 設定と鍵。もうあれば触らない。ここまででつまずいたら、動いているものには何もしない
        SecureDataDir();
        WriteConfig(server, name);
        var config = AgentConfig.Load([]);
        if (!File.Exists(config.KeyFile)) AgentKey.Generate(config.KeyFile, force: false);
        AgentKey.Read(config.KeyFile);

        Directory.CreateDirectory(Dir);
        // 入っている場所の exe で動かしたときは、写さずにサービスだけ登録し直す
        var here = string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Dir, StringComparison.OrdinalIgnoreCase);
        var upgrade = !here && File.Exists(Path.Combine(Dir, Exe));
        if (upgrade)
            foreach (var f in Files.Where(f => File.Exists(Path.Combine(Dir, f))))
                File.Copy(Path.Combine(Dir, f), Path.Combine(Dir, f + ".old"), overwrite: true);
        try
        {
            Stop();
            if (!here)
            {
                RemoveMsi();
                Place(AppContext.BaseDirectory, "");
            }
            Register();
            Start();
        }
        catch (Exception e) when (upgrade)
        {
            Console.Error.WriteLine($"入れられなかったので前のものに戻す: {e.Message}");
            Stop();
            Place(Dir, ".old");
            Register();
            Start();
            DeleteBackup();
            throw new InstallException("前のものに戻した");
        }
        DeleteBackup();
        Console.WriteLine($"サービス {Name} を入れて起動した({Dir})");
        Console.WriteLine("mado.json の targets に足す(もうあればそのまま):");
        Console.WriteLine(AgentKey.TargetLine(config));
    }

    /// <summary>控えを消す。戻すのにも失敗したときは呼ばず、手で戻せるように残す</summary>
    static void DeleteBackup()
    {
        foreach (var f in Files) File.Delete(Path.Combine(Dir, f + ".old"));
    }

    /// <summary>サービスとプログラムを消す。設定と鍵(ProgramData)は残す</summary>
    public static void Uninstall()
    {
        RequireAdmin();
        Stop();
        RemoveMsi();
        if (Exists()) Run("sc.exe", "delete", Name);
        foreach (var f in Files)
        {
            var path = Path.Combine(Dir, f);
            // 動いている自分は消せないので、次に Windows を起動したときに消す
            if (string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) MoveFileEx(path, null, DelayUntilReboot);
            else File.Delete(path);
        }
        if (Directory.Exists(Dir) && !Directory.EnumerateFileSystemEntries(Dir).Any()) Directory.Delete(Dir);
        Console.WriteLine($"サービス {Name} を外した。設定と鍵は {DataDir} に残っている");
    }

    static void RequireAdmin()
    {
        using var me = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) throw new InstallException("管理者で動かす");
    }

    /// <summary>鍵が入るので、継承を切って SYSTEM と Administrators だけが触れるフォルダにする</summary>
    static void SecureDataDir()
    {
        var dir = new DirectoryInfo(DataDir);
        var acl = new DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm("O:BAG:SYD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
        if (!dir.Exists)
        {
            dir.Create(acl);
            return;
        }
        // ProgramData には誰でもフォルダを作れる。ほかの利用者が先に作っていたら、中身を信じない
        var owner = (SecurityIdentifier?)dir.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid)))
            throw new InstallException($"{DataDir} の持ち主が管理者でない。中を確かめて、消すか持ち主を Administrators に替えてからやり直す");
        dir.SetAccessControl(acl);
    }

    static void WriteConfig(string? server, string? name)
    {
        var path = AgentConfig.DefaultPath;
        if (File.Exists(path))
        {
            if (server is not null || name is not null) Console.WriteLine($"{path} がもうあるので、--server と --name は使わない");
            return;
        }
        if (server is null || name is null) throw new InstallException("初めて入れるときは --server <mado の URL> --name <この PC の名前> が要る");
        File.WriteAllText(path, JsonSerializer.Serialize(new AgentConfig.Raw { Server = server, Name = name }, AgentConfigJson.Default.Raw));
        try { AgentConfig.Load([]); }
        catch (AgentConfigException)
        {
            File.Delete(path);
            throw;
        }
    }

    /// <summary>from の中の「名前 + suffix」を Dir に置く。終わりかけのプロセスが掴んでいても置けるように、前のものは名前を変えてよける</summary>
    static void Place(string from, string suffix)
    {
        foreach (var f in Files)
        {
            var source = Path.Combine(from, f + suffix);
            if (!File.Exists(source)) continue;
            var to = Path.Combine(Dir, f);
            if (File.Exists(to))
            {
                var aside = Path.Combine(Dir, $"{f}.{Guid.NewGuid():N}.del");
                File.Move(to, aside);
                try { File.Delete(aside); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MoveFileEx(aside, null, DelayUntilReboot); }
            }
            File.Copy(source, to);
        }
    }

    static bool Exists() => ServiceController.GetServices().Any(s => s.ServiceName == Name);

    static void Stop()
    {
        if (!Exists()) return;
        using var s = new ServiceController(Name);
        if (s.Status == ServiceControllerStatus.Stopped) return;
        if (s.Status != ServiceControllerStatus.StopPending) s.Stop();
        s.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
    }

    static void Start()
    {
        using var s = new ServiceController(Name);
        s.Start();
        s.WaitForStatus(ServiceControllerStatus.Running, Wait);
    }

    static void Register()
    {
        string[] settings = ["binPath=", $"\"{Path.Combine(Dir, Exe)}\"", "start=", "auto", "obj=", "LocalSystem", "DisplayName=", Name];
        Run("sc.exe", [Exists() ? "config" : "create", Name, .. settings]);
        Run("sc.exe", "description", Name, "mado から届かない PC の RDP を、mado へ外向きにつないで中継するエージェント");
        Run("sc.exe", "failure", Name, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/5000");
    }

    /// <summary>v0.25 までの MSI で入れたものを外す。設定と鍵は残る</summary>
    static void RemoveMsi()
    {
        var product = new char[39];
        while (MsiEnumRelatedProducts("{A0A7D9BA-CC91-4D4A-99BA-025AFCA172EF}", 0, 0, product) == 0)
            Run("msiexec.exe", "/x", new string(product, 0, 38), "/qn", "/norestart");
    }

    static void Run(string file, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), args) { RedirectStandardOutput = true };
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        // 3010 は、終わったが再起動が要る(msiexec)
        if (p.ExitCode is not (0 or 3010)) throw new InstallException($"{file} {args[0]}: {new Win32Exception(p.ExitCode).Message}({p.ExitCode}) {output.Trim()}");
    }

    const int DelayUntilReboot = 4;

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string from, string? to, int flags);

    [LibraryImport("msi.dll", EntryPoint = "MsiEnumRelatedProductsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MsiEnumRelatedProducts(string upgradeCode, int reserved, int index, [Out] char[] product);
}

internal sealed class InstallException(string message) : Exception(message);
