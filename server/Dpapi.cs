using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Mado;

/// <summary>DPAPI(CryptProtectData / CryptUnprotectData)。保護は試験と、手元で作るとき用</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Dpapi
{
    const int UiForbidden = 0x1;
    const int LocalMachine = 0x4;

    public static byte[] Unprotect(byte[] blob) => Call(blob, protect: false, localMachine: false);

    /// <summary>LocalMachine の範囲で保護する(その PC のどのアカウントでも開ける。読める人はファイルの ACL で絞る)</summary>
    public static byte[] Protect(byte[] plain, bool localMachine = true) => Call(plain, protect: true, localMachine);

    static byte[] Call(byte[] input, bool protect, bool localMachine)
    {
        fixed (byte* p = input)
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = (nint)p };
            DataBlob outBlob = default;
            var flags = UiForbidden | (localMachine ? LocalMachine : 0);
            var ok = protect
                ? CryptProtectData(&inBlob, 0, null, 0, 0, flags, &outBlob)
                : CryptUnprotectData(&inBlob, 0, null, 0, 0, flags, &outBlob);
            if (!ok) throw new CryptographicException(Marshal.GetLastPInvokeError());
            try { return new Span<byte>((void*)outBlob.pbData, outBlob.cbData).ToArray(); }
            finally
            {
                new Span<byte>((void*)outBlob.pbData, outBlob.cbData).Clear();
                LocalFree(outBlob.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(DataBlob* dataIn, nint description, DataBlob* entropy, nint reserved, nint prompt, int flags, DataBlob* dataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(DataBlob* dataIn, nint description, DataBlob* entropy, nint reserved, nint prompt, int flags, DataBlob* dataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint mem);
}
