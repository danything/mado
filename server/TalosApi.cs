using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Mado;

// Talos API(gRPC)のうち、ダッシュボードと電源の操作に使うものだけを自前で話す。
// gRPC は HTTP/2 の POST で、本文はメッセージごとに「圧縮の印 1 バイト + 長さ 4 バイト(ビッグエンディアン)+ protobuf」、
// 結果は trailers の grpc-status(と grpc-message)。HTTP/2 は .NET の SocketsHttpHandler に任せ、TLS は TalosTls(Ed25519 のため)。
// メッセージの形は server/talos/proto/ の .proto(siderolabs/talos の api/ から使うものだけを写したもの。MPL-2.0)。
// 番号は TalosProto.Fields に書き、試験(TalosApiTests)が .proto と突き合わせる

/// <summary>Talos API が返した失敗。Code は gRPC の状態(7 は PermissionDenied、14 は Unavailable など)</summary>
internal sealed class TalosApiException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    public const int PermissionDenied = 7, Unauthenticated = 16, Unavailable = 14, Unimplemented = 12;
}

internal sealed record TalosVersion(string Tag);
internal sealed record TalosMemory(ulong Total, ulong Free, ulong Available, ulong Buffers, ulong Cached);
internal sealed record TalosCpu(double User, double Nice, double System, double Idle, double Iowait, double Irq, double SoftIrq, double Steal)
{
    public double Total => User + Nice + System + Idle + Iowait + Irq + SoftIrq + Steal;
    public double Busy => Total - Idle - Iowait;
}
internal sealed record TalosSystemStat(ulong BootTime, TalosCpu? CpuTotal, int Cores, ulong ProcsRunning, ulong ProcsBlocked);
internal sealed record TalosLoad(double Load1, double Load5, double Load15);
internal sealed record TalosProcess(int Pid, string State, int Threads, double CpuTime, ulong Rss, string Command, string Executable);
internal sealed record TalosService(string Id, string State, bool HealthUnknown, bool Healthy, string HealthMessage);

/// <summary>ダッシュボードと電源の操作が使う Talos API。TalosClient が本物で、試験では偽物を渡す</summary>
internal interface ITalosMachine : IDisposable
{
    Task<TalosVersion> Version(CancellationToken ct);
    Task<string> Hostname(CancellationToken ct);
    Task<TalosMemory> Memory(CancellationToken ct);
    Task<TalosSystemStat> SystemStat(CancellationToken ct);
    Task<TalosLoad> LoadAvg(CancellationToken ct);
    Task<IReadOnlyList<TalosProcess>> Processes(CancellationToken ct);
    Task<IReadOnlyList<TalosService>> ServiceList(CancellationToken ct);
    /// <summary>machined などのサービスのログ(follow)。届いた塊ごと(行の途中で切れることがある)</summary>
    IAsyncEnumerable<byte[]> ServiceLogs(string id, int tailLines, CancellationToken ct);
    /// <summary>カーネルのログ(follow)。今あるものを全部送ってから、新しい行を 1 行ずつ</summary>
    IAsyncEnumerable<byte[]> Dmesg(CancellationToken ct);
    /// <summary>止める準備(cordon・drain・サービスの停止)をしてから電源を切る。受け付けたら返る</summary>
    Task Shutdown(CancellationToken ct);
    /// <summary>止める準備をしてから再起動する。受け付けたら返る</summary>
    Task Reboot(CancellationToken ct);
}

/// <summary>Talos API の MachineService のクライアント。1 つの HTTP/2 の接続を使い回し、切れたらつなぎ直す</summary>
internal sealed class TalosClient : ITalosMachine
{
    /// <summary>1 つのメッセージの大きさの上限(Processes でも数十 KB)</summary>
    const int MaxMessage = 16 * 1024 * 1024;
    const string Service = "/machine.MachineService/";
    /// <summary>入口 1 つにつなぐ(TCP と TLS の握手)期限</summary>
    static readonly TimeSpan EndpointTimeout = TimeSpan.FromSeconds(10);

