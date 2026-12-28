using System.IO;

namespace P2PRemote.App.Host;

/// <summary>Host 命令行参数：常规托盘 UI / --minimized / --headless（联调与计划任务）/ --smoke-test。</summary>
public sealed class HostArguments
{
    public string? ConfigPath { get; private set; }
    public bool Headless { get; private set; }
    public bool Minimized { get; private set; }
    public string? LogFile { get; private set; }
    public string? PolicyOverride { get; private set; }
    public string? AskAnswer { get; private set; }
    public int Seconds { get; private set; }
    public bool RecordInput { get; private set; }
    public int TestEchoPort { get; private set; }
    public string? TestClipboardText { get; private set; }
    public bool SmokeTest { get; private set; }
    public string? SmokeLogPath { get; private set; }
    public bool AutoStart { get; private set; } = true;
    public string? UpdateBaseUrl { get; private set; }
    public string? UpdateChannel { get; private set; }
    public bool NoUpdateCheck { get; private set; }

    public static HostArguments Parse(string[] args)
    {
        var result = new HostArguments();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? Next()
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return args[++i];
                }
                return null;
            }
            switch (arg.ToLowerInvariant())
            {
                case "--config":
                    result.ConfigPath = Next();
                    break;
                case "--headless":
                    result.Headless = true;
                    break;
                case "--minimized":
                    result.Minimized = true;
                    break;
                case "--log-file":
                    result.LogFile = Next();
                    break;
                case "--policy":
                    result.PolicyOverride = Next();
                    break;
                case "--ask-answer":
                    result.AskAnswer = Next();
                    break;
                case "--seconds":
                    if (int.TryParse(Next(), out int sec))
                    {
                        result.Seconds = Math.Max(1, sec);
                    }
                    break;
                case "--record-input":
                    result.RecordInput = true;
                    break;
                case "--test-echo-port":
                    if (int.TryParse(Next(), out int port))
                    {
                        result.TestEchoPort = port;
                    }
                    break;
                case "--test-clipboard-text":
                    result.TestClipboardText = Next();
                    break;
                case "--smoke-test":
                    result.SmokeTest = true;
                    result.SmokeLogPath = Next();
                    break;
                case "--no-autostart":
                    result.AutoStart = false;
                    break;
                case "--update-base-url":
                    result.UpdateBaseUrl = Next();
                    break;
                case "--update-channel":
                    result.UpdateChannel = Next();
                    break;
                case "--no-update-check":
                    result.NoUpdateCheck = true;
                    break;
            }
        }
        return result;
    }

    public string? ResolveLogPath(string configDirectory)
    {
        if (!string.IsNullOrWhiteSpace(LogFile))
        {
            return Path.GetFullPath(LogFile);
        }
        return Headless ? Path.Combine(configDirectory, "host.log") : null;
    }
}
