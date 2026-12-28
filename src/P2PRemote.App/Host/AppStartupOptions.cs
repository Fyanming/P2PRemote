namespace P2PRemote.App.Host;

/// <summary>
/// App 命令行入口解析：默认启动统一 GUI（同时具备控制端与被控端）；
/// 支持 `host [--headless] ...`（兼容旧 P2PRemote.Host 参数）、`agent ...`（无头被控端）
/// 以及不写子命令直接传旧 Host 参数（如 --headless / --config / --minimized）。
/// </summary>
public sealed class AppStartupOptions
{
    public bool HostMode { get; private set; }
    public bool AgentMode { get; private set; }
    public bool Headless { get; private set; }
    public HostArguments HostArgs { get; private set; } = new();
    public string[] RawArgs { get; private set; } = Array.Empty<string>();

    public bool SmokeTest => HostArgs.SmokeTest;

    public static AppStartupOptions Parse(string[] args)
    {
        var result = new AppStartupOptions { RawArgs = args ?? Array.Empty<string>() };
        string[] remaining = result.RawArgs;
        if (remaining.Length > 0)
        {
            string first = remaining[0].ToLowerInvariant();
            if (first is "host")
            {
                result.HostMode = true;
                remaining = remaining[1..];
            }
            else if (first is "agent" or "agent-host" or "service" or "--agent" or "--service")
            {
                result.HostMode = true;
                result.AgentMode = true;
                result.Headless = true;
                remaining = remaining[1..];
            }
        }
        // 兼容旧 P2PRemote.Host 的直接参数形式（不写 host 子命令）。
        if (remaining.Any(a => a is "--headless" or "--config" or "--log-file" or "--policy" or "--ask-answer"
                or "--record-input" or "--test-echo-port" or "--test-clipboard-text" or "--no-autostart" or "--minimized"
                or "--update-base-url" or "--update-channel" or "--no-update-check"))
        {
            result.HostMode = true;
        }
        result.HostArgs = HostArguments.Parse(remaining);
        if (result.HostArgs.Headless || result.AgentMode)
        {
            result.Headless = true;
        }
        // --smoke-test 统一走 WPF 冒烟（覆盖主窗口/远控/被控端页/Ask 弹窗），不进入无头循环。
        if (result.HostArgs.SmokeTest)
        {
            result.Headless = false;
        }
        return result;
    }
}
