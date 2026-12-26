using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Agent;

/// <summary>本机 Harness 进程信息（进程指纹来源：可执行文件路径 + 启动时间 + PID + Token 指纹，不存 Token 明文）。</summary>
public sealed record HarnessProcessInfo(
    string ProcessName,
    string ExecutablePath,
    int Pid,
    DateTimeOffset? StartedAt,
    bool Resolved)
{
    public static HarnessProcessInfo Unknown { get; } = new("unknown", string.Empty, 0, null, false);
}

/// <summary>由回环连接（来源端口）解析建立连接的本机进程；测试可注入伪实现。</summary>
public interface IHarnessProcessResolver
{
    HarnessProcessInfo Resolve(string remoteAddress, int remotePort, int serverPort);
}

/// <summary>默认解析器：Windows GetExtendedTcpTable 查客户端 PID；Linux 解析 /proc/net/tcp + /proc/*/fd。失败返回 Unknown（不抛）。</summary>
public sealed class SystemHarnessProcessResolver : IHarnessProcessResolver
{
    public HarnessProcessInfo Resolve(string remoteAddress, int remotePort, int serverPort)
    {
        try
        {
            int pid = OperatingSystem.IsWindows()
                ? FindPidWindows(remotePort, serverPort)
                : OperatingSystem.IsLinux()
                    ? FindPidLinux(remotePort, serverPort)
                    : 0;
            if (pid <= 0)
            {
                return HarnessProcessInfo.Unknown;
            }
            return Describe(pid);
        }
        catch
        {
            return HarnessProcessInfo.Unknown;
        }
    }

    private static HarnessProcessInfo Describe(int pid)
    {
        string path = string.Empty;
        DateTimeOffset? started = null;
        try
        {
            using Process process = Process.GetProcessById(pid);
            try
            {
                started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            }
            catch
            {
            }
            if (OperatingSystem.IsWindows())
            {
                path = QueryImagePathWindows(pid) ?? string.Empty;
            }
            else
            {
                try
                {
                    path = new FileInfo($"/proc/{pid}/exe").LinkTarget ?? string.Empty;
                }
                catch
                {
                }
            }
            if (string.IsNullOrEmpty(path))
            {
                try
                {
                    path = process.MainModule?.FileName ?? string.Empty;
                }
                catch
                {
                }
            }
            string name = string.IsNullOrEmpty(path) ? process.ProcessName : Path.GetFileName(path);
            return new HarnessProcessInfo(name, path, pid, started, true);
        }
        catch
        {
            return new HarnessProcessInfo("unknown", path, pid, started, false);
        }
    }