    readonly HttpMessageInvoker _http;
    readonly Uri _base;
    readonly string _node;
    readonly IDisposable? _owned;

    /// <summary>
    /// connect は (endpoint, port, ct) で TLS まで済ませた流れを返す。endpoints を順に試す。
    /// 頼みには gRPC のメタデータ node(talosctl の --nodes と同じ。apid がそのノードに回す)を付ける
    /// </summary>
    internal TalosClient(TalosOptions o, Func<string, int, CancellationToken, Task<Stream>> connect, IDisposable? owned = null)
    {
        _node = o.Node;
        _owned = owned;
        // endpoints は 1 つ以上(Config が空を断る)
        var endpoints = o.Endpoints;
        _base = new Uri($"http://{(endpoints[0].Contains(':') ? $"[{endpoints[0]}]" : endpoints[0])}:{Target.TalosApi}/");
        _http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            // つなぐ期限は入口ごと(下の ConnectCallback)。1 つ目が黙っても 2 つ目を試す
            ConnectTimeout = Timeout.InfiniteTimeSpan,
            // ノードが止まったら早く気づく(HTTP/2 の PING)
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            ConnectCallback = async (_, ct) =>
            {
                Exception? last = null;
                foreach (var e in endpoints)
                {
                    using var each = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    each.CancelAfter(EndpointTimeout);
                    try { return await connect(e, Target.TalosApi, each.Token); }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { last = new TimeoutException($"{e}:{Target.TalosApi} に {EndpointTimeout.TotalSeconds} 秒でつながらない", ex); }
                    // 届かない・TLS で断った(OpenSSL は TalosTlsException、SslStream は AuthenticationException)なら次の入口へ。どの入口も同じ CA で確かめる
                    catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException) { last = ex; }
                }
                throw last!;
            },
        }, disposeHandler: true);
    }

    /// <summary>talosconfig の鍵でつなぐ本物</summary>
    public static TalosClient Open(TalosOptions o, TalosCredentials cred)
    {
        var tls = TalosTls.Create(cred);
        return new TalosClient(o, tls.ConnectAsync, tls);
    }

    HttpRequestMessage Request(string method, byte[] message)
    {
        var body = new byte[5 + message.Length];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(1), (uint)message.Length);
        message.CopyTo(body, 5);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, Service + method))
        {
            Content = content,
            // h2c の事前の取り決め(TLS は ConnectCallback が済ませている)
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        req.Headers.TE.Add(new TransferCodingWithQualityHeaderValue("trailers"));
        req.Headers.Add("node", _node);
        return req;
    }

    /// <summary>1 つ頼んで、返事を 1 つ受ける</summary>
    async Task<byte[]> Unary(string method, byte[] request, CancellationToken ct)
    {
        byte[]? reply = null;
        await foreach (var m in Stream(method, request, ct))
            reply ??= m;
        return reply ?? throw new TalosApiException(13, $"{method}: 返事が無い");
    }

    /// <summary>頼んで、返事を順に受ける。終わったら trailers の grpc-status を確かめる</summary>
    async IAsyncEnumerable<byte[]> Stream(string method, byte[] request, [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = Request(method, request);
        using var res = await _http.SendAsync(req, ct);
        // 失敗だけのときは、grpc-status が headers に来る(Trailers-Only)
        Check(res.Headers, method);
        if (res.StatusCode != HttpStatusCode.OK)
            throw new TalosApiException(14, $"{method}: HTTP {(int)res.StatusCode}");
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        var head = new byte[5];
        while (true)
        {
            var got = await body.ReadAtLeastAsync(head, 5, throwOnEndOfStream: false, ct);
            if (got == 0) break;
            if (got < 5) throw new TalosApiException(13, $"{method}: 返事の途中で切れた");
            if (head[0] != 0) throw new TalosApiException(12, $"{method}: 圧縮した返事は読めない");
            var length = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(1));
            if (length > MaxMessage) throw new TalosApiException(8, $"{method}: 返事が大きすぎる ({length} バイト)");
            var message = new byte[length];
            await body.ReadExactlyAsync(message, ct);
            yield return message;
        }
        if (!res.TrailingHeaders.Contains("grpc-status") && !res.Headers.Contains("grpc-status"))
            throw new TalosApiException(13, $"{method}: grpc-status が無い");
        Check(res.TrailingHeaders, method);
    }

    static void Check(HttpHeaders headers, string method)
    {
        if (!headers.TryGetValues("grpc-status", out var status)) return;
        var code = int.TryParse(status.FirstOrDefault(), out var c) ? c : 2;
        if (code == 0) return;
        var message = headers.TryGetValues("grpc-message", out var m) ? Uri.UnescapeDataString(m.FirstOrDefault() ?? "") : "";
        throw new TalosApiException(code, $"{method}: {(message.Length > 0 ? message : $"grpc-status {code}")}");
    }

    public async Task<TalosVersion> Version(CancellationToken ct) => TalosProto.Version(await Unary("Version", [], ct));
    public async Task<string> Hostname(CancellationToken ct) => TalosProto.Hostname(await Unary("Hostname", [], ct));
    public async Task<TalosMemory> Memory(CancellationToken ct) => TalosProto.Memory(await Unary("Memory", [], ct));
    public async Task<TalosSystemStat> SystemStat(CancellationToken ct) => TalosProto.SystemStat(await Unary("SystemStat", [], ct));
    public async Task<TalosLoad> LoadAvg(CancellationToken ct) => TalosProto.LoadAvg(await Unary("LoadAvg", [], ct));
    public async Task<IReadOnlyList<TalosProcess>> Processes(CancellationToken ct) => TalosProto.Processes(await Unary("Processes", [], ct));
    public async Task<IReadOnlyList<TalosService>> ServiceList(CancellationToken ct) => TalosProto.ServiceList(await Unary("ServiceList", [], ct));

    public async IAsyncEnumerable<byte[]> ServiceLogs(string id, int tailLines, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var m in Stream("Logs", TalosProto.LogsRequest("system", id, follow: true, tailLines), ct))
            yield return TalosProto.Data(m);
    }

    public async IAsyncEnumerable<byte[]> Dmesg([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var m in Stream("Dmesg", TalosProto.DmesgRequest(follow: true, tail: false), ct))
            yield return TalosProto.Data(m);
    }

    // force は false(止める準備をする)、mode は DEFAULT。talosctl shutdown / reboot の既定と同じ
    public async Task Shutdown(CancellationToken ct) => TalosProto.CheckReply(await Unary("Shutdown", [], ct));
    public async Task Reboot(CancellationToken ct) => TalosProto.CheckReply(await Unary("Reboot", [], ct));

    public void Dispose()
    {
        _http.Dispose();
        _owned?.Dispose();
    }
}

