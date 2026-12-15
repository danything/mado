namespace Mado.Tests;

[TestClass]
public class SignerTests
{
    static Signer New() => Signer.Open(Directory.CreateTempSubdirectory("mado-signer-").FullName);

    [TestMethod]
    public async Task 署名したものは読める()
    {
        var s = New();
        var t = s.Sign(new User("sub", "名前"), ApiJson.Default.User, 60);
        Assert.AreEqual(new User("sub", "名前"), s.Verify(t, ApiJson.Default.User));
    }

    [TestMethod]
    public async Task 中身を変えたら通さない()
    {
        var s = New();
        var t = s.Sign(new User("sub", "a"), ApiJson.Default.User, 60);
        var forged = New().Sign(new User("admin", "a"), ApiJson.Default.User, 60);
        Assert.IsNull(s.Verify(forged.Split('.')[0] + "." + t.Split('.')[1], ApiJson.Default.User));
        Assert.IsNull(s.Verify("garbage", ApiJson.Default.User));
        Assert.IsNull(s.Verify(null, ApiJson.Default.User));
    }

    [TestMethod]
    public async Task 期限が切れたら通さない()
    {
        var s = New();
        Assert.IsNull(s.Verify(s.Sign(new User("sub", "a"), ApiJson.Default.User, -1), ApiJson.Default.User));
    }

    [TestMethod]
    public async Task 壊れた鍵のファイルは作り直す()
    {
        var dir = Directory.CreateTempSubdirectory("mado-signer-").FullName;
        File.WriteAllBytes(Path.Combine(dir, "session.key"), new byte[5]);
        Signer.Open(dir);
        Assert.AreEqual(32, new FileInfo(Path.Combine(dir, "session.key")).Length);
    }

    [TestMethod]
    public async Task 鍵はファイルに残り次の起動でも同じ()
    {
        var dir = Directory.CreateTempSubdirectory("mado-signer-").FullName;
        var t = Signer.Open(dir).Sign(new User("sub", "a"), ApiJson.Default.User, 60);
        Assert.IsNotNull(Signer.Open(dir).Verify(t, ApiJson.Default.User));
    }

    [TestMethod]
    public async Task 戻る先は自分のところの絶対パスだけ()
    {
        Assert.AreEqual("/a?b=c", Oidc.SafeReturn("/a?b=c"));
        Assert.AreEqual("/", Oidc.SafeReturn("//evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("https://evil.example"));
        // ブラウザは \ を / として扱う
        Assert.AreEqual("/", Oidc.SafeReturn("/\\evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("/a\\b"));
        // タブや改行はブラウザが取り除くので、/\t/evil.example は //evil.example になる
        Assert.AreEqual("/", Oidc.SafeReturn("/\t/evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("/\n/evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn(null));
    }
}