    // ---------- Windows：GetExtendedTcpTable(TCP_TABLE_OWNER_PID_CONNECTIONS) ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static int FindPidWindows(int clientPort, int serverPort)
    {
        const int afInet = 2;
        const int tableClass = 4; // TCP_TABLE_OWNER_PID_CONNECTIONS
        int size = 0;
        const int errorInsufficientBuffer = 122;
        uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, true, afInet, tableClass, 0);
        if (result != errorInsufficientBuffer && result != 0)
        {
            return 0;
        }
        if (size <= 0)
        {
            return 0;
        }
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            result = GetExtendedTcpTable(buffer, ref size, true, afInet, tableClass, 0);
            if (result != 0)
            {
                return 0;
            }
            int count = Marshal.ReadInt32(buffer);
            IntPtr rowPtr = IntPtr.Add(buffer, 4);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                MibTcpRowOwnerPid row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                int localPort = (ushort)IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF));
                int remotePort = (ushort)IPAddress.NetworkToHostOrder((short)(row.RemotePort & 0xFFFF));
                // 取客户端一侧：本地端口=客户端来源端口，远端端口=API 服务端口
                if (localPort == clientPort && remotePort == serverPort && row.OwningPid > 0)
                {
                    return (int)row.OwningPid;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return 0;
    }

    private static string? QueryImagePathWindows(int pid)
    {
        IntPtr handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(handle, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ---------- Linux：/proc/net/tcp + /proc/<pid>/fd ----------
    private static int FindPidLinux(int clientPort, int serverPort)
    {
        string? inode = null;
        if (File.Exists("/proc/net/tcp"))
        {
            foreach (string line in File.ReadLines("/proc/net/tcp").Skip(1))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10)
                {
                    continue;
                }
                string[] local = parts[1].Split(':');
                string[] remote = parts[2].Split(':');
                if (local.Length != 2 || remote.Length != 2)
                {
                    continue;
                }
                if (!int.TryParse(local[1], System.Globalization.NumberStyles.HexNumber, null, out int lp) ||
                    !int.TryParse(remote[1], System.Globalization.NumberStyles.HexNumber, null, out int rp))
                {
                    continue;
                }
                if (lp == clientPort && rp == serverPort)
                {
                    inode = parts[9];
                    break;
                }
            }
        }
        if (string.IsNullOrEmpty(inode) || inode == "0")
        {
            return 0;
        }
        string target = $"socket:[{inode}]";
        try
        {
            foreach (string procDir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(procDir);
                if (!int.TryParse(name, out int pid) || pid <= 0)
                {
                    continue;
                }
                try
                {
                    foreach (string fd in Directory.EnumerateFileSystemEntries(Path.Combine(procDir, "fd")))
                    {
                        try
                        {
                            string? link = new FileInfo(fd).LinkTarget;
                            if (link == target)
                            {
                                return pid;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return 0;
    }
}

public static class HarnessFingerprint
{
    /// <summary>Token 指纹：SHA-256(token) 前 16 位 hex（展示仅露后 4 位；不存 Token 明文）。</summary>
    public static string TokenFingerprint(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return string.Empty;
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    public static string ShortTokenFingerprint(string tokenFingerprint) =>
        string.IsNullOrEmpty(tokenFingerprint) ? "…" : "…" + tokenFingerprint[^Math.Min(4, tokenFingerprint.Length)..];

    /// <summary>进程指纹 = SHA-256(可执行路径 | 启动时间UTC | PID | Token 指纹)。</summary>
    public static string Compute(HarnessProcessInfo info, string tokenFingerprint)
    {
        string started = info.StartedAt?.ToUniversalTime().ToString("O") ?? string.Empty;
        string raw = $"{info.ExecutablePath}|{started}|{info.Pid}|{tokenFingerprint}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }
}

public sealed class HarnessAuthorization
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; set; } = string.Empty;
    [JsonPropertyName("processName")] public string ProcessName { get; set; } = string.Empty;
    [JsonPropertyName("executablePath")] public string ExecutablePath { get; set; } = string.Empty;
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("startedAt")] public string? StartedAt { get; set; }
    [JsonPropertyName("tokenFingerprint")] public string TokenFingerprint { get; set; } = string.Empty;
    [JsonPropertyName("allowedDeviceIds")] public List<string> AllowedDeviceIds { get; set; } = new();
    [JsonPropertyName("grantedAt")] public string GrantedAt { get; set; } = string.Empty;
    [JsonPropertyName("lastSeenAt")] public string? LastSeenAt { get; set; }
}

public sealed record HarnessApprovalRequest(
    string Fingerprint,
    string TokenFingerprint,
    HarnessProcessInfo Process,
    DateTimeOffset RequestedAt);

public sealed record HarnessGateResult(bool Authorized, HarnessAuthorization? Authorization, string? Code, string? Message)
{
    public static HarnessGateResult Allowed(HarnessAuthorization authorization) => new(true, authorization, null, null);
    public static HarnessGateResult ApprovalRequired(string message) => new(false, null, "HARNESS_APPROVAL_REQUIRED", message);
}

/// <summary>Harness 授权记录本地存储（JSON，无 Token 明文；只存进程指纹与允许设备范围）。</summary>
public sealed class AgentHarnessAuthStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly object _gate = new();
    private readonly string _path;
    private List<HarnessAuthorization> _items = new();

    public AgentHarnessAuthStore(string path)
    {
        _path = path;
        Load();
    }

    public string FilePath => _path;

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                _items = new();
                return;
            }
            _items = JsonSerializer.Deserialize<List<HarnessAuthorization>>(File.ReadAllText(_path, Encoding.UTF8), JsonOptions) ?? new();
        }
        catch
        {
            _items = new();
        }
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, JsonOptions), Encoding.UTF8);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                }
            }
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
        }
    }

    public IReadOnlyList<HarnessAuthorization> List()
    {
        lock (_gate)
        {
            return _items.Select(Clone).ToList();
        }
    }

    public HarnessAuthorization? Find(string fingerprint, string tokenFingerprint)
    {
        lock (_gate)
        {
            HarnessAuthorization? item = _items.FirstOrDefault(a =>
                string.Equals(a.Fingerprint, fingerprint, StringComparison.Ordinal) &&
                string.Equals(a.TokenFingerprint, tokenFingerprint, StringComparison.Ordinal));
            return item is null ? null : Clone(item);
        }
    }

    public HarnessAuthorization Approve(HarnessProcessInfo process, string tokenFingerprint, IReadOnlyList<string> allowedDeviceIds, DateTimeOffset now)
    {
        string fingerprint = HarnessFingerprint.Compute(process, tokenFingerprint);
        var auth = new HarnessAuthorization
        {
            Id = "ha_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),
            Fingerprint = fingerprint,
            ProcessName = process.ProcessName,
            ExecutablePath = process.ExecutablePath,
            Pid = process.Pid,
            StartedAt = process.StartedAt?.ToUniversalTime().ToString("O"),
            TokenFingerprint = tokenFingerprint,
            AllowedDeviceIds = allowedDeviceIds.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal).ToList(),
            GrantedAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            LastSeenAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        };
        lock (_gate)
        {
            _items.RemoveAll(a => string.Equals(a.Fingerprint, fingerprint, StringComparison.Ordinal));
            _items.Add(auth);
            SaveLocked();
            return Clone(auth);
        }
    }

    public bool Revoke(string id)
    {
        lock (_gate)
        {
            int removed = _items.RemoveAll(a => string.Equals(a.Id, id, StringComparison.Ordinal) || string.Equals(a.Fingerprint, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveLocked();
                return true;
            }
            return false;
        }
    }

    public int ClearAll()
    {
        lock (_gate)
        {
            int count = _items.Count;
            _items.Clear();
            SaveLocked();
            return count;
        }
    }

    public void Touch(string fingerprint, string tokenFingerprint, DateTimeOffset now)
    {
        lock (_gate)
        {
            HarnessAuthorization? item = _items.FirstOrDefault(a => a.Fingerprint == fingerprint && a.TokenFingerprint == tokenFingerprint);
            if (item is null)
            {
                return;
            }
            string ts = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            if (item.LastSeenAt is null || (DateTimeOffset.TryParse(item.LastSeenAt, out var last) && (now - last).TotalSeconds > 30))
            {
                item.LastSeenAt = ts;
                SaveLocked();
            }
        }
    }

    private static HarnessAuthorization Clone(HarnessAuthorization a) => new()
    {
        Id = a.Id,
        Fingerprint = a.Fingerprint,
        ProcessName = a.ProcessName,
        ExecutablePath = a.ExecutablePath,
        Pid = a.Pid,
        StartedAt = a.StartedAt,
        TokenFingerprint = a.TokenFingerprint,
        AllowedDeviceIds = a.AllowedDeviceIds.ToList(),
        GrantedAt = a.GrantedAt,
        LastSeenAt = a.LastSeenAt,
    };
}

