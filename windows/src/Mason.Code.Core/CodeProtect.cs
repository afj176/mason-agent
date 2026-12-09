using System.Runtime.InteropServices;
using System.Text;

namespace Mason.Code;

/// <summary>Windows data protection for secrets Mason keeps in its data folder (MCP sign-ins, keys for model servers on
/// other computers): only the same Windows user on the same computer can read them back. The same scheme the app uses
/// for connection keys (ProtectedData, CurrentUser), called directly so every project that compiles this can use it.</summary>
public static class CodeProtect
{
    [StructLayout(LayoutKind.Sequential)] struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);

    static byte[] Transform(byte[] data, bool protect)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = handle.AddrOfPinnedObject() };
            // 1 = CRYPTPROTECT_UI_FORBIDDEN
            bool done = protect ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)
                                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!done) throw new System.Security.Cryptography.CryptographicException(Marshal.GetLastWin32Error());
            try { var bytes = new byte[output.Size]; Marshal.Copy(output.Data, bytes, 0, output.Size); return bytes; }
            finally { LocalFree(output.Data); }
        }
        finally { handle.Free(); }
    }

    public static string Protect(string text) => text.Length == 0 ? "" : Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(text), true));
    /// <summary>The text back, or "" when it cannot be read (another user, another computer, damaged).</summary>
    public static string Unprotect(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try { return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(text), false)); }
        catch (Exception e) when (e is FormatException or System.Security.Cryptography.CryptographicException) { return ""; }
    }
}
