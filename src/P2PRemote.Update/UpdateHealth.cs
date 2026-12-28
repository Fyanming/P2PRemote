namespace P2PRemote.Update;

/// <summary>
/// 新版本启动健康确认：由 WPF（窗口/主视图初始化完成）或 Host（监听真正就绪）显式调用 Report；
/// 不使用固定延时定时写标记。辅助进程据此确认更新成功，超时或进程退出则回滚。
/// </summary>
public static class UpdateHealth
{
    public sealed record Request(string File, string? Token);

    public static bool TryGetRequest(IEnumerable<string>? args, out Request? request)
    {
        request = null;
        if (args is null)
        {
            return false;
        }
        string? file = null;
        string? token = null;
        bool expectFile = false;
        bool expectToken = false;
        foreach (string arg in args)
        {
            if (expectFile)
            {
                file = arg;
                expectFile = false;
                continue;
            }
            if (expectToken)
            {
                token = arg;
                expectToken = false;
                continue;
            }
            if (arg == "--update-health-file")
            {
                expectFile = true;
            }
            else if (arg == "--update-health-token")
            {
                expectToken = true;
            }
        }
        if (string.IsNullOrWhiteSpace(file))
        {
            return false;
        }
        request = new Request(file, token);
        return true;
    }

    public static bool ReportIfRequested(IEnumerable<string>? args)
    {
        if (!TryGetRequest(args, out Request? request) || request is null)
        {
            return false;
        }
        return Report(request);
    }

    public static bool Report(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            string file = request.File;
            string? dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, request.Token ?? "healthy");
            File.Move(tmp, file, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>移除健康确认参数，避免重启参数层层累积。</summary>
    public static IReadOnlyList<string> StripHealthArguments(IEnumerable<string>? args)
    {
        var result = new List<string>();
        if (args is null)
        {
            return result;
        }
        bool skipNext = false;
        foreach (string arg in args)
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }
            if (arg is "--update-health-file" or "--update-health-token")
            {
                skipNext = true;
                continue;
            }
            result.Add(arg);
        }
        return result;
    }
}
