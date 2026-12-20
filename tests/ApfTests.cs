using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Mado.Agent;

namespace Mado.Tests;

/// <summary>エージェントの APF(agent/Apf.cs)。偽の ME と、手順・窓・MEI の最大長・閉じ方を見る(docs/amt-local.md)</summary>
[TestClass]
public class ApfTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// 偽の ME。PROTOCOL_VERSION を受けたら、ME と同じく PROTOCOL_VERSION・SERVICE_REQUEST・tcpip-forward(ports)・KEEPALIVE を送る。
    /// チャンネルを開かれたら window で受け、届いたバイトを大文字にして返す。ホストが送ったメッセージを残す
    /// </summary>
    sealed class FakeMe(int maxMessage, uint window, uint[] ports, bool refuse = false) : IMePort
    {
        public const uint MeChannel = 5;
        readonly Channel<byte[]> toHost = Channel.CreateUnbounded<byte[]>();
        public readonly List<byte[]> FromHost = [];
        public uint HostWindow;
        public long Outstanding;
        public bool WindowExceeded;
        public int MaxMessage => maxMessage;

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (!await toHost.Reader.WaitToReadAsync(ct)) return 0;
            var m = await toHost.Reader.ReadAsync(ct);
            m.CopyTo(buffer);
            return m.Length;
        }

        void Send(byte[] m) => toHost.Writer.TryWrite(m);

        static byte[] Msg(byte type, params uint[] values)
        {
            var m = new byte[1 + 4 * values.Length];
            m[0] = type;
            for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(1 + 4 * i), values[i]);
            return m;
        }

        static byte[] Str(byte type, string s, params byte[] rest)
        {
            var b = Encoding.ASCII.GetBytes(s);
            var m = new byte[5 + b.Length + rest.Length];
            m[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(1), (uint)b.Length);
            b.CopyTo(m, 5);
            rest.CopyTo(m, 5 + b.Length);
            return m;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
        {
            var m = message.ToArray();
            lock (FromHost) FromHost.Add(m);
            if (m.Length > maxMessage) throw new IOException("MEI の最大長を超えた");
            uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(at));
            switch (m[0])
            {
                case ApfStream.ProtocolVersion when m.Length == 93:
                    if (FromHost.Count(x => x[0] == ApfStream.ProtocolVersion) == 1)
                    {
                        Send(m);
                        Send(Str(ApfStream.ServiceRequest, "pfwd@amt.intel.com"));
                        Send(Str(ApfStream.UserAuthRequest, ""));
                        foreach (var p in ports)
                        {
                            var rest = new byte[1 + 4 + 9 + 4];
                            rest[0] = 1;
                            BinaryPrimitives.WriteUInt32BigEndian(rest.AsSpan(1), 9);
                            "127.0.0.1"u8.CopyTo(rest.AsSpan(5));
                            BinaryPrimitives.WriteUInt32BigEndian(rest.AsSpan(14), p);
                            Send(Str(ApfStream.GlobalRequest, "tcpip-forward", rest));
                        }
                        Send(Msg(ApfStream.KeepAliveRequest, 0xC0FFEE));
                        // ME から開くチャンネル(WS-Man のイベントなど)。ホストは断る
                        var open = new byte[12];
                        BinaryPrimitives.WriteUInt32BigEndian(open, 77);
                        BinaryPrimitives.WriteUInt32BigEndian(open.AsSpan(4), 4096);
                        BinaryPrimitives.WriteUInt32BigEndian(open.AsSpan(8), 4096);
                        Send(Str(ApfStream.ChannelOpen, "forwarded-tcpip", open));
                    }
                    break;
                case ApfStream.ChannelOpen:
                {
                    var typeLen = (int)U32(1);
                    var type = Encoding.ASCII.GetString(m, 5, typeLen);
                    var at = 5 + typeLen;
                    var sender = U32(at);
                    HostWindow = U32(at + 8);
                    var addrLen = (int)U32(at + 12);
                    var port = U32(at + 16 + addrLen);
                    if (refuse || type != "forwarded-tcpip" || port != 16992) Send(Msg(ApfStream.ChannelOpenFailure, sender, 1, 0, 0));
                    else
                    {
                        Outstanding = window;
                        Send(Msg(ApfStream.ChannelOpenConfirmation, sender, MeChannel, window, 0xFFFFFFFF));
                    }
                    break;
                }
                case ApfStream.ChannelData:
                {
                    if (U32(1) != MeChannel) throw new IOException("相手のチャンネルが違う");
                    var len = (int)U32(5);
                    Outstanding -= len;
                    if (Outstanding < 0) WindowExceeded = true;
                    var data = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(m, 9, len).ToUpperInvariant());
                    // ホストの窓の分だけ返し、使い切ったら窓が戻るまで待つ(試験では窓より短い)
                    var reply = new byte[9 + data.Length];
                    reply[0] = ApfStream.ChannelData;
                    BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(1), 1);
                    BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(5), (uint)data.Length);
                    data.CopyTo(reply, 9);
                    Send(reply);
                    // 受けた分の窓を戻す
                    Outstanding += len;
                    Send(Msg(ApfStream.WindowAdjust, 1, (uint)len));
                    break;
                }
                case ApfStream.ChannelClose:
                    toHost.Writer.TryComplete();
                    break;
            }
            return ValueTask.CompletedTask;
        }

        /// <summary>ME の側からチャンネルを閉じる</summary>
        public void CloseChannel() => Send(Msg(ApfStream.ChannelClose, 1));

        public void SendRaw(byte[] m) => Send(m);

        public void Dispose() => toHost.Writer.TryComplete();
    }

    [TestMethod]
    public async Task 手順に答えてチャンネルを開き_窓と最大長を守って運ぶ()
    {
        var me = new FakeMe(maxMessage: 128, window: 40, ports: [16992, 623]);
        await using var s = await ApfStream.Open(me, 16992, TestContext.CancellationToken);
        var text = string.Concat(Enumerable.Repeat("abcdefghij", 20));
        await s.WriteAsync(Encoding.ASCII.GetBytes(text), TestContext.CancellationToken);
        var got = new MemoryStream();
        var buf = new byte[64];
        while (got.Length < text.Length)
        {
            var n = await s.ReadAsync(buf, TestContext.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
            Assert.AreNotEqual(0, n);
            got.Write(buf, 0, n);
        }
        Assert.AreEqual(text.ToUpperInvariant(), Encoding.ASCII.GetString(got.ToArray()));
        Assert.IsFalse(me.WindowExceeded);

        byte[][] sent;
        lock (me.FromHost) sent = [.. me.FromHost];
        // ホストから先に PROTOCOL_VERSION、ME の PROTOCOL_VERSION にも返す
        Assert.AreEqual(ApfStream.ProtocolVersion, sent[0][0]);
        Assert.AreEqual(2, sent.Count(m => m[0] == ApfStream.ProtocolVersion));
        // SERVICE_REQUEST には同じ名前で SERVICE_ACCEPT
        Assert.Contains(m => m[0] == ApfStream.ServiceAccept && Encoding.ASCII.GetString(m, 5, m.Length - 5) == "pfwd@amt.intel.com", sent);
        // tcpip-forward は 16992 も 623 も成功で返す(port を付けて)
        var ok = sent.Where(m => m[0] == ApfStream.RequestSuccess).Select(m => BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(1))).ToArray();
        Assert.AreSequenceEqual(new uint[] { 623, 16992 }, ok.Order().ToArray());
        // KEEPALIVE には cookie を返す
        Assert.Contains(m => m[0] == ApfStream.KeepAliveReply && BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(1)) == 0xC0FFEE, sent);
        // USERAUTH_REQUEST は成功で返す(LMS と同じ)
        Assert.Contains(m => m is [ApfStream.UserAuthSuccess], sent);
        // ME から開くチャンネルは断る
        Assert.Contains(m => m[0] == ApfStream.ChannelOpenFailure && BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(1)) == 77, sent);
        // 受けた分は窓を戻す
        Assert.Contains(m => m[0] == ApfStream.WindowAdjust && BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(1)) == FakeMe.MeChannel, sent);
        Assert.AreEqual(ApfStream.RxWindow, me.HostWindow);
        Assert.IsTrue(sent.All(m => m.Length <= 128));
    }

    [TestMethod]
    public async Task ローカルの_TLS_を強制した_ME_は断る()
    {
        var me = new FakeMe(4096, 4096, [16993, 664]);
        var e = await Assert.ThrowsExactlyAsync<IOException>(() => ApfStream.Open(me, 16992, TestContext.CancellationToken));
        Assert.Contains("TLS", e.Message);
    }

    [TestMethod]
    public async Task チャンネルを断られたら理由を返す()
    {
        var me = new FakeMe(4096, 4096, [16992, 623], refuse: true);
        var e = await Assert.ThrowsExactlyAsync<IOException>(() => ApfStream.Open(me, 16992, TestContext.CancellationToken));
        Assert.Contains("断った", e.Message);
    }

    [TestMethod]
    public async Task 壊れた長さのメッセージで口を閉じる()
    {
        var me = new FakeMe(4096, 4096, [16992, 623]);
        await using var s = await ApfStream.Open(me, 16992, TestContext.CancellationToken);
        // CHANNEL_DATA の長さが 0xFFFFFFF0(int では負)
        me.SendRaw([ApfStream.ChannelData, 0, 0, 0, 1, 0xFF, 0xFF, 0xFF, 0xF0]);
        var n = await s.ReadAsync(new byte[16], TestContext.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.AreEqual(0, n);
    }

    [TestMethod]
    public async Task ME_がチャンネルを閉じたら読み終わる()
    {
        var me = new FakeMe(4096, 4096, [16992, 623]);
        await using var s = await ApfStream.Open(me, 16992, TestContext.CancellationToken);
        me.CloseChannel();
        var n = await s.ReadAsync(new byte[16], TestContext.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.AreEqual(0, n);
        await Assert.ThrowsExactlyAsync<IOException>(() => s.WriteAsync("x"u8.ToArray(), TestContext.CancellationToken).AsTask());
    }
}
