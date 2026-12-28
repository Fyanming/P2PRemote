using System.IO;
using System.Text;
using P2PRemote.Session.Diagnostics;

namespace P2PRemote.App.Host;

/// <summary>Host 日志：同时写控制台（若可用）与落盘文件；不记录剪贴板内容/密码/密钥。</summary>
public sealed class HostLog
{
    private readonly object _gate = new();
    private readonly string? _filePath;
    private readonly bool _isDefaultRolling;
    private readonly Action<string>? _sink;

    public HostLog(string? filePath = null, Action<string>? sink = null)
    {
        _isDefaultRolling = string.IsNullOrWhiteSpace(filePath);
        // GUI 默认落盘滚动日志：%LocalAppData%\P2PRemote\logs\host.log（5MB×3 轮转）。
        _filePath = _isDefaultRolling ? Path.Combine(DiagnosticLog.Directory, "host.log") : Path.GetFullPath(filePath!);
        _sink = sink;
        if (!_isDefaultRolling)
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
        if (_isDefaultRolling)
        {
            RollingTextLog.Write("host.log", line);
        }
        lock (_gate)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
            }
            if (!_isDefaultRolling && _filePath is not null)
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