/// <summary>protobuf の読み書き(使う型だけ)。番号は Fields に .proto の名前で書く</summary>
internal static class TalosProto
{
    /// <summary>
    /// .proto(server/talos/proto/)の番号。入れ子のクラスの名前がメッセージ、定数の名前がフィールド。
    /// 試験がこの表を .proto と突き合わせるので、ここに無い番号はデコードで使わない
    /// </summary>
    internal static class Fields
    {
        internal static class Metadata { public const int error = 2; }
        internal static class Data { public const int metadata = 1, bytes = 2; }
        internal static class VersionResponse { public const int messages = 1; }
        internal static class Version { public const int metadata = 1, version = 2; }
        internal static class VersionInfo { public const int tag = 1; }
        internal static class HostnameResponse { public const int messages = 1; }
        internal static class Hostname { public const int metadata = 1, hostname = 2; }
        internal static class MemoryResponse { public const int messages = 1; }
        internal static class Memory { public const int metadata = 1, meminfo = 2; }
        internal static class MemInfo { public const int memtotal = 1, memfree = 2, memavailable = 3, buffers = 4, cached = 5; }
        internal static class SystemStatResponse { public const int messages = 1; }
        internal static class SystemStat { public const int metadata = 1, boot_time = 2, cpu_total = 3, cpu = 4, process_running = 9, process_blocked = 10; }
        internal static class CPUStat { public const int user = 1, nice = 2, system = 3, idle = 4, iowait = 5, irq = 6, soft_irq = 7, steal = 8; }
        internal static class LoadAvgResponse { public const int messages = 1; }
        internal static class LoadAvg { public const int metadata = 1, load1 = 2, load5 = 3, load15 = 4; }
        internal static class ProcessesResponse { public const int messages = 1; }
        internal static class Process { public const int metadata = 1, processes = 2; }
        internal static class ProcessInfo { public const int pid = 1, state = 3, threads = 4, cpu_time = 5, resident_memory = 7, command = 8, executable = 9; }
        internal static class ServiceListResponse { public const int messages = 1; }
        internal static class ServiceList { public const int metadata = 1, services = 2; }
        internal static class ServiceInfo { public const int id = 1, state = 2, health = 4; }
        internal static class ServiceHealth { public const int unknown = 1, healthy = 2, last_message = 3; }
        internal static class LogsRequest { public const int @namespace = 1, id = 2, follow = 4, tail_lines = 5; }
        internal static class DmesgRequest { public const int follow = 1, tail = 2; }
        internal static class ShutdownResponse { public const int messages = 1; }
        internal static class Shutdown { public const int metadata = 1; }
    }

