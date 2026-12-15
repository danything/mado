namespace Mado.Tests;

[TestClass]
public class RdCleanPathTests
{
    static byte[] Field(int n, byte[] v) => Der.Write(Der.Context(n), v);

    /// <summary>ブラウザ(web/rdp/rdcleanpath.ts)が送る形の要求(version / destination / proxy_auth / x224)</summary>
    static byte[] Request(byte[] x224) => Der.Write(Der.Sequence,
        Field(0, Der.WriteInteger(RdCleanPath.Version)),
        Field(2, Der.WriteUtf8("mado")),
        Field(3, Der.WriteUtf8("token")),
        Field(6, Der.WriteOctets(x224)));

    [TestMethod]
    public async Task 要求を読む()
    {
        var x224 = Enumerable.Range(0, 19).Select(i => (byte)i).ToArray();
        var parsed = RdCleanPath.Parse(Request(x224));
        Assert.IsNotNull(parsed);
        var (req, rest) = (parsed!.Value.Request, parsed.Value.Remaining);
        Assert.AreEqual(RdCleanPath.Version, req.Version);
        Assert.AreEqual("mado", req.Destination);
        Assert.AreEqual("token", req.ProxyAuth);
        Assert.IsTrue(req.X224!.SequenceEqual(x224));
        Assert.IsEmpty(rest);
    }

    [TestMethod]
    public async Task 分かれて届いたら揃うまで_null()
    {
        var whole = Request(new byte[19]);
        for (var i = 0; i < whole.Length; i++)
            Assert.IsNull(RdCleanPath.Parse(whole.AsMemory(0, i)));
        Assert.IsNotNull(RdCleanPath.Parse(whole));
    }

    [TestMethod]
    public async Task 後ろに続きがあれば残す()
    {
        var parsed = RdCleanPath.Parse((byte[])[.. Request(new byte[3]), 9, 9]);
        Assert.IsTrue(parsed!.Value.Remaining.ToArray().SequenceEqual(new byte[] { 9, 9 }));
    }

    [TestMethod]
    public async Task 応答は長い証明書でも長形式で書く()
    {
        var output = RdCleanPath.Response(new byte[19], [new byte[1500]], "127.0.0.1:3389");
        var outer = Der.Read(output)!.Value;
        Assert.AreEqual(Der.Sequence, outer.Tag);
        Assert.AreEqual(output.Length, outer.End);
        var tags = Der.ReadAll(outer.Value).Select(t => t.Tag).ToArray();
        Assert.IsTrue(tags.SequenceEqual(new[] { Der.Context(0), Der.Context(6), Der.Context(7), Der.Context(9) }));
    }

    [TestMethod]
    public async Task エラーは_1_に入る()
    {
        var output = RdCleanPath.Error(RdCleanPath.GeneralError, 401);
        var tags = Der.ReadAll(Der.Read(output)!.Value.Value).Select(t => t.Tag).ToArray();
        Assert.IsTrue(tags.SequenceEqual(new[] { Der.Context(0), Der.Context(1) }));
    }

    [TestMethod]
    public async Task INTEGER_は最小の長さで先頭が_0x80_以上なら_0x00_を足す()
    {
        Assert.IsTrue(Der.WriteInteger(RdCleanPath.Version).SequenceEqual(new byte[] { 0x02, 0x02, 0x0d, 0x3e }));
        Assert.IsTrue(Der.WriteInteger(0x80).SequenceEqual(new byte[] { 0x02, 0x02, 0x00, 0x80 }));
        Assert.IsTrue(Der.WriteInteger(0).SequenceEqual(new byte[] { 0x02, 0x01, 0x00 }));
    }

    [TestMethod]
    public async Task TPKT_を_1_つ読む()
    {
        var cc = new byte[] { 3, 0, 0, 19, 14, 0xd0, 0, 0, 0, 0, 0, 2, 0, 8, 0, 2, 0, 0, 0 };
        var read = await Relay.ReadTpkt(new MemoryStream([.. cc, 0xff]), CancellationToken.None);
        Assert.IsTrue(read.SequenceEqual(cc));
    }
}
