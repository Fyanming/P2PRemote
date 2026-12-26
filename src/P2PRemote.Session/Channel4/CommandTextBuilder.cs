namespace P2PRemote.Session.Channel4;

/// <summary>
/// 控制端与被控端共用的命令文本拼接（保证审计 commandSha256 两端一致，且按 shell 正确字面量引用 args）。
/// PowerShell 单引号字面量（'→''）；cmd 双引号（内部 "→""，%→%%）。
/// </summary>
public static class CommandTextBuilder
{
    public static string Build(string shell, string command, string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return command;
        }
        string quoted = string.Equals(shell, Channel4Protocol.ShellCmd, StringComparison.Ordinal)
            ? string.Join(' ', args.Select(QuoteCmdArg))
            : string.Join(' ', args.Select(QuotePowerShellArg));
        return command + " " + quoted;
    }

    public static string QuotePowerShellArg(string arg) => "'" + arg.Replace("'", "''") + "'";

    public static string QuoteCmdArg(string arg) => "\"" + arg.Replace("%", "%%").Replace("\"", "\"\"") + "\"";
}