    // ---- 頼み ----

    public static byte[] LogsRequest(string ns, string id, bool follow, int tailLines)
    {
        var w = new ProtoWriter();
        w.String(Fields.LogsRequest.@namespace, ns);
        w.String(Fields.LogsRequest.id, id);
        w.Bool(Fields.LogsRequest.follow, follow);
        w.Varint(Fields.LogsRequest.tail_lines, (ulong)tailLines);
        return w.ToArray();
    }

    public static byte[] DmesgRequest(bool follow, bool tail)
    {
        var w = new ProtoWriter();
        w.Bool(Fields.DmesgRequest.follow, follow);
        w.Bool(Fields.DmesgRequest.tail, tail);
        return w.ToArray();
    }

    // ---- 返事 ----
    // どの返事も「repeated X messages = 1」で、X の 1 番が common.Metadata(apid が回したときの失敗の文が error に入る)

    /// <summary>messages の 1 つ目。無ければ空。metadata.error があれば失敗にする</summary>
    static ReadOnlySpan<byte> First(ReadOnlySpan<byte> response)
    {
        var r = new ProtoReader(response);
        while (r.Next(out var field, out var wire))
        {
            if (field == 1 && wire == ProtoReader.Len)
            {
                var m = r.Bytes();
                CheckMetadata(m);
                return m;
            }
            r.Skip(wire);
        }
        return [];
    }

    static void CheckMetadata(ReadOnlySpan<byte> message)
    {
        var r = new ProtoReader(message);
        while (r.Next(out var field, out var wire))
        {
            if (field == 1 && wire == ProtoReader.Len)
            {
                var md = new ProtoReader(r.Bytes());
                while (md.Next(out var f, out var w))
                {
                    if (f == Fields.Metadata.error && w == ProtoReader.Len && md.String() is { Length: > 0 } error)
                        throw new TalosApiException(2, error);
                    if (f != Fields.Metadata.error || w != ProtoReader.Len) md.Skip(w);
                }
                continue;
            }
            r.Skip(wire);
        }
    }

    /// <summary>Shutdown / Reboot の返事。中身は使わず、metadata.error だけ確かめる</summary>
    public static void CheckReply(byte[] response) => First(response);

