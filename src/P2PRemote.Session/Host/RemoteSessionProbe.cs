using System.Net.Sockets;
using System.Security.Cryptography;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Input;
using P2PRemote.Session.PortMapping;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

public sealed class RemoteSessionProbeOptions
{
    public required ArqConnection Connection { get; init; }
    public required string LocalDeviceId { get; init; }
    public required IVideoDecoder Decoder { get; init; }
    public required IVideoRenderer Renderer { get; init; }
    public Func<long>? RenderedFrames { get; init; }
    public bool SameAccount { get; init; } = true;
    public bool CheckClipboard { get; init; } = true;
    public bool CheckFiles { get; init; } = true;
    public bool CheckPortMap { get; init; } = true;
    public bool CheckInput { get; init; } = true;
    public bool CheckDisplay { get; init; } = true;
    public int EchoPort { get; init; }
    public string? ExpectedHostClipboardText { get; init; }
    public int HoldSeconds { get; init; } = 2;
    public Action<string>? Log { get; init; }
}

public sealed class RemoteSessionProbeResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public ControllerSessionStats? Video { get; init; }
    public long FramesRendered { get; init; }
    public bool ClipboardSent { get; init; }
    public bool ClipboardReceivedExpected { get; init; }
    public string? ClipboardReceivedText { get; init; }
    public bool FileListOk { get; init; }
    public bool FileRoundTripOk { get; init; }
    public int FileEntries { get; init; }
    public bool PortMappingOk { get; init; }
    public int InputEventsSent { get; init; }
    public bool DisplayStateOk { get; init; }
    public string? DisplaySummary { get; init; }
}

/// <summary>
/// 控制端端到端探针（CLI 联调/自测）：建立视频（信道 1）+ 剪贴板（3）+ 文件（5）+ 端口映射（7）+ 输入（2）+ 显示控制（0）校验。
/// 输入仅发送事件到被控端记录/注入接口，不触碰本机键鼠；端口映射需被控端提供回显目标端口。
/// </summary>
public sealed class RemoteSessionProbe
{
    private readonly RemoteSessionProbeOptions _options;
    private readonly Action<string>? _log;

    public RemoteSessionProbe(RemoteSessionProbeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _log = options.Log;
    }

