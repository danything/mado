using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace Mado;

/// <summary>
/// Linux の擬似端末(pty)で 1 つのプロセスを動かす。ConPty の Linux 版で、コンテナで動かすときの Talos のダッシュボードに使う。
/// Native AOT で動くよう、P/Invoke は LibraryImport(ソース生成)で書く。
///
/// - posix_openpt で pty を開き、子は posix_spawn で動かす(fork はしない。.NET のプロセスで fork のあとに管理コードへ戻るのは危ない)
/// - 子は POSIX_SPAWN_SETSID で新しいセッションを作り、pty の子側を開いて制御端末にする(talosctl dashboard は /dev/tty を開く)。
///   標準の入出力はその 1 つの口。シグナルは既定に戻し、マスクは空にする(.NET が無視している SIGPIPE などを継がせない)
/// - 出力は 1 本のスレッドが読み続ける。子が終わって子側の口が全部閉じると read が EIO を返す
/// - 閉じるときはプロセスグループごと SIGKILL で止める(ConPTY のジョブと同じく、talosctl を残さない)
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class PosixPty : ITerminal
{
    readonly int _master;
    readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    readonly Task _reader;
    readonly Task _exited;
    byte[]? _rest;
    // 終了コード。WaitExit が書き、中継が読む。int.MinValue はまだ
    int _exitCode = int.MinValue;
    int _disposed;

    public int ProcessId { get; }
    public int? ExitCode => Volatile.Read(ref _exitCode) is var c && c != int.MinValue ? c : null;

    PosixPty(int master, int pid)
    {
        _master = master;
        ProcessId = pid;
        _exited = Task.Factory.StartNew(WaitExit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _reader = Task.Factory.StartNew(ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>exe を args で動かす(シェルは通さない)。環境変数は mado のものを継ぎ、TERM は xterm-256color にする(画面の xterm.js)</summary>
    public static unsafe PosixPty Start(string exe, IReadOnlyList<string> args, int cols, int rows)
    {
        var master = posix_openpt(ORdwr | ONoctty | OCloexec);
        if (master < 0) throw Error("posix_openpt");
        var spawned = false;
        var strings = new List<nint>();
        var fa = NativeMemory.AllocZeroed(FileActionsSize);
        var attr = NativeMemory.AllocZeroed(SpawnAttrSize);
        var sigs = NativeMemory.AllocZeroed(SigsetSize);
        try
        {
            if (grantpt(master) != 0) throw Error("grantpt");
            if (unlockpt(master) != 0) throw Error("unlockpt");
            var name = stackalloc byte[256];
            var r = ptsname_r(master, name, 256);
            if (r != 0) throw Error("ptsname_r", r);
            var size = new Winsize { Rows = (ushort)rows, Cols = (ushort)cols };
            if (ioctl(master, Tiocswinsz, &size) != 0) throw Error("ioctl(TIOCSWINSZ)");

            // 子の 0・1・2 は pty の子側。セッションを作ったあとに O_NOCTTY なしで開くので、制御端末になる
            Check(posix_spawn_file_actions_init(fa), "posix_spawn_file_actions_init");
            Check(posix_spawn_file_actions_addopen(fa, 0, name, ORdwr, 0), "posix_spawn_file_actions_addopen");
            Check(posix_spawn_file_actions_adddup2(fa, 0, 1), "posix_spawn_file_actions_adddup2");
            Check(posix_spawn_file_actions_adddup2(fa, 0, 2), "posix_spawn_file_actions_adddup2");
            Check(posix_spawnattr_init(attr), "posix_spawnattr_init");
            Check(posix_spawnattr_setflags(attr, (short)(PosixSpawnSetsid | PosixSpawnSetsigdef | PosixSpawnSetsigmask)), "posix_spawnattr_setflags");
            sigemptyset(sigs);
            Check(posix_spawnattr_setsigmask(attr, sigs), "posix_spawnattr_setsigmask");
            sigfillset(sigs);
            Check(posix_spawnattr_setsigdefault(attr, sigs), "posix_spawnattr_setsigdefault");

            nint Utf8(string s)
            {
                var p = Marshal.StringToCoTaskMemUTF8(s);
                strings.Add(p);
                return p;
            }
            var argv = new nint[args.Count + 2];
            argv[0] = Utf8(exe);
            for (var i = 0; i < args.Count; i++) argv[i + 1] = Utf8(args[i]);
            var env = new List<nint>();
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if ((string)e.Key != "TERM") env.Add(Utf8($"{e.Key}={e.Value}"));
            env.Add(Utf8("TERM=xterm-256color"));
            env.Add(0);
            var envp = env.ToArray();
            int pid;
            fixed (nint* a = argv)
            fixed (nint* e = envp)
            {
                r = posix_spawn(&pid, (byte*)argv[0], fa, attr, a, e);
            }
            if (r != 0) throw Error($"posix_spawn({exe})", r);
            spawned = true;
            return new PosixPty(master, pid);
        }
        finally
        {
            posix_spawn_file_actions_destroy(fa);
            posix_spawnattr_destroy(attr);
            NativeMemory.Free(fa);
            NativeMemory.Free(attr);
            NativeMemory.Free(sigs);
            foreach (var p in strings) Marshal.FreeCoTaskMem(p);
            if (!spawned) close(master);
        }
    }

    unsafe void ReadLoop()
    {
        var b = new byte[16 * 1024];
        try
        {
            while (true)
            {
                nint n;
                fixed (byte* p = b) n = read(_master, p, b.Length);
                if (n > 0)
                {
                    _out.Writer.TryWrite(b[..(int)n]);
                    continue;
                }
                // 0 か EIO(子側の口が全部閉じた)で終わり。EINTR だけは読み直す
                if (n < 0 && Marshal.GetLastPInvokeError() == Eintr) continue;
                break;
            }
        }
        finally
        {
            // 終了コードが取れてから終わりを知らせる(中継は読み終えたら ExitCode を見る)
            _exited.Wait(TimeSpan.FromSeconds(2));
            _out.Writer.TryComplete();
        }
    }

    /// <summary>子が終わるのを待ち、終了コードを取る。シグナルで終わったときは 128 + シグナルの番号(シェルと同じ)</summary>
    unsafe void WaitExit()
    {
        int status;
        int r;
        do r = waitpid(ProcessId, &status, 0);
        while (r < 0 && Marshal.GetLastPInvokeError() == Eintr);
        Volatile.Write(ref _exitCode, r < 0 ? -1 : (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f));
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
    {
        var b = _rest;
        _rest = null;
        if (b is null)
        {
            if (!await _out.Reader.WaitToReadAsync(ct)) return 0;
            b = await _out.Reader.ReadAsync(ct);
        }
        var n = Math.Min(b.Length, buf.Length);
        b.AsSpan(0, n).CopyTo(buf.Span);
        if (n < b.Length) _rest = b[n..];
        return n;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        // pty への書き込みは端末の入力の溜めに入るだけで、ふつうはすぐ返る
        unsafe
        {
            using var pin = data.Pin();
            var p = (byte*)pin.Pointer;
            var left = data.Length;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                var n = write(_master, p, left);
                if (n < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Eintr) continue;
                    throw new IOException($"write: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
                }
                p += n;
                left -= (int)n;
            }
        }
        return ValueTask.CompletedTask;
    }

    public unsafe void Resize(int cols, int rows)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // 子のフォアグラウンドのプロセスグループに SIGWINCH が届く
        var size = new Winsize { Rows = (ushort)rows, Cols = (ushort)cols };
        ioctl(_master, Tiocswinsz, &size);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // セッションを作ったので、プロセスグループの番号は子のプロセス ID と同じ。孫ごと止める
        if (ExitCode is null) kill(-ProcessId, Sigkill);
        await Settle(_exited);
        await Settle(_reader);
        close(_master);
    }

    static async Task Settle(Task t)
    {
        try { await t.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { }
    }

    static void Check(int r, string what)
    {
        if (r != 0) throw Error(what, r);
    }

    static IOException Error(string what, int? errno = null) =>
        new($"{what}: {Marshal.GetPInvokeErrorMessage(errno ?? Marshal.GetLastPInvokeError())}");

    // ---- libc(Linux の x64 / arm64 の glibc)----

    const int ORdwr = 0x2, ONoctty = 0x100, OCloexec = 0x80000;
    const int Eintr = 4;
    const int Sigkill = 9;
    const ulong Tiocswinsz = 0x5414;
    const int PosixSpawnSetsigdef = 0x04, PosixSpawnSetsigmask = 0x08, PosixSpawnSetsid = 0x80;
    // glibc の posix_spawn_file_actions_t(80 バイト)・posix_spawnattr_t(336 バイト)・sigset_t(128 バイト)より大きく取る
    const nuint FileActionsSize = 256, SpawnAttrSize = 1024, SigsetSize = 256;

    [StructLayout(LayoutKind.Sequential)]
    struct Winsize
    {
        public ushort Rows, Cols, XPixel, YPixel;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int posix_openpt(int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int grantpt(int fd);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int unlockpt(int fd);

    [LibraryImport("libc")]
    private static unsafe partial int ptsname_r(int fd, byte* buf, nuint len);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int ioctl(int fd, ulong request, Winsize* size);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn_file_actions_init(void* actions);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn_file_actions_destroy(void* actions);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn_file_actions_addopen(void* actions, int fd, byte* path, int flags, uint mode);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn_file_actions_adddup2(void* actions, int fd, int newfd);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawnattr_init(void* attr);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawnattr_destroy(void* attr);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawnattr_setflags(void* attr, short flags);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawnattr_setsigmask(void* attr, void* sigmask);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawnattr_setsigdefault(void* attr, void* sigdefault);

    [LibraryImport("libc")]
    private static unsafe partial int sigemptyset(void* set);

    [LibraryImport("libc")]
    private static unsafe partial int sigfillset(void* set);

    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn(int* pid, byte* path, void* actions, void* attr, nint* argv, nint* envp);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int waitpid(int pid, int* status, int options);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint read(int fd, byte* buf, nint count);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint write(int fd, byte* buf, nint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int sig);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);
}
