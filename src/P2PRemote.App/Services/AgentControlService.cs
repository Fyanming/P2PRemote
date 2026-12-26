using System.IO;
using System.Windows;
using P2PRemote.Agent;
using P2PRemote.App.Models;
using P2PRemote.App.Views;
using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Security;

namespace P2PRemote.App.Services;

/// <summary>
/// 控制端 Agent 接入运行时（WPF 进程内）：持久化 AgentSettings（本机 JSON）、DPAPI token/设备身份、
/// AgentControllerRunner（真实 Punch+PPE1+ARQ + 本机 API）、Harness 首次接入授权弹窗协调与审计目录。
/// </summary>
public sealed class AgentControlService : IAsyncDisposable
{
    private readonly AuthService _auth;
    private readonly ToastService _toast;
    private readonly AccountSession _session;
    private readonly AgentSettingsStore _settingsStore;
    private readonly string _tokenPath;
    private readonly string _harnessAuthPath;
    private readonly SemaphoreSlim _approvalGate = new(1, 1);
    private AgentControllerRunner? _runner;
    private DeviceIdentity? _identity;
    private AgentTokenStore? _tokenStore;
    private IReadOnlyList<DeviceInfo> _devices = Array.Empty<DeviceInfo>();
    private bool _starting;
    private int _disposed;

