using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using static Mado.Agent.Rtc;

namespace Mado.Agent;

/// <summary>
/// ブラウザの offer 1 つに答える PeerConnection と、その上の DataChannel `rdp` 1 本。docs/agent.md の「流れ」。
/// DataChannel が開いたら IRelayChannel として Relay.Run に渡す(proxy_auth は見ない。つなぐのは 127.0.0.1 の RDP だけ)。
///
/// - offer の a=fingerprint と DTLS の証明書を libdatachannel が比べるので、つながるのは offer を作ったブラウザだけ
/// - 受けるのは `rdp` という名前の 1 本目だけ。ほかは閉じる
/// - 送るのは 16 KiB ずつ。libdatachannel に溜まった分が HighWater を超えたら、LowWater まで減ったという知らせを待つ
/// </summary>
internal sealed class RtcPeer : IRelayChannel, IDisposable
{
    /// <summary>1 つのメッセージの大きさ。ブラウザの間で確実に通る</summary>
    public const int Chunk = 16 * 1024;
    const int HighWater = 1024 * 1024, LowWater = 256 * 1024;
    /// <summary>STUN の候補が来てから、ほかの候補(IPv6 など)を待つ時間</summary>
    static readonly TimeSpan ReflexiveGrace = TimeSpan.FromMilliseconds(300);

    readonly int pc;
    readonly Action<string> log;
    GCHandle self;
    int dc = -1;
    readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>STUN の候補(外から見た住所)が 1 つ来た</summary>
    readonly TaskCompletionSource reflexive = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Channel<byte[]> inbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    ReadOnlyMemory<byte> leftover;
    TaskCompletionSource? low;
    volatile bool closed;
    int disposed;
    /// <summary>受けなかった DataChannel。Dispose で消す</summary>
    readonly System.Collections.Concurrent.ConcurrentBag<int> rejected = [];

    RtcPeer(int pc, Action<string> log)
    {
        this.pc = pc;
        this.log = log;
    }

    /// <summary>PeerConnection を作る。stun は "stun:host:port" の並び(空なら同じ網の候補だけ)</summary>
    public static unsafe RtcPeer Create(IReadOnlyList<string> stun, Action<string> log)
    {
        var urls = stun.Select(s => Marshal.StringToCoTaskMemUTF8(s)).ToArray();
        try
        {
            int pc;
            fixed (nint* servers = urls)
            {
                var config = new Configuration { IceServers = (byte**)servers, IceServersCount = urls.Length };
                pc = rtcCreatePeerConnection(&config);
            }
            if (pc < 0) throw new IOException($"PeerConnection を作れない ({pc})");
            var peer = new RtcPeer(pc, log);
            peer.self = GCHandle.Alloc(peer);
            var ptr = GCHandle.ToIntPtr(peer.self);
            rtcSetUserPointer(pc, ptr);
            rtcSetStateChangeCallback(pc, &OnState);
            rtcSetGatheringStateChangeCallback(pc, &OnGathering);
            rtcSetLocalCandidateCallback(pc, &OnCandidate);
            rtcSetDataChannelCallback(pc, &OnDataChannel);
            return peer;
        }
        finally
        {
            foreach (var u in urls) Marshal.FreeCoTaskMem(u);
        }
    }

