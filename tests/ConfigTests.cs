using System.Security.Cryptography;

namespace Mado.Tests;

[TestClass]
public class ConfigTests
{
    const string Base = """
        "host": "md.example.com",
        "acme": { "email": "a@example.com" },
        "oidc": { "issuer": "https://idp.example.com", "client_id": "id", "client_secret": "s" }
        """;

    static Config Load(string json, string name = "mado.json")
    {
        var dir = Directory.CreateTempSubdirectory("mado-config-").FullName;
        var file = Path.Combine(dir, name);
        File.WriteAllText(file, json);
        return Config.Load(["--config", file]);
    }

    [TestMethod]
    public async Task targets_を省くとこのマシンだけ()
    {
        var c = Load($"{{ {Base} }}");
        Assert.HasCount(1, c.Targets);
        Assert.AreEqual(new Target("localhost", "127.0.0.1", 3389), c.Targets[0]);
        Assert.AreEqual("https://md.example.com", c.Origin);
        Assert.AreEqual(8788, c.StatusPort);
    }

    [TestMethod]
    public async Task name_の既定は_host_で_port_の既定は_3389()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "host": "10.0.0.20" }, { "name": "b", "host": "10.0.0.21", "port": 3390 }] }""");
        Assert.AreEqual(new Target("10.0.0.20", "10.0.0.20", 3389), c.Targets[0]);
        Assert.AreEqual(new Target("b", "10.0.0.21", 3390), c.Targets[1]);
    }

    [TestMethod]
    [DataRow("\"targets\": []", "1 つ以上")]
    [DataRow("\"targets\": [{ \"name\": \"a\" }]", "host が要る")]
    [DataRow("\"targets\": [{ \"host\": \"x\", \"port\": 70000 }]", "1〜65535")]
    [DataRow("\"targets\": [{ \"host\": \"x\" }, { \"host\": \"x\" }]", "重なっている")]
    public async Task targets_の間違いは起動時に止める(string bad, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, {bad} }}"));
        Assert.Contains(message, e.Message);
    }

    const string AgentTarget = """{ "name": "居間", "type": "agent", "key_sha256": "000102030405060708090a0b0c0d0e0f000102030405060708090a0b0c0d0e0f" }""";

    [TestMethod]
    public void 起こす先には_mac_と送るエージェントを書く()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "host": "10.0.0.20", "mac": "00:00:5e:00:53:01", "wake_via": "居間" }, {{AgentTarget}}] }""");
        Assert.AreEqual("00005E005301", c.Targets[0].Mac);
        Assert.AreEqual("居間", c.Targets[0].WakeVia);
        Assert.IsNull(c.Targets[1].Mac);
    }

    [TestMethod]
    [DataRow("""{ "host": "x", "mac": "00:00:5E" }""", "MAC アドレス")]
    [DataRow("""{ "host": "x", "wake_via": "居間" }""", "mac と一緒")]
    [DataRow("""{ "host": "x", "mac": "00:00:5E:00:53:01", "wake_via": "居ない" }""", "エージェントの名前")]
    [DataRow("""{ "type": "amt", "host": "x", "mac": "00:00:5E:00:53:01" }""", "電源オン")]
    [DataRow("""{ "name": "書斎", "type": "agent", "key_sha256": "000102030405060708090a0b0c0d0e0f000102030405060708090a0b0c0d0e0f", "mac": "00:00:5E:00:53:01", "wake_via": "書斎" }""", "ほかの PC")]
    public void 起こす設定の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($$"""{ {{Base}}, "targets": [{{target}}, {{AgentTarget}}] }"""));
        Assert.Contains(message, e.Message);
    }

    [TestMethod]
    [DataRow("", 443)]
    [DataRow(", \"webtransport\": true", 443)]
    [DataRow(", \"webtransport\": false", 0)]
    [DataRow(", \"webtransport\": { \"port\": 8443 }", 8443)]
    [DataRow(", \"webtransport\": { \"port\": 0 }", 0)]
    [DataRow(", \"listen\": { \"https\": 9443 }", 9443)]
    public async Task webtransport_は既定で_https_と同じ_port(string extra, int port)
    {
        Assert.AreEqual(port, Load($"{{ {Base}{extra} }}").WebTransportPort);
    }

    [TestMethod]
    [DataRow("", "stun:stun.cloudflare.com:3478")]
    [DataRow(", \"stun\": \"stun:stun.l.google.com:19302\"", "stun:stun.l.google.com:19302")]
    [DataRow(", \"stun\": [\"stun:a.example\", \"stun:[2001:db8::1]:3478\", \"stun:192.0.2.1:3478\"]", "stun:a.example stun:[2001:db8::1]:3478 stun:192.0.2.1:3478")]
    [DataRow(", \"stun\": \"\"", "")]
    [DataRow(", \"stun\": []", "")]
    public async Task stun_の既定は_Cloudflare_で空なら使わない(string extra, string want)
    {
        Assert.AreEqual(want, string.Join(' ', Load($"{{ {Base}{extra} }}").Stun!));
    }

    [TestMethod]
    [DataRow("\"turn:t.example:3478\"")]
    [DataRow("\"stun:\"")]
    [DataRow("\"stun:a.example:99999\"")]
    [DataRow("\"stun:a b\"")]
    [DataRow("\"stun:[::1\"")]
    [DataRow("[1]")]
    [DataRow("1")]
    public async Task stun_の間違いは起動時に止める(string bad)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"stun\": {bad} }}"));
        Assert.Contains("stun", e.Message);
    }

    [TestMethod]
    public async Task tls_が_off_なら_webtransport_は使わない()
    {
        Assert.AreEqual(0, Load($"{{ {Base}, \"tls\": \"off\" }}").WebTransportPort);
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"tls\": \"off\", \"webtransport\": {{ \"port\": 443 }} }}"));
        Assert.Contains("acme", e.Message);
        e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"webtransport\": 1 }}"));
        Assert.Contains("webtransport", e.Message);
    }

    [TestMethod]
    public async Task tls_が_proxy_なら_origin_は_https_で_ACME_も_webtransport_も使わない()
    {
        const string proxy = """
            "host": "md.example.com",
            "tls": "proxy",
            "listen": { "http": 8080 },
            "oidc": { "issuer": "https://idp.example.com", "client_id": "id", "client_secret": "s" }
            """;
        // 待ち受けの port は origin に入れない(外からは前のプロキシの 443 に来る)。acme.email は要らない
        var c = Load($"{{ {proxy} }}");
        Assert.AreEqual("https://md.example.com", c.Origin);
        Assert.AreEqual(8080, c.Listen.Http);
        Assert.AreEqual(0, c.WebTransportPort);
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {proxy}, \"webtransport\": true }}"));
        Assert.Contains("acme", e.Message);
        e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"tls\": \"https\" }}"));
        Assert.Contains("proxy", e.Message);
    }

    [TestMethod]
    public async Task 古い_TOML_には_JSON_に変わったと言う()
    {
        var e = Assert.Throws<ConfigException>(() => Load("host = \"x\"", "mado.toml"));
        Assert.Contains("JSON", e.Message);
    }

    [TestMethod]
    public async Task 読めない_JSON_はファイル名つきで止める()
    {
        var e = Assert.Throws<ConfigException>(() => Load("{ host: ", "broken.json"));
        Assert.Contains("broken.json", e.Message);
    }

    [TestMethod]
    public async Task client_secret_file_の_1_行目を読む()
    {
        var dir = Directory.CreateTempSubdirectory("mado-config-").FullName;
        File.WriteAllText(Path.Combine(dir, "secret.txt"), "s3cret\nignored\n");
        var file = Path.Combine(dir, "mado.json");
        File.WriteAllText(file, """
            { "host": "h", "acme": { "email": "a@b" },
              "oidc": { "issuer": "https://i", "client_id": "c", "client_secret_file": "secret.txt" } }
            """);
        Assert.AreEqual("s3cret", Config.Load(["--config", file]).Oidc.ClientSecret);
    }

    [TestMethod]
    [DataRow("/", "https://md.example.com/")]
    [DataRow("/login?to=%2Fx", "https://md.example.com/login?to=%2Fx")]
    [DataRow("/a%20b?q=1&r=%3F", "https://md.example.com/a%20b?q=1&r=%3F")]
    [DataRow("/@evil.example", "https://md.example.com/@evil.example")]
    public async Task SameOrigin_はパスとクエリを付ける(string pathAndQuery, string expected) =>
        Assert.AreEqual(expected, Config.SameOrigin("https://md.example.com", pathAndQuery));

    [TestMethod]
    public async Task SameOrigin_はポートを残す() =>
        Assert.AreEqual("https://md.example.com:8443/x?y", Config.SameOrigin("https://md.example.com:8443", "/x?y"));

    [TestMethod]
    [DataRow("//evil.example/x")]
    [DataRow("https://evil.example/")]
    [DataRow("http://md.example.com/")]
    [DataRow("https://md.example.com:444/")]
    public async Task SameOrigin_は外を指したら_origin_の根にする(string pathAndQuery) =>
        Assert.AreEqual("https://md.example.com/", Config.SameOrigin("https://md.example.com", pathAndQuery));

    [TestMethod]
    public async Task AMT_の先は_tls_で_port_が決まる()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "pc", "host": "10.0.0.20" }, { "name": "z", "type": "amt", "host": "10.10.0.3" }, { "name": "t", "type": "amt", "host": "10.10.0.4", "tls": true, "cert_sha256": "ab:CD {{new string('0', 60)}}" }] }""");
        Assert.AreEqual(new Target("pc", "10.0.0.20", 3389), c.Targets[0]);
        Assert.AreEqual(new Target("z", "10.10.0.3", 16992, TargetKind.Amt), c.Targets[1]);
        Assert.AreEqual(16994, c.Targets[1].RedirectPort);
        Assert.AreEqual("amt", c.Targets[1].Type);
        Assert.AreEqual(new Target("t", "10.10.0.4", 16993, TargetKind.Amt, true, "ABCD" + new string('0', 60)), c.Targets[2]);
        Assert.AreEqual(16995, c.Targets[2].RedirectPort);
    }

    [TestMethod]
    public async Task RDP_と_AMT_の先は種類で引き分ける()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "pc", "host": "10.0.0.20" }, { "name": "z", "type": "amt", "host": "10.10.0.3" }] }""");
        Assert.AreEqual("pc", c.Rdp("pc")?.Name);
        Assert.IsNull(c.Rdp("z"));
        Assert.AreEqual("z", c.Amt("z")?.Name);
        Assert.IsNull(c.Amt("pc"));
        Assert.IsNull(c.Amt("10.10.0.3"));
        Assert.IsNull(c.Amt(null));
    }

    [TestMethod]
    public async Task エージェントの先は名前と鍵の_SHA_256_だけで_RDP_の中継に出る()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "OD00", "type": "agent", "key_sha256": "{{new string('a', 64)}}" }] }""");
        Assert.AreEqual(new Target("OD00", "", 0, TargetKind.Agent, KeySha256: new string('A', 64)), c.Targets[0]);
        Assert.AreEqual("agent", c.Targets[0].Type);
        Assert.AreEqual(TargetKind.Agent, c.Rdp("OD00")?.Kind);
        Assert.AreEqual("OD00", c.Agent("OD00")?.Name);
        Assert.IsNull(c.Amt("OD00"));
    }

    [TestMethod]
    [DataRow("{ \"name\": \"a\", \"type\": \"agent\" }", "key_sha256 が要る")]
    [DataRow("{ \"name\": \"a\", \"type\": \"agent\", \"key_sha256\": \"zz\" }", "key_sha256 が要る")]
    [DataRow("{ \"type\": \"agent\", \"key_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "name が要る")]
    [DataRow("{ \"name\": \"a\", \"type\": \"agent\", \"host\": \"x\", \"key_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "name と key_sha256 だけ")]
    [DataRow("{ \"host\": \"x\", \"key_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "type が agent か amt のときだけ")]
    public async Task エージェントの先の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"targets\": [{target}] }}"));
        Assert.Contains(message, e.Message);
    }

    [TestMethod]
    [DataRow("{ \"host\": \"x\", \"type\": \"vnc\" }", "rdp・amt・talos")]
    [DataRow("{ \"host\": \"x\", \"type\": \"amt\", \"port\": 16992 }", "port は書かない")]
    [DataRow("{ \"host\": \"x\", \"type\": \"amt\", \"cert_sha256\": \"zz\" }", "64 文字")]
    [DataRow("{ \"host\": \"x\", \"type\": \"amt\", \"cert_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "tls が true のときだけ")]
    [DataRow("{ \"host\": \"x\", \"tls\": true }", "type が amt のときだけ")]
    public async Task AMT_の先の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"targets\": [{target}] }}"));
        Assert.Contains(message, e.Message);
    }

    /// <summary>
    /// 中継のトークンは先の名前だけを持つ。AMT の先のトークンを RDP の中継に出しても、使う側が種類で引くのでつながらない。
    /// 使い捨てで、別のユーザーには使えない
    /// </summary>
    [TestMethod]
    public async Task 中継のトークンは使い捨てで種類の違う中継には使えない()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "pc", "host": "10.0.0.20" }, { "name": "z", "type": "amt", "host": "10.10.0.3" }] }""");
        var tokens = new RelayTokens(new Signer(RandomNumberGenerator.GetBytes(32)), 60);
        var token = tokens.Issue(new RelayToken("u1", "z", "j1", "u"));
        Assert.IsNull(tokens.Consume(token, "u2"));
        var t = tokens.Consume(token, "u1");
        Assert.AreEqual("z", t?.Target);
        Assert.IsNull(c.Rdp(t!.Target));
        Assert.AreEqual("10.10.0.3", c.Amt(t.Target)?.Host);
        Assert.IsNull(tokens.Consume(token, "u1"));
        // 別の鍵で署名したものは通らない
        var other = new RelayTokens(new Signer(RandomNumberGenerator.GetBytes(32)), 60).Issue(new RelayToken("u1", "z", "j2"));
        Assert.IsNull(tokens.Consume(other, "u1"));
    }
}
