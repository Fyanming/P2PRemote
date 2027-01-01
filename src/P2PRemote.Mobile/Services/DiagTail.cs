using P2PRemote.Session.Diagnostics;

namespace P2PRemote.Mobile.Services;

/// <summary>
/// 读取诊断日志尾部（JSONL，写入侧已脱敏），供连接失败时在界面展示现场证据：
/// 打洞注册/探测结果、学到的对端真实来源、中继端点、ready 状态等。
/// </summary>
public static class DiagTail
{
    public static string LoadTail(int maxLines = 60)
    {
        try
        {
            string dir = DiagnosticLog.Directory;
            if (!Directory.Exists(dir))
            {
                return "(暂无诊断日志)";
            }
            var file = Directory.EnumerateFiles(dir, "p2premote-*.log")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();
            if (file is null)
            {
                return "(暂无诊断日志)";
            }

            var tail = new Queue<string>(maxLines);
            foreach (string line in File.ReadLines(file.FullName))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (tail.Count == maxLines)
                    {
                        tail.Dequeue();
                    }
                    tail.Enqueue(line);
                }
            }
            return string.Join("\n", tail);
        }
        catch (Exception ex)
        {
            return $"(诊断日志读取失败: {ex.GetType().Name})";
        }
    }
}
