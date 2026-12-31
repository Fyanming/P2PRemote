using System.Net;
using System.Net.Sockets;
using P2PRemote.Session;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Host;
using P2PRemote.Session.Lan;
using P2PRemote.Session.PortMapping;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.SelfTest;

/// <summary>Host 被控端整合自测（跨平台，合成视频 + 假显示/剪贴板桥 + 回显端口）。</summary>
internal static class HostAgentTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static async Task TestHostConfigAndPolicy()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-host-cfg-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "host.json");
        try
        {
            var store = new HostConfigStore(path);
            HostConfig config = store.Load();
            Assert(config.AccessPolicyValue == HostAccessPolicy.Ask, "默认准入策略应为 Ask（不静默后台）");
            Assert(config.LanPort == 47820 && config.LanMode == "auto", "默认 LAN 配置错误");
            config.DeviceId = "123456789";
            config.DeviceSecret = "secret";
            config.ConnectionPassword = "Pass#12345";
            config.AccessPolicy = "allow";
            config.FileTransferRoot = Path.Combine(dir, "root");
            store.Save(config);

            HostConfig loaded = new HostConfigStore(path).Load();
            Assert(loaded.DeviceId == "123456789" && loaded.DeviceSecret == "secret", "设备身份未持久化");
            Assert(loaded.AccessPolicyValue == HostAccessPolicy.Allow, "策略未持久化");
            Assert(loaded.ResolveFileRoot(dir) == Path.Combine(dir, "root"), "文件根目录未持久化");
            Assert(HostPolicyNames.ParseAccess("off") == HostAccessPolicy.Off &&
                   HostPolicyNames.ParseAccess("allow") == HostAccessPolicy.Allow &&
                   HostPolicyNames.ParseAccess("ask") == HostAccessPolicy.Ask &&
                   HostPolicyNames.ParseAccess("garbage") == HostAccessPolicy.Ask, "准入策略解析错误");
            Assert(HostPolicyNames.ParseClipboard("auto") == HostClipboardMode.Auto &&
                   HostPolicyNames.ParseClipboard("ask") == HostClipboardMode.Ask &&
                   HostPolicyNames.ParseClipboard("allow") == HostClipboardMode.Allow &&
                   HostPolicyNames.ParseClipboard("off") == HostClipboardMode.Off, "剪贴板策略解析错误");
            string generated = HostProvisioner.GenerateConnectionPassword();
            Assert(generated.Length == 10 && generated.All(c => char.IsLetterOrDigit(c)), "自动连接密码格式错误");
            await Task.CompletedTask;
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch
            {
            }
        }
    }

    public static async Task TestHostAgentLanOptionsIncludeAccountToken()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-host-lan-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "host.json");
        const string deviceId = "777654321";
        const string deviceSecret = "secret-host-lan";
        const string token = "host-same-account-token";
        var store = new HostConfigStore(path);
        var config = new HostConfig
        {
            DeviceId = deviceId,
            DeviceSecret = deviceSecret,
            Username = "owner",
            AccountToken = token,
            AccessPolicy = "allow",
            LanMode = "on",
            LanBindAddress = "127.0.0.1",
            LanPort = 47842,
            LanIncludeLoopbackInterfaces = true,
            LanAdmissionPolicy = "same_account_and_device_code",
        };
        store.Save(config);
        var endpoints = new ServerEndpoints
        {
            AuthHost = "127.0.0.1",
            AuthPort = 9,
            PunchHost = "127.0.0.1",
            PunchPort = 9,
            RelayHost = "127.0.0.1",
            RelayPort = 9,
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = new HostAgent(new HostAgentOptions
        {
            ConfigStore = store,
            Config = config,
            Endpoints = endpoints,
            ApprovalCallback = (_, _) => Task.FromResult(true),
            PunchWaitTimeout = TimeSpan.FromSeconds(10),
            AcceptRetryDelay = TimeSpan.FromMilliseconds(200),
        });
        Task runTask = Task.Run(() => agent.RunAsync(cts.Token));
        LocalDeviceEndpoint? endpoint = null;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!agent.Status.Listening && sw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(30);
            }
            Assert(agent.Status.Listening, $"HostAgent 未进入监听: {agent.Status.LastError}");
            await agent.WaitUntilReadyAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(1));
            Assert(!agent.IsUpdating, "初始不应处于更新阻断态");
            agent.SetForcedUpdatePending(true);
            Assert(agent.IsUpdating, "强制待更新时 HostAgent 应处于更新阻断态（拒绝新入站 host_updating）");
            agent.SetForcedUpdatePending(false);
            Assert(!agent.IsUpdating, "强制待更新解除后应复位更新阻断态");
            endpoint = LocalDeviceEndpointRegistry.Acquire(deviceId, deviceSecret, endpoints, null);
            Assert(endpoint.LanOptions is not null, "HostAgent 常驻端点缺少 LAN 选项");
            Assert(endpoint.LanOptions!.AccountToken == token, "HostAgent.BuildLanOptions 未携带 AccountToken");
            Assert(endpoint.LanOptions.Verifier is not null, "HostAgent LAN 选项应带准入校验器");
        }
        finally
        {
            LocalDeviceEndpointRegistry.Release(endpoint);
            cts.Cancel();
            try
            {
                await runTask.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch
            {
            }
        }
    }

    public static async Task TestHostSessionRunnerEndToEnd()
    {
        string root = Path.Combine(Path.GetTempPath(), "p2p-host-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string hostClipboardText = "host-clipboard-" + "a1b2c3";
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        var options = new VideoPipelineOptions { Width = 320, Height = 180, FrameRate = 60, KeyFrameInterval = 30, BitRate = 8_000_000 };
        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        var display = new FakeDisplayController();
        var bridge = new FakeClipboardBridge(hostClipboardText);
        var injector = new RecordingInputInjector();
        await using var echo = new EchoServer();
        var hostLogs = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));

        var hostOptions = new HostSessionOptions
        {
            HostDeviceId = "222222222",
            Capture = source,
            Encoder = encoder,
            DisplayControl = display,
            SameAccount = true,
            ControllerDeviceId = "111111111",
            Path = "lan",
            AuthMode = "token",
            Clipboard = new ClipboardSessionOptions { Policy = ClipboardHostPolicy.Allow, SameAccount = true },
            ClipboardBridge = bridge,
            FileTransfer = new FileTransferHostOptions { Enabled = true, RootDirectory = root },
            PortMapping = new PortMappingHostOptions(),
            Shell = new P2PRemote.Session.Shell.ShellHostOptions { Policy = P2PRemote.Session.Shell.ShellPolicy.Allow },
            InputInjector = injector,
            Log = msg =>
            {
                lock (hostLogs)
                {
                    hostLogs.Add(msg);
                }
            },
        };
        var runner = new HostSessionRunner(hostConn, hostOptions);
        Task<HostSessionRunResult> hostTask = Task.Run(() => runner.RunAsync(cts.Token));

        var probe = new RemoteSessionProbe(new RemoteSessionProbeOptions
        {
            Connection = controllerConn,
            LocalDeviceId = "111111111",
            Decoder = decoder,
            Renderer = renderer,
            SameAccount = true,
            CheckClipboard = true,
            CheckFiles = true,
            CheckPortMap = true,
            CheckInput = true,
            CheckDisplay = true,
            EchoPort = echo.Port,
            ExpectedHostClipboardText = hostClipboardText,
            HoldSeconds = 1,
        });
        RemoteSessionProbeResult result = await probe.RunAsync(cts.Token);
        Assert(result.Ok, $"Host 会话探针失败: {result.Error} (clipboardSent={result.ClipboardSent} hostClip={result.ClipboardReceivedExpected} file={result.FileRoundTripOk} port={result.PortMappingOk} input={result.InputEventsSent} display={result.DisplayStateOk})");
        Assert(result.FramesRendered > 0 && result.Video is not null && result.Video.FramesRendered > 0, "视频未渲染任何帧");
        Assert(result.FileRoundTripOk && result.FileEntries >= 0, "文件上传/下载校验失败");
        Assert(result.PortMappingOk, "端口映射回显失败");
        Assert(result.InputEventsSent == 6, $"输入事件发送数错误: {result.InputEventsSent}");
        Assert(result.DisplayStateOk && result.DisplaySummary is not null && result.DisplaySummary.Contains("320x180", StringComparison.Ordinal), $"显示状态回执错误: {result.DisplaySummary}");
        Assert(bridge.Received.Count > 0 && bridge.Received.Any(t => t.StartsWith("P2PRemote E2E clipboard", StringComparison.Ordinal)), "被控端剪贴板桥未收到控制端剪贴板");

        // 关闭控制端连接，让被控端会话自然结束并返回统计。
        await controllerConn.DisposeAsync();
        HostSessionRunResult hostResult = await hostTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert(hostResult.Video.FramesEncoded > 0 && hostResult.Video.FramesCaptured > 0, "被控端未编码视频帧");
        Assert(hostResult.InputEventsReceived == 6 && hostResult.InputEventsInjected == 6, $"输入事件统计错误: received={hostResult.InputEventsReceived} injected={hostResult.InputEventsInjected}");
        Assert(injector.Count == 6 && injector.Snapshot()[0].Type == P2PRemote.Session.Input.InputEventType.MouseMove, "记录型注入器事件不匹配");
        Assert(display.GetStateCalls >= 1, "显示控制未处理 get_state");
        Assert(hostLogs.Any(l => l.Contains("命令行=True", StringComparison.Ordinal)), "Host 会话未接入信道 4 远程命令行模块");
        await runner.DisposeAsync();
        try
        {
            Directory.Delete(root, true);
        }
        catch
        {
        }
    }

    private sealed class FakeDisplayController : IHostDisplayController
    {
        private readonly DisplayState _state = new()
        {
            Width = 320,
            Height = 180,
            RefreshHz = 60,
            ScalePercent = 100,
            VirtualDisplaySupported = true,
            DisplayName = "FakeDisplay",
            CaptureSource = "Synthetic",
        };

        public int GetStateCalls { get; private set; }

        public Task<DisplayState> GetStateAsync(CancellationToken ct = default)
        {
            GetStateCalls++;
            return Task.FromResult(Clone(_state));
        }

        public Task<DisplayOperationResult> SetModeAsync(int width, int height, int? refreshHz, CancellationToken ct = default)
        {
            _state.Width = width;
            _state.Height = height;
            _state.RefreshHz = refreshHz ?? _state.RefreshHz;
            _state.ModeTemporary = true;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public Task<DisplayOperationResult> SetScaleAsync(int scalePercent, CancellationToken ct = default)
            => Task.FromResult(new DisplayOperationResult(false, "缩放由控制端本机应用", Clone(_state)));

        public Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default)
        {
            _state.ModeTemporary = false;
            _state.MonitorOff = false;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public Task<DisplayOperationResult> SetMonitorOffAsync(bool off, CancellationToken ct = default)
        {
            _state.MonitorOff = off;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public Task<DisplayOperationResult> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default)
        {
            _state.VirtualDisplayActive = enabled;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static DisplayState Clone(DisplayState s) => new()
        {
            Width = s.Width,
            Height = s.Height,
            RefreshHz = s.RefreshHz,
            ScalePercent = s.ScalePercent,
            MonitorOff = s.MonitorOff,
            VirtualDisplayActive = s.VirtualDisplayActive,
            VirtualDisplaySupported = s.VirtualDisplaySupported,
            VirtualDisplayReason = s.VirtualDisplayReason,
            VirtualDisplayName = s.VirtualDisplayName,
            ModeTemporary = s.ModeTemporary,
            DisplayName = s.DisplayName,
            CaptureSource = s.CaptureSource,
        };
    }

    private sealed class FakeClipboardBridge : IHostClipboardBridge
    {
        private readonly string _hostText;
        private ClipboardSession? _session;
        private int _sent;

        public FakeClipboardBridge(string hostText)
        {
            _hostText = hostText;
        }

        public List<string> Received { get; } = new();

        public void Attach(ClipboardSession session)
        {
            _session = session;
            session.ContentReceived += OnContent;
        }

        private void OnContent(ClipboardPayload payload, string source)
        {
            string? text = payload.Text;
            if (text is null)
            {
                return;
            }
            lock (Received)
            {
                Received.Add(text);
            }
            if (Interlocked.Exchange(ref _sent, 1) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                        ClipboardSession? session = _session;
                        if (session is not null)
                        {
                            await session.SendAsync(ClipboardPayload.FromText(_hostText), automatic: false).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }

        public void Detach()
        {
            ClipboardSession? session = _session;
            _session = null;
            if (session is not null)
            {
                session.ContentReceived -= OnContent;
            }
        }

        public ValueTask DisposeAsync()
        {
            Detach();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }
            catch
            {
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    var buffer = new byte[4096];
                    while (!_cts.IsCancellationRequested)
                    {
                        int read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }
                        await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