    public AgentControlService(AuthService auth, ToastService toast, AccountSession session)
    {
        _auth = auth;
        _toast = toast;
        _session = session;
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Path.GetTempPath(), "P2PRemote");
        }
        string baseDir = Path.Combine(root, "P2PRemote");
        string agentDir = Path.Combine(baseDir, "agent");
        Directory.CreateDirectory(agentDir);
        _settingsStore = new AgentSettingsStore(Path.Combine(agentDir, "settings.json"));
        _tokenPath = Path.Combine(agentDir, "api-token.dat");
        _harnessAuthPath = Path.Combine(agentDir, "harness-auth.json");
        Settings = new AgentSettings
        {
            ListenHost = "127.0.0.1",
            ListenPort = 47821,
            CurrentDeviceId = session.DeviceId,
            ApiEnabled = false,
            AuditDirectory = Path.Combine(baseDir, "audit"),
        };
        _settingsStore.ApplyTo(Settings);
        HarnessStore = new AgentHarnessAuthStore(_harnessAuthPath, msg => LastError = msg);
        HarnessStore.Changed += OnHarnessStoreChanged;
    }

    private void OnHarnessStoreChanged() => NotifyStateChanged();

    public AgentSettings Settings { get; }
    public AgentHarnessAuthStore HarnessStore { get; }
    public string AgentDirectory => Path.GetDirectoryName(_settingsStore.FilePath) ?? string.Empty;
    public string AuditDirectory => Settings.AuditDirectory;
    public AgentControllerRunner? Runner => _runner;
    public AgentApiServer? Server => _runner?.Server;
    public AgentHarnessGate? Gate => _runner?.HarnessGate;
    public bool IsApiRunning => _runner is not null && Settings.ApiEnabled;
    public string LocalDeviceId => _session.DeviceId;
    public bool IsVersionGateActive { get; private set; }
    public string? VersionGateTitle { get; private set; }
    public string? VersionGateMessage { get; private set; }
    public string? LastError { get; private set; }
    public IReadOnlyList<DeviceInfo> Devices => _devices;

    public event Action? StateChanged;
    public event Action<string, string?, string?, object>? EventPublished;

    private void NotifyStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch
        {
        }
    }

    private IKeyProtector Protector => OperatingSystem.IsWindows() ? new DpapiProtector() : new PassThroughProtector();

    private AgentTokenStore GetTokenStore() => _tokenStore ??= new AgentTokenStore(_tokenPath, Protector);

    public string? CurrentToken
    {
        get
        {
            try
            {
                return GetTokenStore().CurrentToken;
            }
            catch
            {
                return null;
            }
        }
    }

    private DeviceIdentity GetIdentity()
    {
        if (_identity is not null)
        {
            return _identity;
        }
        string keyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2PRemote", "keys", "device_identity.key");
        _identity = DeviceIdentityStore.LoadOrCreate(keyPath, Protector);
        return _identity;
    }

    public async Task<IReadOnlyList<DeviceInfo>> RefreshDevicesAsync(CancellationToken ct = default)
    {
        try
        {
            _devices = await _auth.RefreshDevicesAsync(ct).ConfigureAwait(true);
        }
        catch
        {
        }
        NotifyStateChanged();
        return _devices;
    }

    /// <summary>P2-02：API 启动（含 Auth 身份登记）最长等待时间，避免 Auth 不可达时 UI 无限忙碌。</summary>
    public TimeSpan StartApiTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public async Task<bool> StartApiAsync(CancellationToken ct = default)
    {
        if (_runner is not null)
        {
            return true;
        }
        if (_starting)
        {
            return false;
        }
        _starting = true;
        LastError = null;
        IsVersionGateActive = false;
        VersionGateMessage = null;
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startCts.CancelAfter(StartApiTimeout);
        try
        {
            DeviceIdentity identity = GetIdentity();
            var options = new AgentControllerRunnerOptions
            {
                Settings = Settings,
                DeviceId = _session.DeviceId,
                DeviceSecret = _session.DeviceSecret,
                AccountToken = _session.Token,
                Identity = identity,
                Endpoints = ServerEndpoints.Default,
                TokenProtector = Protector,
                TokenPath = _tokenPath,
                HarnessAuthPath = _harnessAuthPath,
                HarnessAuthStore = HarnessStore,
                PersistSettings = _settingsStore.Save,
                RequireHarnessApproval = true,
                Log = msg => Console.WriteLine("[agent-wpf] " + msg),
            };
            var runner = new AgentControllerRunner(options);
            runner.HarnessGate!.ApprovalRequired += OnHarnessApprovalRequired;
            runner.HarnessGate!.AuthorizationsChanged += NotifyStateChanged;
            runner.Server.EventPublished += OnServerEvent;
            try
            {
                await runner.StartAsync(startCts.Token).ConfigureAwait(true);
            }
            catch (ClientVersionGateException ex)
            {
                await runner.DisposeAsync().ConfigureAwait(true);
                IsVersionGateActive = true;
                VersionGateTitle = "客户端版本过低，无法使用 Agent 操作（426 Upgrade Required）";
                VersionGateMessage = $"服务端要求 {ex.MinVersion ?? "更高版本"}（当前 {P2PClientInfo.ClientVersion}，code {ex.Code ?? "CLIENT_VERSION_TOO_OLD"}）。请升级客户端后重启；现有设置不会丢失。";
                Settings.ApiEnabled = false;
                _settingsStore.Save(Settings);
                NotifyStateChanged();
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await runner.DisposeAsync().ConfigureAwait(true);
                LastError = $"等待 Auth 身份登记超时（{StartApiTimeout.TotalSeconds:F0}s），已取消启动；请确认网络后重试";
                Settings.ApiEnabled = false;
                _settingsStore.Save(Settings);
                NotifyStateChanged();
                return false;
            }
            catch (Exception ex)
            {
                await runner.DisposeAsync().ConfigureAwait(true);
                LastError = ex.Message;
                Settings.ApiEnabled = false;
                _settingsStore.Save(Settings);
                NotifyStateChanged();
                return false;
            }
            _runner = runner;
            Settings.ApiEnabled = true;
            _settingsStore.Save(Settings);
            if (_devices.Count == 0)
            {
                _ = RefreshDevicesAsync();
            }
            NotifyStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            NotifyStateChanged();
            return false;
        }
        finally
        {
            _starting = false;
        }
    }

    public async Task InitializeIfEnabledAsync(CancellationToken ct = default)
    {
        if (Settings.ApiEnabled && _runner is null)
        {
            await StartApiAsync(ct).ConfigureAwait(true);
        }
    }

    public async Task StopApiAsync()
    {
        AgentControllerRunner? runner = _runner;
        _runner = null;
        Settings.ApiEnabled = false;
        _settingsStore.Save(Settings);
        if (runner is not null)
        {
            if (runner.HarnessGate is not null)
            {
                runner.HarnessGate.ApprovalRequired -= OnHarnessApprovalRequired;
                runner.HarnessGate.AuthorizationsChanged -= NotifyStateChanged;
            }
            runner.Server.EventPublished -= OnServerEvent;
            await runner.DisposeAsync().ConfigureAwait(true);
        }
        NotifyStateChanged();
    }

    public string RotateToken()
    {
        string token;
        if (_runner is not null)
        {
            token = _runner.RotateToken();
        }
        else
        {
            token = GetTokenStore().Rotate();
            // P2-02：runner 为空时也必须清理旧 token 的 Harness 授权，避免残留幽灵授权
            HarnessStore.ClearAll();
            NotifyStateChanged();
        }
        return token;
    }

    public async Task UpdateAllowedDevicesAsync(IReadOnlyList<string> deviceIds)
    {
        lock (Settings.AllowedDeviceIds)
        {
            Settings.AllowedDeviceIds.Clear();
            Settings.AllowedDeviceIds.AddRange(deviceIds.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal));
        }
        _settingsStore.Save(Settings);
        // P0-01/P1-01：同步裁剪所有 Harness 授权快照，确保全局移除设备立即生效
        _runner?.HarnessGate?.PruneGlobalDevices(deviceIds);
        if (_runner is not null)
        {
            foreach (SessionSnapshot snapshot in _runner.Pool.ListSessions())
            {
                if (snapshot.State is not ("closed" or "failed") && !Settings.IsDeviceAllowed(snapshot.DeviceId))
                {
                    try
                    {
                        await _runner.Pool.CloseSessionAsync(snapshot.SessionId).ConfigureAwait(true);
                    }
                    catch
                    {
                    }
                }
            }
        }
        NotifyStateChanged();
    }

    public void SetAllowAdminRequest(bool value)
    {
        Settings.AllowAdminRequest = value;
        _settingsStore.Save(Settings);
        NotifyStateChanged();
    }

    public bool RevokeHarness(string id)
    {
        bool removed = _runner?.HarnessGate?.Revoke(id) ?? HarnessStore.Revoke(id);
        if (removed)
        {
            _toast.Show("已撤销 Harness 授权，下次连接需重新确认", ToastKind.Success);
            NotifyStateChanged();
        }
        return removed;
    }

    private void OnServerEvent(string eventName, string? sessionId, string? jobId, object data)
    {
        try
        {
            EventPublished?.Invoke(eventName, sessionId, jobId, data);
        }
        catch
        {
        }
    }

    private async void OnHarnessApprovalRequired(HarnessApprovalRequest request)
    {
        await _approvalGate.WaitAsync().ConfigureAwait(true);
        try
        {
            AgentHarnessGate? gate = _runner?.HarnessGate;
            if (gate is null || gate.Store.Find(request.Fingerprint, request.TokenFingerprint) is not null)
            {
                return;
            }
            if (_devices.Count == 0)
            {
                await RefreshDevicesAsync().ConfigureAwait(true);
            }
            IReadOnlyList<DeviceInfo> devices = _devices;
            if (Application.Current is null)
            {
                gate.Deny(request, "no_ui");
                return;
            }
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (_runner?.HarnessGate is not { } activeGate)
                {
                    return;
                }
                // P1-06：弹窗带 60s 超时自动拒绝；关闭(X)/Esc/超时均拒绝
                var window = new HarnessApprovalWindow(request, devices, _session.DeviceId, Settings.AllowedDeviceIds.ToList());
                if (Application.Current.MainWindow is { IsVisible: true } owner && !ReferenceEquals(owner, window))
                {
                    window.Owner = owner;
                }
                bool? result = window.ShowDialog();
                if (result == true)
                {
                    HarnessAuthorization? auth = activeGate.Approve(request, window.SelectedDeviceIds);
                    if (auth is null)
                    {
                        _toast.Show("授权请求已过期（Token 已轮换），请让 Harness 重新发起连接", ToastKind.Warning, 3600);
                        NotifyStateChanged();
                    }
                    else
                    {
                        string names = string.Join("、", window.SelectedDeviceIds);
                        _toast.Show($"已允许 Harness 接入 · 设备范围：{(string.IsNullOrEmpty(names) ? "空（不允许任何设备）" : names)}", ToastKind.Success, 3200);
                        NotifyStateChanged();
                    }
                }
                else
                {
                    activeGate.Deny(request, window.TimedOut ? "timeout" : "user_rejected");
                    _toast.Show(window.TimedOut ? "审批已超时，已自动拒绝本次接入" : "已拒绝本次接入（Harness 收到 403 HARNESS_APPROVAL_REQUIRED）", ToastKind.Warning, 3200);
                    NotifyStateChanged();
                }
            });
        }
        catch
        {
            try
            {
                _runner?.HarnessGate?.Deny(request, "ui_error");
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                _approvalGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await StopApiAsync().ConfigureAwait(false);
        HarnessStore.Changed -= OnHarnessStoreChanged;
        _approvalGate.Dispose();
    }
}
