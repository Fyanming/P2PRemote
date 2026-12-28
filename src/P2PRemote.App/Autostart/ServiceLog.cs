using System.IO;
using System.Text;

namespace P2PRemote.App.Autostart;

/// <summary>服务/助手日志：仅状态、世代、Win32 错误码与计数，绝不记录密码/密钥/token/票据/剪贴板/按键内容。</summary>
internal sealed class ServiceLog
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly string? _filePath;
    private bool _secured;

    public ServiceLog(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? null : filePath;
        if (_filePath is not null)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    if (string.Equals(Path.GetFileName(Path.GetDirectoryName(_filePath) ?? string.Empty), "logs", StringComparison.OrdinalIgnoreCase))
                    {
                        ProgramDataSecurity.EnsureRoot();
                        ProgramDataSecurity.EnsureSubdirectory("logs");
                    }
                    ProgramDataSecurity.SecureFile(_filePath);
                }
            }
            catch
            {
                _filePath = null;
            }
        }
    }

    public static ServiceLog Create(string name)
    {
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            return new ServiceLog(Path.Combine(root, "P2PRemote", "logs", name));
        }
        catch
        {
            return new ServiceLog(null);
        }
    }

    public void Write(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}";
        lock (_gate)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
            }
            if (_filePath is null)
            {
                return;
            }
            try
            {
                var info = new FileInfo(_filePath);
                if (info.Exists && info.Length > MaxBytes)
                {
                    string rotated = _filePath + ".1";
                    if (File.Exists(rotated))
                    {
                        File.Delete(rotated);
                    }
                    File.Move(_filePath, rotated);
                }
                File.AppendAllText(_filePath, line + Environment.NewLine, Encoding.UTF8);
                if (!_secured)
                {
                    _secured = true;
                    ProgramDataSecurity.SecureFile(_filePath);
                }
            }
            catch
            {
            }
        }
    }
}
