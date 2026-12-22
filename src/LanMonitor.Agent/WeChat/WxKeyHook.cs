using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace LanMonitor.Agent.WeChat;

internal static class WxKeyNative
{
    private const string DllName = "wx_key.dll";

    static WxKeyNative()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "native", DllName);
            if (File.Exists(path))
            {
                NativeLibrary.SetDllImportResolver(
                    typeof(WxKeyNative).Assembly,
                    (libraryName, _, _) =>
                        string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase)
                            && File.Exists(path)
                            ? NativeLibrary.Load(path)
                            : IntPtr.Zero);
            }
        }
        catch
        {
            // 让实际调用处的异常转成可读的 Hook 错误。
        }
    }

    [DllImport(DllName, EntryPoint = "InitializeHook", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte InitializeHook(uint pid);

    [DllImport(DllName, EntryPoint = "PollKeyData", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte PollKeyData([Out] byte[] buffer, int size);

    [DllImport(DllName, EntryPoint = "GetStatusMessage", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte GetStatusMessage([Out] byte[] buffer, int size, out int level);

    [DllImport(DllName, EntryPoint = "CleanupHook", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte CleanupHook();

    [DllImport(DllName, EntryPoint = "GetLastErrorMsg", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr GetLastErrorMsg();
}

/// <summary>对 wx_key.dll 的托管封装；一次安装一个 Hook，直到 Cleanup 或进程退出。</summary>
internal sealed class WxKeyHook : IDisposable
{
    public int HookedPid { get; private set; }

    public static bool IsAvailable =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "native", "wx_key.dll"));

    public bool Install(uint pid)
    {
        if (!IsAvailable)
        {
            return false;
        }

        try
        {
            if (WxKeyNative.InitializeHook(pid) != 0)
            {
                HookedPid = (int)pid;
                return true;
            }
        }
        catch
        {
            // 下面读取错误详情；某些版本在加载失败时只抛异常。
        }

        return false;
    }

    public string? PollKey()
    {
        try
        {
            var buffer = new byte[65];
            if (WxKeyNative.PollKeyData(buffer, buffer.Length) == 0)
            {
                return null;
            }

            var key = Encoding.ASCII.GetString(buffer, 0, 64).TrimEnd('\0').Trim();
            return WeChatCrypto.IsValidMasterKey(key) ? key : null;
        }
        catch
        {
            return null;
        }
    }

    public List<(string Message, int Level)> DrainStatus()
    {
        var messages = new List<(string Message, int Level)>();
        try
        {
            var buffer = new byte[256];
            for (var i = 0; i < 64; i++)
            {
                if (WxKeyNative.GetStatusMessage(buffer, buffer.Length, out var level) == 0)
                {
                    break;
                }

                var end = Array.IndexOf(buffer, (byte)0);
                var length = end >= 0 ? end : buffer.Length;
                var text = Encoding.UTF8.GetString(buffer, 0, length).Trim();
                if (text.Length > 0)
                {
                    messages.Add((text, level));
                }
            }
        }
        catch
        {
            // ignore status read errors
        }

        return messages;
    }

    public string LastError()
    {
        try
        {
            var ptr = WxKeyNative.GetLastErrorMsg();
            return ptr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(ptr) ?? "";
        }
        catch
        {
            return "";
        }
    }

    public void Cleanup()
    {
        if (HookedPid == 0)
        {
            return;
        }

        try
        {
            WxKeyNative.CleanupHook();
        }
        catch
        {
            // ignore cleanup errors
        }

        HookedPid = 0;
    }

    public void Dispose() => Cleanup();
}
