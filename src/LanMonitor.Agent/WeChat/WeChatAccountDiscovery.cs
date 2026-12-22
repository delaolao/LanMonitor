using System.Security.Cryptography;
using System.Text;

namespace LanMonitor.Agent.WeChat;

public sealed record WeChatProfile(string DataRoot, string AccountDir, string Wxid, string DbStorageDir);

/// <summary>定位 WeChat 4.x 数据目录与当前账号目录。</summary>
public static class WeChatAccountDiscovery
{
    public static WeChatProfile? Resolve(AgentOptions options)
    {
        var configured = (options.WeChatDataDir ?? "").Trim();
        if (configured.Length > 0)
        {
            try
            {
                var full = Path.GetFullPath(configured);
                if (Directory.Exists(Path.Combine(full, "db_storage")))
                {
                    var accountName = Path.GetFileName(full);
                    var root = Directory.GetParent(full)?.FullName ?? "";
                    var wxid = ReadActiveWxid(root) ?? DeriveWxid(accountName) ?? "";
                    return new WeChatProfile(root, full, wxid, Path.Combine(full, "db_storage"));
                }
            }
            catch
            {
                // 继续使用自动探测
            }
        }

        var dataRoot = FindDataRoot(configured);
        if (dataRoot is null)
        {
            return null;
        }

        List<(string Dir, string DbStorage)> accounts;
        try
        {
            accounts = Directory.EnumerateDirectories(dataRoot)
                .Select(d => (Dir: d, DbStorage: Path.Combine(d, "db_storage")))
                .Where(x => Directory.Exists(x.DbStorage))
                .ToList();
        }
        catch
        {
            return null;
        }

        if (accounts.Count == 0)
        {
            return null;
        }

        var wantedAccount = (options.WeChatAccountId ?? "").Trim();
        var selected = accounts.FirstOrDefault(a =>
        {
            var dirName = Path.GetFileName(a.Dir);
            return wantedAccount.Length > 0
                && (string.Equals(dirName, wantedAccount, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(DeriveWxid(dirName), wantedAccount, StringComparison.OrdinalIgnoreCase));
        }).Dir;

        var activeWxid = ReadActiveWxid(dataRoot);
        if (string.IsNullOrEmpty(selected) && !string.IsNullOrEmpty(activeWxid))
        {
            selected = accounts.FirstOrDefault(a =>
            {
                var dirName = Path.GetFileName(a.Dir);
                return dirName.StartsWith(activeWxid, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(DeriveWxid(dirName), activeWxid, StringComparison.OrdinalIgnoreCase);
            }).Dir;
        }

        if (string.IsNullOrEmpty(selected))
        {
            selected = accounts
                .OrderByDescending(a => LatestMessageWrite(a.DbStorage))
                .First().Dir;
        }

        var wxidFinal = activeWxid;
        if (string.IsNullOrEmpty(wxidFinal))
        {
            wxidFinal = DeriveWxid(Path.GetFileName(selected));
        }

        return new WeChatProfile(
            dataRoot,
            selected,
            wxidFinal ?? "",
            Path.Combine(selected, "db_storage"));
    }

    public static string? FindDataRoot(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                var full = Path.GetFullPath(configured);
                if (Directory.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // ignore
            }
        }

        var candidates = new List<string>();
        try
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(docs))
            {
                candidates.Add(Path.Combine(docs, "xwechat_files"));
            }

            if (!string.IsNullOrWhiteSpace(profile))
            {
                candidates.Add(Path.Combine(profile, "xwechat_files"));
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable))
                {
                    continue;
                }

                var root = drive.RootDirectory.FullName;
                candidates.Add(Path.Combine(root, "WeChatStorage", "xwechat_files"));
                candidates.Add(Path.Combine(root, "xwechat_files"));
                candidates.Add(Path.Combine(root, "Documents", "xwechat_files"));
            }
        }
        catch
        {
            // ignore
        }

        foreach (var c in candidates)
        {
            try
            {
                if (Directory.Exists(c))
                {
                    return c;
                }
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

    public static string? ReadActiveWxid(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            return null;
        }

        var path = Path.Combine(dataRoot, "all_users", "config", "global_config");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length <= 4)
            {
                return null;
            }

            var key = Encoding.ASCII.GetBytes("xwechat_crypt_ke");
            var decrypted = DecryptCfb128(data.AsSpan(4), key, new byte[16]);
            var value = ExtractMmkvString(decrypted, "mmkv_key_user_name");
            if (!string.IsNullOrWhiteSpace(value) && !value.StartsWith("mmkv_", StringComparison.Ordinal))
            {
                return value.Trim();
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static string? DeriveWxid(string? accountDirName)
    {
        if (string.IsNullOrEmpty(accountDirName))
        {
            return null;
        }

        if (!accountDirName.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase))
        {
            return accountDirName;
        }

        var idx = accountDirName.LastIndexOf('_');
        if (idx > 0)
        {
            return accountDirName[..idx];
        }

        return accountDirName;
    }

    private static DateTime LatestMessageWrite(string dbStorage)
    {
        try
        {
            var messageDir = Path.Combine(dbStorage, "message");
            if (Directory.Exists(messageDir))
            {
                var latest = Directory.EnumerateFiles(messageDir, "message_*.db")
                    .Where(f =>
                    {
                        var name = Path.GetFileName(f);
                        return !name.Contains("_fts", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("message_resource.db", StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(File.GetLastWriteTimeUtc)
                    .DefaultIfEmpty(DateTime.MinValue)
                    .Max();
                if (latest > DateTime.MinValue)
                {
                    return latest;
                }
            }

            return Directory.GetLastWriteTimeUtc(dbStorage);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static byte[] DecryptCfb128(ReadOnlySpan<byte> cipher, byte[] key, byte[] iv)
    {
        var output = new byte[cipher.Length];
        var previous = (byte[])iv.Clone();
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();
        var block = new byte[16];

        for (var offset = 0; offset < cipher.Length; offset += 16)
        {
            var length = Math.Min(16, cipher.Length - offset);
            encryptor.TransformBlock(previous, 0, 16, block, 0);
            for (var i = 0; i < length; i++)
            {
                output[offset + i] = (byte)(cipher[offset + i] ^ block[i]);
            }

            if (length == 16)
            {
                previous = cipher.Slice(offset, 16).ToArray();
            }
        }

        return output;
    }

    private static string? ExtractMmkvString(byte[] data, string key)
    {
        var keyBytes = Encoding.ASCII.GetBytes(key);
        var idx = data.AsSpan().IndexOf(keyBytes);
        if (idx < 0)
        {
            return null;
        }

        var pos = idx + keyBytes.Length;
        while (pos < data.Length && (data[pos] < 0x20 || data[pos] > 0x7E))
        {
            pos++;
        }

        var start = pos;
        while (pos < data.Length && data[pos] >= 0x20 && data[pos] <= 0x7E)
        {
            pos++;
        }

        if (pos <= start)
        {
            return null;
        }

        return Encoding.ASCII.GetString(data, start, pos - start);
    }
}
