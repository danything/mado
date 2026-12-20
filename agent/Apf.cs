using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace Mado.Agent;

/// <summary>
/// ME との 1 つのメッセージの口(Linux の /dev/mei* の LME のクライアント。試験では偽の ME)。
/// ReadAsync と WriteAsync は 1 回で 1 つのメッセージ。MaxMessage は 1 つのメッセージの上限(接続のときに ME が返す)
/// </summary>
internal interface IMePort : IDisposable
{
    int MaxMessage { get; }
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken ct);
}

/// <summary>
/// APF(Intel AMT Port Forwarding。SSH の port forwarding を元にした形)で ME の WS-Man に 1 本つなぐ(docs/amt-local.md)。
/// 形は Intel の rpc-go(internal/lm)・go-wsman-messages(pkg/apf)・LMS(UNS/PortForwardingService)に合わせて書いた(Apache-2.0。コードは写していない)。
///
/// 1. こちらから PROTOCOL_VERSION を送る
/// 2. ME の要求に答える: PROTOCOL_VERSION には同じものを返し、SERVICE_REQUEST は受け、GLOBAL_REQUEST(tcpip-forward)は成功で返し、KEEPALIVE には答え、ME から開くチャンネルは断る
/// 3. ME が 16992 と 623 の tcpip-forward を知らせたら(623 は少し待つだけ)、チャンネルを 1 つ開く(forwarded-tcpip、宛先の port 16992)。16993 だけならローカルの TLS を強制した AMT なので断る
/// 4. あとは CHANNEL_DATA でバイトを運ぶ。送るのは相手の窓と MEI の最大長の小さいほうずつ。受けた分は WINDOW_ADJUST で返す
///
/// ME はチャンネルを閉じると APF の手順を捨てるので、1 つの口で開くチャンネルは 1 本だけ(閉じたら口ごと閉じる)
/// </summary>
internal sealed class ApfStream : Stream
{
    public const byte Disconnect = 1, ServiceRequest = 5, ServiceAccept = 6, GlobalRequest = 80, RequestSuccess = 81, RequestFailure = 82,
        ChannelOpen = 90, ChannelOpenConfirmation = 91, ChannelOpenFailure = 92, WindowAdjust = 93, ChannelData = 94, ChannelClose = 97,
        UserAuthRequest = 50, UserAuthSuccess = 52, ProtocolVersion = 192, KeepAliveRequest = 208, KeepAliveReply = 209;
    /// <summary>こちらの受けの窓。rpc-go と LMS と同じ大きさ</summary>
    public const uint RxWindow = 4096;
    const uint OurChannel = 1;
    /// <summary>ME が tcpip-forward を出し終えるまで待つ時間</summary>
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    /// <summary>16992 のあとに 623 の登録を待つ時間。来ないまま開くと、後から来る登録とチャンネルを開く要求がぶつかる(rpc-go と同じ考え)</summary>
    static readonly TimeSpan PairWait = TimeSpan.FromSeconds(1);
    const uint PairPort = 623;

    readonly IMePort me;
    readonly CancellationTokenSource stop = new();
    readonly Channel<byte[]> rx = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    readonly TaskCompletionSource<string?> forwarded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<string?> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource pair = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SemaphoreSlim sendGate = new(1, 1);
    readonly SemaphoreSlim windowChanged = new(0);
    readonly int port;
    Task? loop;
    uint meChannel;
    long txWindow;
    byte[]? pending;
    int pendingAt;
    bool closed;
    /// <summary>ME との口が終わった理由(終わっていなければ null)</summary>
    volatile string? ended;

    ApfStream(IMePort me, int port)
    {
        this.me = me;
        this.port = port;
    }

