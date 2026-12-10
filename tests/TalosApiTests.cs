using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Core.Enums;

namespace Mado.Tests;

/// <summary>
/// Talos API のクライアント(TalosApi.cs)と mTLS(TalosTls.cs)。
/// 番号を .proto(server/talos/proto/)と突き合わせ、偽の gRPC のサーバー(Kestrel)と話し、TLS は OpenSSL(Linux)と SslStream を試す。
/// Ed25519 の鍵は .NET で作れないので、openssl のコマンドがあるとき(Linux の CI とコンテナ)だけ試す
/// </summary>
public class TalosApiTests
{
    // ---- .proto との突き合わせ ----

    static string ProtoDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "server", "talos", "proto");
            if (Directory.Exists(p)) return p;
        }
        throw new DirectoryNotFoundException("server/talos/proto");
    }

    [Test]
    public async Task 使う番号は_proto_の番号と同じ()
    {
        var dir = ProtoDir();
        var protos = Directory.GetFiles(dir, "*.proto", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
        // message 名 { … } の中の「型 名前 = 番号;」(入れ子の enum は読み飛ばす)
        var fields = new Dictionary<string, Dictionary<string, int>>();
        foreach (var text in protos)
            foreach (Match m in Regex.Matches(text, @"(?ms)^message (\w+) \{(.*?)^\}"))
            {
                var body = Regex.Replace(m.Groups[2].Value, @"(?s)enum \w+ \{.*?\}", "");
                fields[m.Groups[1].Value] = Regex.Matches(body, @"(?m)^\s*(?:repeated\s+)?[\w.]+\s+(\w+)\s*=\s*(\d+);")
                    .ToDictionary(f => f.Groups[1].Value, f => int.Parse(f.Groups[2].Value));
            }
        var checkedCount = 0;
        foreach (var type in typeof(TalosProto.Fields).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
        {
            await Assert.That(fields.ContainsKey(type.Name)).IsTrue().Because($"message {type.Name} が .proto に無い");
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral))
            {
                await Assert.That(fields[type.Name].TryGetValue(f.Name, out var n) ? n : -1).IsEqualTo((int)f.GetRawConstantValue()!)
                    .Because($"{type.Name}.{f.Name}");
                checkedCount++;
            }
        }
        await Assert.That(checkedCount).IsGreaterThan(40);
        // MPL-2.0 の表記が残っていること
        foreach (var text in protos)
            await Assert.That(text).Contains("https://mozilla.org/MPL/2.0/");
    }

    [Test]
    public async Task 手で書いたバイトを読める()
    {
        // LoadAvgResponse{ messages: [ LoadAvg{ load1: 1.5, load5: 0.25 } ] }。double は fixed64(リトルエンディアン)
        byte[] inner = [0x11, .. BitConverter.GetBytes(1.5), 0x19, .. BitConverter.GetBytes(0.25)];
        byte[] response = [0x0a, (byte)inner.Length, .. inner];
        await Assert.That(TalosProto.LoadAvg(response)).IsEqualTo(new TalosLoad(1.5, 0.25, 0));
        // HostnameResponse{ messages: [ Hostname{ hostname: "z" } ] }、知らないフィールド(99、varint)は読み飛ばす
        byte[] host = [0x0a, 0x06, 0x12, 0x01, (byte)'z', 0x98, 0x06, 0x01];
        await Assert.That(TalosProto.Hostname(host)).IsEqualTo("z");
        // DmesgRequest{ follow: true }
        await Assert.That(TalosProto.DmesgRequest(follow: true, tail: false)).IsEquivalentTo(new byte[] { 0x08, 0x01 });
        // 壊れた形は失敗にする
        await Assert.That(() => TalosProto.Hostname([0x0a, 0x10, 0x12])).Throws<TalosApiException>();
    }

    [Test]
    public async Task metadata_の_error_は失敗にする()
    {
        // apid がノードに回せなかったとき
        var response = new ProtoWriter().Message(1, m => m.Message(1, md => md.String(2, "node unreachable"))).ToArray();
        var e = Assert.Throws<TalosApiException>(() => TalosProto.Hostname(response));
        await Assert.That(e.Message).IsEqualTo("node unreachable");
    }

    // ---- 偽の gRPC のサーバー ----

    static byte[] Frame(byte[] message)
    {
        var b = new byte[5 + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), (uint)message.Length);
        message.CopyTo(b, 5);
        return b;
    }

    /// <summary>Kestrel の HTTP/2 の上の MachineService。handle は (メソッド, 頼みの本文, 返事) で、返事の後に trailers を付ける</summary>
    sealed class FakeTalos : IAsyncDisposable
    {
        readonly WebApplication _app;
        public int Port { get; }
        public readonly List<(string Method, string? Node, string ContentType, byte[] Request)> Calls = [];

        FakeTalos(WebApplication app, int port) { _app = app; Port = port; }

        public static async Task<FakeTalos> Start(Func<string, byte[], HttpResponse, Task<int>> handle, X509Certificate2? cert = null, X509Certificate2? clientCa = null)
        {
            var b = WebApplication.CreateSlimBuilder();
            // mado は TLS を自分で済ませて h2c として話すので、:scheme は http のまま来る。Talos(grpc-go)は :scheme を見ないので、Kestrel にも見させない
            b.WebHost.ConfigureKestrel(k => { k.AllowAlternateSchemes = true; k.Listen(IPAddress.Loopback, 0, lo =>
            {
                lo.Protocols = HttpProtocols.Http2;
                if (cert is not null)
                    lo.UseHttps(new HttpsConnectionAdapterOptions
                    {
                        ServerCertificate = cert,
                        ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                        ClientCertificateValidation = (c, _, _) =>
                        {
                            using var chain = new X509Chain();
                            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                            chain.ChainPolicy.CustomTrustStore.Add(clientCa!);
                            return chain.Build(c);
                        },
                    });
            }); });
            var app = b.Build();
            FakeTalos? self = null;
            app.MapPost("/machine.MachineService/{method}", async (HttpContext ctx, string method) =>
            {
                var body = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(body);
                var raw = body.ToArray();
                lock (self!.Calls)
                    self.Calls.Add((method, ctx.Request.Headers["node"].FirstOrDefault(), ctx.Request.ContentType ?? "", raw.Length >= 5 ? raw[5..] : []));
                ctx.Response.ContentType = "application/grpc";
                var status = await handle(method, raw.Length >= 5 ? raw[5..] : [], ctx.Response);
                ctx.Response.AppendTrailer("grpc-status", status.ToString());
                if (status != 0) ctx.Response.AppendTrailer("grpc-message", Uri.EscapeDataString("not authorized"));
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            self = new FakeTalos(app, new Uri(address).Port);
            return self;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    static readonly TalosOptions Opts = new("t", "10.0.0.2", ["127.0.0.1"]);

    /// <summary>TLS なし(h2c)で偽のサーバーにつなぐクライアント</summary>
    static TalosClient Plain(int port) => new(Opts, async (host, _, ct) =>
    {
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(IPAddress.Loopback, port, ct);
        return new NetworkStream(s, ownsSocket: true);
    });

    static async Task Write(HttpResponse res, byte[] message) => await res.Body.WriteAsync(Frame(message));

    [Test]
    public async Task 入口が断れば次の入口につなぐ()
    {
        await using var fake = await FakeTalos.Start(async (_, _, res) =>
        {
            await Write(res, new ProtoWriter().Message(1, m => m.String(2, "z")).ToArray());
            return 0;
        });
        var tried = new List<string>();
        using var c = new TalosClient(new TalosOptions("t", "10.0.0.2", ["a", "b", "c"]), async (host, _, ct) =>
        {
            tried.Add(host);
            // SslStream の断り方と、OpenSSL の断り方
            if (host == "a") throw new System.Security.Authentication.AuthenticationException("bad cert");
            if (host == "b") throw new TalosTlsException("相手の証明書: x");
            var s = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await s.ConnectAsync(IPAddress.Loopback, fake.Port, ct);
            return new NetworkStream(s, ownsSocket: true);
        });
        await Assert.That(await c.Hostname(default)).IsEqualTo("z");
        await Assert.That(tried).IsEquivalentTo(["a", "b", "c"]);
    }

    [Test]
    public async Task 返事を読んで型にする()
    {
        await using var fake = await FakeTalos.Start(async (method, _, res) =>
        {
            var w = new ProtoWriter();
            switch (method)
            {
                case "Version":
                    w.Message(1, m => m.Message(2, v => v.String(1, "v1.15.0").String(2, "abc")));
                    break;
                case "Memory":
                    w.Message(1, m => m.Message(2, mi => mi.Varint(1, 32 * 1024 * 1024).Varint(3, 16 * 1024 * 1024).Varint(5, 1024)));
                    break;
                case "SystemStat":
                    w.Message(1, m => m.Varint(2, 1_700_000_000)
                        .Message(3, c => c.Double(1, 100).Double(3, 50).Double(4, 800).Double(5, 50))
                        .Message(4, _ => { }).Message(4, _ => { })
                        .Varint(9, 3));
                    break;
                case "Processes":
                    w.Message(1, m => m
                        .Message(2, p => p.Varint(1, 1).String(3, "S").Varint(4, 2).Double(5, 1.5).Varint(7, 4096).String(8, "init").String(9, "/sbin/init"))
                        .Message(2, p => p.Varint(1, 42).String(8, "kubelet")));
                    break;
                case "ServiceList":
                    w.Message(1, m => m
                        .Message(2, s => s.String(1, "etcd").String(2, "Running").Message(4, h => h.Bool(2, true)))
                        .Message(2, s => s.String(1, "udevd").String(2, "Running").Message(4, h => h.Bool(1, true)))
                        .Message(2, s => s.String(1, "cri").String(2, "Running").Message(4, h => h.String(3, "not ready")))
                        .Message(2, s => s.String(1, "machined").String(2, "Running")));
                    break;
                default:
                    return 12;
            }
            await Write(res, w.ToArray());
            return 0;
        });
        using var c = Plain(fake.Port);
        await Assert.That((await c.Version(default)).Tag).IsEqualTo("v1.15.0");
        await Assert.That(await c.Memory(default)).IsEqualTo(new TalosMemory(32UL << 30, 0, 16UL << 30, 0, 1UL << 20));
        var stat = await c.SystemStat(default);
        await Assert.That(stat.BootTime).IsEqualTo(1_700_000_000UL);
        await Assert.That(stat.Cores).IsEqualTo(2);
        await Assert.That(stat.ProcsRunning).IsEqualTo(3UL);
        await Assert.That(stat.CpuTotal!.Total).IsEqualTo(1000.0);
        await Assert.That(stat.CpuTotal.Busy).IsEqualTo(150.0);
        var procs = await c.Processes(default);
        await Assert.That(procs[0]).IsEqualTo(new TalosProcess(1, "S", 2, 1.5, 4096, "init", "/sbin/init"));
        await Assert.That(procs[1].Command).IsEqualTo("kubelet");
        var services = await c.ServiceList(default);
        await Assert.That(services.Select(s => (s.Id, s.HealthUnknown, s.Healthy, s.HealthMessage)))
            .IsEquivalentTo([("etcd", false, true, ""), ("udevd", true, false, ""), ("cri", false, false, "not ready"), ("machined", true, false, "")]);
        // 頼みは gRPC の形(content-type、node のメタデータ、空の本文)
        var call = fake.Calls.First(x => x.Method == "Version");
        await Assert.That(call.ContentType).IsEqualTo("application/grpc");
        await Assert.That(call.Node).IsEqualTo("10.0.0.2");
        await Assert.That(call.Request).IsEmpty();
        // 知らないメソッドの失敗(Unimplemented)は TalosApiException
        var e = Assert.Throws<TalosApiException>(() => c.LoadAvg(default).GetAwaiter().GetResult());
        await Assert.That(e.Code).IsEqualTo(12);
    }

    [Test]
    public async Task ログは流れてきた順に受け取り_頼みに_follow_と行数を入れる()
    {
        await using var fake = await FakeTalos.Start(async (method, _, res) =>
        {
            foreach (var line in new[] { "a\n", "b\nc", "\n" })
            {
                await Write(res, new ProtoWriter().Bytes(2, Encoding.UTF8.GetBytes(line)).ToArray());
                await res.Body.FlushAsync();
            }
            return 0;
        });
        using var c = Plain(fake.Port);
        var chunks = new List<string>();
        await foreach (var b in c.ServiceLogs("machined", 200, default))
            chunks.Add(Encoding.UTF8.GetString(b));
        await Assert.That(chunks).IsEquivalentTo(["a\n", "b\nc", "\n"]);
        var req = fake.Calls.Single(x => x.Method == "Logs").Request;
        await Assert.That(req).IsEquivalentTo(TalosProto.LogsRequest("system", "machined", true, 200));
        var dmesg = new List<string>();
        await foreach (var b in c.Dmesg(default)) dmesg.Add(Encoding.UTF8.GetString(b));
        await Assert.That(dmesg.Count).IsEqualTo(3);
        await Assert.That(fake.Calls.Single(x => x.Method == "Dmesg").Request).IsEquivalentTo(new byte[] { 0x08, 0x01 });
    }

    [Test]
    public async Task 権限が無ければ_PermissionDenied()
    {
        await using var fake = await FakeTalos.Start((_, _, _) => Task.FromResult(7));
        using var c = Plain(fake.Port);
        var e = Assert.Throws<TalosApiException>(() => c.Reboot(default).GetAwaiter().GetResult());
        await Assert.That(e.Code).IsEqualTo(TalosApiException.PermissionDenied);
        await Assert.That(e.Message).Contains("not authorized");
        await Assert.That(TalosFailure.Of(e).Reason).IsEqualTo("permission denied");
        // 電源の操作は force も mode も付けない(止める準備をする)
        await Assert.That(fake.Calls.Single().Request).IsEmpty();
    }

    [Test]
    public async Task 届かなければ_unreachable()
    {
        var port = FreePort();
        using var c = Plain(port);
        var e = Assert.Throws<HttpRequestException>(() => c.Hostname(default).GetAwaiter().GetResult());
        await Assert.That(TalosFailure.Of(e).Reason).IsEqualTo("unreachable");
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    // ---- 鍵と TLS ----

    /// <summary>試験の CA と、その CA が出したサーバー(127.0.0.1)とクライアント(os:operator)の証明書。どれも ECDSA P-384(Talos 1.15 からの形)</summary>
    sealed class Pki : IDisposable
    {
        public readonly X509Certificate2 Ca, Server, Client;
        public readonly ECDsa ClientKey;

        public Pki(string serverIp = "127.0.0.1")
        {
            using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var caReq = new CertificateRequest("O=talos", caKey, HashAlgorithmName.SHA384);
            caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
            // Go の x509 と同じく、CA に SKI、出した証明書に AKI を付ける(OpenSSL は名前が同じ O=talos でも、これで親子を見分ける)
            caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
            Ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

            using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            // apid と同じく CN はノードの名前(CA の O=talos と名前が違う)
            var sreq = new CertificateRequest("CN=z440", serverKey, HashAlgorithmName.SHA384);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Parse(serverIp));
            sreq.CertificateExtensions.Add(san.Build());
            sreq.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Ca, true, false));
            sreq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            using var s = sreq.Create(Ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
            var withKey = s.CopyWithPrivateKey(serverKey);
            // Windows の SChannel は保存していない鍵を使えないので、PKCS#12 を通す
            Server = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
            withKey.Dispose();

            ClientKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var creq = new CertificateRequest("O=os:operator", ClientKey, HashAlgorithmName.SHA384);
            creq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
            creq.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Ca, true, false));
            Client = creq.Create(Ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [5, 6, 7, 8]);
        }

        /// <summary>Go の書く形(鍵は SEC1 の EC PRIVATE KEY)</summary>
        public TalosCredentials Credentials() => new(Ca.ExportCertificatePem(), Client.ExportCertificatePem(), ClientKey.ExportECPrivateKeyPem());

        public void Dispose()
        {
            Ca.Dispose();
            Server.Dispose();
            Client.Dispose();
            ClientKey.Dispose();
        }
    }

    [Test]
    public async Task mTLS_の上で_HTTP2_の_gRPC_を話す()
    {
        // Linux では OpenSSL、Windows では SslStream。相手は Kestrel(ALPN で h2、クライアント証明書を CA で確かめる)
        using var pki = new Pki();
        await using var fake = await FakeTalos.Start(async (_, _, res) =>
        {
            await Write(res, new ProtoWriter().Message(1, m => m.String(2, "z440")).ToArray());
            return 0;
        }, pki.Server, pki.Ca);
        using var cred = pki.Credentials();
        var tls = TalosTls.Create(cred);
        using var c = new TalosClient(Opts, (h, _, ct) => tls.ConnectAsync(h, fake.Port, ct), tls);
        await Assert.That(await c.Hostname(default)).IsEqualTo("z440");
        // 2 回目も同じ接続で(HTTP/2 の多重化)
        await Assert.That(await c.Hostname(default)).IsEqualTo("z440");
    }

    [Test]
    public async Task 知らない_CA_の相手にはつながない()
    {
        using var pki = new Pki();
        using var other = new Pki();
        await using var fake = await FakeTalos.Start((_, _, _) => Task.FromResult(0), other.Server, pki.Ca);
        using var cred = pki.Credentials();
        var tls = TalosTls.Create(cred);
        using var c = new TalosClient(Opts, (h, _, ct) => tls.ConnectAsync(h, fake.Port, ct), tls);
        var e = Assert.Throws<HttpRequestException>(() => c.Hostname(default).GetAwaiter().GetResult());
        await Assert.That(TalosFailure.Of(e).Reason).IsEqualTo("tls failed");
    }

    [Test]
    public async Task 証明書のアドレスが違う相手にはつながない()
    {
        // 正しい CA が出した証明書でも、SAN が 10.0.0.9 なら 127.0.0.1 の相手としては受けない
        using var pki = new Pki("10.0.0.9");
        await using var fake = await FakeTalos.Start((_, _, _) => Task.FromResult(0), pki.Server, pki.Ca);
        using var cred = pki.Credentials();
        var tls = TalosTls.Create(cred);
        using var c = new TalosClient(Opts, (h, _, ct) => tls.ConnectAsync(h, fake.Port, ct), tls);
        var e = Assert.Throws<HttpRequestException>(() => c.Hostname(default).GetAwaiter().GetResult());
        await Assert.That(TalosFailure.Of(e).Reason).IsEqualTo("tls failed");
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task Windows_では_Ed25519_の鍵は扱えないと返す()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var pki = new Pki();
        // 中身は試さない(名前で弾く)
        using var cred = new TalosCredentials(pki.Ca.ExportCertificatePem(), pki.Client.ExportCertificatePem(),
            PemEncoding.WriteString("ED25519 PRIVATE KEY", new byte[48]));
        var e = Assert.Throws<TalosException>(() => TalosTls.Create(cred));
        await Assert.That(e.Reason).IsEqualTo("key not supported");
    }

    /// <summary>openssl のコマンドで Ed25519 の CA・サーバー・クライアントを作る。無ければ null</summary>
    static string? OpenSslPki()
    {
        var dir = Directory.CreateTempSubdirectory("mado-ed25519-").FullName;
        string[] steps =
        [
            "genpkey -algorithm ed25519 -out ca.key",
            "req -x509 -new -key ca.key -subj /O=talos -days 10 -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign -out ca.crt",
            "genpkey -algorithm ed25519 -out server.key",
            "req -new -key server.key -subj /CN=z440 -out server.csr",
            "x509 -req -in server.csr -CA ca.crt -CAkey ca.key -days 5 -extfile san.ext -out server.crt",
            "genpkey -algorithm ed25519 -out client.key",
            "req -new -key client.key -subj /O=os:operator -out client.csr",
            "x509 -req -in client.csr -CA ca.crt -CAkey ca.key -days 5 -out client.crt",
        ];
        File.WriteAllText(Path.Combine(dir, "san.ext"), "subjectAltName=IP:127.0.0.1\n");
        foreach (var args in steps)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("openssl", args)
                {
                    WorkingDirectory = dir, RedirectStandardError = true, RedirectStandardOutput = true,
                })!;
                p.WaitForExit();
                if (p.ExitCode != 0) return null;
            }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }
        return dir;
    }

    /// <summary>Talos の talosconfig と同じく、鍵の PEM の名前を ED25519 PRIVATE KEY にする(中身は PKCS#8)</summary>
    static string GoKey(string pem) => pem.Replace("BEGIN PRIVATE KEY", "BEGIN ED25519 PRIVATE KEY").Replace("END PRIVATE KEY", "END ED25519 PRIVATE KEY");

    [Test]
    [RunOn(OS.Linux)]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task Linux_では_Ed25519_の鍵で_mTLS_できる()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (OpenSslPki() is not { } dir)
        {
            Skip.Test("openssl のコマンドが無い");
            return;
        }
        string R(string f) => File.ReadAllText(Path.Combine(dir, f));
        using var clientCred = new TalosCredentials(R("ca.crt"), R("client.crt"), GoKey(R("client.key")));
        using var serverCred = new TalosCredentials(R("ca.crt"), R("server.crt"), GoKey(R("server.key")));
        using var client = TalosTls.Create(clientCred);
        using var server = new OpenSslTls(serverCred, server: true);

        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        var accept = Task.Run(async () =>
        {
            var s = await l.AcceptSocketAsync();
            await using var tls = await server.HandshakeAsync(new NetworkStream(s, ownsSocket: true), "", default);
            // 届いたものを返す(読みと書きを同時に動かして、_gate と _send を試す)
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await tls.ReadAsync(buf)) > 0)
                await tls.WriteAsync(buf.AsMemory(0, n));
        });
        await using (var stream = await client.ConnectAsync("127.0.0.1", port, default))
        {
            var payload = RandomNumberGenerator.GetBytes(200_000);
            var reading = Task.Run(async () =>
            {
                var got = new byte[payload.Length];
                await stream.ReadExactlyAsync(got);
                return got;
            });
            await stream.WriteAsync(payload);
            await Assert.That(await reading.WaitAsync(TimeSpan.FromSeconds(10))).IsEquivalentTo(payload);
        }
        await accept.WaitAsync(TimeSpan.FromSeconds(10));

        // 名前(アドレス)が違えば握手で落ちる
        var wrongAccept = Task.Run(async () =>
        {
            var s = await l.AcceptSocketAsync();
            try { await using var _ = await server.HandshakeAsync(new NetworkStream(s, ownsSocket: true), "", default); }
            catch (IOException) { }
        });
        var e = Assert.Throws<TalosTlsException>(() => client.ConnectAsync("localhost", port, default).GetAwaiter().GetResult());
        await Assert.That(e.Message).Contains("相手の証明書");
        await wrongAccept.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task talosconfig_から鍵を読む()
    {
        using var pki = new Pki();
        string B64(string s) => Convert.ToBase64String(Encoding.ASCII.GetBytes(s));
        var yaml = $"context: z\ncontexts:\n    other:\n        ca: {B64("x")}\n    z:\n        endpoints:\n            - 10.0.0.2\n" +
            $"        ca: {B64(pki.Ca.ExportCertificatePem())}\n        crt: {B64(pki.Client.ExportCertificatePem())}\n        key: {B64(pki.ClientKey.ExportECPrivateKeyPem())}\n";
        using var cred = TalosSecret.Credentials(Encoding.UTF8.GetBytes(yaml));
        await Assert.That(cred.Ca).Contains("BEGIN CERTIFICATE");
        await Assert.That(cred.KeyLabel).IsEqualTo("EC PRIVATE KEY");
        var key = cred.Key;
        cred.Dispose();
        await Assert.That(key.All(b => b == 0)).IsTrue();
        var e = Assert.Throws<TalosException>(() => TalosSecret.Credentials("context: z\ncontexts:\n    z:\n        ca: eA==\n"u8));
        await Assert.That(e.Reason).IsEqualTo("talosconfig unreadable");
        await Assert.That(e.Detail).IsEqualTo("crt・key が読めない");
        // 使う context に無い項目を、次の context から拾わない(CRLF でも同じ)
        var split = Encoding.UTF8.GetBytes($"context: z\r\ncontexts:\r\n    z:\r\n        ca: {B64("x")}\r\n    y:\r\n        crt: {B64("y")}\r\n        key: {B64("k")}\r\n");
        var e2 = Assert.Throws<TalosException>(() => TalosSecret.Credentials(split));
        await Assert.That(e2.Detail).IsEqualTo("crt・key が読めない");
    }


    [Test]
    public async Task 壊れた番号と大きすぎる値は失敗にする()
    {
        // key が 2^32 を超える(切り詰めると番号 1 に化ける)
        byte[] big = [0x8a, 0x80, 0x80, 0x80, 0x10, 0x00];
        await Assert.That(() => TalosProto.Hostname(big)).Throws<TalosApiException>();
        // MemoryResponse{ messages: [ Memory{ meminfo: { memtotal: 2^63 } } ] }。kB を B にするとあふれる
        var mem = new ProtoWriter().Message(1, m => m.Message(2, mi => mi.Varint(1, 1UL << 63))).ToArray();
        await Assert.That(() => TalosProto.Memory(mem)).Throws<TalosApiException>();
    }

    [Test]
    [Arguments("10.0.0.2", true)]
    [Arguments("fd00::2", true)]
    [Arguments("10.1", false)]
    [Arguments("1", false)]
    [Arguments("z440.local", false)]
    public async Task アドレスか名前かを分ける(string host, bool address) =>
        await Assert.That(TalosTls.IsAddress(host)).IsEqualTo(address);
    [Test]
    public async Task 開けない_talosconfig_は理由を返す()
    {
        var e = Assert.Throws<TalosException>(() => TalosSecret.Open(new TalosOptions(Path.Combine(Path.GetTempPath(), "mado-none", "talosconfig"), "n", ["n"])));
        await Assert.That(e.Reason).IsEqualTo("talosconfig unreadable");
    }
}
