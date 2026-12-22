using System.Runtime.InteropServices;
using System.Text;

using LanMonitor.Agent.Storage;

namespace LanMonitor.Agent.Collectors;

/// <summary>
/// 读取当前用户的 Recent 快捷方式（.lnk），直接解析 Shell Link 二进制格式得到目标路径。
/// 不依赖 COM，兼容 Native AOT / 裁剪发布；只读元数据，不读取文件内容。
/// </summary>
public sealed class FileRecentCollector
{
    private readonly Dictionary<string, (long Length, long LastWriteTicks)> _processed = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<FileEvent> Collect(DateTime sinceUtc)
    {
        var events = new List<FileEvent>();
        var since = DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc);

        foreach (var profile in UserProfilePaths.Enumerate())
        {
            var recentDir = Path.Combine(profile, "AppData", "Roaming", "Microsoft", "Windows", "Recent");
            if (!Directory.Exists(recentDir))
            {
                continue;
            }

            try
            {
                foreach (var lnk in Directory.EnumerateFiles(recentDir, "*.lnk"))
                {
                    try
                    {
                        var info = new FileInfo(lnk);
                        if (info.LastWriteTimeUtc < since)
                        {
                            continue;
                        }

                        if (_processed.TryGetValue(lnk, out var seen) &&
                            seen.Length == info.Length &&
                            seen.LastWriteTicks == info.LastWriteTimeUtc.Ticks)
                        {
                            continue;
                        }

                        var target = TryReadTargetPath(lnk);
                        _processed[lnk] = (info.Length, info.LastWriteTimeUtc.Ticks);
                        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target))
                        {
                            continue;
                        }

                        events.Add(new FileEvent(
                            info.LastWriteTimeUtc.ToString("O"),
                            target,
                            "open",
                            "",
                            "recent_lnk"));
                    }
                    catch
                    {
                        // 单个快捷方式损坏不影响其他记录
                    }
                }
            }
            catch (Exception ex)
            {
                AgentLog.Warn("recent collector failed: " + ex.Message);
            }
        }

        return events;
    }

    /// <summary>解析 MS-SHLLINK 中的 LinkInfo（本地路径）部分。</summary>
    private static string? TryReadTargetPath(string lnkPath)
    {
        var b = File.ReadAllBytes(lnkPath);
        if (b.Length < 0x4C || BitConverter.ToUInt32(b, 0) != 0x4C)
        {
            return null;
        }

        var flags = BitConverter.ToUInt32(b, 20);
        // 需要 HasLinkInfo，且不是 ForceNoLinkInfo
        if ((flags & 0x02) == 0 || (flags & 0x100) != 0)
        {
            return null;
        }

        var pos = 0x4C;
        if ((flags & 0x01) != 0) // HasLinkTargetIDList
        {
            if (pos + 2 > b.Length)
            {
                return null;
            }

            pos += 2 + BitConverter.ToUInt16(b, pos);
        }

        if (pos + 0x1C > b.Length)
        {
            return null;
        }

        var linkInfoSize = BitConverter.ToUInt32(b, pos);
        var headerSize = BitConverter.ToUInt32(b, pos + 4);
        var linkInfoFlags = BitConverter.ToUInt32(b, pos + 8);
        if (linkInfoSize < 0x1C || (ulong)pos + linkInfoSize > (ulong)b.Length)
        {
            return null;
        }

        if ((linkInfoFlags & 0x01) == 0) // 仅处理 VolumeIDAndLocalBasePath
        {
            return null;
        }

        var end = (int)(pos + linkInfoSize);
        var basePath = "";
        var suffix = "";

        if (headerSize >= 0x24 && pos + 0x24 <= end)
        {
            var baseOffU = BitConverter.ToUInt32(b, pos + 28);
            var suffixOffU = BitConverter.ToUInt32(b, pos + 32);
            if (baseOffU > 0 && pos + (long)baseOffU < end)
            {
                basePath = ReadUtf16(b, (int)(pos + baseOffU), end);
            }

            if (suffixOffU > 0 && pos + (long)suffixOffU < end)
            {
                suffix = ReadUtf16(b, (int)(pos + suffixOffU), end);
            }
        }

        if (basePath.Length == 0)
        {
            var baseOff = BitConverter.ToUInt32(b, pos + 16);
            if (baseOff > 0 && pos + (long)baseOff < end)
            {
                basePath = ReadAnsi(b, (int)(pos + baseOff), end);
            }
        }

        if (suffix.Length == 0)
        {
            var suffixOff = BitConverter.ToUInt32(b, pos + 24);
            if (suffixOff > 0 && pos + (long)suffixOff < end)
            {
                suffix = ReadAnsi(b, (int)(pos + suffixOff), end);
            }
        }

        if (basePath.Length == 0)
        {
            return null;
        }

        return basePath + suffix;
    }

    private static string ReadUtf16(byte[] b, int start, int end)
    {
        var p = start;
        while (p + 1 < end && !(b[p] == 0 && b[p + 1] == 0))
        {
            p += 2;
        }

        return p <= start ? "" : Encoding.Unicode.GetString(b, start, p - start);
    }

    private static string ReadAnsi(byte[] b, int start, int end)
    {
        var p = start;
        while (p < end && b[p] != 0)
        {
            p++;
        }

        var len = p - start;
        if (len <= 0)
        {
            return "";
        }

        var bytes = new byte[len];
        Buffer.BlockCopy(b, start, bytes, 0, len);
        var wide = new byte[len * 2];
        var count = MultiByteToWideChar(0, 0, bytes, len, wide, len);
        return count > 0 ? Encoding.Unicode.GetString(wide, 0, count * 2) : Encoding.ASCII.GetString(bytes);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        byte[] lpMultiByteStr,
        int cbMultiByte,
        [Out] byte[]? lpWideCharStr,
        int cchWideChar);
}
