using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace PackagesUI.Services;

/// <summary>
/// Reads the encrypted Password that <c>dotnet nuget add source --password</c> writes on Windows: DPAPI for the
/// current user, with "NuGet" as extra entropy. Calls crypt32 directly so no extra package is needed.
/// </summary>
internal static partial class WindowsDataProtection
{
    [SupportedOSPlatform("windows")]
    public static string UnprotectNuGetPassword(string base64)
    {
        var data = Convert.FromBase64String(base64);
        var entropy = Encoding.UTF8.GetBytes("NuGet");
        var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var output = default(DataBlob);
        try
        {
            var input = new DataBlob { Size = data.Length, Data = dataHandle.AddrOfPinnedObject() };
            var extra = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref extra, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed ({Marshal.GetLastPInvokeError()}).");
            }

            var bytes = new byte[output.Size];
            Marshal.Copy(output.Data, bytes, 0, output.Size);
            var text = Encoding.UTF8.GetString(bytes);
            Array.Clear(bytes);
            return text;
        }
        finally
        {
            dataHandle.Free();
            entropyHandle.Free();
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }
        }
    }

    private const int UiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr LocalFree(IntPtr memory);
}
