using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LanMonitor.Agent.WeChat;

/// <summary>
/// 微信 4.x SQLCipher 4 数据库解密：AES-256-CBC、HMAC-SHA512、
/// 主密钥（32 字节，64 位十六进制）经 PBKDF2-HMAC-SHA512(256000) 派生每个数据库的 AES key。
/// </summary>
public static class WeChatCrypto
{
    public const int PageSize = 4096;
    private const int SaltSize = 16;
    private const int IvSize = 16;
    private const int HmacSize = 64;
    private const int ReserveSize = 80;
    private const int MasterKeyIterations = 256000;
    private const int HmacKeyIterations = 2;
    private const int WalHeaderSize = 32;
    private const int WalFrameHeaderSize = 24;
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();
    private static readonly byte[] ReserveZeros = new byte[ReserveSize];
    private static readonly ConcurrentDictionary<string, KeyMaterial> KeyCache = new(StringComparer.Ordinal);

    private sealed class KeyMaterial
    {
        public KeyMaterial(byte[] aesKey, byte[] macKey)
        {
            AesKey = aesKey;
            MacKey = macKey;
        }

        public byte[] AesKey { get; }
        public byte[] MacKey { get; }
    }

    public static bool IsValidMasterKey(string? keyHex)
    {
        if (string.IsNullOrWhiteSpace(keyHex) || keyHex.Length != 64)
        {
            return false;
        }

        foreach (var c in keyHex)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryVerifyMasterKey(string masterKeyHex, string dbPath, out string? error)
    {
        error = null;
        try
        {
            if (!IsValidMasterKey(masterKeyHex))
            {
                error = "invalid_master_key";
                return false;
            }

            using var fs = new FileStream(
                dbPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var page = new byte[PageSize];
            if (fs.ReadAtLeast(page, PageSize, throwOnEndOfStream: false) < PageSize)
            {
                error = "db_too_small";
                return false;
            }

            var masterKey = Convert.FromHexString(masterKeyHex);
            var salt = page.AsSpan(0, SaltSize).ToArray();
            var keys = GetOrDeriveKeys(dbPath, masterKey, salt);
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, keys.MacKey);
            if (!VerifyPage(page, hmac, 1))
            {
                error = "hmac_failed";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryDecryptDatabase(
        string sourcePath,
        string destPath,
        string masterKeyHex,
        out string? error) =>
        TryDecryptDatabaseWithWal(sourcePath, destPath, masterKeyHex, out error, out _);

    public static bool TryDecryptDatabaseWithWal(
        string sourcePath,
        string destPath,
        string masterKeyHex,
        out string? error,
        out int walFrames)
    {
        walFrames = 0;
        if (!TryDecryptMainDatabase(
                sourcePath,
                destPath,
                masterKeyHex,
                out error,
                out var aesKey,
                out var macKey))
        {
            return false;
        }

        var walPath = sourcePath + "-wal";
        if (aesKey is not null && macKey is not null && File.Exists(walPath))
        {
            try
            {
                walFrames = TryMergeWal(walPath, destPath, aesKey, macKey);
            }
            catch
            {
                walFrames = 0;
            }
        }

        return true;
    }

    private static bool TryDecryptMainDatabase(
        string sourcePath,
        string destPath,
        string masterKeyHex,
        out string? error,
        out byte[]? aesKeyOut,
        out byte[]? macKeyOut)
    {
        error = null;
        aesKeyOut = null;
        macKeyOut = null;
        try
        {
            if (!IsValidMasterKey(masterKeyHex))
            {
                error = "invalid_master_key";
                return false;
            }

            var info = new FileInfo(sourcePath);
            if (info.Length < PageSize || info.Length % PageSize != 0)
            {
                error = "invalid_db_size";
                return false;
            }

            var masterKey = Convert.FromHexString(masterKeyHex);
            using var input = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var output = File.Create(destPath);
            var page = new byte[PageSize];
            var plain = new byte[PageSize];
            byte[]? aesKey = null;
            byte[]? macKey = null;
            Aes? aes = null;
            IncrementalHash? hmac = null;
            uint pageNo = 1;
            try
            {
                while (true)
                {
                    var read = input.ReadAtLeast(page, PageSize, throwOnEndOfStream: false);
                    if (read == 0)
                    {
                        break;
                    }

                    if (read < PageSize)
                    {
                        error = "truncated_db";
                        return false;
                    }

                    // SQLite 文件可能被预分配/扩展，末尾存在全零的未使用页；
                    // 这些页不是 SQLCipher 数据，遇到后按数据库末尾处理。
                    if (IsAllZero(page))
                    {
                        if (pageNo == 1)
                        {
                            error = "empty_db";
                            return false;
                        }

                        break;
                    }

                    if (pageNo == 1)
                    {
                        var salt = page.AsSpan(0, SaltSize).ToArray();
                        var keys = GetOrDeriveKeys(sourcePath, masterKey, salt);
                        aesKey = keys.AesKey;
                        macKey = keys.MacKey;
                        aes = Aes.Create();
                        aes.Key = aesKey;
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.None;
                        hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, macKey);
                    }

                    if (hmac is null || !VerifyPage(page, hmac, pageNo))
                    {
                        error = $"hmac_failed_page_{pageNo}";
                        return false;
                    }

                    var dataStart = pageNo == 1 ? SaltSize : 0;
                    var cipherLength = PageSize - ReserveSize - dataStart;
                    if (!aes!.TryDecryptCbc(
                            page.AsSpan(dataStart, cipherLength),
                            page.AsSpan(PageSize - ReserveSize, IvSize),
                            plain,
                            out var written,
                            PaddingMode.None) ||
                        written != cipherLength)
                    {
                        error = $"decrypt_failed_page_{pageNo}";
                        return false;
                    }

                    if (pageNo == 1)
                    {
                        output.Write(SqliteHeader);
                    }

                    output.Write(plain, 0, written);
                    output.Write(ReserveZeros, 0, ReserveZeros.Length);
                    pageNo++;
                }

                aesKeyOut = aesKey;
                macKeyOut = macKey;
                return true;
            }
            finally
            {
                aes?.Dispose();
                hmac?.Dispose();
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int TryMergeWal(string walPath, string dbPath, byte[] aesKey, byte[] macKey)
    {
        var frameSize = WalFrameHeaderSize + PageSize;
        using var walStream = new FileStream(
            walPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (walStream.Length < WalHeaderSize + frameSize)
        {
            return 0;
        }

        var walHeader = new byte[WalHeaderSize];
        if (walStream.ReadAtLeast(walHeader, walHeader.Length, throwOnEndOfStream: false) < walHeader.Length)
        {
            return 0;
        }

        var magic = BinaryPrimitives.ReadUInt32BigEndian(walHeader.AsSpan(0, 4));
        if (magic != 0x377F0682 && magic != 0x377F0683)
        {
            return 0;
        }

        var pageSize = BinaryPrimitives.ReadUInt32BigEndian(walHeader.AsSpan(8, 4));
        if (pageSize != PageSize)
        {
            return 0;
        }

        var walSalt = walHeader.AsSpan(16, 8).ToArray();
        var frameCount = (walStream.Length - WalHeaderSize) / frameSize;
        var frames = new List<(long Offset, int PageNo)>();
        var committedCount = 0;
        var frameHeader = new byte[WalFrameHeaderSize];

        for (var i = 0; i < frameCount; i++)
        {
            var offset = WalHeaderSize + (long)i * frameSize;
            walStream.Position = offset;
            if (walStream.ReadAtLeast(frameHeader, frameHeader.Length, throwOnEndOfStream: false) <
                frameHeader.Length)
            {
                break;
            }

            var pageNo = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(0, 4));
            var commitSize = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(4, 4));
            if (pageNo == 0 || !frameHeader.AsSpan(8, 8).SequenceEqual(walSalt))
            {
                break;
            }

            frames.Add((offset, (int)pageNo));
            if (commitSize != 0)
            {
                committedCount = frames.Count;
            }
        }

        if (committedCount == 0)
        {
            return 0;
        }

        var applied = 0;
        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var pageData = new byte[PageSize];
        var plain = new byte[PageSize];
        using var aes = Aes.Create();
        aes.Key = aesKey;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, macKey);
        for (var i = 0; i < committedCount; i++)
        {
            var (offset, pageNo) = frames[i];
            walStream.Position = offset + WalFrameHeaderSize;
            if (walStream.ReadAtLeast(pageData, PageSize, throwOnEndOfStream: false) < PageSize)
            {
                break;
            }

            if (IsAllZero(pageData))
            {
                break;
            }

            if (!VerifyPage(pageData, hmac, (uint)pageNo))
            {
                break;
            }

            var dataStart = pageNo == 1 ? SaltSize : 0;
            var cipherLength = PageSize - ReserveSize - dataStart;
            if (!aes.TryDecryptCbc(
                    pageData.AsSpan(dataStart, cipherLength),
                    pageData.AsSpan(PageSize - ReserveSize, IvSize),
                    plain,
                    out var written,
                    PaddingMode.None) ||
                written != cipherLength)
            {
                break;
            }

            var position = (long)(pageNo - 1) * PageSize;
            if (fs.Length < position + PageSize)
            {
                fs.SetLength(position + PageSize);
            }

            fs.Position = position;
            if (pageNo == 1)
            {
                fs.Write(SqliteHeader);
            }

            fs.Write(plain, 0, written);
            fs.Write(ReserveZeros, 0, ReserveZeros.Length);
            applied++;
        }

        return applied;
    }

    private static KeyMaterial GetOrDeriveKeys(string sourcePath, byte[] masterKey, byte[] salt)
    {
        var masterHash = Convert.ToHexString(SHA256.HashData(masterKey));
        var cacheKey = masterHash + "|" + sourcePath + "|" + Convert.ToHexString(salt);
        return KeyCache.GetOrAdd(
            cacheKey,
            _ =>
            {
                var aesKey = DeriveAesKey(masterKey, salt);
                return new KeyMaterial(aesKey, DeriveHmacKey(aesKey, salt));
            });
    }

    private static byte[] DeriveAesKey(byte[] masterKey, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            masterKey,
            salt,
            MasterKeyIterations,
            HashAlgorithmName.SHA512,
            32);

    private static byte[] DeriveHmacKey(byte[] aesKey, byte[] salt)
    {
        var macSalt = new byte[salt.Length];
        for (var i = 0; i < salt.Length; i++)
        {
            macSalt[i] = (byte)(salt[i] ^ 0x3A);
        }

        return Rfc2898DeriveBytes.Pbkdf2(
            aesKey,
            macSalt,
            HmacKeyIterations,
            HashAlgorithmName.SHA512,
            32);
    }

    private static bool VerifyPage(byte[] page, IncrementalHash hmac, uint pageNo)
    {
        var bodyStart = pageNo == 1 ? SaltSize : 0;
        var bodyEnd = PageSize - ReserveSize;
        hmac.AppendData(page, bodyStart, bodyEnd - bodyStart);
        hmac.AppendData(page, bodyEnd, IvSize);
        Span<byte> pgno = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pgno, pageNo);
        hmac.AppendData(pgno);
        var computed = hmac.GetHashAndReset();
        return CryptographicOperations.FixedTimeEquals(
            computed,
            page.AsSpan(PageSize - HmacSize, HmacSize));
    }

    private static bool IsAllZero(byte[] data)
    {
        foreach (var b in data)
        {
            if (b != 0)
            {
                return false;
            }
        }

        return true;
    }
}
