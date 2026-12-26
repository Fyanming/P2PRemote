using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using P2PRemote.Media.Windows;
using P2PRemote.Session;
using P2PRemote.Session.Input;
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
                case "input-selftest":
                    return InputInjectorSelfTest.Run();
                case "input-host":
                    return await RunInputHostAsync(ParseArgs(args.Skip(1)));
                case "input-client":
                    return await RunInputClientAsync(ParseArgs(args.Skip(1)));
                case "agent":
                    return await RunAgentAsync(ParseArgs(args.Skip(1)));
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

              P2PRemote.Client input-selftest
                  输入注入短测（需在 Windows 交互桌面会话）：创建测试窗口，用真实 SendInput
                  验证键盘输入/Ctrl 组合键/退格、点击/拖拽/滚轮；Session 0 下验证拒绝注入。

              P2PRemote.Client input-host [--port 47830] [--seconds 30]
                  被控端输入注入测试宿主（直连 UDP ARQ，仅信道 2）：等待控制端连接并注入，
                  结束时打印 INPUT_HOST_STATS 计数（需交互桌面会话）。

              P2PRemote.Client input-client [--host 127.0.0.1] [--port 47830] [--text "abc"] [--mouse] [--wait 800]
                  控制端输入测试发起方（直连 UDP ARQ，仅信道 2）：发送文本/点击/拖拽/滚轮事件。

              P2PRemote.Client agent [--device-id ID --device-secret SECRET] [--auth host:port] [--punch host:port] [--relay host:port]
                  被控端 Host Agent 宿主入口（--agent / --service 等价）：
                  等待打洞/中继连接 → DXGI 采集 + MFT 编码 → 信道 1 视频；同时运行信道 2 输入注入
                  （Windows 交互桌面会话可用；Session 0 自动拒绝注入并记录原因）。
                  选项: --fps 60 --bitrate 20000000 --output -1 --software-only --software-encode
                        --no-input（禁用输入注入） --no-video（仅输入注入，用于短测）
                        --direct-port 47830（本地直连测试，不经打洞/中继） --once --seconds 0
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
                    conn = await negotiator.AcceptAsync(deviceId!, deviceSecret!, cts.Token);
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
                        var host = new RemoteSessionHost(conn, capture, encoder, Log, injector, injector is null ? null : new InputHostOptions());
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
