using System.Runtime.InteropServices;
using System.Text;

namespace DiskAssistant.Services;

public static class DpapiSecretProtector
{
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
        var inputBlob = new DataBlob
        {
            cbData = bytes.Length,
            pbData = Marshal.AllocHGlobal(bytes.Length)
        };
        var outputBlob = new DataBlob();

        try
        {
            Marshal.Copy(bytes, 0, inputBlob.pbData, bytes.Length);
            if (!CryptProtectData(
                    ref inputBlob,
                    "WinDirStatCompanionApiKey",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                int error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(
                    $"Failed to encrypt API key with Windows DPAPI (error {error}).");
            }

            byte[] protectedBytes = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, protectedBytes, 0, outputBlob.cbData);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            Array.Clear(bytes);
            if (inputBlob.pbData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputBlob.pbData);
            }

            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }

    public static string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return null;
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(protectedBase64.Trim());
        }
        catch (FormatException)
        {
            return null;
        }

        if (protectedBytes.Length == 0)
        {
            return null;
        }

        var inputBlob = new DataBlob
        {
            cbData = protectedBytes.Length,
            pbData = Marshal.AllocHGlobal(protectedBytes.Length)
        };
        var outputBlob = new DataBlob();

        try
        {
            Marshal.Copy(protectedBytes, 0, inputBlob.pbData, protectedBytes.Length);
            if (!CryptUnprotectData(
                    ref inputBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                return null;
            }

            byte[] plaintextBytes = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, plaintextBytes, 0, outputBlob.cbData);
            try
            {
                return Encoding.UTF8.GetString(plaintextBytes);
            }
            finally
            {
                Array.Clear(plaintextBytes);
            }
        }
        finally
        {
            if (inputBlob.pbData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputBlob.pbData);
            }

            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }
}
