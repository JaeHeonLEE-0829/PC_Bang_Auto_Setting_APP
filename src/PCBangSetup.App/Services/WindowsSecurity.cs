using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class WindowsSecurity
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr ptr);

    /// <summary>The key of the records on this PC, or a new one. A new one is written by <see cref="KeepJournalKey"/> with the first record: opening the app alone leaves nothing.</summary>
    public static byte[] JournalKey(string dataRoot)
    {
        var file = PathSafety.Child(dataRoot, "journal.key");
        return File.Exists(file) ? Unprotect(File.ReadAllBytes(file)) : RandomNumberGenerator.GetBytes(32);
    }

    public static void KeepJournalKey(string dataRoot, byte[] key)
    {
        var file = PathSafety.Child(dataRoot, "journal.key");
        if (File.Exists(file)) return;
        Directory.CreateDirectory(dataRoot);
        var part = file + ".tmp";
        File.WriteAllBytes(part, Transform(key, true)); File.Move(part, file);
    }

    /// <summary>Only once no record is left.</summary>
    public static void ForgetJournalKey(string dataRoot)
    {
        if (!Directory.Exists(dataRoot)) return;
        foreach (var name in new[] { "journal.key", "journal.key.tmp" }) { var file = PathSafety.Child(dataRoot, name); if (File.Exists(file)) File.Delete(file); }
        if (!Directory.EnumerateFileSystemEntries(dataRoot).Any()) Directory.Delete(dataRoot);
    }

    public static byte[] Protect(byte[] input) => Transform(input, true);
    public static byte[] Unprotect(byte[] input) => Transform(input, false);
    private static byte[] Transform(byte[] bytes, bool protect)
    {
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            Blob output;
            bool ok = protect
                ? CryptProtectData(ref input, "PCBangSetup journal", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException("이 Windows 사용자의 변경 기록 키를 열 수 없습니다.");
            try { var result = new byte[output.Length]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally { LocalFree(output.Data); }
        }
        finally
        {
            for (int i = 0; i < input.Length; i++) Marshal.WriteByte(input.Data, i, 0);
            Marshal.FreeHGlobal(input.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string File; public IntPtr Handle; public IntPtr Subject; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustData
    {
        public uint Size; public IntPtr PolicyCallback, SipClient; public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File; public uint StateAction; public IntPtr StateData; public IntPtr Url;
        public uint ProviderFlags, UiContext;
    }
    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr window, [In] ref Guid action, ref TrustData data);

    public static void VerifyPublisher(string path, bool brave) =>
        VerifyPublisher(path, brave ? ["Brave Software, Inc.", "Brave Software Inc"] : ["AnyDesk Software GmbH", "philandro Software GmbH"]);

    public static void VerifyPublisher(string path, params string[] publishers)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), File = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = pointer, ProviderFlags = 0x1000 };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0)
                throw new SetupException("다운로드한 파일의 Windows 전자서명을 검증할 수 없습니다. 파일을 실행하지 않았습니다.");
#pragma warning disable SYSLIB0057
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            string name = certificate.GetNameInfo(X509NameType.SimpleName, false);
            if (!publishers.Contains(name, StringComparer.Ordinal)) throw new SetupException("공식 배포자의 전자서명과 일치하지 않아 실행을 중단했습니다.");
        }
        finally { Marshal.DestroyStructure<TrustFile>(pointer); Marshal.FreeHGlobal(pointer); }
    }
}
