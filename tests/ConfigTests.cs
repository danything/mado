using System.Security.Cryptography;

namespace Mado.Tests;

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

    [Test]
    public async Task targets_を省くとこのマシンだけ()
    {
        var c = Load($"{{ {Base} }}");
        await Assert.That(c.Targets.Count).IsEqualTo(1);
        await Assert.That(c.Targets[0]).IsEqualTo(new Target("localhost", "127.0.0.1", 3389));
        await Assert.That(c.Origin).IsEqualTo("https://md.example.com");
        await Assert.That(c.StatusPort).IsEqualTo(8788);
    }

    [Test]
    public async Task name_の既定は_host_で_port_の既定は_3389()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "host": "10.0.0.20" }, { "name": "b", "host": "10.0.0.21", "port": 3390 }] }""");
        await Assert.That(c.Targets[0]).IsEqualTo(new Target("10.0.0.20", "10.0.0.20", 3389));
        await Assert.That(c.Targets[1]).IsEqualTo(new Target("b", "10.0.0.21", 3390));
    }

    [Test]
    [Arguments("\"targets\": []", "1 つ以上")]
    [Arguments("\"targets\": [{ \"name\": \"a\" }]", "host が要る")]
    [Arguments("\"targets\": [{ \"host\": \"x\", \"port\": 70000 }]", "1〜65535")]
    [Arguments("\"targets\": [{ \"host\": \"x\" }, { \"host\": \"x\" }]", "重なっている")]
    public async Task targets_の間違いは起動時に止める(string bad, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, {bad} }}"));
        await Assert.That(e.Message).Contains(message);
    }

    [Test]
    [Arguments("", 443)]
    [Arguments(", \"webtransport\": true", 443)]
    [Arguments(", \"webtransport\": false", 0)]
    [Arguments(", \"webtransport\": { \"port\": 8443 }", 8443)]
    [Arguments(", \"webtransport\": { \"port\": 0 }", 0)]
    [Arguments(", \"listen\": { \"https\": 9443 }", 9443)]
    public async Task webtransport_は既定で_https_と同じ_port(string extra, int port)
    {
        await Assert.That(Load($"{{ {Base}{extra} }}").WebTransportPort).IsEqualTo(port);
    }

    [Test]
    [Arguments("", "stun:stun.cloudflare.com:3478")]
    [Arguments(", \"stun\": \"stun:stun.l.google.com:19302\"", "stun:stun.l.google.com:19302")]
    [Arguments(", \"stun\": [\"stun:a.example\", \"stun:[2001:db8::1]:3478\", \"stun:192.0.2.1:3478\"]", "stun:a.example stun:[2001:db8::1]:3478 stun:192.0.2.1:3478")]
    [Arguments(", \"stun\": \"\"", "")]
    [Arguments(", \"stun\": []", "")]
    public async Task stun_の既定は_Cloudflare_で空なら使わない(string extra, string want)
    {
        await Assert.That(string.Join(' ', Load($"{{ {Base}{extra} }}").Stun!)).IsEqualTo(want);
    }

    [Test]
    [Arguments("\"turn:t.example:3478\"")]
    [Arguments("\"stun:\"")]
    [Arguments("\"stun:a.example:99999\"")]
    [Arguments("\"stun:a b\"")]
    [Arguments("\"stun:[::1\"")]
    [Arguments("[1]")]
    [Arguments("1")]
    public async Task stun_の間違いは起動時に止める(string bad)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"stun\": {bad} }}"));
        await Assert.That(e.Message).Contains("stun");
    }

    [Test]
    public async Task tls_が_off_なら_webtransport_は使わない()
    {
        await Assert.That(Load($"{{ {Base}, \"tls\": \"off\" }}").WebTransportPort).IsEqualTo(0);
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"tls\": \"off\", \"webtransport\": {{ \"port\": 443 }} }}"));
        await Assert.That(e.Message).Contains("acme");
        e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"webtransport\": 1 }}"));
        await Assert.That(e.Message).Contains("webtransport");
    }

    [Test]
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
        await Assert.That(c.Origin).IsEqualTo("https://md.example.com");
        await Assert.That(c.Listen.Http).IsEqualTo(8080);
        await Assert.That(c.WebTransportPort).IsEqualTo(0);
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {proxy}, \"webtransport\": true }}"));
        await Assert.That(e.Message).Contains("acme");
        e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"tls\": \"https\" }}"));
        await Assert.That(e.Message).Contains("proxy");
    }

    [Test]
    public async Task 古い_TOML_には_JSON_に変わったと言う()
    {
        var e = Assert.Throws<ConfigException>(() => Load("host = \"x\"", "mado.toml"));
        await Assert.That(e.Message).Contains("JSON");
    }

    [Test]
    public async Task 読めない_JSON_はファイル名つきで止める()
    {
        var e = Assert.Throws<ConfigException>(() => Load("{ host: ", "broken.json"));
        await Assert.That(e.Message).Contains("broken.json");
    }

    [Test]
    public async Task client_secret_file_の_1_行目を読む()
    {
        var dir = Directory.CreateTempSubdirectory("mado-config-").FullName;
        File.WriteAllText(Path.Combine(dir, "secret.txt"), "s3cret\nignored\n");
        var file = Path.Combine(dir, "mado.json");
        File.WriteAllText(file, """
            { "host": "h", "acme": { "email": "a@b" },
              "oidc": { "issuer": "https://i", "client_id": "c", "client_secret_file": "secret.txt" } }
            """);
        await Assert.That(Config.Load(["--config", file]).Oidc.ClientSecret).IsEqualTo("s3cret");
    }

    [Test]
    [Arguments("/", "https://md.example.com/")]
    [Arguments("/login?to=%2Fx", "https://md.example.com/login?to=%2Fx")]
    [Arguments("/a%20b?q=1&r=%3F", "https://md.example.com/a%20b?q=1&r=%3F")]
    [Arguments("/@evil.example", "https://md.example.com/@evil.example")]
    public async Task SameOrigin_はパスとクエリを付ける(string pathAndQuery, string expected) =>
        await Assert.That(Config.SameOrigin("https://md.example.com", pathAndQuery)).IsEqualTo(expected);

    [Test]
    public async Task SameOrigin_はポートを残す() =>
        await Assert.That(Config.SameOrigin("https://md.example.com:8443", "/x?y")).IsEqualTo("https://md.example.com:8443/x?y");

    [Test]
    [Arguments("//evil.example/x")]
    [Arguments("https://evil.example/")]
    [Arguments("http://md.example.com/")]
    [Arguments("https://md.example.com:444/")]
    public async Task SameOrigin_は外を指したら_origin_の根にする(string pathAndQuery) =>
        await Assert.That(Config.SameOrigin("https://md.example.com", pathAndQuery)).IsEqualTo("https://md.example.com/");

    [Test]
    public async Task AMT_の先は_tls_で_port_が決まる()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "pc", "host": "10.0.0.20" }, { "name": "z", "type": "amt", "host": "10.10.0.3" }, { "name": "t", "type": "amt", "host": "10.10.0.4", "tls": true, "cert_sha256": "ab:CD {{new string('0', 60)}}" }] }""");
        await Assert.That(c.Targets[0]).IsEqualTo(new Target("pc", "10.0.0.20", 3389));
        await Assert.That(c.Targets[1]).IsEqualTo(new Target("z", "10.10.0.3", 16992, TargetKind.Amt));
        await Assert.That(c.Targets[1].RedirectPort).IsEqualTo(16994);
        await Assert.That(c.Targets[1].Type).IsEqualTo("amt");
        await Assert.That(c.Targets[2]).IsEqualTo(new Target("t", "10.10.0.4", 16993, TargetKind.Amt, true, "ABCD" + new string('0', 60)));
        await Assert.That(c.Targets[2].RedirectPort).IsEqualTo(16995);
    }

    [Test]
    public async Task RDP_と_AMT_の先は種類で引き分ける()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "pc", "host": "10.0.0.20" }, { "name": "z", "type": "amt", "host": "10.10.0.3" }] }""");
        await Assert.That(c.Rdp("pc")?.Name).IsEqualTo("pc");
        await Assert.That(c.Rdp("z")).IsNull();
        await Assert.That(c.Amt("z")?.Name).IsEqualTo("z");
        await Assert.That(c.Amt("pc")).IsNull();
        await Assert.That(c.Amt("10.10.0.3")).IsNull();
        await Assert.That(c.Amt(null)).IsNull();
    }

    [Test]
    public async Task エージェントの先は名前と鍵の_SHA_256_だけで_RDP_の中継に出る()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "OD00", "type": "agent", "key_sha256": "{{new string('a', 64)}}" }] }""");
        await Assert.That(c.Targets[0]).IsEqualTo(new Target("OD00", "", 0, TargetKind.Agent, KeySha256: new string('A', 64)));
        await Assert.That(c.Targets[0].Type).IsEqualTo("agent");
        await Assert.That(c.Rdp("OD00")?.Kind).IsEqualTo(TargetKind.Agent);
        await Assert.That(c.Agent("OD00")?.Name).IsEqualTo("OD00");
        await Assert.That(c.Amt("OD00")).IsNull();
    }

    [Test]
    [Arguments("{ \"name\": \"a\", \"type\": \"agent\" }", "key_sha256 が要る")]
    [Arguments("{ \"name\": \"a\", \"type\": \"agent\", \"key_sha256\": \"zz\" }", "key_sha256 が要る")]
    [Arguments("{ \"type\": \"agent\", \"key_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "name が要る")]
    [Arguments("{ \"name\": \"a\", \"type\": \"agent\", \"host\": \"x\", \"key_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "name と key_sha256 だけ")]
    [Arguments("{ \"host\": \"x\", \"key_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "type が agent のときだけ")]
    public async Task エージェントの先の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"targets\": [{target}] }}"));
        await Assert.That(e.Message).Contains(message);
    }

    [Test]
    [Arguments("{ \"host\": \"x\", \"type\": \"vnc\" }", "rdp・amt・talos")]
    [Arguments("{ \"host\": \"x\", \"type\": \"amt\", \"port\": 16992 }", "port は書かない")]
    [Arguments("{ \"host\": \"x\", \"type\": \"amt\", \"cert_sha256\": \"zz\" }", "64 文字")]
    [Arguments("{ \"host\": \"x\", \"type\": \"amt\", \"cert_sha256\": \"0000000000000000000000000000000000000000000000000000000000000000\" }", "tls が true のときだけ")]
    [Arguments("{ \"host\": \"x\", \"tls\": true }", "type が amt のときだけ")]
    public async Task AMT_の先の間違いは起動時に止める(string target, string message)
    {
        var e = Assert.Throws<ConfigException>(() => Load($"{{ {Base}, \"targets\": [{target}] }}"));
        await Assert.That(e.Message).Contains(message);
    }

    /// <summary>
    /// 中継のトークンは先の名前だけを持つ。AMT の先のトークンを RDP の中継に出しても、使う側が種類で引くのでつながらない。
    /// 使い捨てで、別のユーザーには使えない
    /// </summary>
    [Test]
    public async Task 中継のトークンは使い捨てで種類の違う中継には使えない()
    {
        var c = Load($$"""{ {{Base}}, "targets": [{ "name": "pc", "host": "10.0.0.20" }, { "name": "z", "type": "amt", "host": "10.10.0.3" }] }""");
        var tokens = new RelayTokens(new Signer(RandomNumberGenerator.GetBytes(32)), 60);
        var token = tokens.Issue(new RelayToken("u1", "z", "j1", "u"));
        await Assert.That(tokens.Consume(token, "u2")).IsNull();
        var t = tokens.Consume(token, "u1");
        await Assert.That(t?.Target).IsEqualTo("z");
        await Assert.That(c.Rdp(t!.Target)).IsNull();
        await Assert.That(c.Amt(t.Target)?.Host).IsEqualTo("10.10.0.3");
        await Assert.That(tokens.Consume(token, "u1")).IsNull();
        // 別の鍵で署名したものは通らない
        var other = new RelayTokens(new Signer(RandomNumberGenerator.GetBytes(32)), 60).Issue(new RelayToken("u1", "z", "j2"));
        await Assert.That(tokens.Consume(other, "u1")).IsNull();
    }
}
