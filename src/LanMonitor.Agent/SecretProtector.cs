using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LanMonitor.Agent;

/// <summary>
/// Windows DPAPI 本地保护（LocalMachine 范围 + 应用 entropy）。
/// 用于避免 Token / 微信主密钥以明文形式落盘；不能抵御拥有本机管理员权限的攻击者。
/// </summary>
internal static class SecretProtector
{
    private const string Prefix = "dpapi1:";
    private const int UiForbidden = 0x1;
    private const int LocalMachine = 0x4;
    private static readonly byte[] TokenEntropy = Encoding.UTF8.GetBytes("LanMonitor.Agent.Token.v1");
    private static readonly byte[] WeChatKeyEntropy = Encoding.UTF8.GetBytes("LanMonitor.Agent.WeChatKey.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static bool IsProtected(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string ProtectToken(string token) => Protect(token, TokenEntropy);

    public static string UnprotectToken(string value) => Unprotect(value, TokenEntropy);

    public static string ProtectWeChatKey(string key) => Protect(key, WeChatKeyEntropy);

    public static string UnprotectWeChatKey(string value) => Unprotect(value, WeChatKeyEntropy);

    private static string Protect(string plaintext, byte[] entropy)
    {
        if (plaintext.Length == 0)
        {
            return plaintext;
        }

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = ProtectBytes(plainBytes, entropy);
        return Prefix + Convert.ToBase64String(protectedBytes);
    }

    private static string Unprotect(string value, byte[] entropy)
    {
        if (!IsProtected(value))
        {
            return value;
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(value[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return "";
        }

        var plainBytes = UnprotectBytes(protectedBytes, entropy);
        return Encoding.UTF8.GetString(plainBytes);
    }

    private static byte[] ProtectBytes(byte[] plainBytes, byte[] entropy)
    {
        var inputPtr = IntPtr.Zero;
        var entropyPtr = IntPtr.Zero;
        var output = default(DataBlob);
        try
        {
            inputPtr = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inputPtr, plainBytes.Length);
            var input = new DataBlob { cbData = plainBytes.Length, pbData = inputPtr };

            entropyPtr = Marshal.AllocHGlobal(entropy.Length);
            Marshal.Copy(entropy, 0, entropyPtr, entropy.Length);
            var entropyBlob = new DataBlob { cbData = entropy.Length, pbData = entropyPtr };

            if (!CryptProtectData(
                    ref input,
                    null,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    UiForbidden | LocalMachine,
                    out output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (entropyPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyPtr);
            }

            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }

    private static byte[] UnprotectBytes(byte[] protectedBytes, byte[] entropy)
    {
        var inputPtr = IntPtr.Zero;
        var entropyPtr = IntPtr.Zero;
        var output = default(DataBlob);
        try
        {
            inputPtr = Marshal.AllocHGlobal(protectedBytes.Length);
            Marshal.Copy(protectedBytes, 0, inputPtr, protectedBytes.Length);
            var input = new DataBlob { cbData = protectedBytes.Length, pbData = inputPtr };

            entropyPtr = Marshal.AllocHGlobal(entropy.Length);
            Marshal.Copy(entropy, 0, entropyPtr, entropy.Length);
            var entropyBlob = new DataBlob { cbData = entropy.Length, pbData = entropyPtr };

            if (!CryptUnprotectData(
                    ref input,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    UiForbidden | LocalMachine,
                    out output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (entropyPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyPtr);
            }

            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }
}
