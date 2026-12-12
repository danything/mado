using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Mado.Agent;

/// <summary>
/// libdatachannel(MPL-2.0)の C の API(rtc/rtc.h)のうち、DataChannel に要るものだけ。docs/agent.md の「エージェントの WebRTC」。
/// Windows は exe の隣の datachannel.dll(リリースの x64 のもの。agent/libdatachannel.targets が取る)、
/// Linux(e2e)はソースから作って入れた libdatachannel.so を読む。どちらも名前は "datachannel"。
/// 呼び返しは libdatachannel のスレッドから来る。例外を外に出さないよう、受けたら RtcPeer に渡すだけにする
/// </summary>
internal static unsafe partial class Rtc
{
    const string Lib = "datachannel";

    public const int LogWarning = 3;
    // rtcState
    public const int StateConnected = 2, StateDisconnected = 3, StateFailed = 4, StateClosed = 5;
    // rtcGatheringState
    public const int GatheringComplete = 2;

    /// <summary>rtcConfiguration。C の bool は 1 バイト</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Configuration
    {
        public byte** IceServers;
        public int IceServersCount;
        public byte* ProxyServer;
        public byte* BindAddress;
        public int CertificateType;
        public byte* CertificatePemFile;
        public byte* KeyPemFile;
        public byte* KeyPemPass;
        public byte EnableIceTcp;
        public byte EnableIceUdpMux;
        public byte DisableAutoNegotiation;
        public ushort PortRangeBegin;
        public ushort PortRangeEnd;
        public int Mtu;
        public int MaxMessageSize;
        /// <summary>0 のまま。DTLS の証明書を offer の a=fingerprint と比べ、offer を作ったブラウザだけとつなぐ</summary>
        public byte DisableFingerprintVerification;
    }

    [LibraryImport(Lib)] public static partial void rtcInitLogger(int level, delegate* unmanaged[Cdecl]<int, byte*, void> cb);
    [LibraryImport(Lib)] public static partial void rtcPreload();
    [LibraryImport(Lib)] public static partial void rtcSetUserPointer(int id, nint ptr);

    [LibraryImport(Lib)] public static partial int rtcCreatePeerConnection(Configuration* config);
    [LibraryImport(Lib)] public static partial int rtcClosePeerConnection(int pc);
    [LibraryImport(Lib)] public static partial int rtcDeletePeerConnection(int pc);
    [LibraryImport(Lib)] public static partial int rtcSetStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, nint, void> cb);
    [LibraryImport(Lib)] public static partial int rtcSetGatheringStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, nint, void> cb);
    [LibraryImport(Lib)] public static partial int rtcSetLocalCandidateCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, nint, void> cb);
    [LibraryImport(Lib)] public static partial int rtcSetDataChannelCallback(int pc, delegate* unmanaged[Cdecl]<int, int, nint, void> cb);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int rtcSetRemoteDescription(int pc, string sdp, string type);
    [LibraryImport(Lib)] public static partial int rtcGetLocalDescription(int pc, byte* buffer, int size);

    [LibraryImport(Lib)] public static partial int rtcGetDataChannelLabel(int dc, byte* buffer, int size);
    [LibraryImport(Lib)] public static partial int rtcSetClosedCallback(int id, delegate* unmanaged[Cdecl]<int, nint, void> cb);
    [LibraryImport(Lib)] public static partial int rtcSetErrorCallback(int id, delegate* unmanaged[Cdecl]<int, byte*, nint, void> cb);
    [LibraryImport(Lib)] public static partial int rtcSetMessageCallback(int id, delegate* unmanaged[Cdecl]<int, byte*, int, nint, void> cb);
    [LibraryImport(Lib)] public static partial int rtcSendMessage(int id, byte* data, int size);
    [LibraryImport(Lib)] public static partial int rtcClose(int id);
    [LibraryImport(Lib)] public static partial int rtcDelete(int id);
    [LibraryImport(Lib)] public static partial int rtcGetBufferedAmount(int id);
    [LibraryImport(Lib)] public static partial int rtcSetBufferedAmountLowThreshold(int id, int amount);
    [LibraryImport(Lib)] public static partial int rtcSetBufferedAmountLowCallback(int id, delegate* unmanaged[Cdecl]<int, nint, void> cb);

    static Action<string>? logSink;

    /// <summary>
    /// libdatachannel を読んで、警告より重いログを log に流す。読めなければ(DLL が無い、など)理由を返す。
    /// 2 回目からは何もしない
    /// </summary>
    public static string? Init(Action<string> log)
    {
        if (Interlocked.CompareExchange(ref logSink, log, null) is not null) return null;
        try
        {
            rtcInitLogger(LogWarning, &OnLog);
            rtcPreload();
            return null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            logSink = null;
            return e.Message;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnLog(int level, byte* message)
    {
        try { logSink?.Invoke($"libdatachannel: {Marshal.PtrToStringUTF8((nint)message)}"); }
        catch { }
    }

    /// <summary>C の文字列を返す関数(buffer と size を受ける)を呼んで、string にする</summary>
    public static string? ReadString(Func<nint, int, int> get, int size)
    {
        var buf = new byte[size];
        fixed (byte* p = buf)
        {
            var n = get((nint)p, size);
            if (n <= 0) return null;
            return Marshal.PtrToStringUTF8((nint)p);
        }
    }
}