    /// <summary>ME の port(16992)へのチャンネルを開いて返す。開けなければ理由つきの IOException</summary>
    public static async Task<ApfStream> Open(IMePort me, int port, CancellationToken ct)
    {
        var s = new ApfStream(me, port);
        try
        {
            s.loop = Task.Run(s.ReadLoop, CancellationToken.None);
            await s.Send(VersionMessage(), ct);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(HandshakeTimeout);
            string? error;
            try { error = await s.forwarded.Task.WaitAsync(wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = $"ME が {port} の tcpip-forward を出さない"; }
            if (error is not null) throw new IOException(error);
            await Task.WhenAny(s.pair.Task, Task.Delay(PairWait, ct));
            ct.ThrowIfCancellationRequested();
            await s.Send(OpenMessage(port), ct);
            try { error = await s.opened.Task.WaitAsync(HandshakeTimeout, ct); }
            catch (TimeoutException) { error = "ME がチャンネルを開かない"; }
            if (error is not null) throw new IOException(error);
            return s;
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    static byte[] VersionMessage()
    {
        // 種類・major 1・minor 0・理由(9 は rpc-go と同じ)・UUID 16 バイト・予約 64 バイト
        var m = new byte[1 + 4 * 3 + 16 + 64];
        m[0] = ProtocolVersion;
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(1), 1);
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(9), 9);
        return m;
    }

    /// <summary>forwarded-tcpip のチャンネルを開く。宛先と元は ::1(rpc-go と同じ)</summary>
    static byte[] OpenMessage(int port)
    {
        var type = "forwarded-tcpip"u8;
        var addr = "::1"u8;
        var m = new List<byte> { ChannelOpen };
        Put(m, (uint)type.Length);
        m.AddRange(type);
        Put(m, OurChannel);
        Put(m, 0xFFFFFFFF);
        Put(m, RxWindow);
        Put(m, (uint)addr.Length);
        m.AddRange(addr);
        Put(m, (uint)port);
        Put(m, (uint)addr.Length);
        m.AddRange(addr);
        Put(m, 123);
        return [.. m];
    }

    static void Put(List<byte> m, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        m.AddRange(b);
    }

    static byte[] Message(byte type, params uint[] values)
    {
        var m = new byte[1 + 4 * values.Length];
        m[0] = type;
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(1 + 4 * i), values[i]);
        return m;
    }

    async Task Send(byte[] message, CancellationToken ct)
    {
        await sendGate.WaitAsync(ct);
        try { await me.WriteAsync(message, ct); }
        finally { sendGate.Release(); }
    }

