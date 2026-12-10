using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Mado;

/// <summary>
/// Talos API の鍵(talosconfig の使う context の ca・crt・key。どれも PEM)。key は DER にして持ち、Dispose で 0 で消す。
/// 中身は画面にもログにも出さない
/// </summary>
internal sealed class TalosCredentials : IDisposable
{
    /// <summary>信じる CA(PEM。CA の入れ替えの間は 2 つ並ぶことがある)</summary>
    public string Ca { get; }
    /// <summary>クライアント証明書(PEM)</summary>
    public string Crt { get; }
    /// <summary>鍵の PEM の名前(ED25519 PRIVATE KEY・EC PRIVATE KEY・RSA PRIVATE KEY・PRIVATE KEY)</summary>
    public string KeyLabel { get; }
    /// <summary>鍵の DER。Dispose で 0 にする</summary>
    public byte[] Key { get; }

    /// <summary>keyPem は文字列にしない(呼ぶ側が 0 で消せるように)。中身の base64 も文字列を通さずに外す</summary>
    public TalosCredentials(string ca, string crt, ReadOnlySpan<char> keyPem)
    {
        Ca = ca;
        Crt = crt;
        var found = PemEncoding.Find(keyPem);
        KeyLabel = keyPem[found.Label].ToString();
        var b64 = keyPem[found.Base64Data];
        var buf = new byte[found.DecodedDataLength];
        if (!Convert.TryFromBase64Chars(b64, buf, out var n))
        {
            CryptographicOperations.ZeroMemory(buf);
            throw new FormatException("key の base64 が壊れている");
        }
        if (n == buf.Length) Key = buf;
        else
        {
            Key = buf[..n];
            CryptographicOperations.ZeroMemory(buf);
        }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(Key);
}

/// <summary>TLS でつなげなかった。Detail は OpenSSL か .NET の理由(鍵の中身は含まない)</summary>
internal sealed class TalosTlsException(string detail, Exception? inner = null) : IOException(detail, inner);

/// <summary>
/// Talos API(50000)への mTLS。Talos のクライアント証明書は Talos 1.15 より前に作ったクラスタでは Ed25519 で、
/// .NET の SslStream は Ed25519 の鍵を扱えない(X509Certificate2 に付けられない)。そこで Linux では OpenSSL(libssl。
/// .NET 自身も Linux の TLS に使っているもので、chiseled のイメージにも入っている)を直接呼ぶ。
/// Windows では SslStream(SChannel)を使い、ECDSA と RSA の鍵だけ扱える(Ed25519 なら "key not supported")。
/// どちらも信じるのは talosconfig の CA だけで、相手の証明書の名前(アドレス)も確かめる。ALPN は h2
/// </summary>
internal abstract class TalosTls : IDisposable
{
    /// <summary>鍵から接続の道具を作る。鍵の形が扱えなければ TalosException("key not supported")、読めなければ ("talosconfig unreadable")</summary>
    public static TalosTls Create(TalosCredentials cred) =>
        OperatingSystem.IsLinux() ? new OpenSslTls(cred) : new ManagedTls(cred);

    /// <summary>TCP でつないで TLS の握手まで済ませる。host は証明書と照らす名前(アドレスかホスト名)</summary>
    public async Task<Stream> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new DnsEndPoint(host, port), ct);
            return await HandshakeAsync(new NetworkStream(socket, ownsSocket: true), host, ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>つないだ流れの上で握手する。失敗したら inner を閉じて例外</summary>
    public abstract Task<Stream> HandshakeAsync(Stream inner, string host, CancellationToken ct);

    public abstract void Dispose();

    /// <summary>
    /// IP のアドレスか(IPv6 か、点が 3 つの IPv4)。IPAddress.TryParse は "10.1" も通すが、OpenSSL の set1_ip_asc は通さないので名前として確かめる
    /// </summary>
    internal static bool IsAddress(string host) =>
        IPAddress.TryParse(host, out var ip)
        && (ip.AddressFamily == AddressFamily.InterNetworkV6 || host.Count(c => c == '.') == 3);
}

/// <summary>Windows など。SslStream で、ECDSA と RSA の鍵だけ</summary>
internal sealed class ManagedTls : TalosTls
{
    readonly X509Certificate2 _cert;
    readonly X509Certificate2Collection _ca;
    readonly SslStreamCertificateContext _context;