    /// <summary>
    /// offer を入れて answer を作り、候補を集めて、候補ごとの SDP を返す。揃うか、STUN の候補が来てから ReflexiveGrace 経つか、
    /// gatherTimeout が過ぎるまで待つ(STUN が遅れて返らないことがあり、揃うのを待つと 10 秒かかった)
    /// </summary>
    public async Task<string> Answer(string offer, TimeSpan gatherTimeout, CancellationToken ct)
    {
        var r = rtcSetRemoteDescription(pc, offer, "offer");
        if (r < 0) throw new IOException($"offer を読めない ({r})");
        var reflexiveThenGrace = reflexive.Task.ContinueWith(_ => Task.Delay(ReflexiveGrace, ct), ct, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        try { await Task.WhenAny(gathered.Task, reflexiveThenGrace).WaitAsync(gatherTimeout, ct); }
        // 揃わなくても、集まった候補で答える(STUN が返らないときなど)
        catch (TimeoutException) { log("rtc: 候補が揃う前に答える"); }
        return LocalDescription() ?? throw new IOException("answer を作れない");
    }

    unsafe string? LocalDescription()
    {
        var id = pc;
        return ReadString((p, n) => rtcGetLocalDescription(id, (byte*)p, n), AgentProtocol.MaxMessage / 2);
    }

    static unsafe int SendPart(int id, ReadOnlySpan<byte> part)
    {
        fixed (byte* p = part) return rtcSendMessage(id, p, part.Length);
    }

    /// <summary>DataChannel `rdp` が開くのを待つ</summary>
    public Task WaitOpen(TimeSpan timeout, CancellationToken ct) => opened.Task.WaitAsync(timeout, ct);

    static RtcPeer? Of(nint ptr) => ptr == 0 ? null : GCHandle.FromIntPtr(ptr).Target as RtcPeer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnState(int pc, int state, nint ptr)
    {
        try
        {
            if (state is StateDisconnected or StateFailed or StateClosed) Of(ptr)?.End();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnGathering(int pc, int state, nint ptr)
    {
        try
        {
            if (state == GatheringComplete) Of(ptr)?.gathered.TrySetResult();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnCandidate(int pc, byte* candidate, byte* mid, nint ptr)
    {
        try
        {
            if (Marshal.PtrToStringUTF8((nint)candidate)?.Contains(" typ srflx", StringComparison.Ordinal) == true)
                Of(ptr)?.reflexive.TrySetResult();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnDataChannel(int pc, int dc, nint ptr)
    {
        try
        {
            if (Of(ptr) is { } peer) peer.Accept(dc, ptr);
            else rtcClose(dc);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnMessage(int id, byte* message, int size, nint ptr)
    {
        try
        {
            // size が負なら文字列のメッセージ。RDP はバイナリだけなので捨てる
            if (size > 0 && Of(ptr) is { } peer) peer.inbox.Writer.TryWrite(new ReadOnlySpan<byte>(message, size).ToArray());
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnClosed(int id, nint ptr)
    {
        try { Of(ptr)?.End(); }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnError(int id, byte* error, nint ptr)
    {
        try
        {
            if (Of(ptr) is not { } peer) return;
            peer.log($"rtc: {Marshal.PtrToStringUTF8((nint)error)}");
            peer.End();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnLow(int id, nint ptr)
    {
        try
        {
            if (Of(ptr) is { } peer) Volatile.Read(ref peer.low)?.TrySetResult();
        }
        catch { }
    }

    unsafe void Accept(int channel, nint ptr)
    {
        var label = ReadString((p, n) => rtcGetDataChannelLabel(channel, (byte*)p, n), 256);
        if (label != AgentProtocol.RtcLabel || Interlocked.CompareExchange(ref dc, channel, -1) != -1)
        {
            log($"rtc: DataChannel {label} は受けない");
            rtcClose(channel);
            rejected.Add(channel);
            return;
        }
        rtcSetUserPointer(channel, ptr);
        rtcSetMessageCallback(channel, &OnMessage);
        rtcSetClosedCallback(channel, &OnClosed);
        rtcSetErrorCallback(channel, &OnError);
        rtcSetBufferedAmountLowThreshold(channel, LowWater);
        rtcSetBufferedAmountLowCallback(channel, &OnLow);
        // 相手が作った DataChannel は、知らせが来たときにはもう開いている
        opened.TrySetResult();
    }

    /// <summary>閉じた。読む側には 0 を、送って待っている側には例外を返す</summary>
    void End()
    {
        closed = true;
        inbox.Writer.TryComplete();
        opened.TrySetException(new IOException("DataChannel が開く前に閉じた"));
        Volatile.Read(ref low)?.TrySetResult();
    }

    public async ValueTask<int> ReceiveAsync(Memory<byte> buf, CancellationToken ct)
    {
        if (leftover.IsEmpty)
        {
            try { leftover = await inbox.Reader.ReadAsync(ct); }
            catch (ChannelClosedException) { return 0; }
        }
        var n = Math.Min(buf.Length, leftover.Length);
        leftover[..n].CopyTo(buf);
        leftover = leftover[n..];
        return n;
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var id = dc;
        if (id < 0) throw new InvalidOperationException("DataChannel がまだ無い");
        for (var at = 0; at < data.Length; at += Chunk)
        {
            if (closed) throw new IOException("DataChannel が閉じた");
            var part = data.Slice(at, Math.Min(Chunk, data.Length - at));
            var r = SendPart(id, part.Span);
            if (r < 0) throw new IOException($"DataChannel に送れない ({r})");
            // 溜まりすぎたら、減ったという知らせを待つ。知らせを待つ形にしてから数え直す(間に来た知らせを落とさない)
            while (!closed && rtcGetBufferedAmount(id) > HighWater)
            {
                var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref low, wait);
                if (closed || rtcGetBufferedAmount(id) <= HighWater) break;
                await wait.Task.WaitAsync(ct);
            }
        }
    }

    public Task CloseAsync(string reason, CancellationToken ct)
    {
        if (dc >= 0 && !closed) rtcClose(dc);
        End();
        return Task.CompletedTask;
    }

    /// <summary>
    /// DataChannel と PeerConnection を消す。呼び返しの中からは呼ばない(libdatachannel が呼び返しの終わりを待つ)。
    /// rtcDelete と rtcDeletePeerConnection が返った後は呼び返しが来ない(DOC.md)ので、そのあとで GCHandle を放す
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        End();
        if (dc >= 0) rtcDelete(dc);
        foreach (var id in rejected) rtcDelete(id);
        rtcDeletePeerConnection(pc);
        if (self.IsAllocated) self.Free();
    }
}
