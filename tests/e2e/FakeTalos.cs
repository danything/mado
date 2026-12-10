using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Hosting;

namespace Mado.E2E;

/// <summary>
/// 偽の Talos API(amt.test:50000)。Kestrel の https と HTTP/2 で MachineService の一部を返し、クライアント証明書を CA で確かめる。
/// 鍵は Talos 1.15 からの形(ECDSA P-384)。talosconfig は mado のコンテナと分けているリポジトリの obj/amt-e2e/ に書く(tools/amt-e2e/run.sh の mado.json が読む)。
/// 返す値は決まったもの(ホスト名 z440-e2e)。Shutdown / Reboot は受けたことを覚えるだけ
/// </summary>
sealed class FakeTalos : IAsyncDisposable
{
    public const string Hostname = "z440-e2e";
    readonly WebApplication _app;
    readonly X509Certificate2 _ca, _server;
    public readonly List<string> Calls = [];

    FakeTalos(WebApplication app, X509Certificate2 ca, X509Certificate2 server)
    {
        _app = app;
        _ca = ca;
        _server = server;
    }

    public static async Task<FakeTalos> Start(string talosconfigPath)
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var caReq = new CertificateRequest("O=talos", caKey, HashAlgorithmName.SHA384);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var sreq = new CertificateRequest($"CN={Hostname}", serverKey, HashAlgorithmName.SHA384);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("amt.test");
        sreq.CertificateExtensions.Add(san.Build());
        sreq.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        sreq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var s = sreq.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
        using var withKey = s.CopyWithPrivateKey(serverKey);
        var server = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);

        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var creq = new CertificateRequest("O=os:operator", clientKey, HashAlgorithmName.SHA384);
        creq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        creq.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        using var client = creq.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [5, 6, 7, 8]);

        // talosctl config new の書く形
        string B64(string v) => Convert.ToBase64String(Encoding.ASCII.GetBytes(v));
        Directory.CreateDirectory(Path.GetDirectoryName(talosconfigPath)!);
        await File.WriteAllTextAsync(talosconfigPath,
            $"context: e2e\ncontexts:\n    e2e:\n        endpoints:\n            - amt.test\n        nodes:\n            - amt.test\n" +
            $"        ca: {B64(ca.ExportCertificatePem())}\n        crt: {B64(client.ExportCertificatePem())}\n        key: {B64(clientKey.ExportECPrivateKeyPem())}\n");

        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.ConfigureKestrel(k =>
        {
            // mado は TLS を自分で済ませて h2c として話すので、:scheme は http のまま来る(grpc-go は見ない)
            k.AllowAlternateSchemes = true;
            k.Listen(IPAddress.Any, 50000, lo =>
            {
                lo.Protocols = HttpProtocols.Http2;
                lo.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = server,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    ClientCertificateValidation = (c, _, _) =>
                    {
                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        chain.ChainPolicy.CustomTrustStore.Add(ca);
                        return chain.Build(c);
                    },
                });
            });
        });
        var app = b.Build();
        FakeTalos? self = null;
        app.MapPost("/machine.MachineService/{method}", async (HttpContext ctx, string method) =>
        {
            lock (self!.Calls) self.Calls.Add(method);
            ctx.Response.ContentType = "application/grpc";
            var body = Reply(method);
            if (body is null)
            {
                ctx.Response.AppendTrailer("grpc-status", "12");
                return;
            }
            foreach (var m in body) await ctx.Response.Body.WriteAsync(Frame(m));
            if (method is "Dmesg" or "Logs")
            {
                // follow: 閉じられるまで流し続ける
                try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }
            ctx.Response.AppendTrailer("grpc-status", "0");
        });
        await app.StartAsync();
        self = new FakeTalos(app, ca, server);
        return self;
    }

    static byte[][]? Reply(string method)
    {
        var w = new W();
        switch (method)
        {
            case "Version": w.Msg(1, m => m.Msg(2, v => v.Str(1, "v1.15.0").Str(2, "e2e"))); break;
            case "Hostname": w.Msg(1, m => m.Str(2, Hostname)); break;
            case "Memory": w.Msg(1, m => m.Msg(2, mi => mi.Var(1, 32UL * 1024 * 1024).Var(3, 24UL * 1024 * 1024).Var(5, 1024))); break;
            case "SystemStat":
                var t = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                // 呼ぶたびに CPU が進む(割合が出る)
                var tick = t * 100.0;
                w.Msg(1, m => m.Var(2, t - 3 * 3600)
                    .Msg(3, c => c.Dbl(1, tick * 0.2).Dbl(3, tick * 0.05).Dbl(4, tick * 0.75))
                    .Msg(4, _ => { }).Msg(4, _ => { })
                    .Var(9, 1));
                break;
            case "LoadAvg": w.Msg(1, m => m.Dbl(2, 0.5).Dbl(3, 0.25).Dbl(4, 0.1)); break;
            case "Processes":
                w.Msg(1, m => m
                    .Msg(2, p => p.Var(1, 1).Str(3, "S").Var(4, 1).Dbl(5, 1).Var(7, 4096).Str(8, "init"))
                    .Msg(2, p => p.Var(1, 42).Str(3, "S").Var(4, 12).Dbl(5, 2).Var(7, 1 << 20).Str(8, "kubelet")));
                break;
            case "ServiceList":
                w.Msg(1, m => m
                    .Msg(2, s => s.Str(1, "etcd").Str(2, "Running").Msg(4, h => h.Bool(2, true)))
                    .Msg(2, s => s.Str(1, "kubelet").Str(2, "Running").Msg(4, h => h.Str(3, "not ready"))));
                break;
            case "Dmesg": return [new W().Bytes(2, "e2e: kernel hello"u8.ToArray()).ToArray()];
            case "Logs": return [new W().Bytes(2, "e2e: machined hello\n"u8.ToArray()).ToArray()];
            case "Shutdown" or "Reboot": w.Msg(1, _ => { }); break;
            default: return null;
        }
        return [w.ToArray()];
    }

    static byte[] Frame(byte[] message)
    {
        var b = new byte[5 + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), (uint)message.Length);
        message.CopyTo(b, 5);
        return b;
    }

    /// <summary>protobuf を書く(使う型だけ)</summary>
    sealed class W
    {
        readonly MemoryStream _s = new();
        void Raw(ulong v)
        {
            while (v >= 0x80) { _s.WriteByte((byte)(v | 0x80)); v >>= 7; }
            _s.WriteByte((byte)v);
        }
        void Tag(int f, int wire) => Raw((ulong)(f << 3 | wire));
        public W Var(int f, ulong v) { Tag(f, 0); Raw(v); return this; }
        public W Bool(int f, bool v) => Var(f, v ? 1UL : 0);
        public W Dbl(int f, double v) { Tag(f, 1); Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteDoubleLittleEndian(b, v); _s.Write(b); return this; }
        public W Bytes(int f, byte[] v) { Tag(f, 2); Raw((ulong)v.Length); _s.Write(v); return this; }
        public W Str(int f, string v) => Bytes(f, Encoding.UTF8.GetBytes(v));
        public W Msg(int f, Action<W> build) { var w = new W(); build(w); return Bytes(f, w.ToArray()); }
        public byte[] ToArray() => _s.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _ca.Dispose();
        _server.Dispose();
    }
}