    async Task ReadLoop()
    {
        var buf = new byte[Math.Max(me.MaxMessage, 4096)];
        string? reason = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var n = await me.ReadAsync(buf, stop.Token);
                if (n == 0) break;
                if (await Handle(buf.AsMemory(0, n)) is { } end)
                {
                    reason = end;
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        // 壊れたメッセージ(長さが合わないなど)も、口を閉じた理由にする。ここで止めないと読む側が待ち続ける
        catch (Exception e)
        {
            reason = e.Message;
        }
        reason ??= "ME との口が閉じた";
        ended = reason;
        forwarded.TrySetResult(reason);
        opened.TrySetResult(reason);
        rx.Writer.TryComplete();
        windowChanged.Release();
    }

    /// <summary>ME からの 1 つ。終わるときは理由を返す</summary>
    async Task<string?> Handle(ReadOnlyMemory<byte> m)
    {
        var s = m.Span;
        // 長さはメッセージより長くない(負や大きすぎる値は壊れたメッセージ)
        int Len(int at) => U32(at) is var v && v <= (uint)m.Length ? (int)v : throw new IOException("APF の長さが合わない");
        uint U32(int at) => at >= 0 && m.Length >= at + 4 ? BinaryPrimitives.ReadUInt32BigEndian(m.Span[at..]) : throw new IOException("APF のメッセージが短い");
        switch (s[0])
        {
            case ProtocolVersion:
                await Send(VersionMessage(), stop.Token);
                return null;
            case ServiceRequest:
            {
                var len = Len(1);
                if (s.Length < 5 + len) throw new IOException("APF のメッセージが短い");
                var reply = new byte[5 + len];
                reply[0] = ServiceAccept;
                s[1..(5 + len)].CopyTo(reply.AsSpan(1));
                await Send(reply, stop.Token);
                return null;
            }
            case GlobalRequest:
            {
                var len = Len(1);
                if (s.Length < 5 + len + 1) throw new IOException("APF のメッセージが短い");
                var name = Encoding.ASCII.GetString(s.Slice(5, len));
                var at = 5 + len;
                var wantReply = s[at] != 0;
                var addrLen = Len(at + 1);
                var fwdPort = U32(at + 5 + addrLen);
                if (name == "tcpip-forward")
                {
                    if (wantReply) await Send(Message(RequestSuccess, fwdPort), stop.Token);
                    if (fwdPort == port) forwarded.TrySetResult(null);
                    else if (fwdPort == PairPort) pair.TrySetResult();
                    else if (fwdPort == 16993 && port == 16992)
                        forwarded.TrySetResult("ME がローカルの TLS を強制している(16993 だけ)。中からの道は 16992 だけを扱う");
                }
                else if (wantReply)
                {
                    await Send(name == "cancel-tcpip-forward" ? [RequestSuccess] : [RequestFailure], stop.Token);
                }
                return null;
            }
            case UserAuthRequest:
                // ローカルの LME では認証しない(LMS と同じく成功で返す)
                await Send([UserAuthSuccess], stop.Token);
                return null;
            case KeepAliveRequest:
                await Send(Message(KeepAliveReply, U32(1)), stop.Token);
                return null;
            case ChannelOpenConfirmation:
                if (U32(1) != OurChannel) return null;
                meChannel = U32(5);
                Interlocked.Exchange(ref txWindow, U32(9));
                opened.TrySetResult(null);
                return null;
            case ChannelOpenFailure:
                if (U32(1) != OurChannel) return null;
                opened.TrySetResult($"ME がチャンネルを断った(理由 {U32(5)})");
                return null;
            case WindowAdjust:
                if (U32(1) != OurChannel) return null;
                Interlocked.Add(ref txWindow, U32(5));
                windowChanged.Release();
                return null;
            case ChannelData:
            {
                if (U32(1) != OurChannel) return null;
                var len = Len(5);
                if (s.Length < 9 + len) throw new IOException("APF のメッセージが短い");
                if (len > 0) rx.Writer.TryWrite(s.Slice(9, len).ToArray());
                return null;
            }
            case ChannelClose:
                if (U32(1) != OurChannel) return null;
                return "ME がチャンネルを閉じた";
            case ChannelOpen:
            {
                // ME から開くチャンネル(WS-Man のイベントなど)は受けない。ホストの網へ出る中継にはならない
                var len = Len(1);
                await Send(Message(ChannelOpenFailure, U32(5 + len), 1, 0, 0), stop.Token);
                return null;
            }
            case Disconnect:
                return $"ME が切った(理由 {U32(1)})";
            default:
                // 知らない要求は読み飛ばす(LMS と同じ)
                return null;
        }
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (pending is null)
        {
            if (!await rx.Reader.WaitToReadAsync(ct) || !rx.Reader.TryRead(out pending)) return 0;
            pendingAt = 0;
            // 受け取った分だけ ME の窓を戻す
            await Send(Message(WindowAdjust, meChannel, (uint)pending.Length), ct);
        }
        var n = Math.Min(buffer.Length, pending.Length - pendingAt);
        pending.AsMemory(pendingAt, n).CopyTo(buffer);
        pendingAt += n;
        if (pendingAt == pending.Length) pending = null;
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        // 頭 9 バイト(種類・相手のチャンネル・長さ)
        var max = Math.Max(1, me.MaxMessage - 9);
        while (!buffer.IsEmpty)
        {
            if (ended is { } why) throw new IOException(why);
            long window;
            while ((window = Interlocked.Read(ref txWindow)) <= 0)
            {
                if (ended is { } why2) throw new IOException(why2);
                await windowChanged.WaitAsync(ct);
            }
            var n = (int)Math.Min(Math.Min(buffer.Length, max), window);
            var m = new byte[9 + n];
            m[0] = ChannelData;
            BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(1), meChannel);
            BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(5), (uint)n);
            buffer[..n].CopyTo(m.AsMemory(9));
            Interlocked.Add(ref txWindow, -n);
            await Send(m, ct);
            buffer = buffer[n..];
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (!closed)
        {
            closed = true;
            if (opened.Task is { IsCompletedSuccessfully: true, Result: null } && loop is { IsCompleted: false })
                try { await Send(Message(ChannelClose, meChannel), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException) { }
            stop.Cancel();
            me.Dispose();
            if (loop is not null)
                try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { }
            stop.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}
