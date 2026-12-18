using System.Text.Json;

namespace LanMonitor.Agent.Collectors;

/// <summary>
/// 运行在交互用户会话中的前台窗口采样助手（由服务在用户会话中启动）。
/// 仅采样前台窗口并按分钟写入收件箱文件，不访问配置、数据库或网络。
/// </summary>
public static class AppUsageSamplerHelper
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(5);

    public static async Task<int> RunAsync(string inboxDir, int sessionId = 0, int maxTitleLength = 200)
    {
        try
        {
            Directory.CreateDirectory(inboxDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("inbox dir error: " + ex.Message);
            return 2;
        }

        FileStream? lockHandle = null;
        if (sessionId > 0)
        {
            try
            {
                lockHandle = new FileStream(
                    Path.Combine(inboxDir, $"sampler-{sessionId}.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException)
            {
                return 3; // 该会话已有采样助手在运行
            }
            catch
            {
                return 2;
            }
        }

        using var lockKeepAlive = lockHandle;
        var pending = new Dictionary<(DateTime Bucket, string Process, string Title), double>();
        var lastTick = DateTime.UtcNow;

        while (true)
        {
            try
            {
                await Task.Delay(SampleInterval).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            var now = DateTime.UtcNow;
            try
            {
                var sample = ForegroundWindow.Sample(maxTitleLength);
                if (sample is not null)
                {
                    var elapsed = (now - lastTick).TotalSeconds;
                    if (elapsed > 0)
                    {
                        var bucket = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
                        var key = (bucket, sample.Value.Process, sample.Value.Title);
                        pending.TryGetValue(key, out var seconds);
                        pending[key] = seconds + elapsed;
                    }
                }

                lastTick = now;
                FlushCompleted(pending, now, inboxDir);
            }
            catch
            {
                // 单次采样失败不影响后续
            }
        }

        return 0;
    }

    private static void FlushCompleted(
        Dictionary<(DateTime Bucket, string Process, string Title), double> pending,
        DateTime now,
        string inboxDir)
    {
        var current = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var keys = pending.Keys.Where(k => k.Bucket < current).ToList();
        if (keys.Count == 0)
        {
            return;
        }

        using var ms = new MemoryStream();
        var wroteAny = false;
        foreach (var key in keys)
        {
            var seconds = (int)Math.Round(pending[key]);
            pending.Remove(key);
            if (seconds <= 0)
            {
                continue;
            }

            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("ts", key.Bucket.ToString("O"));
                writer.WriteString("process", key.Process);
                writer.WriteString("title", key.Title);
                writer.WriteNumber("seconds", seconds);
                writer.WriteEndObject();
            }

            ms.WriteByte((byte)'\n');
            wroteAny = true;
        }

        if (!wroteAny)
        {
            return;
        }

        var name = $"app-{Environment.ProcessId}-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.jsonl";
        var tempPath = Path.Combine(inboxDir, name + ".tmp");
        var finalPath = Path.Combine(inboxDir, name);
        File.WriteAllBytes(tempPath, ms.ToArray());
        File.Move(tempPath, finalPath);
    }
}