    public ManagedTls(TalosCredentials cred)
    {
        if (cred.KeyLabel is not ("EC PRIVATE KEY" or "RSA PRIVATE KEY" or "PRIVATE KEY"))
            throw new TalosException("key not supported", $"{cred.KeyLabel} の鍵はこの OS では使えない(Linux で動かす)");
        X509Certificate2? cert = null;
        try
        {
            // 鍵は DER から直接読む(PEM の文字列を作らない)
            using (var pub = X509Certificate2.CreateFromPem(cred.Crt))
                cert = WithKey(pub, cred);
            if (OperatingSystem.IsWindows())
            {
                // SChannel は保存していない鍵をクライアント証明書に使えない(EphemeralKeySet も使えない)ので、PKCS#12 を通して持ち直す。
                // このとき Windows は鍵をキーコンテナに置き、Dispose で消す
                var pfx = cert.Export(X509ContentType.Pkcs12);
                try
                {
                    var loaded = X509CertificateLoader.LoadPkcs12(pfx, null);
                    cert.Dispose();
                    cert = loaded;
                }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
            _ca = [];
            _ca.ImportFromPem(cred.Ca);
            _context = SslStreamCertificateContext.Create(cert, null, offline: true);
            _cert = cert;
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            cert?.Dispose();
            // .NET の言う理由に鍵は入らない
            throw new TalosException("talosconfig unreadable", e.Message);
        }
        catch
        {
            cert?.Dispose();
            throw;
        }
    }

    /// <summary>証明書に鍵を付ける。ECDSA か RSA でなければ key not supported</summary>
    static X509Certificate2 WithKey(X509Certificate2 pub, TalosCredentials cred)
    {
        switch (cred.KeyLabel)
        {
            case "EC PRIVATE KEY":
            {
                using var ec = ECDsa.Create();
                ec.ImportECPrivateKey(cred.Key, out _);
                return pub.CopyWithPrivateKey(ec);
            }
            case "RSA PRIVATE KEY":
            {
                using var rsa = RSA.Create();
                rsa.ImportRSAPrivateKey(cred.Key, out _);
                return pub.CopyWithPrivateKey(rsa);
            }
            default:
            {
                // PKCS#8。ECDSA か RSA のどちらか(Ed25519 の PKCS#8 はどちらでも読めない)
                using (var ec = ECDsa.Create())
                    try
                    {
                        ec.ImportPkcs8PrivateKey(cred.Key, out _);
                        return pub.CopyWithPrivateKey(ec);
                    }
                    catch (CryptographicException) { }
                using var rsa = RSA.Create();
                try { rsa.ImportPkcs8PrivateKey(cred.Key, out _); }
                catch (CryptographicException e) { throw new TalosException("key not supported", $"この OS では ECDSA と RSA の鍵だけ使える(Linux で動かす): {e.Message}"); }
                return pub.CopyWithPrivateKey(rsa);
            }
        }
    }

    public override async Task<Stream> HandshakeAsync(Stream inner, string host, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ClientCertificateContext = _context,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, cert, _, errors) => Trusted(cert, errors),
            }, ct);
            return ssl;
        }
        catch (AuthenticationException e)
        {
            await ssl.DisposeAsync();
            throw new TalosTlsException(e.Message, e);
        }
        catch
        {
            await ssl.DisposeAsync();
            throw;
        }
    }

    /// <summary>名前が合い、talosconfig の CA だけを根にして鎖が組めること(OS の信じる CA は使わない)</summary>
    bool Trusted(X509Certificate? cert, SslPolicyErrors errors)
    {
        if (cert is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable) || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.AddRange(_ca);
        // サーバーの証明書であること(apid の証明書は serverAuth)
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        if (cert is X509Certificate2 c2) return chain.Build(c2);
        using var copy = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return chain.Build(copy);
    }

    public override void Dispose()
    {
        _cert.Dispose();
        foreach (var c in _ca) c.Dispose();
    }
}