    public static TalosVersion Version(byte[] response)
    {
        var r = new ProtoReader(First(response));
        var tag = "";
        while (r.Next(out var field, out var wire))
        {
            if (field == Fields.Version.version && wire == ProtoReader.Len)
            {
                var v = new ProtoReader(r.Bytes());
                while (v.Next(out var f, out var w))
                    if (f == Fields.VersionInfo.tag && w == ProtoReader.Len) tag = v.String();
                    else v.Skip(w);
            }
            else r.Skip(wire);
        }
        return new TalosVersion(tag);
    }

    public static string Hostname(byte[] response)
    {
        var r = new ProtoReader(First(response));
        var name = "";
        while (r.Next(out var field, out var wire))
            if (field == Fields.Hostname.hostname && wire == ProtoReader.Len) name = r.String();
            else r.Skip(wire);
        return name;
    }

    public static TalosMemory Memory(byte[] response)
    {
        var r = new ProtoReader(First(response));
        ulong total = 0, free = 0, available = 0, buffers = 0, cached = 0;
        while (r.Next(out var field, out var wire))
        {
            if (field != Fields.Memory.meminfo || wire != ProtoReader.Len) { r.Skip(wire); continue; }
            var m = new ProtoReader(r.Bytes());
            while (m.Next(out var f, out var w))
            {
                if (w != ProtoReader.VarintType) { m.Skip(w); continue; }
                // /proc/meminfo と同じ kB。あふれるような値は壊れた返事
                var raw = m.Varint();
                if (raw > ulong.MaxValue / 1024) throw new TalosApiException(13, "Memory: 値が大きすぎる");
                var v = raw * 1024;
                switch (f)
                {
                    case Fields.MemInfo.memtotal: total = v; break;
                    case Fields.MemInfo.memfree: free = v; break;
                    case Fields.MemInfo.memavailable: available = v; break;
                    case Fields.MemInfo.buffers: buffers = v; break;
                    case Fields.MemInfo.cached: cached = v; break;
                }
            }
        }
        return new TalosMemory(total, free, available, buffers, cached);
    }

    public static TalosSystemStat SystemStat(byte[] response)
    {
        var r = new ProtoReader(First(response));
        ulong boot = 0, running = 0, blocked = 0;
        TalosCpu? total = null;
        var cores = 0;
        while (r.Next(out var field, out var wire))
        {
            switch (field)
            {
                case Fields.SystemStat.boot_time when wire == ProtoReader.VarintType: boot = r.Varint(); break;
                case Fields.SystemStat.process_running when wire == ProtoReader.VarintType: running = r.Varint(); break;
                case Fields.SystemStat.process_blocked when wire == ProtoReader.VarintType: blocked = r.Varint(); break;
                case Fields.SystemStat.cpu_total when wire == ProtoReader.Len: total = Cpu(r.Bytes()); break;
                case Fields.SystemStat.cpu when wire == ProtoReader.Len: r.Skip(wire); cores++; break;
                default: r.Skip(wire); break;
            }
        }
        return new TalosSystemStat(boot, total, cores, running, blocked);
    }

    static TalosCpu Cpu(ReadOnlySpan<byte> message)
    {
        var r = new ProtoReader(message);
        double user = 0, nice = 0, system = 0, idle = 0, iowait = 0, irq = 0, softIrq = 0, steal = 0;
        while (r.Next(out var field, out var wire))
        {
            if (wire != ProtoReader.Fixed64) { r.Skip(wire); continue; }
            var v = r.Double();
            switch (field)
            {
                case Fields.CPUStat.user: user = v; break;
                case Fields.CPUStat.nice: nice = v; break;
                case Fields.CPUStat.system: system = v; break;
                case Fields.CPUStat.idle: idle = v; break;
                case Fields.CPUStat.iowait: iowait = v; break;
                case Fields.CPUStat.irq: irq = v; break;
                case Fields.CPUStat.soft_irq: softIrq = v; break;
                case Fields.CPUStat.steal: steal = v; break;
            }
        }
        return new TalosCpu(user, nice, system, idle, iowait, irq, softIrq, steal);
    }

