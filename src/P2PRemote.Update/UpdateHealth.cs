namespace P2PRemote.Update;

/// <summary>新版本启动健康确认：读取 --update-health-file / --update-health-token 并落盘标记，辅助进程据此确认更新成功。</summary>
public static class UpdateHealth
{
    public static void ReportIfRequested(IEnumerable<string>? args)
    {
        if (args is null)
        {
            return;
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
            return;
        }
        try
        {
            string? dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(file, token ?? "healthy");
        }
        catch
        {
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
