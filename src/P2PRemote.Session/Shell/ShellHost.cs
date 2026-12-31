using System.Diagnostics;
using System.Text;
using P2PRemote.Transport;

namespace P2PRemote.Session.Shell;

/// <summary>
/// 远程命令行被控端（mux 信道 4）：会话内按需启动 shell 子进程（Windows powershell/cmd，
/// 其余平台 /bin/sh），转发 stdin/stdout/stderr/exited；隐藏窗口、Ask/Allow 策略准入、
/// 单包 ≤64 KiB、待发输出累计上限防刷屏、暂停/断连/会话结束时 Kill 进程树。
/// </summary>
public sealed class ShellHost : IAsyncDisposable
{
    private const string DisabledCode = "shell_disabled";
    private const string ApprovalRequiredCode = "approval_required";
    private const string AlreadyOpenCode = "shell_already_open";
    private const string ProtocolCode = "protocol_error";
    private const string SpawnFailedCode = "spawn_failed";
    private const string SessionPausedCode = "session_paused";

    private readonly MuxChannel _channel;
    private readonly ShellHostOptions _options;
    private readonly Action<string>? _log;
    private readonly SessionPauseState? _pause;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();
    private Process? _process;
    private ShellPolicy _policy;
    private int _disposed;
    private int _pendingOutputBytes;
    private bool _suppressExited;