/// <summary>Linux。OpenSSL の SSL_CTX を 1 つ作って持つ(鍵は OpenSSL の中にだけ残る)。つなぐたびに SSL を作る</summary>
[SupportedOSPlatform("linux")]
internal sealed class OpenSslTls : TalosTls
{
    nint _ctx;
    readonly bool _server;
    /// <summary>_ctx を読んで SSL を作るところと、放すところを分ける(SSL は SSL_CTX の参照を持つので、作ったあとは放してよい)</summary>
    readonly Lock _ctxGate = new();

    public OpenSslTls(TalosCredentials cred) : this(cred, server: false) { }

    /// <summary>server は試験の偽の Talos API 用(相手のクライアント証明書を求めて CA で確かめる)</summary>
    internal unsafe OpenSslTls(TalosCredentials cred, bool server)
    {
        _server = server;
        _ctx = OpenSsl.SSL_CTX_new(server ? OpenSsl.TLS_server_method() : OpenSsl.TLS_client_method());
        if (_ctx == 0) throw OpenSsl.Error("SSL_CTX_new");
        try
        {
            if (OpenSsl.SSL_CTX_ctrl(_ctx, OpenSsl.SSL_CTRL_SET_MIN_PROTO_VERSION, OpenSsl.TLS1_2_VERSION, 0) != 1) throw OpenSsl.Error("SSL_CTX_set_min_proto_version");
            var certs = Certificates(cred.Crt);
            if (certs.Count == 0) throw new TalosException("talosconfig unreadable", "crt に証明書が無い");
            UseCertificate(certs);
            UseKey(cred.Key);
            var store = OpenSsl.SSL_CTX_get_cert_store(_ctx);
            var cas = Certificates(cred.Ca);
            if (cas.Count == 0) throw new TalosException("talosconfig unreadable", "ca に証明書が無い");
            foreach (var der in cas)
            {
                var x = D2iX509(der);
                try { if (OpenSsl.X509_STORE_add_cert(store, x) != 1) throw OpenSsl.Error("X509_STORE_add_cert"); }
                finally { OpenSsl.X509_free(x); }
            }
            OpenSsl.SSL_CTX_set_verify(_ctx, server ? OpenSsl.SSL_VERIFY_PEER | OpenSsl.SSL_VERIFY_FAIL_IF_NO_PEER_CERT : OpenSsl.SSL_VERIFY_PEER, 0);
            if (!server)
            {
                ReadOnlySpan<byte> h2 = [2, (byte)'h', (byte)'2'];
                fixed (byte* p = h2)
                    if (OpenSsl.SSL_CTX_set_alpn_protos(_ctx, p, (uint)h2.Length) != 0) throw OpenSsl.Error("SSL_CTX_set_alpn_protos");
            }
        }
        catch
        {
            OpenSsl.SSL_CTX_free(_ctx);
            _ctx = 0;
            throw;
        }
    }

    static List<byte[]> Certificates(string pem)
    {
        var list = new List<byte[]>();
        var rest = pem.AsSpan();
        while (PemEncoding.TryFind(rest, out var f))
        {
            if (rest[f.Label].SequenceEqual("CERTIFICATE")) list.Add(Convert.FromBase64String(rest[f.Base64Data].ToString()));
            rest = rest[f.Location.End..];
        }
        return list;
    }

    static unsafe nint D2iX509(byte[] der)
    {
        fixed (byte* p = der)
        {
            var q = p;
            var x = OpenSsl.d2i_X509(0, &q, der.Length);
            return x != 0 ? x : throw new TalosException("talosconfig unreadable", OpenSsl.Error("d2i_X509").Message);
        }
    }

    /// <summary>証明書と、続く中間の証明書(あれば)</summary>
    void UseCertificate(List<byte[]> certs)
    {
        var leaf = D2iX509(certs[0]);
        try { if (OpenSsl.SSL_CTX_use_certificate(_ctx, leaf) != 1) throw OpenSsl.Error("SSL_CTX_use_certificate"); }
        finally { OpenSsl.X509_free(leaf); }
        foreach (var der in certs.Skip(1))
        {
            // add0 は x を持っていくので、成功したら free しない
            var x = D2iX509(der);
            if (OpenSsl.SSL_CTX_ctrl(_ctx, OpenSsl.SSL_CTRL_EXTRA_CHAIN_CERT, 0, x) != 1)
            {
                OpenSsl.X509_free(x);
                throw OpenSsl.Error("SSL_CTX_add_extra_chain_cert");
            }
        }
    }

