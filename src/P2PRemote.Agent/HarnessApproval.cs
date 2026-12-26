using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
            if (!IPAddress.TryParse(string.IsNullOrEmpty(remoteAddress) ? "127.0.0.1" : remoteAddress, out IPAddress? clientAddr))
            {
                clientAddr = IPAddress.Loopback;
            }
            int pid = OperatingSystem.IsWindows()
                ? FindPidWindows(clientAddr, remotePort, serverPort)
                : OperatingSystem.IsLinux()
                    ? FindPidLinux(clientAddr, remotePort, serverPort)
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    private static int FindPidWindows(IPAddress clientAddress, int clientPort, int serverPort)
    {
        int pid = FindPidWindowsV4(clientAddress, clientPort, serverPort);
        if (pid > 0)
        {
            return pid;
        }
        if (clientAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 || Socket.OSSupportsIPv6)
        {
            pid = FindPidWindowsV6(clientAddress, clientPort, serverPort);
        }
        return pid;
    }

    private static int FindPidWindowsV4(IPAddress clientAddress, int clientPort, int serverPort)
    {
        const int afInet = 2;
        const int tableClass = 4; // TCP_TABLE_OWNER_PID_CONNECTIONS
        const uint stateEstablished = 5; // MIB_TCP_STATE_ESTABLISHED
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
            uint expectedLocal = BitConverter.ToUInt32(clientAddress.MapToIPv4().GetAddressBytes(), 0);
            uint expectedRemote = BitConverter.ToUInt32(IPAddress.Loopback.GetAddressBytes(), 0);
            for (int i = 0; i < count; i++)
            {
                MibTcpRowOwnerPid row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                if (row.State != stateEstablished)
                {
                    continue;
                }
                int localPort = (ushort)IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF));
                int remotePort = (ushort)IPAddress.NetworkToHostOrder((short)(row.RemotePort & 0xFFFF));
                // 完整四元组匹配：客户端本地地址/端口 + 服务端回环地址/端口 + ESTABLISHED
                if (localPort == clientPort && remotePort == serverPort &&
                    row.LocalAddr == expectedLocal && row.RemoteAddr == expectedRemote && row.OwningPid > 0)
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

    private static int FindPidWindowsV6(IPAddress clientAddress, int clientPort, int serverPort)
    {
        const int afInet6 = 23;
        const int tableClass = 4;
        const uint stateEstablished = 5;
        int size = 0;
        const int errorInsufficientBuffer = 122;
        uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, true, afInet6, tableClass, 0);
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
            result = GetExtendedTcpTable(buffer, ref size, true, afInet6, tableClass, 0);
            if (result != 0)
            {
                return 0;
            }
            int count = Marshal.ReadInt32(buffer);
            IntPtr rowPtr = IntPtr.Add(buffer, 4);
            int rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();
            byte[] expectedLocal = clientAddress.IsIPv4MappedToIPv6 ? clientAddress.GetAddressBytes() : clientAddress.GetAddressBytes();
            byte[] loopbackV6 = IPAddress.IPv6Loopback.GetAddressBytes();
            byte[] mappedLoopback = IPAddress.Loopback.MapToIPv6().GetAddressBytes();
            for (int i = 0; i < count; i++)
            {
                MibTcp6RowOwnerPid row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                if (row.State != stateEstablished || row.LocalAddr is null || row.RemoteAddr is null)
                {
                    continue;
                }
                int localPort = (ushort)IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF));
                int remotePort = (ushort)IPAddress.NetworkToHostOrder((short)(row.RemotePort & 0xFFFF));
                bool localMatch = row.LocalAddr.AsSpan().SequenceEqual(expectedLocal) ||
                                  row.LocalAddr.AsSpan().SequenceEqual(mappedLoopback);
                bool remoteMatch = row.RemoteAddr.AsSpan().SequenceEqual(loopbackV6) ||
                                   row.RemoteAddr.AsSpan().SequenceEqual(mappedLoopback);
                if (localPort == clientPort && remotePort == serverPort && localMatch && remoteMatch && row.OwningPid > 0)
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
    private static int FindPidLinux(IPAddress clientAddress, int clientPort, int serverPort)
    {
        string? inode = FindProcInode("/proc/net/tcp", clientAddress, clientPort, serverPort, ipv6: false)
                        ?? FindProcInode("/proc/net/tcp6", clientAddress, clientPort, serverPort, ipv6: true);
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

    private static string? FindProcInode(string path, IPAddress clientAddress, int clientPort, int serverPort, bool ipv6)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            foreach (string line in File.ReadLines(path).Skip(1))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10)
                {
                    continue;
                }
                // 状态 01 = ESTABLISHED
                if (!string.Equals(parts[3], "01", StringComparison.OrdinalIgnoreCase))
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
                if (lp != clientPort || rp != serverPort)
                {
                    continue;
                }
                if (!TryParseProcAddress(local[0], ipv6, out IPAddress? localAddr) ||
                    !TryParseProcAddress(remote[0], ipv6, out IPAddress? remoteAddr))
                {
                    continue;
                }
                IPAddress? localNorm = localAddr is null ? null : (localAddr.IsIPv4MappedToIPv6 ? localAddr.MapToIPv4() : localAddr);
                IPAddress clientNorm = clientAddress.IsIPv4MappedToIPv6 ? clientAddress.MapToIPv4() : clientAddress;
                IPAddress? remoteNorm = remoteAddr is null ? null : (remoteAddr.IsIPv4MappedToIPv6 ? remoteAddr.MapToIPv4() : remoteAddr);
                bool localOk = localNorm is not null && localNorm.Equals(clientNorm);
                bool remoteOk = remoteNorm is not null && IPAddress.IsLoopback(remoteNorm);
                if (localOk && remoteOk)
                {
                    return parts[9];
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static bool TryParseProcAddress(string hex, bool ipv6, out IPAddress? address)
    {
        address = null;
        try
        {
            if (!ipv6)
            {
                if (hex.Length != 8)
                {
                    return false;
                }
                uint value = uint.Parse(hex, System.Globalization.NumberStyles.HexNumber);
                byte[] bytes = BitConverter.GetBytes(value);
                address = new IPAddress(bytes);
                return true;
            }
            if (hex.Length != 32)
            {
                return false;
            }
            byte[] result = new byte[16];
            for (int word = 0; word < 4; word++)
            {
                byte[] wordBytes = Convert.FromHexString(hex.Substring(word * 8, 8));
                Array.Reverse(wordBytes);
                Buffer.BlockCopy(wordBytes, 0, result, word * 4, 4);
            }
            address = new IPAddress(result);
            return true;
        }
        catch
        {
            return false;
        }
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
    DateTimeOffset RequestedAt,
    string? RequestedPath = null,
    bool IsWebSocket = false);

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
    private readonly Action<string>? _onSaveError;
    private List<HarnessAuthorization> _items = new();
    private string? _lastSaveError;

    public AgentHarnessAuthStore(string path, Action<string>? onSaveError = null)
    {
        _path = path;
        _onSaveError = onSaveError;
        Load();
        PruneLocked(DateTimeOffset.UtcNow);
    }

    public string FilePath => _path;
    public string? LastSaveError => Volatile.Read(ref _lastSaveError);
    public const int MaxItems = 64;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    /// <summary>授权列表变更事件（批准/撤销/清空/裁剪）；UI 线程订阅者需自行切回 Dispatcher。</summary>
    public event Action? Changed;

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

    private void PruneLocked(DateTimeOffset now)
    {
        bool changed = false;
        int before = _items.Count;
        _items.RemoveAll(a =>
        {
            DateTimeOffset last = now;
            if (DateTimeOffset.TryParse(a.LastSeenAt ?? a.GrantedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            {
                last = parsed;
            }
            return now - last > MaxAge;
        });
        if (_items.Count > MaxItems)
        {
            _items = _items.OrderByDescending(a => a.LastSeenAt ?? a.GrantedAt ?? string.Empty, StringComparer.Ordinal).Take(MaxItems).ToList();
        }
        changed = before != _items.Count;
        if (changed)
        {
            SaveLocked();
        }
    }

    private bool SaveLocked()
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
            Volatile.Write(ref _lastSaveError, null);
            return true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastSaveError, ex.Message);
            try
            {
                _onSaveError?.Invoke($"保存 Harness 授权失败: {ex.Message}");
            }
            catch
            {
            }
            return false;
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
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
            if (_items.Count > MaxItems)
            {
                _items = _items.OrderByDescending(a => a.LastSeenAt ?? a.GrantedAt ?? string.Empty, StringComparer.Ordinal).Take(MaxItems).ToList();
            }
            SaveLocked();
            HarnessAuthorization result = Clone(auth);
            RaiseChanged();
            return result;
        }
    }

    public bool Revoke(string id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _items.RemoveAll(a => string.Equals(a.Id, id, StringComparison.Ordinal) || string.Equals(a.Fingerprint, id, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                SaveLocked();
            }
        }
        if (removed)
        {
            RaiseChanged();
        }
        return removed;
    }

    public int ClearAll()
    {
        int count;
        lock (_gate)
        {
            count = _items.Count;
            _items.Clear();
            SaveLocked();
        }
        RaiseChanged();
        return count;
    }

    /// <summary>全局允许设备被裁剪/移除时，同步裁剪所有 Harness 授权范围（防止旧快照绕过撤销）。</summary>
    public int PruneGlobalDevices(IEnumerable<string> globalAllowed)
    {
        var global = new HashSet<string>(globalAllowed, StringComparer.Ordinal);
        int changed = 0;
        lock (_gate)
        {
            foreach (HarnessAuthorization item in _items)
            {
                int before = item.AllowedDeviceIds.Count;
                item.AllowedDeviceIds = item.AllowedDeviceIds.Where(global.Contains).ToList();
                if (item.AllowedDeviceIds.Count != before)
                {
                    changed++;
                }
            }
            if (changed > 0)
            {
                SaveLocked();
            }
        }
        if (changed > 0)
        {
            RaiseChanged();
        }
        return changed;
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
    private readonly Dictionary<string, DateTimeOffset> _notifiedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _deniedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _repeatCount = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly Func<string?>? _currentTokenProvider;

    public const double PromptCooldownSeconds = 60;
    public const double DeniedCooldownSeconds = 5;
    public const double UnknownAuditCooldownSeconds = 30;

    public AgentHarnessGate(AgentHarnessAuthStore store, int serverPort, IHarnessProcessResolver? resolver = null, ControllerAuditSink? audit = null, TimeProvider? time = null, Func<string?>? currentTokenProvider = null)
    {
        _store = store;
        _serverPort = serverPort;
        _resolver = resolver ?? new SystemHarnessProcessResolver();
        _audit = audit;
        _time = time ?? TimeProvider.System;
        _currentTokenProvider = currentTokenProvider;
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
        bool unresolved = !process.Resolved || process.Pid <= 0 || string.IsNullOrEmpty(process.ExecutablePath) || process.StartedAt is null;
        if (unresolved)
        {
            // P1-07：无法确认进程身份不得共享持久化授权，直接拒绝并审计（不弹窗避免骚扰/误批）
            string unknownKey = $"{tokenFp}|{remoteAddress}|{remotePort}";
            bool auditUnknown;
            lock (_gate)
            {
                auditUnknown = !_notifiedAt.TryGetValue("unknown:" + unknownKey, out DateTimeOffset last) ||
                               (now - last).TotalSeconds >= UnknownAuditCooldownSeconds;
                if (auditUnknown)
                {
                    _notifiedAt["unknown:" + unknownKey] = now;
                }
            }
            if (auditUnknown)
            {
                _audit?.Write("harness_denied", detail: new Dictionary<string, object?>
                {
                    ["fingerprint"] = string.Empty,
                    ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(tokenFp),
                    ["processName"] = process.ProcessName,
                    ["pid"] = process.Pid,
                    ["executablePath"] = process.ExecutablePath,
                    ["requestedPath"] = path,
                    ["isWebSocket"] = isWebSocket,
                    ["reason"] = "process_unresolved",
                });
            }
            return new HarnessGateResult(false, null, "HARNESS_PROCESS_UNRESOLVED", "无法确认 Harness 进程身份，已拒绝接入（请使用可识别的本机用户进程发起请求）");
        }
        string fingerprint = HarnessFingerprint.Compute(process, tokenFp);
        HarnessAuthorization? existing = _store.Find(fingerprint, tokenFp);
        if (existing is not null)
        {
            _store.Touch(fingerprint, tokenFp, now);
            return HarnessGateResult.Allowed(existing);
        }
        var request = new HarnessApprovalRequest(fingerprint, tokenFp, process, now, path, isWebSocket);
        bool notify = false;
        int repeatCount = 1;
        lock (_gate)
        {
            if (_deniedAt.TryGetValue(fingerprint, out DateTimeOffset deniedAt) && (now - deniedAt).TotalSeconds < DeniedCooldownSeconds)
            {
                notify = false;
            }
            else if (_notifiedAt.TryGetValue(fingerprint, out DateTimeOffset notifiedAt) && (now - notifiedAt).TotalSeconds < PromptCooldownSeconds)
            {
                repeatCount = _repeatCount.TryGetValue(fingerprint, out int c) ? c + 1 : 1;
                _repeatCount[fingerprint] = repeatCount;
                notify = false;
            }
            else
            {
                repeatCount = _repeatCount.TryGetValue(fingerprint, out int c) ? c + 1 : 1;
                _repeatCount.Remove(fingerprint);
                _notifiedAt[fingerprint] = now;
                _deniedAt.Remove(fingerprint);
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
                ["repeatCount"] = repeatCount,
            });
            // P1-06：异步派发审批，不阻塞 HTTP/WS 处理线程（当前请求立即 403，Harness 重试）
            _ = Task.Run(() =>
            {
                try
                {
                    ApprovalRequired?.Invoke(request);
                }
                catch
                {
                }
            });
        }
        return HarnessGateResult.ApprovalRequired("新的 Harness 进程请求接入，需本机用户确认授权（403 HARNESS_APPROVAL_REQUIRED）");
    }

    public HarnessAuthorization? Approve(HarnessApprovalRequest request, IReadOnlyList<string> allowedDeviceIds)
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (!request.Process.Resolved || request.Process.Pid <= 0 || string.IsNullOrEmpty(request.Process.ExecutablePath) || request.Process.StartedAt is null)
        {
            Deny(request, "process_unresolved");
            return null;
        }
        if (_currentTokenProvider is not null)
        {
            string? current = _currentTokenProvider();
            string currentFp = HarnessFingerprint.TokenFingerprint(current ?? string.Empty);
            if (!string.Equals(currentFp, request.TokenFingerprint, StringComparison.Ordinal))
            {
                _audit?.Write("approval_expired", detail: new Dictionary<string, object?>
                {
                    ["fingerprint"] = request.Fingerprint,
                    ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(request.TokenFingerprint),
                    ["processName"] = request.Process.ProcessName,
                    ["pid"] = request.Process.Pid,
                    ["executablePath"] = request.Process.ExecutablePath,
                    ["requestedPath"] = request.RequestedPath,
                    ["reason"] = "token_rotated_or_expired",
                });
                lock (_gate)
                {
                    _notifiedAt.Remove(request.Fingerprint);
                    _deniedAt.Remove(request.Fingerprint);
                    _repeatCount.Remove(request.Fingerprint);
                }
                return null;
            }
        }
        HarnessAuthorization auth = _store.Approve(request.Process, request.TokenFingerprint, allowedDeviceIds, now);
        lock (_gate)
        {
            _notifiedAt.Remove(request.Fingerprint);
            _deniedAt.Remove(request.Fingerprint);
            _repeatCount.Remove(request.Fingerprint);
        }
        _audit?.Write("harness_approved", detail: new Dictionary<string, object?>
        {
            ["grantId"] = auth.Id,
            ["fingerprint"] = auth.Fingerprint,
            ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(auth.TokenFingerprint),
            ["processName"] = auth.ProcessName,
            ["pid"] = auth.Pid,
            ["executablePath"] = auth.ExecutablePath,
            ["requestedPath"] = request.RequestedPath,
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
        DateTimeOffset now = _time.GetUtcNow();
        lock (_gate)
        {
            _deniedAt[request.Fingerprint] = now;
            _notifiedAt.Remove(request.Fingerprint);
            _repeatCount.Remove(request.Fingerprint);
        }
        _audit?.Write("harness_denied", detail: new Dictionary<string, object?>
        {
            ["fingerprint"] = request.Fingerprint,
            ["tokenFingerprint"] = HarnessFingerprint.ShortTokenFingerprint(request.TokenFingerprint),
            ["processName"] = request.Process.ProcessName,
            ["pid"] = request.Process.Pid,
            ["executablePath"] = request.Process.ExecutablePath,
            ["requestedPath"] = request.RequestedPath,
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
                _notifiedAt.Clear();
                _deniedAt.Clear();
                _repeatCount.Clear();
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
            _notifiedAt.Clear();
            _deniedAt.Clear();
            _repeatCount.Clear();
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

    public int PruneGlobalDevices(IEnumerable<string> globalAllowed)
    {
        int changed = _store.PruneGlobalDevices(globalAllowed);
        if (changed > 0)
        {
            try
            {
                AuthorizationsChanged?.Invoke();
            }
            catch
            {
            }
        }
        return changed;
    }

    public bool IsAuthorizationActive(HarnessAuthorization auth) =>
        _store.Find(auth.Fingerprint, auth.TokenFingerprint) is not null;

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
