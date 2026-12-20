using System.Runtime.InteropServices;

namespace Mado.Agent;

/// <summary>
/// Linux の MEI(/dev/mei*)の LME のクライアント。ME の WS-Man に APF で届く口(ApfStream)。docs/amt-local.md。
/// 開いて IOCTL_MEI_CONNECT_CLIENT で LME の GUID につなぐ。1 回の read / write で 1 つのメッセージ。
/// read は poll で待ち、取り消しを 0.2 秒ごとに見る(閉じても止まらない read で固まらないように)
/// </summary>
internal sealed partial class Mei : IMePort
{
    /// <summary>LME(Local Manageability Engine)のクライアントの GUID</summary>
    public static readonly Guid Lme = new("6733a4db-0476-4e7b-b3af-bcfc29bee7a7");
    /// <summary>探す場所。Arc の GSC など MEI がほかにもあるので、順に開いて LME につながるものを使う(rpc-go・LMS と同じ)</summary>
    public static readonly string[] Paths = ["/dev/mei0", "/dev/mei1", "/dev/mei2", "/dev/mei3"];

    const uint IoctlConnectClient = 0xC0104801;
    const int ORdwr = 2, OCloexec = 0x80000;
    const short PollIn = 1;

    int fd;
    public int MaxMessage { get; }

    Mei(int fd, int max)
    {
        this.fd = fd;
        MaxMessage = max;
    }

    /// <summary>LME につながる MEI を探して開く。無ければ理由つきの IOException</summary>
    public static Mei Open()
    {
        if (!OperatingSystem.IsLinux()) throw new IOException("MEI は Linux だけ");
        var errors = new List<string>();
        foreach (var path in Paths)
        {
            if (!File.Exists(path)) continue;
            var fd = open(path, ORdwr | OCloexec);
            if (fd < 0)
            {
                errors.Add($"{path}: 開けない(errno {Marshal.GetLastPInvokeError()})");
                continue;
            }
            Span<byte> data = stackalloc byte[16];
            Lme.TryWriteBytes(data);
            int r;
            unsafe
            {
                fixed (byte* p = data) r = ioctl(fd, IoctlConnectClient, p);
            }
            if (r < 0)
            {
                errors.Add($"{path}: LME が無い(errno {Marshal.GetLastPInvokeError()})");
                close(fd);
                continue;
            }
            var max = BitConverter.ToInt32(data);
            return new Mei(fd, max > 0 ? max : 4096);
        }
        throw new IOException(errors.Count == 0 ? "MEI が無い(/dev/mei*)" : string.Join("、", errors));
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var ready = await Task.Run(() => Poll(200), ct);
            if (!ready) continue;
            return await Task.Run(() => Read(buffer), ct);
        }
    }

    bool Poll(int ms)
    {
        var p = new PollFd { Fd = Fd, Events = PollIn };
        var r = poll(ref p, 1, ms);
        if (r < 0) throw new IOException($"MEI の poll に失敗(errno {Marshal.GetLastPInvokeError()})");
        return r > 0;
    }

    unsafe int Read(Memory<byte> buffer)
    {
        using var h = buffer.Pin();
        var n = read(Fd, h.Pointer, buffer.Length);
        if (n < 0) throw new IOException($"MEI の read に失敗(errno {Marshal.GetLastPInvokeError()})");
        return (int)n;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        if (message.Length > MaxMessage) throw new IOException($"MEI の 1 つのメッセージは {MaxMessage} バイトまで");
        unsafe
        {
            using var h = message.Pin();
            var n = write(Fd, h.Pointer, message.Length);
            if (n != message.Length) throw new IOException($"MEI の write に失敗(errno {Marshal.GetLastPInvokeError()})");
        }
        return ValueTask.CompletedTask;
    }

    int Fd => fd >= 0 ? fd : throw new ObjectDisposedException(nameof(Mei));

    public void Dispose()
    {
        var f = Interlocked.Exchange(ref fd, -1);
        if (f >= 0) close(f);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int ioctl(int fd, nuint request, void* arg);
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint read(int fd, void* buf, nint count);
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint write(int fd, void* buf, nint count);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(ref PollFd fds, nuint nfds, int timeout);
}