    public static TalosLoad LoadAvg(byte[] response)
    {
        var r = new ProtoReader(First(response));
        double l1 = 0, l5 = 0, l15 = 0;
        while (r.Next(out var field, out var wire))
        {
            if (wire != ProtoReader.Fixed64) { r.Skip(wire); continue; }
            var v = r.Double();
            switch (field)
            {
                case Fields.LoadAvg.load1: l1 = v; break;
                case Fields.LoadAvg.load5: l5 = v; break;
                case Fields.LoadAvg.load15: l15 = v; break;
            }
        }
        return new TalosLoad(l1, l5, l15);
    }

    public static IReadOnlyList<TalosProcess> Processes(byte[] response)
    {
        var list = new List<TalosProcess>();
        var r = new ProtoReader(First(response));
        while (r.Next(out var field, out var wire))
        {
            if (field != Fields.Process.processes || wire != ProtoReader.Len) { r.Skip(wire); continue; }
            var p = new ProtoReader(r.Bytes());
            int pid = 0, threads = 0;
            double cpu = 0;
            ulong rss = 0;
            string state = "", command = "", executable = "";
            while (p.Next(out var f, out var w))
            {
                switch (f)
                {
                    case Fields.ProcessInfo.pid when w == ProtoReader.VarintType: pid = (int)p.Varint(); break;
                    case Fields.ProcessInfo.threads when w == ProtoReader.VarintType: threads = (int)p.Varint(); break;
                    case Fields.ProcessInfo.resident_memory when w == ProtoReader.VarintType: rss = p.Varint(); break;
                    case Fields.ProcessInfo.cpu_time when w == ProtoReader.Fixed64: cpu = p.Double(); break;
                    case Fields.ProcessInfo.state when w == ProtoReader.Len: state = p.String(); break;
                    case Fields.ProcessInfo.command when w == ProtoReader.Len: command = p.String(); break;
                    case Fields.ProcessInfo.executable when w == ProtoReader.Len: executable = p.String(); break;
                    default: p.Skip(w); break;
                }
            }
            list.Add(new TalosProcess(pid, state, threads, cpu, rss, command, executable));
        }
        return list;
    }

    public static IReadOnlyList<TalosService> ServiceList(byte[] response)
    {
        var list = new List<TalosService>();
        var r = new ProtoReader(First(response));
        while (r.Next(out var field, out var wire))
        {
            if (field != Fields.ServiceList.services || wire != ProtoReader.Len) { r.Skip(wire); continue; }
            var s = new ProtoReader(r.Bytes());
            string id = "", state = "", message = "";
            bool unknown = true, healthy = false;
            while (s.Next(out var f, out var w))
            {
                switch (f)
                {
                    case Fields.ServiceInfo.id when w == ProtoReader.Len: id = s.String(); break;
                    case Fields.ServiceInfo.state when w == ProtoReader.Len: state = s.String(); break;
                    case Fields.ServiceInfo.health when w == ProtoReader.Len:
                        // 項目が無い(false)ことも意味があるので、health があれば unknown は false から始める
                        unknown = false;
                        var h = new ProtoReader(s.Bytes());
                        while (h.Next(out var hf, out var hw))
                        {
                            switch (hf)
                            {
                                case Fields.ServiceHealth.unknown when hw == ProtoReader.VarintType: unknown = h.Varint() != 0; break;
                                case Fields.ServiceHealth.healthy when hw == ProtoReader.VarintType: healthy = h.Varint() != 0; break;
                                case Fields.ServiceHealth.last_message when hw == ProtoReader.Len: message = h.String(); break;
                                default: h.Skip(hw); break;
                            }
                        }
                        break;
                    default: s.Skip(w); break;
                }
            }
            list.Add(new TalosService(id, state, unknown, healthy, message));
        }
        return list;
    }

