using System.IO;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

public enum AutostartMode
{
    None = 0,
    Service = 1,
    DesktopHelper = 2,
    BrokerInstall = 3,
    BrokerUninstall = 4,
    BrokerStatus = 5,
    BrokerUpdate = 6,
}

/// <summary>
/// 强类型解析服务/桌面助手/提权 Broker 参数；固定白名单、拒绝未知/危险参数，不回显敏感信息。
/// </summary>
public sealed class AutostartArguments
{
    public AutostartMode Mode { get; private set; } = AutostartMode.None;
    public string? ConfigPath { get; private set; }
    public string? OwnerSid { get; private set; }
    public string? InstanceHash { get; private set; }
    public string? PipeName { get; private set; }
    public uint Generation { get; private set; }
    public int SessionId { get; private set; }
    public int ServicePid { get; private set; }
    public string? Nonce { get; private set; }
    public string? JournalPath { get; private set; }
    public bool NoStage { get; private set; }
    public string? PackagePath { get; private set; }
    public string? PackageSha256 { get; private set; }
    public string? UpdateVersion { get; private set; }
    public string[] RawArgs { get; private set; } = Array.Empty<string>();

    public static bool IsAutostartInvocation(string[] args)
    {
        if (args is null || args.Length == 0)
        {
            return false;
        }
        string first = args[0];
        return first is "--service" or "--desktop-helper" or "--autostart-install" or "--autostart-uninstall" or "--autostart-status" or "--autostart-update";
    }

