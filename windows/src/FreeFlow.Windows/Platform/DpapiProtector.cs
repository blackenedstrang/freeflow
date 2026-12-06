using System.ComponentModel;
using System.Runtime.InteropServices;
using FreeFlow.Core.Settings;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

/// <summary>Encrypts data for the current Windows user with DPAPI (CryptProtectData).</summary>
internal sealed class DpapiProtector : ISecretProtector
{
    // Application-specific entropy so other apps using DPAPI for this user cannot trivially decrypt our blobs.
    private static readonly byte[] Entropy = "FreeFlow.Windows/secrets/v1"u8.ToArray();

    public byte[] Protect(byte[] plaintext) => Transform(plaintext, protect: true);

    public byte[] Unprotect(byte[] ciphertext) => Transform(ciphertext, protect: false);

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inputHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new DATA_BLOB { cbData = input.Length, pbData = inputHandle.AddrOfPinnedObject() };
            var entropyBlob = new DATA_BLOB { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            DATA_BLOB outBlob;
            var ok = protect
                ? CryptProtectData(ref inBlob, "FreeFlow", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (!protect && outBlob.cbData > 0)
                {
                    // Zero the unmanaged plaintext copy before freeing it.
                    Marshal.Copy(new byte[outBlob.cbData], 0, outBlob.pbData, outBlob.cbData);
                }

                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            inputHandle.Free();
            entropyHandle.Free();
        }
    }
}
