using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Video;

namespace P2PRemote.Media.Windows.Desktop;

/// <summary>
/// 助手侧桌面媒体服务：输入桌面跟踪（Default↔Winlogon/UAC）、桌面亲和抓屏线程（DXGI→GDI）、
/// 编码器重建、桌面亲和输入线程、剪贴板桥（STA）与显示控制；仅在控制台会话运行，禁止 Session 0。
/// </summary>
public sealed class WindowsDesktopMediaService : IAsyncDisposable
{
    private readonly Action<string>? _log;
    private readonly string _journalPath;
    private readonly uint _helperGeneration;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _videoGate = new();
    private readonly ConcurrentQueue<InputEvent> _inputQueue = new();
    private readonly SemaphoreSlim _inputSignal = new(0, int.MaxValue);
    private readonly ConcurrentQueue<ClipboardPayload> _clipboardApplyQueue = new();
    private readonly ConcurrentQueue<TaskCompletionSource<bool>> _clipboardApplyResults = new();
    private Task? _monitorTask;
    private WindowsDisplayController _display;
    private VideoPipelineOptions _pipeline;
    private InputDesktopHandle _currentDesktop;
    private bool _hasDesktop;
    private DesktopCaptureWorker? _worker;
    private TaskCompletionSource<bool>? _workerReadyTcs;
    private volatile string? _workerFaultReason;
    private volatile bool _videoActive;
    private bool _inputEnabled;
    private bool _clipboardEnabled;
    private volatile bool _sessionActive;
    private bool _forceGdi;
    private int _desktopFailures;
    private long _nextDesktopRetryMs;
    private CancellationTokenSource? _inputCts;
    private Thread? _inputThread;
    private volatile SendInputInjector? _inputInjector;
    private CancellationTokenSource? _clipboardCts;
    private Thread? _clipboardThread;
    private volatile bool _inputAvailable;
    private volatile bool _clipboardAvailable;
    private int _releaseInputFlag;
    private bool _disposed;
    private bool _displayRestoredForShutdown;
    private long _inputInjected;
    private long _inputErrors;
    private long _lastInputErrorLogMs;
    private long _desktopGeneration;

    public WindowsDesktopMediaService(
        VideoPipelineOptions pipeline,
        uint helperGeneration,
        string? displayJournalPath,
        bool inputEnabled,
        bool clipboardEnabled,
        Action<string>? log = null)
    {
        if (Process.GetCurrentProcess().SessionId == 0)
        {
            throw new InvalidOperationException("桌面媒体服务禁止在 Session 0 运行");
        }
        _pipeline = pipeline;
        _helperGeneration = helperGeneration;
        _journalPath = string.IsNullOrWhiteSpace(displayJournalPath) ? DisplayRestoreJournal.DefaultPath : displayJournalPath;
        _inputEnabled = inputEnabled;
        _clipboardEnabled = clipboardEnabled;
        _log = log;
        _display = new WindowsDisplayController(null, _journalPath, log);
    }

    public HostDesktopStateKind StateKind { get; private set; } = HostDesktopStateKind.WaitingForLogin;
    public string? StateReason { get; private set; }
    public string DesktopKind { get; private set; } = "none";
    public string? DesktopName { get; private set; }
    public bool SecureDesktop { get; private set; }
    public string CaptureSource { get; private set; } = "none";
    public VideoFormat Format { get; private set; }
    public string Codec { get; private set; } = "H264";
    public string EncoderName { get; private set; } = "未初始化";
    public bool IsHardware { get; private set; }
    public string? FallbackReason { get; private set; }
    public string? LastError { get; private set; }
    public bool InputAvailable => _inputAvailable;
    public bool ClipboardAvailable => _clipboardAvailable && _clipboardEnabled;
    public uint HelperGeneration => _helperGeneration;
    public long DesktopGeneration => Interlocked.Read(ref _desktopGeneration);
    public long InputInjected => Interlocked.Read(ref _inputInjected);
    public long InputErrors => Interlocked.Read(ref _inputErrors);

