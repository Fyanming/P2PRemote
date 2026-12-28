using System.IO;
using System.Text;
using P2PRemote.Session.Diagnostics;

namespace P2PRemote.App.Host;

/// <summary>Host 日志：同时写控制台（若可用）与可选日志文件；不记录剪贴板内容/密码/密钥。</summary>
public sealed class HostLog
{
    private readonly object _gate = new();
    private readonly string? _filePath;
    private readonly Action<string>? _sink;

    public HostLog(string? filePath = null, Action<string>? sink = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        _sink = sink;
        if (_filePath is not null)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch
            {
            }
        }
    }

    public void Write(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        DiagnosticLog.Write("host", "host_log", null, null, ("message", DiagnosticMask.SanitizeLogLine(message)));
        lock (_gate)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
            }
            if (_filePath is not null)
            {
                try
                {
                    File.AppendAllText(_filePath, line + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                }
            }
            try
            {
                _sink?.Invoke(line);
            }
            catch
            {
            }
        }
    }
}