/// <summary>
/// HARNESS_APPROVAL_REQUIRED 首次接入门控（UI 设计 §5.6 / §10.3 Q1）：
/// Token 校验后按进程指纹检查本地授权记录；未授权返回 403 HARNESS_APPROVAL_REQUIRED，并触发 ApprovalRequired 事件由本机用户确认。
/// 设备范围 = 全局 allowedDeviceIds ∩ 该 Harness 授权范围（空 = 拒绝）；Token 轮换清空所有 Harness 授权。
/// 不新增远端协议字段，不存 Token 明文。
/// </summary>
public sealed class AgentHarnessGate
{
    private readonly AgentHarnessAuthStore _store;
    private readonly IHarnessProcessResolver _resolver;
    private readonly ControllerAuditSink? _audit;
    private int _serverPort;
    private readonly object _gate = new();
    private readonly HashSet<string> _notified = new(StringComparer.Ordinal);
    private readonly HashSet<string> _denied = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public AgentHarnessGate(AgentHarnessAuthStore store, int serverPort, IHarnessProcessResolver? resolver = null, ControllerAuditSink? audit = null, TimeProvider? time = null)
    {
        _store = store;
        _serverPort = serverPort;
        _resolver = resolver ?? new SystemHarnessProcessResolver();
        _audit = audit;
        _time = time ?? TimeProvider.System;
    }

    public AgentHarnessAuthStore Store => _store;

    public int ServerPort
    {
        get => Volatile.Read(ref _serverPort);
        set => Volatile.Write(ref _serverPort, value);
    }

    /// <summary>未授权/被拒的 Harness 请求触发（在 HTTP 连接线程同步调用；UI 需自行切回 Dispatcher）。</summary>
    public event Action<HarnessApprovalRequest>? ApprovalRequired;

    /// <summary>授权列表变更（授权/撤销/Token 轮换清空）。</summary>
    public event Action? AuthorizationsChanged;