    public event Action<WindowsDesktopMediaService>? StatusChanged;
    public event Action<WindowsDesktopMediaService>? MetadataChanged;
    public event Action<WindowsDesktopMediaService, EncodedVideoFrame>? FrameEncoded;
    public event Action<WindowsDesktopMediaService, ClipboardPayload>? ClipboardOffer;

    public void Start()
    {
        _monitorTask = Task.Run(() => MonitorLoopAsync(_cts.Token), CancellationToken.None);
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                await TickDesktopAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[helper] 桌面监控异常: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public void TriggerDesktopRefresh()
    {
        _nextDesktopRetryMs = 0;
    }

    private async Task TickDesktopAsync(CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            long now = Environment.TickCount64;

            // 1) 处理抓屏 worker 运行期失败（DXGI 失败→GDI 回退；两者失败→no_desktop+退避）
            if (_worker is not null && _workerFaultReason is not null)
            {
                string reason = _workerFaultReason ?? "capture_failed";
                string source = _worker.CaptureSource;
                _workerFaultReason = null;
                await StopWorkerLockedAsync().ConfigureAwait(false);
                LastError = reason;
                if (source == HostCapabilities.Dxgi && !_forceGdi && _hasDesktop)
                {
                    _forceGdi = true;
                    _log?.Invoke($"[helper] DXGI 抓屏失败（{reason}），回退 GDI");
                    StartWorkerLocked();
                }
                else
                {
                    _forceGdi = false;
                    _desktopFailures++;
                    int delay = BackoffMs(_desktopFailures);
                    _nextDesktopRetryMs = now + delay;
                    SetState(HostDesktopStateKind.NoDesktop, $"capture_failed: {reason}");
                    NotifyStatus();
                }
                return;
            }

            if (now < _nextDesktopRetryMs)
            {
                return;
            }

            // 2) 跟踪当前输入桌面（Default ↔ Winlogon/UAC）
            if (!InputDesktopTracker.TryOpen(out InputDesktopHandle opened, out int openError))
            {
                if (_hasDesktop || StateKind != HostDesktopStateKind.NoDesktop)
                {
                    await StopWorkerLockedAsync().ConfigureAwait(false);
                    StopInputThread();
                    StopClipboardThread();
                    CloseCurrentDesktopLocked();
                    _hasDesktop = false;
                    _desktopFailures++;
                    int delay = BackoffMs(_desktopFailures);
                    _nextDesktopRetryMs = now + delay;
                    LastError = $"open_input_desktop_failed: Win32={openError}";
                    SetState(HostDesktopStateKind.NoDesktop, LastError);
                    NotifyStatus();
                }
                return;
            }

            bool changed = !_hasDesktop
                || !string.Equals(opened.Name, _currentDesktop.Name, StringComparison.OrdinalIgnoreCase)
                || opened.Kind != _currentDesktop.Kind;
            if (!changed)
            {
                opened.Dispose();
                if (_videoActive && _worker is null)
                {
                    StartWorkerLocked();
                }
                else if (!_videoActive && StateKind != HostDesktopStateKind.Active)
                {
                    SetState(HostDesktopStateKind.Active, null);
                    NotifyStatus();
                }
                else if (StateKind == HostDesktopStateKind.Switching && _worker is not null)
                {
                    // worker 就绪回调会切 active
                }
                return;
            }

            // 3) 输入桌面变化：停止旧 worker/输入/剪贴板线程并释放句柄，重建新世代
            bool hadDesktop = _hasDesktop;
            if (hadDesktop)
            {
                SetState(HostDesktopStateKind.Switching, "desktop_changed");
                NotifyStatus();
            }
            await StopWorkerLockedAsync().ConfigureAwait(false);
            StopInputThread();
            StopClipboardThread();
            CloseCurrentDesktopLocked();
            _currentDesktop = opened;
            _hasDesktop = true;
            Interlocked.Increment(ref _desktopGeneration);
            _desktopFailures = 0;
            _forceGdi = false;
            DesktopKind = InputDesktopTracker.KindToWire(opened.Kind);
            DesktopName = opened.Name;
            SecureDesktop = opened.SecureDesktop;
            LastError = null;
            _log?.Invoke($"[helper] 跟随输入桌面: {opened.Name} kind={DesktopKind} secure={SecureDesktop} gen={_desktopGeneration}");

            if (_sessionActive && _inputEnabled)
            {
                StartInputThreadLocked();
            }
            if (_sessionActive && _clipboardEnabled)
            {
                StartClipboardThreadLocked();
            }
            _inputAvailable = _sessionActive && _inputEnabled && _inputThread is not null;
            _clipboardAvailable = _sessionActive && _clipboardEnabled && _clipboardThread is not null;
            if (_videoActive)
            {
                StartWorkerLocked();
            }
            else
            {
                CaptureSource = "none";
                SetState(HostDesktopStateKind.Active, null);
                NotifyStatus();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private static int BackoffMs(int failures) => failures switch
    {
        <= 1 => 500,
        2 => 1000,
        _ => 2000,
    };

    private void CloseCurrentDesktopLocked()
    {
        if (_currentDesktop.IsValid)
        {
            _currentDesktop.Dispose();
        }
        _currentDesktop = default;
        _hasDesktop = false;
    }

    private void StartWorkerLocked()
    {
        if (_worker is not null || !_hasDesktop || !_videoActive)
        {
            return;
        }
        var worker = new DesktopCaptureWorker(_currentDesktop, _pipeline, _helperGeneration, _forceGdi, _log);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _workerReadyTcs = readyTcs;
        _worker = worker;
        worker.Ready += w =>
        {
            try
            {
                Format = w.Format;
                Codec = w.Codec;
                EncoderName = w.EncoderName;
                IsHardware = w.IsHardware;
                FallbackReason = w.EncoderFallbackReason ?? w.FallbackReason;
                CaptureSource = w.CaptureSource;
                LastError = null;
                _desktopFailures = 0;
                SetState(HostDesktopStateKind.Active, null);
                readyTcs.TrySetResult(true);
                NotifyStatus();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[helper] worker Ready 处理异常: {ex.Message}");
            }
        };
        worker.MetadataChanged += w =>
        {
            try
            {
                Format = w.Format;
                Codec = w.Codec;
                EncoderName = w.EncoderName;
                IsHardware = w.IsHardware;
                FallbackReason = w.EncoderFallbackReason ?? w.FallbackReason;
                CaptureSource = w.CaptureSource;
                Interlocked.Increment(ref _desktopGeneration);
                _log?.Invoke($"[helper] 编码器/分辨率更新: {Format} 编码器={EncoderName} 硬件={IsHardware} desktopGen={Interlocked.Read(ref _desktopGeneration)}");
                StateKind = HostDesktopStateKind.Active;
                StateReason = null;
                NotifyStatus();
                MetadataChanged?.Invoke(this);
            }
            catch
            {
            }
        };
        worker.FrameEncoded += (w, frame) =>
        {
            if (_videoActive)
            {
                try
                {
                    FrameEncoded?.Invoke(this, frame);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[helper] FrameEncoded 订阅者异常: {ex.Message}");
                }
            }
        };
        worker.Faulted += (w, reason) =>
        {
            _workerFaultReason = reason;
        };
        worker.Start();
    }

    private async Task StopWorkerLockedAsync()
    {
        DesktopCaptureWorker? worker = _worker;
        _worker = null;
        _workerReadyTcs?.TrySetCanceled();
        _workerReadyTcs = null;
        if (worker is not null)
        {
            try
            {
                await worker.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>服务下发会话策略：无远控会话/策略关闭时不启动输入/剪贴板线程，不读取本机剪贴板。</summary>
    public async Task ApplySessionPolicyAsync(bool active, bool inputEnabled, bool clipboardEnabled, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            bool inputChanged = _inputEnabled != inputEnabled || _sessionActive != active;
            bool clipboardChanged = _clipboardEnabled != clipboardEnabled || _sessionActive != active;
            _sessionActive = active;
            _inputEnabled = inputEnabled;
            _clipboardEnabled = clipboardEnabled;
            if (active && inputEnabled)
            {
                if (_inputThread is null && _hasDesktop)
                {
                    StartInputThreadLocked();
                }
            }
            else if (_inputThread is not null || _inputInjector is not null)
            {
                StopInputThread();
            }
            if (active && clipboardEnabled)
            {
                if (_clipboardThread is null && _hasDesktop)
                {
                    StartClipboardThreadLocked();
                }
            }
            else if (_clipboardThread is not null)
            {
                StopClipboardThread();
            }
            if (inputChanged || clipboardChanged)
            {
                NotifyStatus();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    // ===== 视频会话（video_start/video_stop）=====

    public async Task<VideoReadyPayload> HandleVideoStartAsync(HelperOptionsPayload options, CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _pipeline = new VideoPipelineOptions
            {
                Width = _pipeline.Width,
                Height = _pipeline.Height,
                FrameRate = Math.Clamp(options.Fps <= 0 ? 60 : options.Fps, 1, 240),
                BitRate = (int)Math.Clamp(options.BitrateBps > 0 ? options.BitrateBps : _pipeline.BitRate, 100_000L, 500_000_000L),
                KeyFrameInterval = Math.Max(1, options.KeyFrameInterval),
                PreferHardwareEncode = options.PreferHardware,
                PreferHardwareDecode = _pipeline.PreferHardwareDecode,
            };
            if (!_hasDesktop)
            {
                throw new InvalidOperationException($"无可用桌面（{StateKind} {StateReason}）");
            }
            _videoActive = true;
            TaskCompletionSource<bool>? ready = _workerReadyTcs;
            if (_worker is null || ready is null || ready.Task.IsCompleted)
            {
                StartWorkerLocked();
                ready = _workerReadyTcs;
            }
            if (ready is null)
            {
                throw new InvalidOperationException("抓屏线程未启动");
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("等待抓屏/编码器就绪超时");
            }
            return BuildVideoReady();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task HandleVideoStopAsync(string? reason)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _videoActive = false;
            await StopWorkerLockedAsync().ConfigureAwait(false);
            if (_hasDesktop)
            {
                CaptureSource = "none";
                SetState(HostDesktopStateKind.Active, null);
                NotifyStatus();
            }
            _log?.Invoke($"[helper] 视频已停止: {reason ?? "无"}");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void RequestKeyFrame()
    {
        _worker?.RequestKeyFrame();
    }

    private VideoReadyPayload BuildVideoReady() => new()
    {
        Generation = _helperGeneration,
        Width = Format.Width,
        Height = Format.Height,
        Fps = Format.FrameRate,
        Codec = Codec,
        Encoder = EncoderName,
        Hardware = IsHardware,
        FallbackReason = FallbackReason,
        CaptureSource = CaptureSource,
        DesktopKind = DesktopKind,
    };

    // ===== 输入线程（SendInput 跟随输入桌面）=====

    public void EnqueueInput(InputEvent ev)
    {
        _inputQueue.Enqueue(ev);
        try
        {
            _inputSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public void ReleaseInput()
    {
        while (_inputQueue.TryDequeue(out _))
        {
        }
        Interlocked.Exchange(ref _releaseInputFlag, 1);
        try
        {
            _inputSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void StartInputThreadLocked()
    {
        if (!_inputEnabled || !_hasDesktop)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _inputCts = cts;
        InputDesktopHandle desktop = _currentDesktop;
        var thread = new Thread(() => InputThreadMain(desktop, cts.Token))
        {
            IsBackground = true,
            Name = $"P2PRemote.Input.{desktop.Name}",
        };
        _inputThread = thread;
        thread.Start();
    }

    private void InputThreadMain(InputDesktopHandle desktop, CancellationToken ct)
    {
        SendInputInjector? injector = null;
        try
        {
            if (!ThreadDesktopNative.SetThreadDesktop(desktop.Handle))
            {
                int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                _log?.Invoke($"[helper] 输入线程 SetThreadDesktop 失败 Win32={err}");
                return;
            }
            injector = new SendInputInjector();
            _inputInjector = injector;
            if (!injector.IsAvailable)
            {
                _log?.Invoke($"[helper] 输入线程注入器不可用: {injector.UnavailableReason ?? "未知"}");
            }
            _inputAvailable = injector.IsAvailable;
            NotifyStatus();
            while (!ct.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref _releaseInputFlag, 0) != 0)
                {
                    injector.ReleasePressed();
                }
                while (_inputQueue.TryDequeue(out InputEvent ev))
                {
                    if (!injector.IsAvailable)
                    {
                        continue;
                    }
                    if (injector.TryInject(ev, out string? error))
                    {
                        Interlocked.Increment(ref _inputInjected);
                    }
                    else
                    {
                        Interlocked.Increment(ref _inputErrors);
                        long now = Environment.TickCount64;
                        if (now - Interlocked.Read(ref _lastInputErrorLogMs) >= 2000)
                        {
                            Interlocked.Exchange(ref _lastInputErrorLogMs, now);
                            _log?.Invoke($"[helper] 输入注入失败（累计 {Interlocked.Read(ref _inputErrors)}）: {error}");
                        }
                    }
                }
                try
                {
                    _inputSignal.Wait(50, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[helper] 输入线程异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                injector?.ReleasePressed();
            }
            catch
            {
            }
            injector?.Dispose();
            _inputInjector = null;
            _inputAvailable = false;
        }
    }

    private void StopInputThread()
    {
        CancellationTokenSource? cts = _inputCts;
        Thread? thread = _inputThread;
        _inputCts = null;
        _inputThread = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }
        Interlocked.Exchange(ref _releaseInputFlag, 1);
        try
        {
            _inputSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        if (thread is not null)
        {
            try
            {
                thread.Join(1000);
            }
            catch
            {
            }
        }
        cts?.Dispose();
        _inputAvailable = false;
        while (_inputQueue.TryDequeue(out _))
        {
        }
    }

    // ===== 剪贴板（STA 线程，仅内存）=====

    private void StartClipboardThreadLocked()
    {
        if (!_clipboardEnabled || !_hasDesktop)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _clipboardCts = cts;
        InputDesktopHandle desktop = _currentDesktop;
        var thread = new Thread(() => ClipboardThreadMain(desktop, cts.Token))
        {
            IsBackground = true,
            Name = $"P2PRemote.Clipboard.{desktop.Name}",
        };
        try
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        catch
        {
        }
        _clipboardThread = thread;
        thread.Start();
    }

    private void ClipboardThreadMain(InputDesktopHandle desktop, CancellationToken ct)
    {
        try
        {
            if (!ThreadDesktopNative.SetThreadDesktop(desktop.Handle))
            {
                _log?.Invoke("[helper] 剪贴板线程 SetThreadDesktop 失败");
                return;
            }
            _clipboardAvailable = true;
            NotifyStatus();
            string lastHash = string.Empty;
            string suppressedHash = string.Empty;
            while (!ct.IsCancellationRequested)
            {
                if (!_sessionActive || !_clipboardEnabled)
                {
                    try
                    {
                        Task.Delay(200, ct).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
                while (_clipboardApplyQueue.TryDequeue(out ClipboardPayload? payload))
                {
                    if (payload is null)
                    {
                        continue;
                    }
                    bool ok = false;
                    try
                    {
                        ok = WindowsClipboardBridge.ApplyToLocalClipboard(payload);
                        if (ok)
                        {
                            suppressedHash = Convert.ToHexString(SHA256.HashData(payload.Data));
                            lastHash = suppressedHash;
                        }
                    }
                    catch
                    {
                        ok = false;
                    }
                    if (_clipboardApplyResults.TryDequeue(out TaskCompletionSource<bool>? tcs))
                    {
                        tcs?.TrySetResult(ok);
                    }
                }
                try
                {
                    ClipboardPayload? payload = WindowsClipboardBridge.TryReadLocalPayload();
                    if (payload is not null && payload.Data.Length > 0)
                    {
                        string hash = Convert.ToHexString(SHA256.HashData(payload.Data));
                        if (!string.Equals(hash, lastHash, StringComparison.Ordinal) && !string.Equals(hash, suppressedHash, StringComparison.Ordinal))
                        {
                            lastHash = hash;
                            try
                            {
                                ClipboardOffer?.Invoke(this, payload);
                            }
                            catch (Exception ex)
                            {
                                _log?.Invoke($"[helper] 剪贴板上报异常: {ex.Message}");
                            }
                        }
                        suppressedHash = string.Empty;
                    }
                }
                catch
                {
                    // 剪贴板被占用/安全桌面隔离/格式不支持：按无内容处理，不伪造、不记录内容。
                }
                try
                {
                    Task.Delay(600, ct).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[helper] 剪贴板线程异常: {ex.GetType().Name}");
        }
        finally
        {
            _clipboardAvailable = false;
        }
    }

    private void StopClipboardThread()
    {
        CancellationTokenSource? cts = _clipboardCts;
        Thread? thread = _clipboardThread;
        _clipboardCts = null;
        _clipboardThread = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }
        if (thread is not null)
        {
            try
            {
                thread.Join(1000);
            }
            catch
            {
            }
        }
        cts?.Dispose();
        _clipboardAvailable = false;
        while (_clipboardApplyQueue.TryDequeue(out _))
        {
        }
        while (_clipboardApplyResults.TryDequeue(out TaskCompletionSource<bool>? tcs))
        {
            tcs?.TrySetResult(false);
        }
    }

    public async Task<bool> ApplyRemoteClipboardAsync(ClipboardPayload payload, CancellationToken ct = default)
    {
        if (!_clipboardEnabled || !_clipboardAvailable)
        {
            return false;
        }
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboardApplyResults.Enqueue(tcs);
        _clipboardApplyQueue.Enqueue(payload);
        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    // ===== 显示控制 =====

    public async Task<DisplayResultPayload> HandleDisplayRequestAsync(DisplayRequestPayload request, CancellationToken ct)
    {
        var result = new DisplayResultPayload
        {
            RequestId = request.RequestId,
            Ok = false,
        };
        try
        {
            DisplayOperationResult op;
            switch (request.Action)
            {
                case DisplayActions.GetState:
                    op = new DisplayOperationResult(true, null, await _display.GetStateAsync(ct).ConfigureAwait(false));
                    break;
                case DisplayActions.SetMode:
                    op = await _display.SetModeAsync(request.Width ?? 0, request.Height ?? 0, request.RefreshHz, ct).ConfigureAwait(false);
                    break;
                case DisplayActions.SetScale:
                    op = await _display.SetScaleAsync(request.ScalePercent ?? 100, ct).ConfigureAwait(false);
                    break;
                case DisplayActions.Restore:
                    op = await _display.RestoreAsync(ct).ConfigureAwait(false);
                    break;
                case DisplayActions.MonitorOff:
                    bool off = request.MonitorOff ?? request.Enabled ?? false;
                    op = await _display.SetMonitorOffAsync(off, ct).ConfigureAwait(false);
                    break;
                case DisplayActions.VirtualDisplay:
                    op = await _display.SetVirtualDisplayAsync(request.Enabled ?? false, ct).ConfigureAwait(false);
                    break;
                case DisplayActions.ListMonitors:
                    var monitors = await _display.ListMonitorsAsync(ct).ConfigureAwait(false);
                    result.Monitors = monitors.ToArray();
                    op = new DisplayOperationResult(true, null, await _display.GetStateAsync(ct).ConfigureAwait(false));
                    break;
                case DisplayActions.SetMonitor:
                    op = await _display.SwitchMonitorAsync(request.MonitorIndex ?? -1, ct).ConfigureAwait(false);
                    break;
                default:
                    op = new DisplayOperationResult(false, $"未知显示控制动作: {request.Action}", await _display.GetStateAsync(ct).ConfigureAwait(false));
                    break;
            }
            result.Ok = op.Ok;
            result.Error = op.Error;
            result.Display = op.State;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Error = ex.Message;
        }
        return result;
    }

    // ===== 状态通知 =====

    private void SetState(HostDesktopStateKind kind, string? reason)
    {
        StateKind = kind;
        StateReason = reason;
        if (kind != HostDesktopStateKind.Active)
        {
            _inputAvailable = false;
        }
    }

    private void NotifyStatus()
    {
        try
        {
            StatusChanged?.Invoke(this);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[helper] 状态回调异常: {ex.Message}");
        }
    }

    public DesktopStatePayload ToDesktopStatePayload()
    {
        return new DesktopStatePayload
        {
            State = StateKind switch
            {
                HostDesktopStateKind.WaitingForLogin => "waiting_for_login",
                HostDesktopStateKind.NoDesktop => "no_desktop",
                HostDesktopStateKind.HelperUnavailable => "helper_unavailable",
                HostDesktopStateKind.Switching => "switching",
                HostDesktopStateKind.Active => "active",
                HostDesktopStateKind.Degraded => "degraded",
                _ => "no_desktop",
            },
            Reason = StateReason,
            DesktopKind = DesktopKind,
            DesktopName = DesktopName,
            SecureDesktop = SecureDesktop,
            CaptureSource = CaptureSource,
            InputAvailable = _inputAvailable && _inputEnabled,
            ClipboardAvailable = _clipboardAvailable && _clipboardEnabled,
            Width = Format.Width,
            Height = Format.Height,
            Fps = Format.FrameRate,
            DesktopGeneration = Interlocked.Read(ref _desktopGeneration),
            Codec = Codec,
            Hardware = IsHardware,
            Encoder = EncoderName,
            FallbackReason = FallbackReason,
        };
    }

    /// <summary>服务 Shutdown 时优先释放输入（抬起按键）、停止剪贴板并恢复显示，再退出进程，避免遗留卡键/关闭的显示器。</summary>
    public async Task PrepareShutdownAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _displayRestoredForShutdown)
            {
                return;
            }
            _videoActive = false;
            StopInputThread();
            StopClipboardThread();
            await StopWorkerLockedAsync().ConfigureAwait(false);
            try
            {
                await _display.RestoreAsync().ConfigureAwait(false);
                await _display.SetMonitorOffAsync(false).ConfigureAwait(false);
                _displayRestoredForShutdown = true;
            }
            catch
            {
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        if (_monitorTask is not null)
        {
            try
            {
                await _monitorTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _videoActive = false;
            await StopWorkerLockedAsync().ConfigureAwait(false);
            StopInputThread();
            StopClipboardThread();
            CloseCurrentDesktopLocked();
            bool restored = _displayRestoredForShutdown;
            bool monitorOn = _displayRestoredForShutdown;
            try
            {
                if (!_displayRestoredForShutdown)
                {
                    DisplayOperationResult restore = await _display.RestoreAsync().ConfigureAwait(false);
                    restored = restore.Ok;
                    DisplayOperationResult monitor = await _display.SetMonitorOffAsync(false).ConfigureAwait(false);
                    monitorOn = monitor.Ok;
                }
                await _display.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            if (restored && monitorOn)
            {
                DisplayRestoreJournal.Delete(_journalPath);
            }
            else
            {
                _log?.Invoke($"[helper] 显示恢复未完全成功（restore={restored} monitorOn={monitorOn}），保留恢复日志 {_journalPath} 供下次重试");
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
        _cts.Dispose();
        _lifecycleGate.Dispose();
    }
}
