using System;
using System.Runtime.InteropServices;
using System.Text;

namespace RiftDM.Engine;

/// <summary>
/// Encrypts and decrypts persisted session cookies using per-user Windows DPAPI (crypt32.dll).
/// Zero external NuGet dependencies and 100% Native AOT compatible.
/// </summary>
public static partial class CookieProtector
{
    private const string Prefix = "dpapi:";
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public IntPtr pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob pDataIn,
        IntPtr szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr LocalFree(IntPtr hMem);

    public static string? Protect(string? plainCookie)
    {
        if (string.IsNullOrWhiteSpace(plainCookie))
            return null;

        if (plainCookie.StartsWith(Prefix, StringComparison.Ordinal))
            return plainCookie;

        if (!OperatingSystem.IsWindows())
            return null; // Never persist plaintext cookies on platforms without DPAPI

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainCookie);
        IntPtr inPtr = Marshal.AllocHGlobal(plainBytes.Length);
        try
        {
            Marshal.Copy(plainBytes, 0, inPtr, plainBytes.Length);
            var inBlob = new DataBlob { cbData = (uint)plainBytes.Length, pbData = inPtr };

            if (!CryptProtectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
            {
                RiftLogger.Warn("CookieProtector", $"DPAPI protect failed (Win32={Marshal.GetLastWin32Error()}).");
                return null;
            }

            try
            {
                byte[] cipher = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, cipher, 0, cipher.Length);
                return Prefix + Convert.ToBase64String(cipher);
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero)
                    LocalFree(outBlob.pbData);
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("CookieProtector", "Failed to protect cookie.", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public static string? Unprotect(string? storedCookie)
    {
        if (string.IsNullOrWhiteSpace(storedCookie))
            return null;

        // Backward compatibility with legacy v19 plaintext cookies (will be encrypted on next save)
        if (!storedCookie.StartsWith(Prefix, StringComparison.Ordinal))
            return storedCookie;

        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            byte[] cipher = Convert.FromBase64String(storedCookie[Prefix.Length..]);
            if (cipher.Length == 0) return null;

            IntPtr inPtr = Marshal.AllocHGlobal(cipher.Length);
            try
            {
                Marshal.Copy(cipher, 0, inPtr, cipher.Length);
                var inBlob = new DataBlob { cbData = (uint)cipher.Length, pbData = inPtr };

                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                {
                    return null;
                }

                try
                {
                    byte[] plain = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, plain, 0, plain.Length);
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    if (outBlob.pbData != IntPtr.Zero)
                        LocalFree(outBlob.pbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inPtr);
            }
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("CookieProtector", "Failed to unprotect cookie.", ex);
            return null;
        }
    }
}