    /// <summary>鍵(PKCS#8・SEC1 の EC・PKCS#1 の RSA の DER。Go の書く ED25519 PRIVATE KEY の中身は PKCS#8)</summary>
    unsafe void UseKey(byte[] der)
    {
        nint key;
        fixed (byte* p = der)
        {
            var q = p;
            key = OpenSsl.d2i_AutoPrivateKey(0, &q, der.Length);
        }
        if (key == 0) throw new TalosException("key not supported", OpenSsl.Error("d2i_AutoPrivateKey").Message);
        try
        {
            if (OpenSsl.SSL_CTX_use_PrivateKey(_ctx, key) != 1) throw OpenSsl.Error("SSL_CTX_use_PrivateKey");
            if (OpenSsl.SSL_CTX_check_private_key(_ctx) != 1) throw new TalosException("talosconfig unreadable", "key が crt と合わない");
        }
        finally { OpenSsl.EVP_PKEY_free(key); }
    }

    public override async Task<Stream> HandshakeAsync(Stream inner, string host, CancellationToken ct)
    {
        var s = new OpenSslStream(inner, NewSsl(host));
        try
        {
            await s.HandshakeAsync(ct);
            return s;
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    unsafe nint NewSsl(string host)
    {
        nint ssl;
        lock (_ctxGate)
        {
            ObjectDisposedException.ThrowIf(_ctx == 0, this);
            ssl = OpenSsl.SSL_new(_ctx);
        }
        if (ssl == 0) throw OpenSsl.Error("SSL_new");
        try
        {
            if (!_server)
            {
                // 相手の証明書の名前を確かめる。アドレスなら IP の SAN、名前なら DNS の SAN と SNI
                var param = OpenSsl.SSL_get0_param(ssl);
                var name = Encoding.ASCII.GetBytes(host + "\0");
                fixed (byte* p = name)
                {
                    if (IsAddress(host))
                    {
                        if (OpenSsl.X509_VERIFY_PARAM_set1_ip_asc(param, p) != 1) throw OpenSsl.Error("X509_VERIFY_PARAM_set1_ip_asc");
                    }
                    else
                    {
                        if (OpenSsl.X509_VERIFY_PARAM_set1_host(param, p, (nuint)(name.Length - 1)) != 1) throw OpenSsl.Error("X509_VERIFY_PARAM_set1_host");
                        if (OpenSsl.SSL_ctrl(ssl, OpenSsl.SSL_CTRL_SET_TLSEXT_HOSTNAME, OpenSsl.TLSEXT_NAMETYPE_host_name, (nint)p) != 1) throw OpenSsl.Error("SSL_set_tlsext_host_name");
                    }
                }
            }
            var rbio = OpenSsl.BIO_new(OpenSsl.BIO_s_mem());
            var wbio = OpenSsl.BIO_new(OpenSsl.BIO_s_mem());
            if (rbio == 0 || wbio == 0)
            {
                if (rbio != 0) OpenSsl.BIO_free(rbio);
                if (wbio != 0) OpenSsl.BIO_free(wbio);
                throw OpenSsl.Error("BIO_new");
            }
            OpenSsl.SSL_set_bio(ssl, rbio, wbio);
            if (_server) OpenSsl.SSL_set_accept_state(ssl);
            else OpenSsl.SSL_set_connect_state(ssl);
            return ssl;
        }
        catch
        {
            OpenSsl.SSL_free(ssl);
            throw;
        }
    }

    public override void Dispose()
    {
        lock (_ctxGate)
        {
            if (_ctx == 0) return;
            OpenSsl.SSL_CTX_free(_ctx);
            _ctx = 0;
        }
    }
}

/// <summary>
/// OpenSSL の SSL を、メモリの BIO 2 つで非同期の流れにしたもの。暗号化したバイトは inner(TCP)と行き来する。
/// SSL は同時に触れないので、OpenSSL を呼ぶところは _gate で囲む(inner の読み書きの間は持たない)。
/// 書き出しは _send で 1 つずつにし、BIO から出した順に inner に書く(読む側が出したもの、TLS 1.3 の KeyUpdate の返事なども同じ口から)。
/// 読む側は _send を待たない: 書く側が書いている間は、書く側が終わったあとに出す(Kick)。
/// BIO から出した暗号のバイトは、取り消されても必ず inner に書く(途中で捨てると TLS の連番がずれ、その接続は使えなくなる)
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class OpenSslStream(Stream inner, nint ssl) : Stream
{
    nint _ssl = ssl;
    readonly Lock _gate = new();
    readonly SemaphoreSlim _send = new(1, 1);
    readonly byte[] _in = new byte[16 * 1024];

    public async Task HandshakeAsync(CancellationToken ct)
    {
        while (true)
        {
            var (r, err, failure) = Step();
            // 握手の間はほかに書く人がいない。断るときの alert も送る
            await SendPendingAsync();
            if (r == 1) return;
            if (err == OpenSsl.SSL_ERROR_WANT_READ)
            {
                if (!await FillAsync(ct)) throw new TalosTlsException("握手の途中で相手が切った");
                continue;
            }
            throw failure!;
        }
    }

    nint Ssl => _ssl != 0 ? _ssl : throw new ObjectDisposedException(nameof(OpenSslStream));

    // OpenSSL を呼ぶところは同期のメソッドに分ける(await をまたいでポインタや lock を持たない)。
    // 失敗の理由(OpenSSL の失敗の列はスレッドごと)は、失敗したその場で _gate の中で読む

    (int Result, int Error, TalosTlsException? Failure) Step()
    {
        lock (_gate)
        {
            OpenSsl.ERR_clear_error();
            var r = OpenSsl.SSL_do_handshake(Ssl);
            if (r == 1) return (r, 0, null);
            var err = OpenSsl.SSL_get_error(Ssl, r);
            return (r, err, err == OpenSsl.SSL_ERROR_WANT_READ ? null : FailureLocked("握手", err));
        }
    }

    unsafe void Feed(int n)
    {
        lock (_gate)
            fixed (byte* p = _in)
                if (OpenSsl.BIO_write(OpenSsl.SSL_get_rbio(Ssl), p, n) != n) throw OpenSsl.Error("BIO_write");
    }

    unsafe (int Result, int Error, TalosTlsException? Failure) Decrypt(Memory<byte> buffer)
    {
        lock (_gate)
        {
            OpenSsl.ERR_clear_error();
            int r;
            using (var pin = buffer.Pin())
                r = OpenSsl.SSL_read(Ssl, (byte*)pin.Pointer, buffer.Length);
            if (r > 0) return (r, 0, null);
            var err = OpenSsl.SSL_get_error(Ssl, r);
            return (r, err, err is OpenSsl.SSL_ERROR_WANT_READ or OpenSsl.SSL_ERROR_ZERO_RETURN ? null : FailureLocked("読み込み", err));
        }
    }

    /// <summary>平文を最大 16 KiB 暗号化し、書いた量と送るバイトを返す</summary>
    unsafe (int Written, byte[] Out) Encrypt(ReadOnlyMemory<byte> buffer)
    {
        lock (_gate)
        {
            OpenSsl.ERR_clear_error();
            int r;
            using (var pin = buffer.Pin())
                r = OpenSsl.SSL_write(Ssl, (byte*)pin.Pointer, Math.Min(buffer.Length, 16 * 1024));
            if (r <= 0) throw FailureLocked("書き込み", OpenSsl.SSL_get_error(Ssl, r));
            return (r, DrainLocked());
        }
    }

    byte[] Drain()
    {
        lock (_gate) return _ssl == 0 ? [] : DrainLocked();
    }

    bool HasPending()
    {
        lock (_gate) return _ssl != 0 && OpenSsl.BIO_ctrl(OpenSsl.SSL_get_wbio(_ssl), OpenSsl.BIO_CTRL_PENDING, 0, 0) > 0;
    }

    /// <summary>失敗の理由(_gate の中で、失敗したすぐあとに呼ぶ)。証明書を確かめられなかったときは、その理由(期限切れ・知らない CA・名前が違うなど)</summary>
    TalosTlsException FailureLocked(string what, int err)
    {
        var v = OpenSsl.SSL_get_verify_result(Ssl);
        var detail = OpenSsl.Error($"{what} (SSL_get_error {err})").Message;
        return new TalosTlsException(v != 0 ? $"相手の証明書: {Marshal.PtrToStringUTF8(OpenSsl.X509_verify_cert_error_string(v))}" : detail);
    }

    /// <summary>inner から読んで、読む側の BIO に入れる。相手が切ったら false</summary>
    async Task<bool> FillAsync(CancellationToken ct)
    {
        var n = await inner.ReadAsync(_in, ct);
        if (n == 0) return false;
        Feed(n);
        return true;
    }

    /// <summary>書く側の BIO に溜まったものを取り出す(_gate の中で呼ぶ)</summary>
    unsafe byte[] DrainLocked()
    {
        var wbio = OpenSsl.SSL_get_wbio(Ssl);
        var pending = (int)OpenSsl.BIO_ctrl(wbio, OpenSsl.BIO_CTRL_PENDING, 0, 0);
        if (pending <= 0) return [];
        var b = new byte[pending];
        fixed (byte* p = b)
            if (OpenSsl.BIO_read(wbio, p, pending) != pending) throw OpenSsl.Error("BIO_read");
        return b;
    }

    /// <summary>溜まったものを待って書く(握手の間だけ使う)</summary>
    async Task SendPendingAsync()
    {
        await _send.WaitAsync(CancellationToken.None);
        try
        {
            var b = Drain();
            if (b.Length > 0) await inner.WriteAsync(b, CancellationToken.None);
        }
        finally { _send.Release(); }
        await KickAsync();
    }

    /// <summary>溜まったものがあり、ほかに書く人がいなければ書く。書く人がいれば、その人が終わったあとに出す</summary>
    async Task KickAsync()
    {
        while (HasPending() && _send.Wait(0))
        {
            try
            {
                var b = Drain();
                if (b.Length > 0) await inner.WriteAsync(b, CancellationToken.None);
            }
            finally { _send.Release(); }
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            var (r, err, failure) = Decrypt(buffer);
            await KickAsync();
            if (r > 0) return r;
            if (err == OpenSsl.SSL_ERROR_ZERO_RETURN) return 0;
            if (err == OpenSsl.SSL_ERROR_WANT_READ)
            {
                // close_notify を送らずに切られても、終わりとして扱う(HTTP/2 は自分の枠で終わりが分かる)
                if (!await FillAsync(ct)) return 0;
                continue;
            }
            throw failure!;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await _send.WaitAsync(ct);
        try
        {
            var done = 0;
            while (done < buffer.Length)
            {
                var (written, b) = Encrypt(buffer[done..]);
                done += written;
                if (b.Length > 0) await inner.WriteAsync(b, CancellationToken.None);
            }
        }
        finally { _send.Release(); }
        // 書いている間に読む側が出したもの
        await KickAsync();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override void Flush() => inner.Flush();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                // SSL_free は SSL_set_bio で渡した BIO も放す
                if (_ssl != 0) OpenSsl.SSL_free(_ssl);
                _ssl = 0;
            }
            inner.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>libssl と libcrypto(OpenSSL 3)。使うものだけ</summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class OpenSsl
{
    const string Ssl = "libssl.so.3";
    const string Crypto = "libcrypto.so.3";

    public const int SSL_ERROR_WANT_READ = 2;
    public const int SSL_ERROR_ZERO_RETURN = 6;
    public const int SSL_VERIFY_PEER = 1;
    public const int SSL_VERIFY_FAIL_IF_NO_PEER_CERT = 2;
    public const int SSL_CTRL_EXTRA_CHAIN_CERT = 14;
    public const int SSL_CTRL_SET_TLSEXT_HOSTNAME = 55;
    public const int SSL_CTRL_SET_MIN_PROTO_VERSION = 123;
    public const int TLSEXT_NAMETYPE_host_name = 0;
    public const int TLS1_2_VERSION = 0x0303;
    public const int BIO_CTRL_PENDING = 10;

    /// <summary>OpenSSL の失敗の列を読んで消し、1 つの例外にする</summary>
    public static TalosTlsException Error(string what)
    {
        var parts = new List<string>();
        var buf = stackalloc byte[256];
        for (nuint e; (e = ERR_get_error()) != 0 && parts.Count < 4;)
        {
            ERR_error_string_n(e, buf, 256);
            parts.Add(Marshal.PtrToStringUTF8((nint)buf) ?? "");
        }
        ERR_clear_error();
        return new TalosTlsException(parts.Count == 0 ? what : $"{what}: {string.Join("; ", parts)}");
    }

    [LibraryImport(Ssl)] public static partial nint TLS_client_method();
    [LibraryImport(Ssl)] public static partial nint TLS_server_method();
    [LibraryImport(Ssl)] public static partial nint SSL_CTX_new(nint method);
    [LibraryImport(Ssl)] public static partial void SSL_CTX_free(nint ctx);
    [LibraryImport(Ssl)] public static partial nint SSL_CTX_ctrl(nint ctx, int cmd, nint larg, nint parg);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_use_certificate(nint ctx, nint x509);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_use_PrivateKey(nint ctx, nint pkey);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_check_private_key(nint ctx);
    [LibraryImport(Ssl)] public static partial nint SSL_CTX_get_cert_store(nint ctx);
    [LibraryImport(Ssl)] public static partial void SSL_CTX_set_verify(nint ctx, int mode, nint callback);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_alpn_protos(nint ctx, byte* protos, uint len);
    [LibraryImport(Ssl)] public static partial nint SSL_new(nint ctx);
    [LibraryImport(Ssl)] public static partial void SSL_free(nint ssl);
    [LibraryImport(Ssl)] public static partial void SSL_set_bio(nint ssl, nint rbio, nint wbio);
    [LibraryImport(Ssl)] public static partial nint SSL_get_rbio(nint ssl);
    [LibraryImport(Ssl)] public static partial nint SSL_get_wbio(nint ssl);
    [LibraryImport(Ssl)] public static partial void SSL_set_connect_state(nint ssl);
    [LibraryImport(Ssl)] public static partial void SSL_set_accept_state(nint ssl);
    [LibraryImport(Ssl)] public static partial int SSL_do_handshake(nint ssl);
    [LibraryImport(Ssl)] public static partial int SSL_read(nint ssl, byte* buf, int num);
    [LibraryImport(Ssl)] public static partial int SSL_write(nint ssl, byte* buf, int num);
    [LibraryImport(Ssl)] public static partial int SSL_get_error(nint ssl, int ret);
    [LibraryImport(Ssl)] public static partial nint SSL_get0_param(nint ssl);
    [LibraryImport(Ssl)] public static partial nint SSL_ctrl(nint ssl, int cmd, nint larg, nint parg);
    [LibraryImport(Ssl)] public static partial nint SSL_get_verify_result(nint ssl);

    [LibraryImport(Crypto)] public static partial nint BIO_s_mem();
    [LibraryImport(Crypto)] public static partial nint BIO_new(nint method);
    [LibraryImport(Crypto)] public static partial int BIO_free(nint bio);
    [LibraryImport(Crypto)] public static partial int BIO_read(nint bio, byte* buf, int len);
    [LibraryImport(Crypto)] public static partial int BIO_write(nint bio, byte* buf, int len);
    [LibraryImport(Crypto)] public static partial nint BIO_ctrl(nint bio, int cmd, nint larg, nint parg);
    [LibraryImport(Crypto)] public static partial nint d2i_X509(nint px, byte** input, nint len);
    [LibraryImport(Crypto)] public static partial void X509_free(nint x509);
    [LibraryImport(Crypto)] public static partial nint d2i_AutoPrivateKey(nint pkey, byte** input, nint len);
    [LibraryImport(Crypto)] public static partial void EVP_PKEY_free(nint pkey);
    [LibraryImport(Crypto)] public static partial int X509_STORE_add_cert(nint store, nint x509);
    [LibraryImport(Crypto)] public static partial int X509_VERIFY_PARAM_set1_host(nint param, byte* name, nuint namelen);
    [LibraryImport(Crypto)] public static partial int X509_VERIFY_PARAM_set1_ip_asc(nint param, byte* ipasc);
    [LibraryImport(Crypto)] public static partial nint X509_verify_cert_error_string(nint n);
    [LibraryImport(Crypto)] public static partial nuint ERR_get_error();
    [LibraryImport(Crypto)] public static partial void ERR_error_string_n(nuint e, byte* buf, nuint len);
    [LibraryImport(Crypto)] public static partial void ERR_clear_error();
}
