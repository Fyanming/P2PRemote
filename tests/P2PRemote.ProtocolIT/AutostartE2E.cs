using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using P2PRemote.Session;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.ProtocolIT;

/// <summary>
/// 开机自启协议联调（本地 ARQ 回环桩）：
/// 新控制端等待桌面→恢复→首帧→SAS→切换、旧控制端无桌面 error 断开、新控制端连旧 Host 兼容（无 sas 能力）。
/// </summary>
internal static class AutostartE2E
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static async Task<int> RunAsync()
    {
        await TestNewControllerWaitResumeSasSwitch().ConfigureAwait(false);
        await TestLegacyControllerErrorOnNoDesktop().ConfigureAwait(false);
        await TestNewControllerOldHostCompat().ConfigureAwait(false);
        Console.WriteLine("AUTOSTART_E2E PASS");
        return 0;
    }

    private static async Task<(ArqConnection host, ArqConnection controller)> CreateLoopbackAsync()
    {
        var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        ArqConnection hostConn = await ArqConnection.ConnectAsync(clientLink).ConfigureAwait(false);
        ArqConnection controllerConn = await acceptTask.ConfigureAwait(false);
        return (hostConn, controllerConn);
    }

    private static async Task<EncodedVideoFrame> MakeSyntheticFrameAsync(VideoPipelineOptions options, uint seq)
    {
        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        RawVideoFrame? raw = await source.CaptureAsync(CancellationToken.None).ConfigureAwait(false);
        if (raw is null)
        {
            throw new InvalidOperationException("合成视频源无帧");
        }
        IReadOnlyList<EncodedVideoFrame> frames = await encoder.EncodeAsync(raw, CancellationToken.None).ConfigureAwait(false);
        EncodedVideoFrame frame = frames[0];
        return new EncodedVideoFrame
        {
            Codec = frame.Codec,
            Flags = frame.Flags,
            Width = frame.Width,
            Height = frame.Height,
            Sequence = seq,
            PtsUs = frame.PtsUs,
            Payload = frame.Payload,
        };
    }

    private static async Task TestNewControllerWaitResumeSasSwitch()
    {
        var (hostConn, controllerConn) = await CreateLoopbackAsync().ConfigureAwait(false);
        await using (hostConn)
        await using (controllerConn)
        {
            var renderer = new CountingRenderer();
            var controller = new RemoteSessionController(controllerConn, new SyntheticVideoDecoder(), renderer, null,
                helloTimeout: Timeout.InfiniteTimeSpan);
            var states = new ConcurrentQueue<DesktopStateWire>();
            controller.DesktopStateReceived += states.Enqueue;
            int hellos = 0;
            controller.HostHelloReceived += _ => Interlocked.Increment(ref hellos);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            Task hostTask = Task.Run(async () =>
            {
                var control = new ControlChannel(hostConn);
                var video = new VideoFrameChannel(hostConn);
                while (true)
                {
                    ControlMessage? msg = await control.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (msg is null)
                    {
                        return;
                    }
                    if (msg.Type == ControlMessageTypes.StartVideo)
                    {
                        break;
                    }
                }
                await control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.DesktopState,
                    DesktopState = HostDesktopState.WaitingForLogin("no_active_console_session").ToWire(),
                    Capabilities = new[] { HostCapabilities.DesktopState, HostCapabilities.Sas },
                }, cts.Token).ConfigureAwait(false);
                await Task.Delay(150, cts.Token).ConfigureAwait(false);
                var active = new HostDesktopState(HostDesktopStateKind.Active, null, "default", "Default", false, "dxgi", 1, true, true);
                await control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.DesktopState,
                    DesktopState = active.ToWire(),
                    Capabilities = new[] { HostCapabilities.DesktopState, HostCapabilities.Sas },
                }, cts.Token).ConfigureAwait(false);
                await control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.Hello,
                    ProtocolVersion = 2,
                    Role = "host",
                    Width = 320,
                    Height = 180,
                    Fps = 30,
                    Codec = "Synthetic",
                    Encoder = "SyntheticCrcEncoder",
                    Hardware = false,
                    DesktopState = active.ToWire(),
                    Capabilities = new[] { HostCapabilities.DesktopState, HostCapabilities.Sas, HostCapabilities.Dxgi },
                }, cts.Token).ConfigureAwait(false);
                await video.SendAsync(await MakeSyntheticFrameAsync(new VideoPipelineOptions { Width = 320, Height = 180, FrameRate = 30, KeyFrameInterval = 15 }, 0).ConfigureAwait(false), cts.Token).ConfigureAwait(false);
                // 等待 SAS 请求并回执
                while (true)
                {
                    ControlMessage? msg = await control.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (msg is null)
                    {
                        return;
                    }
                    if (msg.Type == ControlMessageTypes.InputSas)
                    {
                        await control.SendAsync(new ControlMessage
                        {
                            Type = ControlMessageTypes.InputSasResult,
                            RequestId = msg.RequestId,
                            Ok = true,
                        }, cts.Token).ConfigureAwait(false);
                        break;
                    }
                }
                await control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.DesktopState,
                    DesktopState = new HostDesktopState(HostDesktopStateKind.Switching, "desktop_changed", "none", null, false, "none", 1, false, false, 500).ToWire(),
                    Capabilities = new[] { HostCapabilities.DesktopState, HostCapabilities.Sas },
                }, cts.Token).ConfigureAwait(false);
                await Task.Delay(400, cts.Token).ConfigureAwait(false);
            }, CancellationToken.None);

            Task<ControllerSessionStats> controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
            await WaitUntilAsync(() => states.Any(s => s.State == "waiting_for_login"), TimeSpan.FromSeconds(4), "新控制端未收到 waiting_for_login");
            Check(Volatile.Read(ref hellos) == 0, "等待态不应收到 hello");
            await WaitUntilAsync(() => Volatile.Read(ref hellos) >= 1 && renderer.Frames > 0, TimeSpan.FromSeconds(4), "桌面恢复后未收到 hello/首帧");
            Check(controller.HostCapabilities.Contains("sas"), "应声明 sas 能力");
            ControlMessage sas = await controller.SendSasAsync(cts.Token).ConfigureAwait(false);
            Check(sas.Ok == true, $"SAS 应成功: {sas.ErrorText}");
            await WaitUntilAsync(() => states.Any(s => s.State == "switching"), TimeSpan.FromSeconds(4), "未收到 switching");
            cts.Cancel();
            try
            {
                await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
            Console.WriteLine($"[PASS] autostart-new-controller-wait-resume-sas-switch frames={renderer.Frames} states={states.Count}");
        }
    }

    private static async Task TestLegacyControllerErrorOnNoDesktop()
    {
        var (hostConn, controllerConn) = await CreateLoopbackAsync().ConfigureAwait(false);
        await using (hostConn)
        await using (controllerConn)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Task hostTask = Task.Run(async () =>
            {
                var control = new ControlChannel(hostConn);
                while (true)
                {
                    ControlMessage? msg = await control.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (msg is null)
                    {
                        return;
                    }
                    if (msg.Type == ControlMessageTypes.StartVideo)
                    {
                        break;
                    }
                }
                await control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.Error,
                    Code = "desktop_unavailable",
                    Message = "等待用户登录 / 无可用桌面",
                    Retryable = true,
                }, cts.Token).ConfigureAwait(false);
                await Task.Delay(150, cts.Token).ConfigureAwait(false);
                await hostConn.DisposeAsync().ConfigureAwait(false);
            }, CancellationToken.None);
            var controller = new RemoteSessionController(controllerConn, new SyntheticVideoDecoder(), new NullVideoRenderer(), null,
                helloTimeout: TimeSpan.FromSeconds(4))
            {
                LegacyMode = true,
            };
            string? error = null;
            try
            {
                await controller.RunAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            Check(error is not null && error.Contains("等待用户登录", StringComparison.Ordinal), $"旧控制端应收到明确 error 文本: {error ?? "无"}");
            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
            Console.WriteLine("[PASS] autostart-legacy-controller-error");
        }
    }

    private static async Task TestNewControllerOldHostCompat()
    {
        var (hostConn, controllerConn) = await CreateLoopbackAsync().ConfigureAwait(false);
        await using (hostConn)
        await using (controllerConn)
        {
            var renderer = new CountingRenderer();
            var controller = new RemoteSessionController(controllerConn, new SyntheticVideoDecoder(), renderer, null,
                helloTimeout: TimeSpan.FromSeconds(4));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task hostTask = Task.Run(async () =>
            {
                var control = new ControlChannel(hostConn);
                var video = new VideoFrameChannel(hostConn);
                bool sawClientHello = false;
                while (true)
                {
                    ControlMessage? msg = await control.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (msg is null)
                    {
                        return;
                    }
                    if (msg.Type == ControlMessageTypes.ClientHello)
                    {
                        sawClientHello = true;
                        continue; // 旧 Host 忽略未知类型
                    }
                    if (msg.Type == ControlMessageTypes.StartVideo)
                    {
                        break;
                    }
                }
                Check(sawClientHello, "新控制端应先发 client_hello");
                await control.SendAsync(new ControlMessage
                {
                    Type = ControlMessageTypes.Hello,
                    ProtocolVersion = 1,
                    Role = "host",
                    Width = 320,
                    Height = 180,
                    Fps = 30,
                    Codec = "Synthetic",
                    Encoder = "OldHostEncoder",
                    Hardware = false,
                }, cts.Token).ConfigureAwait(false);
                await video.SendAsync(await MakeSyntheticFrameAsync(new VideoPipelineOptions { Width = 320, Height = 180, FrameRate = 30, KeyFrameInterval = 15 }, 0).ConfigureAwait(false), cts.Token).ConfigureAwait(false);
                await Task.Delay(300, cts.Token).ConfigureAwait(false);
            }, CancellationToken.None);
            Task<ControllerSessionStats> controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
            await WaitUntilAsync(() => renderer.Frames > 0, TimeSpan.FromSeconds(4), "新控制端连旧 Host 未渲染帧");
            Check(!controller.HostCapabilities.Contains("sas"), "旧 Host 无 sas 能力");
            cts.Cancel();
            try
            {
                await controllerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
            Console.WriteLine("[PASS] autostart-new-controller-old-host-compat");
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string error)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
        throw new Exception(error);
    }

    private sealed class CountingRenderer : IVideoRenderer
    {
        private int _frames;
        public int Frames => Volatile.Read(ref _frames);
        public string Name => "CountingRenderer";
        public void Render(DecodedVideoFrame frame) => Interlocked.Increment(ref _frames);
        public void Dispose()
        {
        }
    }
}