    /// <summary>common.Data の bytes。metadata.error があれば失敗にする</summary>
    public static byte[] Data(byte[] message)
    {
        CheckMetadata(message);
        var r = new ProtoReader(message);
        byte[] bytes = [];
        while (r.Next(out var field, out var wire))
            if (field == Fields.Data.bytes && wire == ProtoReader.Len) bytes = r.Bytes().ToArray();
            else r.Skip(wire);
        return bytes;
    }
}

/// <summary>protobuf のワイヤ形式を読む。形が壊れていれば TalosApiException(Internal)</summary>
internal ref struct ProtoReader(ReadOnlySpan<byte> data)
{
    public const int VarintType = 0, Fixed64 = 1, Len = 2, Fixed32 = 5;
    readonly ReadOnlySpan<byte> _data = data;
    int _pos;

    public bool Next(out int field, out int wire)
    {
        if (_pos >= _data.Length) { field = wire = 0; return false; }
        var key = Varint();
        // 番号は 29 ビットまで(大きすぎる key を切り詰めて既知の番号に化けさせない)
        if (key > uint.MaxValue || (key >> 3) == 0 || (key >> 3) > 0x1FFFFFFF) throw Bad();
        field = (int)(key >> 3);
        wire = (int)(key & 7);

        return true;
    }

    public ulong Varint()
    {
        ulong v = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (_pos >= _data.Length) throw Bad();
            var b = _data[_pos++];
            v |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) return v;
        }
        throw Bad();
    }

    public double Double()
    {
        if (_data.Length - _pos < 8) throw Bad();
        var v = BinaryPrimitives.ReadDoubleLittleEndian(_data[_pos..]);
        _pos += 8;
        return v;
    }

    public ReadOnlySpan<byte> Bytes()
    {
        var n = Varint();
        if (n > (ulong)(_data.Length - _pos)) throw Bad();
        var s = _data.Slice(_pos, (int)n);
        _pos += (int)n;
        return s;
    }

    public string String() => Encoding.UTF8.GetString(Bytes());

    public void Skip(int wire)
    {
        switch (wire)
        {
            case VarintType: Varint(); break;
            case Fixed64: if (_data.Length - _pos < 8) throw Bad(); _pos += 8; break;
            case Len: Bytes(); break;
            case Fixed32: if (_data.Length - _pos < 4) throw Bad(); _pos += 4; break;
            default: throw Bad();
        }
    }

    static TalosApiException Bad() => new(13, "protobuf の形が壊れている");
}

/// <summary>protobuf のワイヤ形式を書く。頼み(と試験の偽の返事)に使う</summary>
internal sealed class ProtoWriter
{
    readonly MemoryStream _out = new();

    void Raw(ulong v)
    {
        while (v >= 0x80) { _out.WriteByte((byte)(v | 0x80)); v >>= 7; }
        _out.WriteByte((byte)v);
    }

    void Key(int field, int wire) => Raw((ulong)field << 3 | (uint)wire);

    /// <summary>0 は書かない(proto3 の既定)</summary>
    public ProtoWriter Varint(int field, ulong v)
    {
        if (v == 0) return this;
        Key(field, ProtoReader.VarintType);
        Raw(v);
        return this;
    }

    public ProtoWriter Bool(int field, bool v) => Varint(field, v ? 1UL : 0);

    public ProtoWriter Double(int field, double v)
    {
        if (v == 0) return this;
        Key(field, ProtoReader.Fixed64);
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(b, v);
        _out.Write(b);
        return this;
    }

    public ProtoWriter Bytes(int field, ReadOnlySpan<byte> v)
    {
        Key(field, ProtoReader.Len);
        Raw((ulong)v.Length);
        _out.Write(v);
        return this;
    }

    public ProtoWriter String(int field, string v) => v.Length == 0 ? this : Bytes(field, Encoding.UTF8.GetBytes(v));

    public ProtoWriter Message(int field, Action<ProtoWriter> build)
    {
        var inner = new ProtoWriter();
        build(inner);
        return Bytes(field, inner.ToArray());
    }

    public byte[] ToArray() => _out.ToArray();
}