    public static AutostartArguments Parse(string[] args)
    {
        var result = new AutostartArguments { RawArgs = args ?? Array.Empty<string>() };
        if (result.RawArgs.Length == 0)
        {
            return result;
        }
        int index = 0;
        string head = result.RawArgs[0];
        switch (head)
        {
            case "--service":
                result.Mode = AutostartMode.Service;
                index = 1;
                break;
            case "--desktop-helper":
                result.Mode = AutostartMode.DesktopHelper;
                index = 1;
                break;
            case "--autostart-install":
                result.Mode = AutostartMode.BrokerInstall;
                index = 1;
                break;
            case "--autostart-uninstall":
                result.Mode = AutostartMode.BrokerUninstall;
                index = 1;
                break;
            case "--autostart-status":
                result.Mode = AutostartMode.BrokerStatus;
                index = 1;
                break;
            case "--autostart-update":
                result.Mode = AutostartMode.BrokerUpdate;
                index = 1;
                break;
            default:
                return result;
        }

        string? NextValue(string name)
        {
            if (index + 1 >= result.RawArgs.Length)
            {
                throw new ArgumentException($"参数 {name} 缺少值");
            }
            return result.RawArgs[++index];
        }

        for (; index < result.RawArgs.Length; index++)
        {
            string arg = result.RawArgs[index];
            switch (arg)
            {
                case "--config":
                    result.ConfigPath = RequirePath(NextValue(arg), arg);
                    break;
                case "--owner-sid":
                {
                    string sid = NextValue(arg);
                    // 合法 SID 形如 S-1-5-21-...：前缀含字母 S，仅须校验 S-1- 之后全为数字或连字符。
                    if (!sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) || sid.Length > 185
                        || !sid[2..].All(c => char.IsDigit(c) || c == '-'))
                    {
                        throw new ArgumentException("--owner-sid 格式非法");
                    }
                    result.OwnerSid = sid;
                    break;
                }
                case "--instance":
                {
                    string instance = NextValue(arg);
                    if (instance.Length is < 4 or > 64 || instance.Any(c => !char.IsLetterOrDigit(c)))
                    {
                        throw new ArgumentException("--instance 格式非法");
                    }
                    result.InstanceHash = instance;
                    break;
                }
                case "--pipe":
                {
                    string pipe = NextValue(arg);
                    if (pipe.Length is < 8 or > 200 || pipe.IndexOfAny(new[] { '\\', '/', '\0', '\r', '\n', ' ' }) >= 0 || pipe.Contains("..", StringComparison.Ordinal))
                    {
                        throw new ArgumentException("--pipe 名称非法");
                    }
                    result.PipeName = pipe;
                    break;
                }
                case "--generation":
                {
                    if (!uint.TryParse(NextValue(arg), out uint generation) || generation == 0)
                    {
                        throw new ArgumentException("--generation 非法");
                    }
                    result.Generation = generation;
                    break;
                }
                case "--session":
                {
                    if (!int.TryParse(NextValue(arg), out int session) || session <= 0)
                    {
                        throw new ArgumentException("--session 非法");
                    }
                    result.SessionId = session;
                    break;
                }
                case "--service-pid":
                {
                    if (!int.TryParse(NextValue(arg), out int pid) || pid <= 0)
                    {
                        throw new ArgumentException("--service-pid 非法");
                    }
                    result.ServicePid = pid;
                    break;
                }
                case "--nonce":
                {
                    string nonce = NextValue(arg);
                    if (nonce.Length != 32 || nonce.Any(c => !Uri.IsHexDigit(c)))
                    {
                        throw new ArgumentException("--nonce 必须为 32 位十六进制");
                    }
                    result.Nonce = nonce;
                    break;
                }
                case "--journal":
                    result.JournalPath = RequirePath(NextValue(arg), arg);
                    break;
                case "--package":
                    result.PackagePath = RequirePath(NextValue(arg), arg);
                    break;
                case "--sha256":
                {
                    string sha = NextValue(arg);
                    if (sha.Length != 64 || sha.Any(c => !Uri.IsHexDigit(c)))
                    {
                        throw new ArgumentException("--sha256 必须为 64 位十六进制");
                    }
                    result.PackageSha256 = sha.ToLowerInvariant();
                    break;
                }
                case "--version":
                {
                    string version = NextValue(arg);
                    if (version.Length is < 1 or > 40 || version.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-' or '_')))
                    {
                        throw new ArgumentException("--version 格式非法");
                    }
                    result.UpdateVersion = version;
                    break;
                }
                case "--no-stage":
                    result.NoStage = true;
                    break;
                default:
                    throw new ArgumentException($"未知参数: {arg}");
            }
        }

        switch (result.Mode)
        {
            case AutostartMode.DesktopHelper:
                if (string.IsNullOrWhiteSpace(result.PipeName) || result.Generation == 0 || result.SessionId <= 0
                    || result.ServicePid <= 0 || string.IsNullOrWhiteSpace(result.Nonce))
                {
                    throw new ArgumentException("desktop-helper 缺少必要参数（pipe/generation/session/service-pid/nonce）");
                }
                break;
            case AutostartMode.Service:
                if (string.IsNullOrWhiteSpace(result.ConfigPath))
                {
                    result.ConfigPath = HostConfigStore.DefaultPath();
                }
                if (string.IsNullOrWhiteSpace(result.InstanceHash))
                {
                    result.InstanceHash = ComputeInstanceHash(result.ConfigPath!);
                }
                if (string.IsNullOrWhiteSpace(result.OwnerSid))
                {
                    throw new ArgumentException("service 模式缺少 --owner-sid");
                }
                break;
            case AutostartMode.BrokerInstall:
                if (string.IsNullOrWhiteSpace(result.ConfigPath))
                {
                    result.ConfigPath = HostConfigStore.DefaultPath();
                }
                if (string.IsNullOrWhiteSpace(result.InstanceHash))
                {
                    result.InstanceHash = ComputeInstanceHash(result.ConfigPath!);
                }
                if (string.IsNullOrWhiteSpace(result.OwnerSid))
                {
                    throw new ArgumentException("install 模式缺少 --owner-sid");
                }
                break;
            case AutostartMode.BrokerUpdate:
                if (string.IsNullOrWhiteSpace(result.ConfigPath))
                {
                    result.ConfigPath = HostConfigStore.DefaultPath();
                }
                if (string.IsNullOrWhiteSpace(result.InstanceHash))
                {
                    result.InstanceHash = ComputeInstanceHash(result.ConfigPath!);
                }
                if (string.IsNullOrWhiteSpace(result.PackagePath) || string.IsNullOrWhiteSpace(result.UpdateVersion)
                    || string.IsNullOrWhiteSpace(result.PackageSha256))
                {
                    throw new ArgumentException("update 模式缺少 --package/--version/--sha256");
                }
                if (string.IsNullOrWhiteSpace(result.OwnerSid))
                {
                    result.OwnerSid = LegacyTaskMigration.CurrentUserSid();
                }
                break;
        }
        return result;
    }

    private static string RequirePath(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(new[] { '\0', '\r', '\n', '"' }) >= 0)
        {
            throw new ArgumentException($"参数 {name} 路径非法");
        }
        return Path.GetFullPath(value);
    }

    public static string ComputeInstanceHash(string configPath)
    {
        string normalized = Path.GetFullPath(configPath).ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return hash[..16];
    }
}
