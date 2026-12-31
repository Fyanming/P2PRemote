using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Client;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        DpiAwareness.EnsurePerMonitorAware();
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        // --export-diagnostics <path>：与 App 设置页共用同一 DiagnosticsExporter。
        for (int i = 0; i < args.Length; i++)
        {
            string? exportPath = null;
            if (args[i].Equals("--export-diagnostics", StringComparison.OrdinalIgnoreCase))
            {
                exportPath = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : string.Empty;
            }
            else if (args[i].StartsWith("--export-diagnostics=", StringComparison.OrdinalIgnoreCase))
            {
                exportPath = args[i]["--export-diagnostics=".Length..];
            }
            if (exportPath is not null)
            {
                try
                {
                    string version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.2.4";
                    int plus = version.IndexOf('+');
                    if (plus > 0)
                    {
                        version = version[..plus];
                    }
                    DiagnosticsExportResult result = DiagnosticsExporter.ExportAsync(new DiagnosticsExportOptions
                    {
                        OutputPath = string.IsNullOrWhiteSpace(exportPath) ? null : exportPath,
                        AppVersion = version,
                        OnProgress = msg => Console.WriteLine(msg),
                    }).GetAwaiter().GetResult();
                    Console.WriteLine(result.ToDisplayText());
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[export-diagnostics] 失败: {ex.GetType().Name}: {ex.Message}");
                    return 1;
                }
            }
        }

        // 兼容 --agent / --service 形式（等价于 agent 子命令）。
        string command = args[0].ToLowerInvariant();
        if (command is "--agent" or "--service")
        {
            command = "agent";
        }

        try
        {
            switch (command)
            {
                case "probe":
                    MftProbe.Run(args.Contains("--types", StringComparer.OrdinalIgnoreCase));
                    return 0;
                case "capture-test":
                    return await RunCaptureTestAsync(ParseArgs(args.Skip(1)));
                case "vp-test":
                    VideoProcessorSelfTest.Run();
                    return 0;
                case "loopback":
                    return await RunLoopbackAsync(ParseArgs(args.Skip(1)));
                case "display-test":
                    return await RunDisplayTestAsync(ParseArgs(args.Skip(1)));
                case "profile":
                    Console.WriteLine($"network_profile={LanNetworkProfile.Detect(forceRefresh: true)} lan_default_enabled={LanNetworkProfile.IsLanEnabledByDefault(LanNetworkProfile.Detect())}");
                    return 0;
                case "input-selftest":
                    return InputInjectorSelfTest.Run();
                case "input-host":
                    return await RunInputHostAsync(ParseArgs(args.Skip(1)));
                case "input-client":
                    return await RunInputClientAsync(ParseArgs(args.Skip(1)));
                case "agent":
                    return await RunAgentAsync(ParseArgs(args.Skip(1)));
                case "host-setup":
                    return await RunHostSetupAsync(ParseArgs(args.Skip(1)));
                case "guest-e2e":
                    return await RunGuestE2EAsync(ParseArgs(args.Skip(1)));
                default:
                    Console.Error.WriteLine($"未知命令: {args[0]}");
                    PrintUsage();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[错误] {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException is not null)
            {
                Console.Error.WriteLine($"  内部错误: {ex.InnerException.Message}");
            }
            return 1;
        }
        finally
        {
            try
            {
                MediaFoundationRuntime.Shutdown();
            }
            catch
            {
            }
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            P2PRemote Windows 客户端（M2/M2c 验证工具）

            用法:
              P2PRemote.Client probe [--types]
                  列出 Media Foundation H.264 编码器/解码器 MFT（HW/SW）与 DXGI 输出；
                  --types 额外逐个激活硬件 MFT 并列出其可用输入/输出媒体类型。

              P2PRemote.Client capture-test [--output 0] [--frames 60] [--seconds 5]
                  仅验证 DXGI Desktop Duplication 抓屏（移动鼠标/窗口可产生新帧，并回读首帧 BGRA 像素统计）。

              P2PRemote.Client vp-test
                  诊断 D3D11 VideoProcessor 的 BGRA↔NV12 转换与 NV12 读写路径。

              P2PRemote.Client loopback [选项]
                  本机端到端回环：DXGI 抓屏 → GPU BGRA→NV12 → MFT H.264 编码（硬编优先/软编回退）
                  → ARQ 可靠 UDP（mux 信道 1）→ MFT H.264 解码 → D3D11 渲染窗口。
                  选项:
                    --seconds 10          运行秒数（默认 10）
                    --frames 120          收到并渲染指定帧数后结束（0=不按帧数结束，默认 0）
                    --no-window           不创建预览窗口（仅解码校验，适合自动化/CI）
                    --no-repeat-last      桌面静止时不重复上一帧（默认回环会重复以保证连续帧）
                    --bitrate 20000000    编码码率 bps（默认 20 Mbps）
                    --fps 60              采集/编码帧率（默认 60）
                    --output -1           DXGI 输出序号（默认 -1 自动选主显示器；多显示器可指定全局序号）
                    --software-only       强制软件编解码（验证软编/软解路径）
                    --software-encode     仅强制软件编码（解码仍硬解优先）
                    --software-decode     仅强制软件解码（编码仍硬编优先）

              P2PRemote.Client display-test [选项]
                  显示控制实测（需交互桌面）：列出 DXGI 输出/虚拟屏检测/支持模式，临时应用分辨率并验证 DXGI/GDI 捕获，
                  关闭显示器后验证抓屏不中断，最后恢复原分辨率/点亮显示器（不改永久显示设置）。
                  选项:
                    --mode WxH[@Hz]       指定临时分辨率（默认自动选择 1920x1080@60 等可用模式）
                    --list-modes          仅列出当前显示器支持的模式
                    --monitor-seconds 2   关闭显示器后观察抓屏的秒数（默认 2）
                    --output -1           DXGI 输出序号（默认 -1 自动）
                    --gdi                 强制使用 GDI 桌面抓屏回退
                    --allow-gdi           DXGI 失败时允许 GDI 回退

              P2PRemote.Client profile
                  输出当前网络位置检测结果（专用网络默认开 LAN，公用网络默认关）。

              P2PRemote.Client input-selftest
                  输入注入短测（需在 Windows 交互桌面会话）：创建测试窗口，用真实 SendInput
                  验证键盘输入/Ctrl 组合键/退格、点击/拖拽/滚轮；Session 0 下验证拒绝注入。

              P2PRemote.Client input-host [--port 47830] [--bind 127.0.0.1] [--seconds 30]
                  被控端输入注入测试宿主（直连 UDP ARQ，仅信道 2）：等待控制端连接并注入，
                  结束时打印 INPUT_HOST_STATS 计数（需交互桌面会话；默认仅绑定回环避免防火墙弹窗）。

              P2PRemote.Client input-client [--host 127.0.0.1] [--port 47830] [--text "abc"] [--click] [--mouse] [--wait 800]
                  控制端输入测试发起方（直连 UDP ARQ，仅信道 2）：发送文本/点击/拖拽/滚轮事件。

              P2PRemote.Client agent [--device-id ID --device-secret SECRET] [--auth host:port] [--punch host:port] [--relay host:port]
                  被控端 Host Agent 宿主入口（--agent / --service 等价）：
                  等待打洞/中继连接 → DXGI 采集 + MFT 编码 → 信道 1 视频；同时运行信道 2 输入注入
                  （Windows 交互桌面会话可用；Session 0 自动拒绝注入并记录原因）。
                  选项: --fps 60 --bitrate 20000000 --output -1 --software-only --software-encode
                        --no-input（禁用输入注入） --no-video（仅输入注入，用于短测）
                        --direct-port 47830 --direct-bind 127.0.0.1（本地直连测试，不经打洞/中继）
                        --once --seconds 0
              P2PRemote.Client host-setup --config <host.json> --user <账号> --password <账号密码> [--register]
                                          [--connection-password <连接密码>] [--name <设备名>]
                                          [--auth host:port] [--punch host:port] [--relay host:port]
                  绑定被控端设备身份（登录/注册账号 → 复用或创建设备 → 同步连接密码 → 保存 host.json）。

              P2PRemote.Client guest-e2e --config <guest.json> --target <9位设备码> [--password <连接密码>]
                                         [--seconds 2] [--software-decode] [--echo-port N]
                                         [--expect-clipboard <文本>] [--no-clipboard] [--no-files]
                                         [--no-portmap] [--no-input] [--no-display]
                                         [--lan] [--no-lan] [--lan-bind IP] [--lan-peer ip:port]
                                         [--auth host:port] [--punch host:port] [--relay host:port]
                  控制端端到端校验：建立 ARQ 会话 → 视频解码/渲染计数 → 剪贴板 → 文件上传下载 →
                  端口映射回显（需被控端 --test-echo-port）→ 输入事件（信道 2）→ 显示控制 get_state。

              P2PRemote.Client --export-diagnostics <path>
              P2PRemote.App.exe --export-diagnostics <path>
                  导出脱敏诊断包（zip 路径或目录，省略输出到桌面）：版本/进程/脱敏配置/脱敏日志（≤50MB）/
                  网络/端口与防火墙/到 Auth、Punch、Relay 的连通性；不采集屏幕、剪贴板、文件内容。
            """);
    }

    private static Dictionary<string, string?> ParseArgs(IEnumerable<string> args)
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string[] arr = args.ToArray();
        for (int i = 0; i < arr.Length; i++)
        {
            string key = arr[i];
            if (!key.StartsWith("--"))
            {
                continue;
            }
            string? value = null;
            if (i + 1 < arr.Length && !arr[i + 1].StartsWith("--"))
            {
                value = arr[i + 1];
                i++;
            }
            dict[key] = value;
        }
        return dict;
    }

    private static bool HasFlag(Dictionary<string, string?> args, string name) => args.ContainsKey(name);

    private static int GetInt(Dictionary<string, string?> args, string name, int defaultValue) =>
        args.TryGetValue(name, out var v) && int.TryParse(v, out int parsed) ? parsed : defaultValue;

    private static string? GetOpt(Dictionary<string, string?> args, string name) =>
        args.TryGetValue(name, out string? value) && !string.IsNullOrEmpty(value) ? value : null;

    private static bool TrySplitHostPort(string text, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        int idx = text.LastIndexOf(':');
        if (idx <= 0 || idx == text.Length - 1 || !int.TryParse(text[(idx + 1)..], out port))
        {
            return false;
        }
        host = text[..idx].Trim('[', ']');
        return !string.IsNullOrEmpty(host) && port is > 0 and <= 65535;
    }

    private static void ApplyEndpointOverrides(HostConfig config, Dictionary<string, string?> args)
    {
        if (GetOpt(args, "--auth") is string auth && TrySplitHostPort(auth, out string ah, out int ap))
        {
            config.AuthHost = ah;
            config.AuthPort = ap;
        }
        if (GetOpt(args, "--punch") is string punch && TrySplitHostPort(punch, out string ph, out int pp))
        {
            config.PunchHost = ph;
            config.PunchPort = pp;
        }
        if (GetOpt(args, "--relay") is string relay && TrySplitHostPort(relay, out string rh, out int rp))
        {
            config.RelayHost = rh;
            config.RelayPort = rp;
        }
    }

    private static async Task<int> RunHostSetupAsync(Dictionary<string, string?> args)
    {
        string? configPath = GetOpt(args, "--config");
        string user = GetOpt(args, "--user") ?? throw new ArgumentException("缺少参数 --user");
        string password = GetOpt(args, "--password") ?? throw new ArgumentException("缺少参数 --password");
        string? connectionPassword = GetOpt(args, "--connection-password") ?? GetOpt(args, "--device-password");
        bool register = HasFlag(args, "--register");
        var store = new HostConfigStore(configPath);
        HostConfig config = store.Load();
        if (GetOpt(args, "--name") is string name)
        {
            config.DeviceName = name;
        }
        ApplyEndpointOverrides(config, args);
        Console.WriteLine($"HOST_SETUP_START config={store.FilePath} user={user} register={register}");
        HostProvisionResult result = await HostProvisioner.ProvisionAsync(
            config,
            store,
            user,
            password,
            connectionPassword,
            register,
            config.BuildEndpoints(),
            msg => Console.WriteLine(msg));
        if (!result.Ok)
        {
            Console.WriteLine($"HOST_SETUP FAIL {result.Error}");
            return 1;
        }
        Console.WriteLine($"HOST_SETUP PASS device_id={config.DeviceId} username={config.Username} config={store.FilePath} password_set={!string.IsNullOrEmpty(config.ConnectionPassword)}");
        return 0;
    }

    private static LanDirectOptions? BuildGuestLanOptions(HostConfig config, HostConfigStore store, Dictionary<string, string?> args, Action<string> log)
    {
        bool enabled = config.LanMode switch
        {
            "on" => true,
            "off" => false,
            _ => LanNetworkProfile.IsLanEnabledByDefault(LanNetworkProfile.Detect()),
        };
        if (HasFlag(args, "--lan"))
        {
            enabled = true;
        }
        if (HasFlag(args, "--no-lan"))
        {
            enabled = false;
        }
        if (!enabled)
        {
            return null;
        }
        string bindText = GetOpt(args, "--lan-bind") ?? "0.0.0.0";
        if (!IPAddress.TryParse(bindText, out IPAddress? bind))
        {
            bind = IPAddress.Any;
        }
        int port = GetInt(args, "--lan-port", config.LanPort);
        var extra = new List<IPEndPoint>();
        foreach (string item in config.LanExtraDiscovery)
        {
            if (IPEndPoint.TryParse(item, out IPEndPoint? ep) && ep is not null)
            {
                extra.Add(ep);
            }
        }
        if (GetOpt(args, "--lan-peer") is string peerText && IPEndPoint.TryParse(peerText, out IPEndPoint? peer) && peer is not null)
        {
            extra.Add(peer);
        }
        LanIdentity identity = LanIdentity.LoadOrCreate(Path.Combine(store.DirectoryPath, "lan_identity.json"), config.DeviceId);
        log($"[lan] 控制端 LAN 已启用 bind={bind}:{port} policy={config.LanAdmissionPolicy} extra={extra.Count}");
        return new LanDirectOptions
        {
            Enabled = true,
            BindAddress = bind,
            Port = port,
            AdmissionPolicy = LanAdmissionPolicyNames.Parse(config.LanAdmissionPolicy),
            Identity = identity,
            TrustStore = new LanTrustStore(Path.Combine(store.DirectoryPath, "lan_trust.json")),
            Cache = new LanPeerCache(),
            AccountToken = string.IsNullOrEmpty(config.AccountToken) ? null : config.AccountToken,
            DeviceName = config.DeviceName,
            ExtraDiscoveryEndpoints = extra,
            IncludeLoopbackInterfaces = HasFlag(args, "--lan-loopback") || config.LanIncludeLoopbackInterfaces,
        };
    }

    private static async Task<int> RunGuestE2EAsync(Dictionary<string, string?> args)
    {
        string? configPath = GetOpt(args, "--config");
        var store = new HostConfigStore(configPath);
        HostConfig config = store.Load();
        if (GetOpt(args, "--device-id") is string did)
        {
            config.DeviceId = did;
        }
        if (GetOpt(args, "--device-secret") is string dsec)
        {
            config.DeviceSecret = dsec;
        }
        if (GetOpt(args, "--token") is string token)
        {
            config.AccountToken = token;
        }
        string target = GetOpt(args, "--target") ?? throw new ArgumentException("缺少参数 --target");
        string? password = GetOpt(args, "--password");
        ApplyEndpointOverrides(config, args);
        if (string.IsNullOrEmpty(config.DeviceId) || string.IsNullOrEmpty(config.DeviceSecret))
        {
            Console.Error.WriteLine("GUEST_E2E FAIL 缺少控制端设备凭证（--config 或 --device-id/--device-secret）");
            return 1;
        }
        ServerEndpoints endpoints = config.BuildEndpoints();
        int seconds = GetInt(args, "--seconds", 2);
        int echoPort = GetInt(args, "--echo-port", 0);
        bool softwareDecode = HasFlag(args, "--software-decode");
        bool checkClipboard = !HasFlag(args, "--no-clipboard");
        bool checkFiles = !HasFlag(args, "--no-files");
        bool checkInput = !HasFlag(args, "--no-input");
        bool checkDisplay = !HasFlag(args, "--no-display");
        bool checkPortMap = echoPort > 0 && !HasFlag(args, "--no-portmap");
        string? expectClipboard = GetOpt(args, "--expect-clipboard");
        int timeoutSeconds = GetInt(args, "--timeout", 90);
        string path = "unknown";
        Action<string> log = msg =>
        {
            Console.WriteLine("LOG " + msg);
            Console.Out.Flush();
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        LanDirectOptions? lanOptions = BuildGuestLanOptions(config, store, args, log);
        await using var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log, lanOptions, relayTransportPreference: config.ResolveRelayTransportPreference(), relayEnabled: config.AllowRelay);
        ArqConnection? conn = null;
        try
        {
            conn = await negotiator.ConnectAsync(config.DeviceId, config.DeviceSecret, target, password, cts.Token);
            path = negotiator.LastPath ?? "unknown";
            Console.WriteLine($"GUEST_CONNECTED path={path} same_owner={negotiator.LastSameOwner?.ToString() ?? "未知"} auth={negotiator.LastAuthMode ?? "未知"}");
            Console.Out.Flush();

            await using var decoder = new MftH264Decoder(!softwareDecode, log);
            var renderer = new NullVideoRenderer();
            var probe = new RemoteSessionProbe(new RemoteSessionProbeOptions
            {
                Connection = conn,
                LocalDeviceId = config.DeviceId,
                Decoder = decoder,
                Renderer = renderer,
                SameAccount = negotiator.LastSameOwner ?? false,
                CheckClipboard = checkClipboard,
                CheckFiles = checkFiles,
                CheckPortMap = checkPortMap,
                CheckInput = checkInput,
                CheckDisplay = checkDisplay,
                EchoPort = echoPort,
                ExpectedHostClipboardText = expectClipboard,
                HoldSeconds = seconds,
                Log = log,
            });
            RemoteSessionProbeResult result = await probe.RunAsync(cts.Token);
            Console.WriteLine($"GUEST_E2E_VIDEO frames_rendered={result.FramesRendered} received={result.Video?.FramesReceived ?? 0} decoded={result.Video?.FramesDecoded ?? 0} errors={result.Video?.DecodeErrors ?? 0} decoder={result.Video?.Decoder} hw={result.Video?.HardwareDecoder} fps={result.Video?.Fps:F1}");
            Console.WriteLine($"GUEST_E2E_CHECKS clipboard_sent={result.ClipboardSent} clipboard_received={result.ClipboardReceivedExpected} file_list={result.FileListOk} file_roundtrip={result.FileRoundTripOk} file_entries={result.FileEntries} portmap={result.PortMappingOk} input_sent={result.InputEventsSent} display={result.DisplayStateOk}");
            if (result.DisplaySummary is not null)
            {
                Console.WriteLine($"GUEST_E2E_DISPLAY {result.DisplaySummary}");
            }
            if (result.Error is not null)
            {
                Console.WriteLine($"GUEST_E2E_ERROR {result.Error}");
            }
            Console.WriteLine(result.Ok ? $"GUEST_E2E_RESULT PASS path={path}" : $"GUEST_E2E_RESULT FAIL path={path}");
            Console.Out.Flush();
            return result.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GUEST_E2E_RESULT FAIL path={path} {ex.GetType().Name}: {ex.Message}");
            Console.Out.Flush();
            return 1;
        }
        finally
        {
            if (conn is not null)
            {
                await conn.DisposeAsync();
            }
        }
    }

    private static async Task<int> RunCaptureTestAsync(Dictionary<string, string?> args)
    {
        int outputIndex = GetInt(args, "--output", -1);
        int frames = GetInt(args, "--frames", 60);
        double seconds = args.TryGetValue("--seconds", out var sv) && double.TryParse(sv, out double s) ? s : 5.0;

        await using var capture = new DxgiDesktopCapture(new DxgiCaptureOptions
        {
            OutputIndex = outputIndex,
            RepeatLastFrameOnTimeout = true,
            AcquireTimeoutMs = 16,
        });
        Console.WriteLine($"抓屏源: {capture.Name}");
        Console.WriteLine($"格式: {capture.Format}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        int count = 0;
        var sw = Stopwatch.StartNew();
        while (!cts.IsCancellationRequested && (frames <= 0 || count < frames))
        {
            var frame = await capture.CaptureAsync(cts.Token);
            if (frame is null)
            {
                continue;
            }
            count++;
            if (count == 1 || count % 30 == 0)
            {
                Console.WriteLine($"  已抓取 {count} 帧, seq={frame.Sequence}, {frame.Width}x{frame.Height}, 耗时 {sw.ElapsedMilliseconds} ms");
            }
            if (count == 1 || count == 2 || count == 30)
            {
                try
                {
                    byte[] bgra = capture.ReadCurrentBgra();
                    Console.WriteLine($"  第 {count} 帧 BGRA 回读: {DescribeBgra(bgra)}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  第 {count} 帧 BGRA 回读失败: {ex.Message}");
                }
            }
        }
        sw.Stop();
        Console.WriteLine($"抓屏测试结束: {count} 帧, {count / Math.Max(sw.Elapsed.TotalSeconds, 0.001):F1} fps");
        return count > 0 ? 0 : 1;
    }

    private static async Task<int> RunDisplayTestAsync(Dictionary<string, string?> args)
    {
        bool listModesOnly = HasFlag(args, "--list-modes");
        double monitorSeconds = args.TryGetValue("--monitor-seconds", out var ms) && double.TryParse(ms, out double parsedMs) ? parsedMs : 2.0;
        int outputIndex = GetInt(args, "--output", -1);
        bool forceGdi = HasFlag(args, "--gdi");
        bool allowGdi = forceGdi || HasFlag(args, "--allow-gdi");
        string? modeText = args.TryGetValue("--mode", out var mt) ? mt : null;

        Console.WriteLine("=== P2PRemote 显示控制实测（临时模式不改永久设置） ===");
        var outputs = DxgiOutputEnumerator.EnumerateAll();
        Console.WriteLine($"DXGI 输出数: {outputs.Count}");
        foreach (var output in outputs)
        {
            Console.WriteLine($"  {output}");
        }
        Console.WriteLine($"DXGI 适配器: {string.Join("; ", DxgiOutputEnumerator.EnumerateAdapters().Select(a => $"[{a.AdapterIndex}] {a.Name}"))}");
        var virtualSummary = VirtualDisplayDetector.GetSummary();
        Console.WriteLine($"显示设备枚举: {string.Join("; ", virtualSummary.DisplayDevices.Select(d => d.ToString()))}");
        Console.WriteLine($"虚拟显示: supported={virtualSummary.Supported} active={(virtualSummary.ActiveOutput is not null)} adapters={virtualSummary.AdapterNames}");
        if (virtualSummary.ActiveOutput is not null)
        {
            Console.WriteLine($"  活动虚拟输出: {virtualSummary.ActiveOutput}");
        }
        Console.WriteLine($"  说明: {virtualSummary.Reason ?? "已有活动虚拟显示输出，可用于无物理显示器画面"}");

        var modes = WindowsDisplayController.GetSupportedModes();
        Console.WriteLine($"支持模式数: {modes.Count}");
        if (listModesOnly)
        {
            foreach (var group in modes.GroupBy(m => (m.Width, m.Height)).OrderByDescending(g => g.Key.Width * g.Key.Height))
            {
                Console.WriteLine($"  {group.Key.Width}x{group.Key.Height}: {string.Join(",", group.Select(m => m.RefreshHz).OrderBy(h => h))} Hz");
            }
            return 0;
        }

        await using var controller = new WindowsDisplayController();
        var initial = await controller.GetStateAsync();
        Console.WriteLine($"初始状态: {initial.Width}x{initial.Height}@{initial.RefreshHz}Hz scale={initial.ScalePercent}% monitorOff={initial.MonitorOff} virtual={initial.VirtualDisplayActive} display={initial.DisplayName}");

        DisplayModeCandidate? target = null;
        if (!string.IsNullOrEmpty(modeText))
        {
            target = ParseModeText(modeText, modes);
            if (target is null)
            {
                Console.WriteLine($"FAIL 不支持指定模式 {modeText}");
                return 1;
            }
        }
        else
        {
            foreach (var preferred in new[] { (1920, 1080, 60), (1600, 900, 60), (1280, 720, 60), (1280, 800, 60) })
            {
                var found = modes.FirstOrDefault(m => m.Width == preferred.Item1 && m.Height == preferred.Item2 && m.RefreshHz == preferred.Item3);
                if (found is not null && !(found.Width == initial.Width && found.Height == initial.Height && found.RefreshHz == initial.RefreshHz))
                {
                    target = found;
                    break;
                }
            }
            target ??= modes.Where(m => !(m.Width == initial.Width && m.Height == initial.Height && m.RefreshHz == initial.RefreshHz))
                .OrderByDescending(m => m.Width * m.Height).FirstOrDefault();
        }

        bool pass = true;
        string? gdiFallbackReason = null;
        IVideoCapture? capture = null;
        bool monitorOffApplied = false;
        try
        {
            if (target is not null)
            {
                Console.WriteLine($"临时应用模式: {target.Width}x{target.Height}@{target.RefreshHz}Hz（CDS_FULLSCREEN，不写注册表）");
                var apply = await controller.SetModeAsync(target.Width, target.Height, target.RefreshHz);
                Console.WriteLine($"  apply ok={apply.Ok} error={apply.Error ?? "无"} -> {apply.State.Width}x{apply.State.Height}@{apply.State.RefreshHz} temporary={apply.State.ModeTemporary}");
                if (!apply.Ok)
                {
                    pass = false;
                }
                else if (apply.State.Width != target.Width || apply.State.Height != target.Height)
                {
                    Console.WriteLine($"  FAIL 应用后分辨率不一致: {apply.State.Width}x{apply.State.Height}");
                    pass = false;
                }
            }
            else
            {
                Console.WriteLine("未找到可切换的临时模式，仅验证当前模式的抓屏/显示器开关/恢复");
            }

            DxgiCaptureOptions captureOptions = new()
            {
                OutputIndex = outputIndex,
                RepeatLastFrameOnTimeout = true,
                AcquireTimeoutMs = 2,
                FrameRate = 60,
            };
            if (forceGdi)
            {
                capture = new GdiDesktopCapture();
                gdiFallbackReason = "强制 --gdi";
            }
            else if (allowGdi)
            {
                capture = DesktopCaptureFactory.Create(out gdiFallbackReason, captureOptions, allowGdiFallback: true);
            }
            else
            {
                capture = new DxgiDesktopCapture(captureOptions);
            }
            Console.WriteLine($"抓屏源: {capture.Name} 格式={capture.Format} fallback={gdiFallbackReason ?? "无"}");
            var before = await MeasureCaptureLumaAsync(capture, 700, CancellationToken.None);
            Console.WriteLine($"关闭显示器前抓屏: frames={before.Frames} lumaMean={before.Mean:F1} min={before.Min} max={before.Max} error={before.Error ?? "无"}");
            if (before.Frames <= 0 || before.Error is not null || before.Max - before.Min <= 2 && before.Mean < 2)
            {
                Console.WriteLine("  FAIL 临时分辨率下抓屏异常/全黑");
                pass = false;
            }

            var off = await controller.SetMonitorOffAsync(true);
            Console.WriteLine($"关闭显示器: ok={off.Ok} error={off.Error ?? "无"} state.monitorOff={off.State.MonitorOff}");
            if (!off.Ok)
            {
                Console.WriteLine("  FAIL SC_MONITORPOWER 关闭显示器失败（不伪称成功）");
                pass = false;
            }
            else
            {
                monitorOffApplied = true;
                int rebuildBefore = capture is DxgiDesktopCapture dxgiBefore ? dxgiBefore.RebuildCount : 0;
                await Task.Delay((int)Math.Max(100, monitorSeconds * 1000));
                var after = await MeasureCaptureLumaAsync(capture, 900, CancellationToken.None);
                int rebuildAfter = capture is DxgiDesktopCapture dxgiAfter ? dxgiAfter.RebuildCount : 0;
                var offState = await controller.GetStateAsync();
                Console.WriteLine($"关闭显示器后状态: mode={offState.Width}x{offState.Height}@{offState.RefreshHz} monitorOff={offState.MonitorOff} captureFormat={capture.Format}");
                Console.WriteLine($"关闭显示器后抓屏（{monitorSeconds:F1}s 后）: frames={after.Frames} lumaMean={after.Mean:F1} min={after.Min} max={after.Max} error={after.Error ?? "无"} dxgi_rebuilds+={rebuildAfter - rebuildBefore}");
                if (after.Frames <= 0 || after.Error is not null || (after.Max - after.Min <= 2 && after.Mean < 2))
                {
                    Console.WriteLine("  FAIL 关闭显示器后抓屏中断/全黑（远控画面未能保持）");
                    pass = false;
                }
                var on = await controller.SetMonitorOffAsync(false);
                Console.WriteLine($"重新点亮显示器: ok={on.Ok} error={on.Error ?? "无"} state.monitorOff={on.State.MonitorOff}");
                if (!on.Ok)
                {
                    pass = false;
                }
                else
                {
                    monitorOffApplied = false;
                }
            }

            var virtualResult = await controller.SetVirtualDisplayAsync(true);
            Console.WriteLine($"虚拟屏检查: ok={virtualResult.Ok} active={virtualResult.State.VirtualDisplayActive} supported={virtualResult.State.VirtualDisplaySupported} error={virtualResult.Error ?? "无"}");
            if (virtualSummary.ActiveOutput is not null)
            {
                Console.WriteLine($"  当前活动虚拟显示输出: {virtualSummary.ActiveOutput}");
            }
        }
        finally
        {
            try
            {
                if (monitorOffApplied)
                {
                    var wake = await controller.SetMonitorOffAsync(false);
                    Console.WriteLine($"清理: 重新点亮显示器 ok={wake.Ok} error={wake.Error ?? "无"}");
                }
                var restore = await controller.RestoreAsync();
                Console.WriteLine($"恢复原始模式: ok={restore.Ok} error={restore.Error ?? "无"} -> {restore.State.Width}x{restore.State.Height}@{restore.State.RefreshHz} temporary={restore.State.ModeTemporary}");
                if (!restore.Ok || restore.State.Width != initial.Width || restore.State.Height != initial.Height)
                {
                    Console.WriteLine($"  FAIL 恢复原始分辨率失败（期望 {initial.Width}x{initial.Height}，实际 {restore.State.Width}x{restore.State.Height}）");
                    pass = false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"清理异常: {ex.Message}");
                pass = false;
            }
            if (capture is not null)
            {
                await capture.DisposeAsync();
            }
        }
        Console.WriteLine(pass ? "DISPLAY_TEST PASS" : "DISPLAY_TEST FAIL");
        return pass ? 0 : 1;
    }

    private static DisplayModeCandidate? ParseModeText(string text, IReadOnlyList<DisplayModeCandidate> modes)
    {
        string modePart = text;
        int? hz = null;
        int at = text.IndexOf('@');
        if (at > 0)
        {
            modePart = text[..at];
            if (int.TryParse(text[(at + 1)..], out int parsedHz))
            {
                hz = parsedHz;
            }
        }
        string[] parts = modePart.Split('x', 'X');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h))
        {
            return null;
        }
        var matches = modes.Where(m => m.Width == w && m.Height == h).ToList();
        if (matches.Count == 0)
        {
            return null;
        }
        int desiredHz = hz ?? 60;
        return matches.OrderBy(m => Math.Abs(m.RefreshHz - desiredHz)).ThenByDescending(m => m.RefreshHz).First();
    }

    private sealed record LumaStats(int Frames, double Mean, int Min, int Max, string? Error);

    private static async Task<LumaStats> MeasureCaptureLumaAsync(IVideoCapture capture, int durationMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int frames = 0;
        byte[]? last = null;
        string? error = null;
        try
        {
            while (sw.ElapsedMilliseconds < durationMs && !ct.IsCancellationRequested)
            {
                var frame = await capture.CaptureAsync(ct);
                if (frame is null)
                {
                    await Task.Delay(1, ct);
                    continue;
                }
                frames++;
                if (capture is DxgiDesktopCapture dxgi)
                {
                    last = dxgi.ReadCurrentBgra();
                }
                else if (capture is GdiDesktopCapture gdi)
                {
                    last = gdi.ReadCurrentBgra();
                }
                await Task.Delay(1, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }
        if (last is null || last.Length < 4)
        {
            return new LumaStats(frames, 0, 0, 0, error);
        }
        int pixels = last.Length / 4;
        int step = Math.Max(1, pixels / 20000);
        int min = 255, max = 0;
        long sum = 0, count = 0;
        for (int i = 0; i < pixels; i += step)
        {
            int b = last[i * 4], g = last[i * 4 + 1], r = last[i * 4 + 2];
            int y = (int)(0.114 * b + 0.587 * g + 0.299 * r);
            if (y < min) min = y;
            if (y > max) max = y;
            sum += y;
            count++;
        }
        return new LumaStats(frames, (double)sum / Math.Max(1, count), min, max, error);
    }

    private static string DescribeBgra(byte[] bgra)
    {
        if (bgra.Length < 4)
        {
            return "空数据";
        }
        int pixels = bgra.Length / 4;
        int step = Math.Max(1, pixels / 20000);
        int min = 255, max = 0;
        long sum = 0, count = 0;
        for (int i = 0; i < pixels; i += step)
        {
            int b = bgra[i * 4], g = bgra[i * 4 + 1], r = bgra[i * 4 + 2];
            int y = (int)(0.114 * b + 0.587 * g + 0.299 * r);
            if (y < min) min = y;
            if (y > max) max = y;
            sum += y;
            count++;
        }
        return $"Y mean={(double)sum / Math.Max(1, count):F1} min={min} max={max} samples={count}";
    }

    private static string DescribeLuma(DecodedVideoFrame frame)
    {
        if (frame.Nv12.Length < frame.Width * frame.Height || frame.Width <= 0 || frame.Height <= 0)
        {
            return "无有效 Y 平面";
        }
        int step = Math.Max(1, frame.Width * frame.Height / 20000);
        int min = 255, max = 0;
        long sum = 0, count = 0;
        int ySize = frame.YStride * frame.Height;
        int yPlaneSize = Math.Min(frame.Nv12.Length, Math.Max(ySize, frame.Width * frame.Height));
        // 按行跨越遍历 Y 平面（跳过行填充）
        for (int y = 0; y < frame.Height; y += Math.Max(1, step / Math.Max(1, frame.Width)))
        {
            int row = y * frame.YStride;
            for (int x = 0; x < frame.Width; x += Math.Max(1, step / Math.Max(1, frame.Height)))
            {
                int index = row + x;
                if (index >= frame.Nv12.Length)
                {
                    break;
                }
                byte v = frame.Nv12[index];
                if (v < min) min = v;
                if (v > max) max = v;
                sum += v;
                count++;
            }
        }
        if (count == 0)
        {
            return "无采样";
        }
        double mean = (double)sum / count;
        string hint = max - min <= 2 ? "（近乎纯色/可能为空白画面）" : "";
        return $"Y mean={mean:F1} min={min} max={max} samples={count}{hint}";
    }

    private static async Task<int> RunLoopbackAsync(Dictionary<string, string?> args)
    {
        double seconds = args.TryGetValue("--seconds", out var sv) && double.TryParse(sv, out double s) ? s : 10.0;
        int targetFrames = GetInt(args, "--frames", 0);
        bool noWindow = HasFlag(args, "--no-window");
        bool repeatLast = !HasFlag(args, "--no-repeat-last");
        bool softwareOnly = HasFlag(args, "--software-only");
        bool softwareEncode = softwareOnly || HasFlag(args, "--software-encode");
        bool softwareDecode = softwareOnly || HasFlag(args, "--software-decode");
        int bitrate = GetInt(args, "--bitrate", 20_000_000);
        int fps = GetInt(args, "--fps", 60);
        int outputIndex = GetInt(args, "--output", -1);

        Console.WriteLine("=== P2PRemote M2c 本机回环（DXGI → GPU NV12 → H.264 MFT → ARQ 信道 1 → H.264 解码 → D3D11 渲染） ===");
        Console.WriteLine($"模式: {(noWindow ? "无窗口解码校验" : "窗口预览")}, 目标秒数={seconds}, 目标帧数={(targetFrames <= 0 ? "不限" : targetFrames)}, 强制软件编码={softwareEncode}, 强制软件解码={softwareDecode}");

        await using var capture = new DxgiDesktopCapture(new DxgiCaptureOptions
        {
            OutputIndex = outputIndex,
            RepeatLastFrameOnTimeout = repeatLast,
            // 超时时间远小于帧间隔，桌面静止时重复上一帧也能在 60fps 节流预算内返回。
            AcquireTimeoutMs = repeatLast ? 2 : 16,
            FrameRate = fps,
        });
        Console.WriteLine($"采集: {capture.Name}");
        Console.WriteLine($"分辨率: {capture.Format}");

        var options = new VideoPipelineOptions
        {
            Width = capture.Format.Width,
            Height = capture.Format.Height,
            FrameRate = fps,
            BitRate = bitrate,
            KeyFrameInterval = Math.Max(1, fps * 2),
            PreferHardwareEncode = !softwareEncode,
            PreferHardwareDecode = !softwareDecode,
        };

        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;
        Console.WriteLine($"ARQ 回环已建立 (session=0x{hostConn.SessionId:X8})，mux 信道 1 传输视频帧");

        using var cts = new CancellationTokenSource();
        var log = new Action<string>(msg => Console.WriteLine("  " + msg));

        // 被控端流水线：采集 → 编码 → 信道 1
        await using var encoder = new MftH264Encoder(options, log, capture.VideoResources);
        Console.WriteLine($"编码器: {encoder.Name} (硬件={encoder.IsHardware}, 回退={encoder.FallbackReason ?? "无"})");
        var host = new RemoteSessionHost(hostConn, capture, encoder, log);
        Task<HostSessionStats> hostTask = Task.Run(() => host.RunAsync(cts.Token));

        Win32Window? window = null;
        IVideoRenderer renderer;
        if (noWindow)
        {
            renderer = new NullVideoRenderer();
        }
        else
        {
            int displayWidth = Math.Min(capture.Format.Width, 1280);
            int displayHeight = Math.Max(2, capture.Format.Height * displayWidth / Math.Max(1, capture.Format.Width));
            window = new Win32Window($"P2PRemote 回环预览 {capture.Format.Width}x{capture.Format.Height}@{fps}", displayWidth, displayHeight);
            renderer = new D3D11VideoRenderer(window.Handle, capture.Format.Width, capture.Format.Height);
        }

        await using var decoder = new MftH264Decoder(options.PreferHardwareDecode, log);
        var videoChannel = new VideoFrameChannel(controllerConn);
        var control = new ControlChannel(controllerConn);
        var sw = Stopwatch.StartNew();

        await control.SendAsync(new ControlMessage { Type = ControlMessageTypes.StartVideo }, cts.Token);

        // 等待被控端 hello
        ControlMessage? hello = null;
        var helloDeadline = Stopwatch.StartNew();
        while (hello is null && !cts.IsCancellationRequested && helloDeadline.Elapsed.TotalSeconds < 15)
        {
            if (!noWindow && window is not null)
            {
                if (!window.ProcessPendingMessages())
                {
                    cts.Cancel();
                    break;
                }
            }
            if (control.TryReceive(out var msg) && msg is not null)
            {
                if (msg.Type == ControlMessageTypes.Hello)
                {
                    hello = msg;
                    break;
                }
            }
            Thread.Sleep(2);
        }
        if (hello is null)
        {
            Console.Error.WriteLine("等待被控端 hello 超时或连接已关闭");
            cts.Cancel();
            try { await hostTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            return 1;
        }
        Console.WriteLine($"被控端 hello: encoder={hello.Encoder}, hardware={hello.Hardware}, fallback={hello.Reason ?? "无"}, {hello.Width}x{hello.Height}@{hello.Fps}");

        int received = 0, decoded = 0, rendered = 0, decodeErrors = 0, keyFrames = 0;
        long receivedBytes = 0;
        double decodeMsTotal = 0, renderMsTotal = 0;
        var lastKeyFrameRequest = Stopwatch.StartNew();
        long lastLogMs = 0;

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"开始回环接收，运行 {seconds:F1}s 后结束（{(noWindow ? "无窗口" : "窗口预览")}）");
        bool loggedLuma = false;
        try
        {
            while (!cts.IsCancellationRequested && !timeoutCts.IsCancellationRequested)
            {
                if (!noWindow && window is not null && !window.ProcessPendingMessages())
                {
                    break;
                }

                bool gotFrame = false;
                // 内层也要检查超时/取消/目标帧数，避免帧积压时长时间出不来。
                while (!cts.IsCancellationRequested && !timeoutCts.IsCancellationRequested &&
                       (targetFrames <= 0 || rendered < targetFrames) &&
                       videoChannel.TryReceive(out var frame) && frame is not null)
                {
                    gotFrame = true;
                    received++;
                    receivedBytes += frame.WireSize;
                    if (frame.IsKeyFrame)
                    {
                        keyFrames++;
                    }

                    long decodeStart = Stopwatch.GetTimestamp();
                    IReadOnlyList<DecodedVideoFrame> decodedFrames;
                    try
                    {
                        decodedFrames = decoder.DecodeAsync(frame, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        decodeErrors++;
                        Console.WriteLine($"  [controller] 解码失败 seq={frame.Sequence}: {ex.Message}");
                        if (lastKeyFrameRequest.ElapsedMilliseconds > 300)
                        {
                            lastKeyFrameRequest.Restart();
                            _ = control.SendAsync(new ControlMessage { Type = ControlMessageTypes.RequestKeyFrame });
                        }
                        continue;
                    }
                    double decodeMs = Stopwatch.GetElapsedTime(decodeStart).TotalMilliseconds;

                    foreach (var df in decodedFrames)
                    {
                        decoded++;
                        decodeMsTotal += decodeMs;
                        if (!loggedLuma)
                        {
                            loggedLuma = true;
                            Console.WriteLine($"  首帧解码输出: {df.Width}x{df.Height} seq={df.Sequence} key={df.IsKeyFrame} NV12={DescribeLuma(df)}");
                        }
                        long renderStart = Stopwatch.GetTimestamp();
                        renderer.Render(df);
                        renderMsTotal += Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
                        df.Dispose();
                        rendered++;
                    }

                    if (targetFrames > 0 && rendered >= targetFrames)
                    {
                        cts.Cancel();
                        break;
                    }
                }

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastLogMs >= 2000)
                {
                    lastLogMs = nowMs;
                    double elapsed = Math.Max(nowMs / 1000.0, 0.001);
                    Console.WriteLine($"  [{elapsed:F1}s] 收帧={received} 解码={decoded} 渲染={rendered} 关键帧={keyFrames} 错误={decodeErrors} 速率={rendered / elapsed:F1}fps {receivedBytes * 8 / elapsed / 1_000_000.0:F2}Mbps 解码均值={(decoded > 0 ? decodeMsTotal / decoded : 0):F2}ms");
                }

                if (!gotFrame)
                {
                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            cts.Cancel();
        }

        // 等待被控端收尾
        HostSessionStats hostStats;
        try
        {
            hostStats = await hostTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("[警告] 被控端任务 10 秒内未退出");
            hostStats = new HostSessionStats();
        }
        catch (OperationCanceledException)
        {
            hostStats = new HostSessionStats();
        }

        double totalSeconds = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var hostTransport = hostConn.Stats;
        var ctrlTransport = controllerConn.Stats;

        Console.WriteLine();
        Console.WriteLine("=== 回环统计 ===");
        Console.WriteLine($"运行时长: {totalSeconds:F2}s");
        Console.WriteLine($"被控端: 采集={hostStats.FramesCaptured} 编码={hostStats.FramesEncoded} 关键帧={hostStats.KeyFrames} 编码字节={hostStats.EncodedBytes} 编码器={hostStats.Encoder} 硬件={hostStats.HardwareEncoder} 回退={hostStats.FallbackReason ?? "无"}");
        Console.WriteLine($"控制端: 收帧={received} 解码={decoded} 渲染={rendered} 关键帧={keyFrames} 解码错误={decodeErrors} 接收字节={receivedBytes}");
        Console.WriteLine($"控制端速率: {rendered / totalSeconds:F1} fps, {receivedBytes * 8 / totalSeconds / 1_000_000.0:F2} Mbps, 解码均值={(decoded > 0 ? decodeMsTotal / decoded : 0):F2} ms, 渲染均值={(rendered > 0 ? renderMsTotal / rendered : 0):F2} ms");
        Console.WriteLine($"解码器: {decoder.Name} 硬件={decoder.IsHardware} 后端={decoder.Backend ?? "未知"} 回退={decoder.FallbackReason ?? "无"}");
        Console.WriteLine($"ARQ(host): sent={hostTransport.PacketsSent} retrans={hostTransport.Retransmits} rtt={hostTransport.RttMs:F1}ms cwnd={hostTransport.Cwnd:F0}");
        Console.WriteLine($"ARQ(ctrl): recv={ctrlTransport.PacketsReceived} msgs={ctrlTransport.MessagesReceived} invalid={ctrlTransport.InvalidPackets}");

        renderer.Dispose();
        window?.Dispose();

        // 解码器可能存在 1~2 帧流水线延迟（尤其硬件解码），允许末尾少量在途帧。
        bool pass = rendered > 0 && rendered == decoded && decodeErrors == 0 && received - decoded <= 4;
        Console.WriteLine(pass ? "回环验证通过。" : "回环验证未通过（请查看上方错误/统计）。");
        Console.WriteLine(noWindow ? "" : "提示：预览窗口显示的是经 UDP 回环传输并解码后的桌面画面。");
        return pass ? 0 : 1;
    }

    // ===== 输入注入测试 / Host Agent =====

    private static async Task<int> RunInputHostAsync(Dictionary<string, string?> args)
    {
        int port = GetInt(args, "--port", 47830);
        double seconds = args.TryGetValue("--seconds", out var sv) && double.TryParse(sv, out double s) ? s : 30.0;
        string bindText = args.TryGetValue("--bind", out var b) && !string.IsNullOrWhiteSpace(b) ? b : "127.0.0.1";
        IPAddress bindAddress = string.Equals(bindText, "localhost", StringComparison.OrdinalIgnoreCase)
            ? IPAddress.Loopback
            : IPAddress.Parse(bindText);
        using var cts = new CancellationTokenSource();
        if (seconds > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        }
        using var injector = new SendInputInjector();
        Console.WriteLine($"INPUT_HOST_READY port={port} bind={bindAddress} injector={injector.Name} available={injector.IsAvailable} reason={injector.UnavailableReason ?? "无"}");
        Console.Out.Flush();

        await using var link = new UdpDatagramLink(new IPEndPoint(bindAddress, port));
        ArqConnection conn;
        try
        {
            conn = await ArqConnection.AcceptAsync(link, null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("INPUT_HOST_TIMEOUT");
            return 1;
        }
        Console.WriteLine($"INPUT_HOST_CONNECTED session=0x{conn.SessionId:X8}");
        Console.Out.Flush();
        await using (conn)
        {
            var host = new InputHostSession(conn, injector, new InputHostOptions(), msg => Console.WriteLine("  " + msg));
            await host.RunAsync(cts.Token);
            InputHostStats stats = host.Stats;
            Console.WriteLine(
                $"INPUT_HOST_STATS received={stats.EventsReceived} injected={stats.EventsInjected} ignored={stats.EventsIgnored} " +
                $"dropped={stats.EventsDropped} malformed={stats.MalformedMessages} errors={stats.InjectErrors} available={stats.InjectorAvailable}");
            bool ok = stats.InjectorAvailable && stats.EventsInjected > 0 && stats.MalformedMessages == 0 && stats.InjectErrors == 0;
            Console.WriteLine($"INPUT_HOST {(ok ? "PASS" : "FAIL")}");
            return ok ? 0 : 1;
        }
    }

    private static async Task<int> RunInputClientAsync(Dictionary<string, string?> args)
    {
        string host = args.TryGetValue("--host", out var h) && !string.IsNullOrWhiteSpace(h) ? h : "127.0.0.1";
        int port = GetInt(args, "--port", 47830);
        string? text = args.TryGetValue("--text", out var t) ? t : null;
        bool mouse = HasFlag(args, "--mouse");
        bool click = HasFlag(args, "--click");
        int waitMs = GetInt(args, "--wait", 800);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0), new IPEndPoint(IPAddress.Parse(host), port));
        await using var conn = await ArqConnection.ConnectAsync(link, null, cts.Token);
        Console.WriteLine($"INPUT_CLIENT_CONNECTED session=0x{conn.SessionId:X8}");

        var controller = new InputController(conn, InputSender.DefaultMoveIntervalMs, msg => Console.WriteLine("  " + msg));
        Task runTask = Task.Run(() => controller.RunAsync(cts.Token));
        controller.SetEnabled(true);
        if (click)
        {
            // 先点击画面中心以聚焦被控端目标窗口/输入区域。
            controller.SendMouseMove(32768, 32768);
            controller.SendMouseButton(MouseButton.Left, true, 32768, 32768);
            controller.SendMouseButton(MouseButton.Left, false, 32768, 32768);
            await Task.Delay(150, cts.Token);
        }
        if (mouse)
        {
            SendMouseScript(controller);
        }
        if (!string.IsNullOrEmpty(text))
        {
            TypeAsciiText(controller, text, msg => Console.WriteLine("  " + msg));
        }
        if (!mouse && string.IsNullOrEmpty(text))
        {
            controller.SendMouseMove(32768, 32768);
            controller.SendMouseButton(MouseButton.Left, true, 32768, 32768);
            controller.SendMouseButton(MouseButton.Left, false, 32768, 32768);
        }

        try
        {
            await Task.Delay(Math.Max(50, waitMs), cts.Token);
            await controller.WaitForIdleAsync(TimeSpan.FromSeconds(3), cts.Token);
            InputSender sender = controller.Sender;
            Console.WriteLine($"INPUT_CLIENT_STATS posted={sender.Posted} sent={sender.Sent} coalesced={sender.Coalesced} dropped={sender.Dropped}");
            controller.ReleaseAll();
            await controller.WaitForIdleAsync(TimeSpan.FromSeconds(2), cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        cts.Cancel();
        try
        {
            await runTask;
        }
        catch
        {
        }
        await controller.DisposeAsync();
        Console.WriteLine("INPUT_CLIENT DONE");
        return 0;
    }

    private static void SendMouseScript(InputController controller)
    {
        // 快速移动序列：验证移动合并限速（控制端合并，被控端仅收到少量最新位置）。
        for (int i = 0; i < 30; i++)
        {
            controller.SendMouseMove(20000 + i * 700, 20000 + i * 600);
        }
        // 点击
        controller.SendMouseButton(MouseButton.Left, true, 40000, 38000);
        controller.SendMouseButton(MouseButton.Left, false, 40000, 38000);
        // 拖拽
        controller.SendMouseButton(MouseButton.Left, true, 30000, 30000);
        for (int i = 1; i <= 10; i++)
        {
            controller.SendMouseMove(30000 + i * 1000, 30000 + i * 500);
        }
        controller.SendMouseButton(MouseButton.Left, false, 40000, 35000);
        // 滚轮
        controller.SendMouseWheel(120, 32768, 32768);
    }

    private static void TypeAsciiText(InputController controller, string text, Action<string>? log)
    {
        ushort shiftScan = (ushort)MapVirtualKeyW(InputKeyMap.VkShift, 0);
        foreach (char ch in text)
        {
            ushort vk;
            bool shift = false;
            if (ch == '\n')
            {
                vk = 0x0D; // VK_RETURN
            }
            else if (ch == '\t')
            {
                vk = 0x09; // VK_TAB
            }
            else
            {
                short mapped = VkKeyScanW(ch);
                if (mapped == -1)
                {
                    log?.Invoke($"[input-client] 跳过无法映射字符 U+{(int)ch:X4}");
                    continue;
                }
                vk = (ushort)(mapped & 0xFF);
                shift = (mapped & 0x100) != 0;
            }
            ushort scanCode = (ushort)MapVirtualKeyW(vk, 0);
            bool extended = InputKeyMap.IsExtendedVirtualKey(vk);
            if (shift)
            {
                controller.SendKey(true, InputKeyMap.VkShift, shiftScan, false);
            }
            controller.SendKey(true, vk, scanCode, extended);
            controller.SendKey(false, vk, scanCode, extended);
            if (shift)
            {
                controller.SendKey(false, InputKeyMap.VkShift, shiftScan, false);
            }
        }
    }

    private static async Task<int> RunAgentAsync(Dictionary<string, string?> args)
    {
        string? deviceId = args.TryGetValue("--device-id", out var id) ? id : null;
        string? deviceSecret = args.TryGetValue("--device-secret", out var secret) ? secret : null;
        int directPort = 0;
        bool directPortSet = args.TryGetValue("--direct-port", out var dpText) && int.TryParse(dpText, out directPort) && directPort > 0;
        string directBindText = args.TryGetValue("--direct-bind", out var db) && !string.IsNullOrWhiteSpace(db) ? db : "127.0.0.1";
        IPAddress directBindAddress = string.Equals(directBindText, "localhost", StringComparison.OrdinalIgnoreCase)
            ? IPAddress.Loopback
            : IPAddress.Parse(directBindText);
        if (!directPortSet && (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(deviceSecret)))
        {
            Console.Error.WriteLine("agent 需要 --device-id/--device-secret，或使用 --direct-port 本地直连测试");
            return 2;
        }

        ServerEndpoints endpoints = ServerEndpoints.Default;
        if (args.TryGetValue("--auth", out var authText))
        {
            if (!TryParseHostPort(authText, out string host, out int port))
            {
                Console.Error.WriteLine($"非法 --auth 地址: {authText}");
                return 2;
            }
            endpoints = CopyEndpoints(endpoints, authHost: host, authPort: port);
        }
        if (args.TryGetValue("--punch", out var punchText))
        {
            if (!TryParseHostPort(punchText, out string host, out int port))
            {
                Console.Error.WriteLine($"非法 --punch 地址: {punchText}");
                return 2;
            }
            endpoints = CopyEndpoints(endpoints, punchHost: host, punchPort: port);
        }
        if (args.TryGetValue("--relay", out var relayText))
        {
            if (!TryParseHostPort(relayText, out string host, out int port))
            {
                Console.Error.WriteLine($"非法 --relay 地址: {relayText}");
                return 2;
            }
            endpoints = CopyEndpoints(endpoints, relayHost: host, relayPort: port);
        }

        bool once = HasFlag(args, "--once");
        bool noInput = HasFlag(args, "--no-input");
        bool noVideo = HasFlag(args, "--no-video");
        if (noVideo && noInput)
        {
            Console.Error.WriteLine("--no-video 与 --no-input 不能同时使用");
            return 2;
        }
        double seconds = args.TryGetValue("--seconds", out var sv) && double.TryParse(sv, out double s) ? s : 0.0;
        int fps = GetInt(args, "--fps", 60);
        int bitrate = GetInt(args, "--bitrate", 20_000_000);
        int outputIndex = GetInt(args, "--output", -1);
        bool softwareOnly = HasFlag(args, "--software-only");
        bool softwareEncode = softwareOnly || HasFlag(args, "--software-encode");

        using var cts = new CancellationTokenSource();
        if (seconds > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        }
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        void Log(string message) => Console.WriteLine($"[agent {DateTime.Now:HH:mm:ss}] {message}");

        using SendInputInjector? injector = noInput ? null : new SendInputInjector();
        if (injector is not null)
        {
            Log($"输入注入: {injector.Name} 可用={injector.IsAvailable} 原因={injector.UnavailableReason ?? "无"}");
        }
        else
        {
            Log("输入注入: 已禁用（--no-input）");
        }

        int sessions = 0;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                ArqConnection conn;
                if (directPortSet)
                {
                    var link = new UdpDatagramLink(new IPEndPoint(directBindAddress, directPort));
                    Log($"等待直连 ARQ（UDP {directBindAddress}:{directPort}）...");
                    conn = await ArqConnection.AcceptAsync(link, null, cts.Token);
                }
                else
                {
                    var negotiator = new ConnectionNegotiator(endpoints, log: Log);
                    Log($"等待连接 device={deviceId} auth={endpoints.AuthHost}:{endpoints.AuthPort} punch={endpoints.PunchHost}:{endpoints.PunchPort} relay={endpoints.RelayHost}:{endpoints.RelayPort}");
                    try
                    {
                        conn = await negotiator.AcceptAsync(deviceId!, deviceSecret!, cts.Token);
                    }
                    catch (TimeoutException) when (!once && !cts.IsCancellationRequested)
                    {
                        Log("等待连接超时，继续等待下一次连接");
                        continue;
                    }
                }
                sessions++;
                Log($"会话 #{sessions} 已建立 session=0x{conn.SessionId:X8}");
                await using (conn)
                {
                    if (noVideo)
                    {
                        var inputHost = new InputHostSession(conn, injector!, new InputHostOptions(), Log);
                        await inputHost.RunAsync(cts.Token);
                        InputHostStats st = inputHost.Stats;
                        Log($"输入统计: 收到={st.EventsReceived} 注入={st.EventsInjected} 忽略={st.EventsIgnored} 非法={st.MalformedMessages} 失败={st.InjectErrors}");
                    }
                    else
                    {
                        await using var capture = new DxgiDesktopCapture(new DxgiCaptureOptions
                        {
                            OutputIndex = outputIndex,
                            RepeatLastFrameOnTimeout = true,
                            AcquireTimeoutMs = 2,
                            FrameRate = fps,
                        });
                        var options = new VideoPipelineOptions
                        {
                            Width = capture.Format.Width,
                            Height = capture.Format.Height,
                            FrameRate = fps,
                            BitRate = bitrate,
                            KeyFrameInterval = Math.Max(1, fps * 2),
                            PreferHardwareEncode = !softwareEncode,
                            PreferHardwareDecode = true,
                        };
                        await using var encoder = new MftH264Encoder(options, Log, capture.VideoResources);
                        Log($"视频: {capture.Name} {capture.Format.Width}x{capture.Format.Height}@{fps} 编码器={encoder.Name} 硬件={encoder.IsHardware} 回退={encoder.FallbackReason ?? "无"}");
                        var host = new RemoteSessionHost(
                            conn,
                            capture,
                            encoder,
                            Log,
                            options: null,
                            inputInjector: injector,
                            inputOptions: injector is null ? null : new InputHostOptions());
                        HostSessionStats stats = await host.RunAsync(cts.Token);
                        Log($"会话结束: 帧={stats.FramesEncoded} fps={stats.Fps:F1} 码率={stats.BitrateMbps:F2}Mbps");
                    }
                }
                if (once)
                {
                    break;
                }
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            Log("已停止");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"错误: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static ServerEndpoints CopyEndpoints(
        ServerEndpoints source,
        string? authHost = null,
        int? authPort = null,
        string? punchHost = null,
        int? punchPort = null,
        string? relayHost = null,
        int? relayPort = null) => new()
    {
        AuthHost = authHost ?? source.AuthHost,
        AuthPort = authPort ?? source.AuthPort,
        PunchHost = punchHost ?? source.PunchHost,
        PunchPort = punchPort ?? source.PunchPort,
        RelayHost = relayHost ?? source.RelayHost,
        RelayPort = relayPort ?? source.RelayPort,
    };

    private static bool TryParseHostPort(string? value, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        int idx = value.LastIndexOf(':');
        if (idx <= 0 || idx == value.Length - 1)
        {
            return false;
        }
        host = value[..idx].Trim();
        return host.Length > 0 && int.TryParse(value[(idx + 1)..], out port) && port is > 0 and <= 65535;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanW(char ch);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);
}
