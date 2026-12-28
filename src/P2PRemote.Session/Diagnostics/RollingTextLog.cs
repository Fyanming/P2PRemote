using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace P2PRemote.Session.Diagnostics;

/// <summary>
/// GUI 默认落盘的滚动文本日志（人可读）：写入 DiagnosticLog.Directory 下（默认 %LocalAppData%\P2PRemote\logs），
/// 单文件超过 5MB 轮转，保留 3 个历史文件；与 JSONL 结构化日志（route_selected/arq_handshake/first_frame_* 等）并存。
/// 写入失败静默，不影响 UI/连接行为。
/// </summary>
public static class RollingTextLog
{
    private const long DefaultMaxBytes = 5 * 1024 * 1024;
    private const int DefaultMaxFiles = 3;
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static string Directory => DiagnosticLog.Directory;

    public static void Write(string fileName, string line, long maxBytes = DefaultMaxBytes, int maxFiles = DefaultMaxFiles)
    {
        if (!DiagnosticLog.Enabled || string.IsNullOrWhiteSpace(fileName))
        {
            return;
        }
        try
        {
            object gate = Gates.GetOrAdd(fileName, _ => new object());
            string sanitized = DiagnosticMask.SanitizeLogLine(line);
            string text = sanitized.EndsWith('\n') ? sanitized : sanitized + Environment.NewLine;
            byte[] bytes = Utf8NoBom.GetBytes(text);
            lock (gate)
            {
                string dir = Directory;
                System.IO.Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, fileName);
                RotateIfNeeded(path, bytes.Length, maxBytes, maxFiles);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch
        {
            // 不抛出，避免影响主链路。
        }
    }

    private static void RotateIfNeeded(string path, int incomingBytes, long maxBytes, int maxFiles)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }
            long length = new FileInfo(path).Length;
            if (length + incomingBytes <= maxBytes)
            {
                return;
            }
            // path.1 最新，path.{maxFiles} 最旧；先删最旧再逐个后移。
            string oldest = $"{path}.{maxFiles}";
            if (File.Exists(oldest))
            {
                File.Delete(oldest);
            }
            for (int i = maxFiles - 1; i >= 1; i--)
            {
                string src = $"{path}.{i}";
                string dst = $"{path}.{i + 1}";
                if (File.Exists(src))
                {
                    File.Move(src, dst, overwrite: true);
                }
            }
            File.Move(path, path + ".1", overwrite: true);
        }
        catch
        {
        }
    }

    public static string FormatTimestamped(string message) =>
        $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} {message}";
}