    public HarnessGateResult Authenticate(string remoteAddress, int remotePort, string token, string path, bool isWebSocket = false)
    {
        DateTimeOffset now = _time.GetUtcNow();
        string tokenFp = HarnessFingerprint.TokenFingerprint(token);
        HarnessProcessInfo process = _resolver.Resolve(remoteAddress, remotePort, _serverPort);
        string fingerprint = HarnessFingerprint.Compute(process, tokenFp);
        HarnessAuthorization? existing = _store.Find(fingerprint, tokenFp);
        if (existing is not null)
        {
            _store.Touch(fingerprint, tokenFp, now);
            return HarnessGateResult.Allowed(existing);
        }
        var request = new HarnessApprovalRequest(fingerprint, tokenFp, process, now);
        bool notify = false;
        lock (_gate)
        {
            if (_notified.Add(fingerprint))
            {
                notify = true;
            }
        }
        if (notify)
        {
            _audit?.Write("harness_approval_required", detail: new Dictionary<string, object?>
            {
                ["fingerprint"] = fingerprint,
                ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(tokenFp),
                ["processName"] = process.ProcessName,
                ["pid"] = process.Pid,
                ["executablePath"] = process.ExecutablePath,
                ["requestedPath"] = path,
                ["isWebSocket"] = isWebSocket,
            });
            try
            {
                ApprovalRequired?.Invoke(request);
            }
            catch
            {
            }
        }
        return HarnessGateResult.ApprovalRequired("新的 Harness 进程请求接入，需本机用户确认授权（403 HARNESS_APPROVAL_REQUIRED）");
    }

    public HarnessAuthorization Approve(HarnessApprovalRequest request, IReadOnlyList<string> allowedDeviceIds)
    {
        DateTimeOffset now = _time.GetUtcNow();
        HarnessAuthorization auth = _store.Approve(request.Process, request.TokenFingerprint, allowedDeviceIds, now);
        lock (_gate)
        {
            _notified.Remove(request.Fingerprint);
            _denied.Remove(request.Fingerprint);
        }
        _audit?.Write("harness_approved", detail: new Dictionary<string, object?>
        {
            ["grantId"] = auth.Id,
            ["fingerprint"] = auth.Fingerprint,
            ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(auth.TokenFingerprint),
            ["processName"] = auth.ProcessName,
            ["pid"] = auth.Pid,
            ["executablePath"] = auth.ExecutablePath,
            ["allowedDeviceIds"] = auth.AllowedDeviceIds,
        });
        try
        {
            AuthorizationsChanged?.Invoke();
        }
        catch
        {
        }
        return auth;
    }

    public void Deny(HarnessApprovalRequest request, string? reason = null)
    {
        lock (_gate)
        {
            _denied.Add(request.Fingerprint);
        }
        _audit?.Write("harness_denied", detail: new Dictionary<string, object?>
        {
            ["fingerprint"] = request.Fingerprint,
            ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(request.TokenFingerprint),
            ["processName"] = request.Process.ProcessName,
            ["pid"] = request.Process.Pid,
            ["reason"] = reason ?? "user_rejected",
        });
    }

    public bool Revoke(string id)
    {
        bool removed = _store.Revoke(id);
        if (removed)
        {
            _audit?.Write("harness_revoked", detail: new Dictionary<string, object?> { ["grantId"] = id });
            lock (_gate)
            {
                _notified.Clear();
                _denied.Clear();
            }
            try
            {
                AuthorizationsChanged?.Invoke();
            }
            catch
            {
            }
        }
        return removed;
    }

    /// <summary>Token 轮换：清除全部 Harness 授权（K6），旧 Harness 需重新确认。</summary>
    public void ClearForTokenRotation()
    {
        int count = _store.ClearAll();
        lock (_gate)
        {
            _notified.Clear();
            _denied.Clear();
        }
        _audit?.Write("api_request", detail: new Dictionary<string, object?>
        {
            ["action"] = "harness_authorizations_cleared",
            ["count"] = count,
            ["reason"] = "token_rotated",
            ["method"] = "LOCAL",
            ["path"] = "/settings/token",
        });
        if (count > 0)
        {
            try
            {
                AuthorizationsChanged?.Invoke();
            }
            catch
            {
            }
        }
    }

    /// <summary>最终可操作设备 = 全局 allowedDeviceIds ∩ 该 Harness 授权范围；空 = 拒绝。</summary>
    public bool IsDeviceAllowed(HarnessAuthorization auth, string deviceId, Func<string, bool> globalAllowed)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return false;
        }
        return auth.AllowedDeviceIds.Contains(deviceId, StringComparer.Ordinal) && globalAllowed(deviceId);
    }
}