    public async Task<RemoteSessionProbeResult> RunAsync(CancellationToken ct = default)
    {
        ArqConnection conn = _options.Connection;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Action<string> log = msg => _log?.Invoke(msg);
        bool clipboardSent = false;
        bool clipboardReceivedExpected = false;
        string? clipboardReceivedText = null;
        bool fileListOk = false;
        bool fileRoundTripOk = false;
        int fileEntries = 0;
        bool portMappingOk = false;
        int inputSent = 0;
        bool displayOk = false;
        string? displaySummary = null;
        string? error = null;

        var controller = new RemoteSessionController(conn, _options.Decoder, _options.Renderer, _log);
        Task<ControllerSessionStats> controllerTask = Task.Run(() => controller.RunAsync(cts.Token), CancellationToken.None);
        ClipboardSession? clipboard = null;
        FileTransferClient? fileClient = null;
        PortMappingClient? portClient = null;
        var featureCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var featureTasks = new List<Task>();
        var receivedClipboard = new List<(ClipboardPayload Payload, string Source)>();
        var clipboardSignal = new SemaphoreSlim(0, 16);
        string tempDir = Path.Combine(Path.GetTempPath(), "p2p-probe-" + Guid.NewGuid().ToString("N"));

        try
        {
            clipboard = new ClipboardSession(conn, string.IsNullOrEmpty(_options.LocalDeviceId) ? "guest" : _options.LocalDeviceId,
                new ClipboardSessionOptions
                {
                    Policy = ClipboardHostPolicy.Allow,
                    SameAccount = _options.SameAccount,
                });
            clipboard.ContentReceived += (payload, source) =>
            {
                lock (receivedClipboard)
                {
                    receivedClipboard.Add((payload, source));
                }
                clipboardSignal.Release();
            };
            featureTasks.Add(Task.Run(() => clipboard.RunAsync(featureCts.Token), CancellationToken.None));

            fileClient = new FileTransferClient(conn, _log);
            featureTasks.Add(Task.Run(() => fileClient.RunAsync(featureCts.Token), CancellationToken.None));

            portClient = new PortMappingClient(conn, new PortMappingClientOptions(), _log);
            featureTasks.Add(Task.Run(() => portClient.RunAsync(featureCts.Token), CancellationToken.None));

            Func<long> framesProvider = _options.RenderedFrames ?? (_options.Renderer is NullVideoRenderer nullRendererA ? () => nullRendererA.FramesRendered : () => 0);
            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            while (!cts.IsCancellationRequested && waitSw.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (controller.HostHello is not null && framesProvider() > 0)
                {
                    break;
                }
                if (controllerTask.IsCompleted)
                {
                    break;
                }
                await Task.Delay(50, cts.Token).ConfigureAwait(false);
            }
            if (controller.HostHello is null)
            {
                if (controllerTask.IsFaulted)
                {
                    throw new InvalidOperationException(controllerTask.Exception!.GetBaseException().Message);
                }
                if (controllerTask.IsCompleted)
                {
                    throw new InvalidOperationException("被控端未发送 hello 即结束会话（可能被拒绝连接）");
                }
                throw new TimeoutException("等待被控端 hello 超时（可能被拒绝或未启动视频）");
            }
            log($"[probe] 收到 hello：编码器={controller.HostHello.Encoder} 硬件={controller.HostHello.Hardware} {controller.HostHello.Width}x{controller.HostHello.Height}@{controller.HostHello.Fps}，已渲染帧={framesProvider()}");
            if (framesProvider() <= 0)
            {
                throw new TimeoutException("等待首帧视频超时");
            }

            if (_options.CheckDisplay)
            {
                ControlMessage result = await controller.SendDisplayRequestAsync(DisplayActions.GetState, ct: cts.Token).ConfigureAwait(false);
                displayOk = result.Ok == true && result.Display is not null;
                if (result.Display is not null)
                {
                    displaySummary = $"{result.Display.Width}x{result.Display.Height}@{result.Display.RefreshHz} scale={result.Display.ScalePercent}% monitorOff={result.Display.MonitorOff} virtual={result.Display.VirtualDisplayActive}";
                }
                log($"[probe] 显示控制回执：ok={displayOk} {displaySummary ?? result.ErrorText ?? "无"}");
                if (!displayOk)
                {
                    throw new InvalidOperationException($"显示控制请求失败: {result.ErrorText}");
                }
            }

            if (_options.CheckInput)
            {
                MuxChannel inputChannel = conn.GetChannel(MuxChannelIds.Input);
                InputEvent[] events =
                {
                    new() { Type = InputEventType.MouseMove, X = 1000, Y = 2000 },
                    new() { Type = InputEventType.MouseButton, Button = (byte)MouseButton.Left, Flags = 1, X = 1000, Y = 2000 },
                    new() { Type = InputEventType.MouseButton, Button = (byte)MouseButton.Left, Flags = 0, X = 1000, Y = 2000 },
                    new() { Type = InputEventType.MouseWheel, WheelDelta = -120, X = 1000, Y = 2000 },
                    new() { Type = InputEventType.KeyDown, ScanCode = 0x1E },
                    new() { Type = InputEventType.KeyUp, ScanCode = 0x1E },
                };
                foreach (InputEvent evt in events)
                {
                    await inputChannel.SendAsync(evt.Serialize(), cts.Token).ConfigureAwait(false);
                    inputSent++;
                }
                log($"[probe] 已发送 {inputSent} 个输入事件（信道 2）");
            }

            if (_options.CheckClipboard)
            {
                string text = "P2PRemote E2E clipboard " + Guid.NewGuid().ToString("N");
                ClipboardSendResult send = await clipboard.SendAsync(ClipboardPayload.FromText(text), automatic: false, cts.Token).ConfigureAwait(false);
                clipboardSent = send.Status == ClipboardSendStatus.Sent;
                log($"[probe] 剪贴板发送：status={send.Status} reason={send.Reason ?? "无"}");
                if (!clipboardSent)
                {
                    throw new InvalidOperationException($"剪贴板发送失败: {send.Status} {send.Reason}");
                }
                if (!string.IsNullOrEmpty(_options.ExpectedHostClipboardText))
                {
                    var wait = System.Diagnostics.Stopwatch.StartNew();
                    while (!cts.IsCancellationRequested && wait.Elapsed < TimeSpan.FromSeconds(8))
                    {
                        if (CheckReceived(receivedClipboard, _options.ExpectedHostClipboardText!, out string? got))
                        {
                            clipboardReceivedExpected = true;
                            clipboardReceivedText = got;
                            break;
                        }
                        try
                        {
                            await clipboardSignal.WaitAsync(TimeSpan.FromMilliseconds(200), cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                    log($"[probe] 等待被控端剪贴板：expected={_options.ExpectedHostClipboardText} got={clipboardReceivedText ?? "无"} match={clipboardReceivedExpected}");
                    if (!clipboardReceivedExpected)
                    {
                        throw new TimeoutException("未收到被控端剪贴板内容");
                    }
                }
                else
                {
                    lock (receivedClipboard)
                    {
                        if (receivedClipboard.Count > 0)
                        {
                            ClipboardPayload first = receivedClipboard[0].Payload;
                            clipboardReceivedText = first.Text ?? $"<{first.Kind} {first.Data.Length}B>";
                        }
                    }
                }
            }

            if (_options.CheckFiles)
            {
                FileListResult list = await fileClient.ListAsync(string.Empty, cts.Token).ConfigureAwait(false);
                fileListOk = list.Ok;
                fileEntries = list.Entries.Count;
                log($"[probe] 远端目录：ok={fileListOk} entries={fileEntries} error={list.Error ?? "无"}");
                if (!fileListOk)
                {
                    throw new InvalidOperationException($"远端列目录失败: {list.Error}");
                }
                Directory.CreateDirectory(tempDir);
                string uploadName = $"e2e-{Guid.NewGuid():N}.bin";
                string localUpload = Path.Combine(tempDir, uploadName);
                byte[] payload = RandomNumberGenerator.GetBytes(128 * 1024);
                await File.WriteAllBytesAsync(localUpload, payload, cts.Token).ConfigureAwait(false);
                long uploaded = await fileClient.UploadAsync(localUpload, string.Empty, overwrite: true, progress: null, ct: cts.Token).ConfigureAwait(false);
                string localDownload = Path.Combine(tempDir, "download-" + uploadName);
                long downloaded = await fileClient.DownloadAsync(uploadName, localDownload, overwrite: true, progress: null, ct: cts.Token).ConfigureAwait(false);
                byte[] roundTrip = await File.ReadAllBytesAsync(localDownload, cts.Token).ConfigureAwait(false);
                fileRoundTripOk = uploaded == payload.Length && downloaded == payload.Length && roundTrip.AsSpan().SequenceEqual(payload);
                log($"[probe] 文件上传/下载：uploaded={uploaded} downloaded={downloaded} match={fileRoundTripOk}");
                if (!fileRoundTripOk)
                {
                    throw new InvalidOperationException("文件往返内容不一致");
                }
            }

            if (_options.CheckPortMap)
            {
                if (_options.EchoPort <= 0)
                {
                    throw new ArgumentException("端口映射校验需要 --echo-port（被控端回显目标端口）");
                }
                PortMappingInfo info = await portClient.AddMappingAsync(new PortMappingDefinition
                {
                    LocalHost = PortMappingLimits.DefaultLoopbackHost,
                    LocalPort = 0,
                    TargetHost = PortMappingLimits.DefaultLoopbackHost,
                    TargetPort = _options.EchoPort,
                    Enabled = true,
                    Label = "e2e-echo",
                }, cts.Token).ConfigureAwait(false);
                log($"[probe] 端口映射登记：status={info.Status} bound={info.BoundLocalPort} error={info.Error ?? "无"}");
                if (info.Status != PortMappingStatus.Listening || info.BoundLocalPort <= 0)
                {
                    throw new InvalidOperationException($"端口映射未就绪: {info.ErrorCode} {info.Error}");
                }
                try
                {
                    byte[] probe = System.Text.Encoding.UTF8.GetBytes("p2p-echo-" + Guid.NewGuid().ToString("N"));
                    using var tcp = new TcpClient();
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await tcp.ConnectAsync(System.Net.IPAddress.Loopback, info.BoundLocalPort, connectCts.Token).ConfigureAwait(false);
                    NetworkStream stream = tcp.GetStream();
                    await stream.WriteAsync(probe, connectCts.Token).ConfigureAwait(false);
                    byte[] response = new byte[probe.Length];
                    int total = 0;
                    while (total < response.Length)
                    {
                        int read = await stream.ReadAsync(response.AsMemory(total, response.Length - total), connectCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }
                        total += read;
                    }
                    portMappingOk = total == probe.Length && response.AsSpan().SequenceEqual(probe);
                    log($"[probe] 端口映射隧道回显：{total}/{probe.Length} 字节 match={portMappingOk}");
                    if (!portMappingOk)
                    {
                        throw new InvalidOperationException("端口映射回显内容不一致");
                    }
                }
                finally
                {
                    try
                    {
                        await portClient.RemoveMappingAsync(info.MappingId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }

            if (_options.HoldSeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.HoldSeconds), cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error ??= "探针超时";
        }
        catch (Exception ex)
        {
            error ??= $"{ex.GetType().Name}: {ex.Message}";
            log($"[probe] 校验失败: {error}");
        }
        finally
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
            featureCts.Cancel();
        }

        ControllerSessionStats? stats = null;
        try
        {
            stats = await controllerTask.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            error ??= $"视频会话异常: {ex.Message}";
        }
        foreach (Task task in featureTasks)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (clipboard is not null)
        {
            await clipboard.DisposeAsync().ConfigureAwait(false);
        }
        if (fileClient is not null)
        {
            await fileClient.DisposeAsync().ConfigureAwait(false);
        }
        if (portClient is not null)
        {
            await portClient.DisposeAsync().ConfigureAwait(false);
        }
        featureCts.Dispose();
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
        catch
        {
        }

        Func<long> rendered = _options.RenderedFrames ?? (_options.Renderer is NullVideoRenderer nullRendererB ? () => nullRendererB.FramesRendered : () => 0);
        long frames = rendered();
        bool ok = error is null && stats is not null && stats.FramesRendered > 0 &&
                  (!_options.CheckClipboard || (clipboardSent && (string.IsNullOrEmpty(_options.ExpectedHostClipboardText) || clipboardReceivedExpected))) &&
                  (!_options.CheckFiles || (fileListOk && fileRoundTripOk)) &&
                  (!_options.CheckPortMap || portMappingOk) &&
                  (!_options.CheckInput || inputSent > 0) &&
                  (!_options.CheckDisplay || displayOk);
        return new RemoteSessionProbeResult
        {
            Ok = ok,
            Error = error,
            Video = stats,
            FramesRendered = frames,
            ClipboardSent = clipboardSent,
            ClipboardReceivedExpected = clipboardReceivedExpected,
            ClipboardReceivedText = clipboardReceivedText,
            FileListOk = fileListOk,
            FileRoundTripOk = fileRoundTripOk,
            FileEntries = fileEntries,
            PortMappingOk = portMappingOk,
            InputEventsSent = inputSent,
            DisplayStateOk = displayOk,
            DisplaySummary = displaySummary,
        };
    }

    private static bool CheckReceived(List<(ClipboardPayload Payload, string Source)> received, string expected, out string? actual)
    {
        lock (received)
        {
            foreach (var (payload, _) in received)
            {
                string? text = payload.Text;
                if (text is not null)
                {
                    actual = text;
                    if (text == expected)
                    {
                        return true;
                    }
                }
            }
        }
        actual = null;
        return false;
    }
}
