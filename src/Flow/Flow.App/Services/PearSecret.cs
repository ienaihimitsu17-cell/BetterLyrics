using System.Runtime.InteropServices;
using System.Text;

namespace Flow.Services;

// DPAPI's default scope is the current Windows user. Do not permit a UI prompt
// from a background save, and never fall back to writing a plaintext token.
internal static class PearSecret
{
    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public nint Data; }

    public static string Protect(string token) => Convert.ToBase64String(ConvertBlob(Encoding.UTF8.GetBytes(token), true));
    public static string Unprotect(string text) => Encoding.UTF8.GetString(ConvertBlob(Convert.FromBase64String(text), false));

    static unsafe byte[] ConvertBlob(byte[] input, bool protect)
    {
        fixed (byte* bytes = input)
        {
            var source = new Blob { Size = input.Length, Data = (nint)bytes };
            Blob output;
            var ok = protect ? CryptProtectData(ref source, 0, 0, 0, 0, 1, out output)
                : CryptUnprotectData(ref source, 0, 0, 0, 0, 1, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptProtectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint memory);
}
