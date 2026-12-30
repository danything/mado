using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Mado.E2E;

/// <summary>偽の RDP サーバー(3389)。NLA を選んで TLS を張るところまでで、その先は何も返さない。つながっている数だけを見る</summary>
sealed class FakeRdp : IDisposable
{
    readonly TcpListener tcp = new(IPAddress.Any, 3389);
    readonly X509Certificate2 cert;
    int open, total;

    public int Open => Volatile.Read(ref open);
    public int Total => Volatile.Read(ref total);

    public FakeRdp()
    {
        using var key = RSA.Create(2048);
        using var c = new CertificateRequest("CN=fake-rdp", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        cert = X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pkcs12), null);
        tcp.Start();
        _ = Serve();
    }

    async Task Serve()
    {
        while (true)
        {
            TcpClient client;
            try { client = await tcp.AcceptTcpClientAsync(); }
            catch (Exception) { return; }
            _ = Talk(client);
        }
    }

    async Task Talk(TcpClient client)
    {
        var counted = false;
        try
        {
            var s = client.GetStream();
            var buf = new byte[4096];
            // TPKT の X.224 Connection Request。長さは 3・4 バイト目。送ってこないもの(一覧の生死の確認)は数えない
            await s.ReadExactlyAsync(buf.AsMemory(0, 4));
            Interlocked.Increment(ref total);
            Interlocked.Increment(ref open);
            counted = true;
            await s.ReadExactlyAsync(buf.AsMemory(4, (buf[2] << 8 | buf[3]) - 4));
            // Connection Confirm(PROTOCOL_HYBRID を選ぶ)
            await s.WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xd0, 0, 0, 0x12, 0x34, 0, 2, 0x1f, 8, 0, 2, 0, 0, 0 });
            await using var tls = new SslStream(s);
            await tls.AuthenticateAsServerAsync(cert);
            while (await tls.ReadAsync(buf) > 0) { }
        }
        catch (Exception) { }
        finally
        {
            client.Dispose();
            if (counted) Interlocked.Decrement(ref open);
        }
    }

    public void Dispose()
    {
        tcp.Dispose();
        cert.Dispose();
    }
}