    public ShellHost(ArqConnection connection, ShellHostOptions? options = null, Action<string>? log = null, SessionPauseState? pause = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = connection.GetChannel(MuxChannelIds.Terminal);
        _options = options ?? new ShellHostOptions();
        _policy = _options.Policy;
        _log = log;
        _pause = pause;
        if (_pause is not null)
        {
            _pause.Changed += OnPauseChanged;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _process is not null && !_process.HasExited;
            }
        }
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                byte[]? message;
                try
                {
                    message = await _channel.ReceiveAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
                if (message is null || message.Length == 0)
                {
                    break;
                }
                try
                {
                    await HandleMessageAsync(message, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host][shell] 消息处理异常: {ex.Message}");
                }
            }
        }
        finally
        {
            _suppressExited = true;
            await KillShellAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleMessageAsync(byte[] message, CancellationToken ct)
    {
        if (!ShellWire.TryParse(message, out byte type, out int offset, out int length))
        {
            await SendErrorAsync("shell_protocol_error", "信道 4 消息帧非法，已丢弃", ct).ConfigureAwait(false);
            return;
        }
        if (!ShellWire.IsClientToHost(type))
        {
            // 不回环被控端自身的输出帧；忽略未知类型保持前向兼容。
            return;
        }
        if (_pause?.IsPaused == true && type != ShellWire.MsgKill && type != ShellWire.MsgClose)
        {
            await SendErrorAsync(SessionPausedCode, "会话已暂停，终端不可用", ct).ConfigureAwait(false);
            return;
        }
        ReadOnlySpan<byte> payload = message.AsSpan(offset, length);
        switch (type)
        {
            case ShellWire.MsgOpen:
                await HandleOpenAsync(message[offset..(offset + length)], ct).ConfigureAwait(false);
                break;
            case ShellWire.MsgStdin:
                await HandleStdinAsync(message[offset..(offset + length)], ct).ConfigureAwait(false);
                break;
            case ShellWire.MsgResize:
                HandleResize(payload);
                break;
            case ShellWire.MsgKill:
            case ShellWire.MsgClose:
                await HandleKillAsync(ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleOpenAsync(byte[] payload, CancellationToken ct)
    {
        if (!_options.Enabled || _policy == ShellPolicy.Off)
        {
            await SendOpenedAsync(false, null, DisabledCode, "被控端已禁用远程命令行", ct).ConfigureAwait(false);
            return;
        }
        lock (_gate)
        {
            if (_process is not null && !_process.HasExited)
            {
                _ = SendOpenedAsync(false, null, AlreadyOpenCode, "本会话已存在命令行进程", ct);
                return;
            }
        }
        if (_policy == ShellPolicy.Ask)
        {
            Func<Task<bool>>? approval = _options.Approval;
            bool approved = approval is not null && await approval().ConfigureAwait(false);
            if (!approved)
            {
                await SendOpenedAsync(false, null, ApprovalRequiredCode, "远程命令行需要被控端确认，未获批准", ct).ConfigureAwait(false);
                return;
            }
        }

        ShellWire.TryParseOpen(payload, out _, out _); // 尺寸仅记录用途，行式 shell 不据此调整窗口

        Process? process = StartShell(out string? shellName, out string? spawnError);
        if (process is null)
        {
            await SendOpenedAsync(false, null, SpawnFailedCode, spawnError ?? "启动 shell 进程失败", ct).ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            _process = process;
            _pendingOutputBytes = 0;
            _suppressExited = false;
        }
        _log?.Invoke($"[host][shell] 已启动 {shellName}（PID={process.Id}）");
        await SendOpenedAsync(true, shellName, null, null, ct).ConfigureAwait(false);
        StartOutputPumps(process);
    }

    private Process? StartShell(out string? shellName, out string? spawnError)
    {
        shellName = null;
        spawnError = null;
        string workingDir = _options.WorkingDirectory ?? string.Empty;
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            workingDir = string.IsNullOrWhiteSpace(profile) ? Environment.CurrentDirectory : profile;
        }

        string fileName;
        string arguments;
        string? initLine;
        Encoding outputEncoding = ResolveEncoding();
        if (OperatingSystem.IsWindows())
        {
            string kind = (_options.ShellKind ?? string.Empty).Trim().ToLowerInvariant();
            if (kind == "cmd")
            {
                shellName = "cmd";
                fileName = "cmd.exe";
                arguments = "/Q /K";
                initLine = "chcp 65001 > nul";
            }
            else
            {
                shellName = "powershell";
                fileName = "powershell.exe";
                arguments = "-NoLogo -NoProfile -ExecutionPolicy Bypass -Command -";
                initLine = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8";
            }
        }
        else
        {
            shellName = "sh";
            fileName = "/bin/sh";
            arguments = string.Empty;
            initLine = null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = outputEncoding,
            StandardErrorEncoding = outputEncoding,
        };
        try
        {
            var process = Process.Start(startInfo);
            if (process is null)
            {
                spawnError = $"无法启动 {fileName}";
                return null;
            }
            if (initLine is not null)
            {
                try
                {
                    process.StandardInput.WriteLine(initLine);
                    process.StandardInput.Flush();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host][shell] 写入初始化行失败: {ex.Message}");
                }
            }
            return process;
        }
        catch (Exception ex)
        {
            spawnError = $"启动 {fileName} 失败: {ex.Message}";
            return null;
        }
    }

    private Encoding ResolveEncoding()
    {
        if (!string.IsNullOrWhiteSpace(_options.EncodingName))
        {
            try
            {
                return Encoding.GetEncoding(_options.EncodingName);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host][shell] 编码 {_options.EncodingName} 不可用，回退 UTF-8: {ex.Message}");
            }
        }
        return Encoding.UTF8;
    }

    private void StartOutputPumps(Process process)
    {
        _ = PumpOutputAsync(process, stdout: true);
        _ = PumpOutputAsync(process, stdout: false);
        _ = DrainOutputAsync();
        _ = WatchExitAsync(process);
    }

    private readonly System.Threading.Channels.Channel<OutChunk> _outputQueue =
        System.Threading.Channels.Channel.CreateUnbounded<OutChunk>(new System.Threading.Channels.UnboundedChannelOptions
        {
            SingleReader = true,
        });

    private readonly struct OutChunk
    {
        public OutChunk(byte type, byte[] data, int length)
        {
            Type = type;
            Data = data;
            Length = length;
        }

        public byte Type { get; }
        public byte[] Data { get; }
        public int Length { get; }
    }

    private async Task PumpOutputAsync(Process process, bool stdout)
    {
        try
        {
            StreamReader reader = stdout ? process.StandardOutput : process.StandardError;
            byte type = stdout ? ShellWire.MsgStdout : ShellWire.MsgStderr;
            byte[] buffer = new byte[ShellLimits.MaxChunkBytes];
            while (true)
            {
                int read = await reader.BaseStream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (read <= 0)
                {
                    return;
                }
                byte[] data = new byte[read];
                Buffer.BlockCopy(buffer, 0, data, 0, read);
                int nowPending = Interlocked.Add(ref _pendingOutputBytes, read);
                if (nowPending > ShellLimits.MaxPendingOutputBytes)
                {
                    // 累计待发输出超上限（对端消费不动/刷屏）：丢弃本段并限频回报，避免内存失控。
                    Interlocked.Add(ref _pendingOutputBytes, -read);
                    NotifyOverflow();
                    continue;
                }
                _outputQueue.Writer.TryWrite(new OutChunk(type, data, read));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // 进程退出/管道关闭属正常路径
        }
    }

    private long _lastOverflowNotifyTicks;

    private void NotifyOverflow()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastOverflowNotifyTicks);
        if (now - last < 2000 || Interlocked.CompareExchange(ref _lastOverflowNotifyTicks, now, last) != last)
        {
            return;
        }
        _ = SendErrorAsync("output_overflow", "被控端输出积压超过上限，部分输出已丢弃", CancellationToken.None);
    }

    private async Task DrainOutputAsync()
    {
        try
        {
            while (await _outputQueue.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (_outputQueue.Reader.TryRead(out OutChunk chunk))
                {
                    try
                    {
                        await _channel.SendAsync(ShellWire.BuildFrame(chunk.Type, chunk.Data.AsSpan(0, chunk.Length)), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    finally
                    {
                        Interlocked.Add(ref _pendingOutputBytes, -chunk.Length);
                    }
                }
            }
        }
        catch
        {
        }
    }

    private async Task WatchExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        bool suppress;
        lock (_gate)
        {
            suppress = _suppressExited || !ReferenceEquals(_process, process);
            if (ReferenceEquals(_process, process))
            {
                _process = null;
            }
        }
        _log?.Invoke($"[host][shell] 进程已退出（code={process.ExitCode}）");
        if (!suppress)
        {
            try
            {
                await _channel.SendAsync(ShellWire.BuildExited(process.ExitCode), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task HandleStdinAsync(byte[] payload, CancellationToken ct)
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
        }
        if (process is null || process.HasExited)
        {
            await SendErrorAsync("shell_not_open", "尚未建立命令行会话，请先打开终端", ct).ConfigureAwait(false);
            return;
        }
        if (payload.Length == 0)
        {
            return;
        }
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(payload.ToArray(), ct).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host][shell] stdin 写入失败: {ex.Message}");
        }
    }

    private void HandleResize(ReadOnlySpan<byte> payload)
    {
        // 行式管道 shell 无真实终端窗口；尺寸仅记录，不据此改变子进程行为。
        if (ShellWire.TryParseResize(payload, out int cols, out int rows))
        {
            _log?.Invoke($"[host][shell] resize {cols}x{rows}（记录）");
        }
    }

    private async Task HandleKillAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _suppressExited = true;
        }
        bool killed = await KillShellAsync().ConfigureAwait(false);
        if (!killed)
        {
            await SendErrorAsync("shell_not_open", "尚未建立命令行会话", ct).ConfigureAwait(false);
        }
        lock (_gate)
        {
            _suppressExited = false;
        }
    }

    /// <summary>Kill 进程树；返回是否确实存在并终止了进程。</summary>
    private async Task<bool> KillShellAsync()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }
        ClearOutputQueue();
        if (process is null)
        {
            return false;
        }
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host][shell] 结束进程树失败: {ex.Message}");
        }
        finally
        {
            try
            {
                process.Dispose();
            }
            catch
            {
            }
        }
        return true;
    }

    private void ClearOutputQueue()
    {
        while (_outputQueue.Reader.TryRead(out OutChunk stale))
        {
            Interlocked.Add(ref _pendingOutputBytes, -stale.Length);
        }
    }

    private async Task SendOpenedAsync(bool ok, string? shell, string? errorCode, string? error, CancellationToken ct)
    {
        try
        {
            await _channel.SendAsync(ShellWire.BuildOpened(ok, shell, errorCode, error), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host][shell] 发送 opened 失败: {ex.Message}");
        }
    }

    private async Task SendErrorAsync(string errorCode, string message, CancellationToken ct)
    {
        // error 帧负载为 UTF-8 文本：errorCode 前缀 + 冒号 + 描述，控制端按 "code: text" 拆分。
        try
        {
            await _channel.SendAsync(ShellWire.BuildError($"{errorCode}: {message}"), ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void OnPauseChanged(bool paused)
    {
        if (!paused)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            lock (_gate)
            {
                _suppressExited = true;
            }
            bool killed = await KillShellAsync().ConfigureAwait(false);
            if (killed)
            {
                _log?.Invoke("[host][shell] 会话暂停，命令行进程已终止");
                await SendErrorAsync(SessionPausedCode, "会话已暂停，终端已关闭", CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_pause is not null)
        {
            _pause.Changed -= OnPauseChanged;
        }
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _suppressExited = true;
        }
        await KillShellAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
    }
}
