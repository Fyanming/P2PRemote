using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 服务侧助手管道：DACL 仅授予 NT AUTHORITY\SYSTEM 完全控制，限制单实例与拒绝远程客户端；
/// 连接后校验对端 PID/令牌(SYSTEM)/会话号，再完成 helper_hello 握手（ipcVersion/generation/session/nonce）。
/// </summary>
internal sealed class HelperPipeServer : IAsyncDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientPid);

    private readonly string _pipeName;
    private readonly uint _generation;
    private readonly int _expectedSessionId;
    private readonly string _pipeNonce;
    private readonly string _appVersion;
    private readonly string _displayJournalPath;
    private readonly Action<string>? _log;
    private NamedPipeServerStream? _server;
    private HelperPipeConnection? _connection;
    private int _disposed;

    public HelperPipeServer(
        string pipeName,
        uint generation,
        int expectedSessionId,
        string pipeNonce,
        string appVersion,
        string displayJournalPath,
        Action<string>? log = null)
    {
        _pipeName = pipeName;
        _generation = generation;
        _expectedSessionId = expectedSessionId;
        _pipeNonce = pipeNonce;
        _appVersion = appVersion;
        _displayJournalPath = displayJournalPath;
        _log = log;
        CreatePipe();
    }

    public HelperPipeConnection? Connection => _connection;
    public HelperHelloPayload? ClientHello { get; private set; }
    public int HelperPid { get; private set; }

    private void CreatePipe()
    {
        // 仅 SYSTEM 完全控制（S-1-5-18）、单实例、PIPE_REJECT_REMOTE_CLIENTS。
        _server = WindowsNamedPipe.CreateSystemOnly(_pipeName);
    }

    public async Task<HelperPipeConnection> AcceptAsync(int expectedHelperPid, TimeSpan timeout, CancellationToken ct)
    {
        if (_server is null)
        {
            throw new InvalidOperationException("管道尚未创建");
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await _server.WaitForConnectionAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"等待助手连接管道超时（{timeout.TotalSeconds:F1}s）");
        }

        bool connected = _server.IsConnected;
        if (!connected)
        {
            throw new IOException("助手管道未连接");
        }

        // 1) 对端 PID 必须等于服务启动的助手 PID。
        IntPtr handle = _server.SafePipeHandle.DangerousGetHandle();
        if (!GetNamedPipeClientProcessId(handle, out uint clientPid) || clientPid == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new UnauthorizedAccessException($"无法读取管道客户端 PID（Win32 {err}）");
        }
        if (expectedHelperPid > 0 && clientPid != (uint)expectedHelperPid)
        {
            throw new UnauthorizedAccessException($"管道客户端 PID {clientPid} 与预期助手 PID {expectedHelperPid} 不一致");
        }
        // 2) 令牌必须为 SYSTEM 且位于目标控制台会话。
        if (!WindowsSecurity.VerifySystemProcess((int)clientPid, _expectedSessionId, out string? securityError))
        {
            throw new UnauthorizedAccessException("助手管道客户端校验失败: " + securityError);
        }
        HelperPid = (int)clientPid;

        // 3) 首帧必须为 helper_hello，字段与启动参数一致。
        using var helloTcs = CancellationTokenSource.CreateLinkedTokenSource(ct);
        helloTcs.CancelAfter(TimeSpan.FromSeconds(5));
        HelperPipeFrame? helloFrame;
        try
        {
            helloFrame = await HelperPipeProtocol.ReadFrameAsync(_server, helloTcs.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待助手 helper_hello 超时");
        }
        if (helloFrame is null || helloFrame.Type != HelperMessageType.HelperHello)
        {
            throw new InvalidDataException($"助手首帧类型非法: {helloFrame?.Type.ToString() ?? "EOF"}");
        }
        HelperHelloPayload? hello = HelperPipeProtocol.DecodeJson<HelperHelloPayload>(helloFrame.Payload);
        if (hello is null)
        {
            throw new InvalidDataException("helper_hello 载荷解析失败");
        }
        if (hello.IpcVersion != HelperPipeProtocol.CurrentVersion)
        {
            throw new InvalidDataException($"IPC 协议版本不匹配: 助手={hello.IpcVersion} 服务={HelperPipeProtocol.CurrentVersion}");
        }
        if (hello.Generation != _generation)
        {
            throw new UnauthorizedAccessException($"助手世代不匹配: {hello.Generation} != {_generation}");
        }
        if (hello.SessionId != _expectedSessionId)
        {
            throw new UnauthorizedAccessException($"助手会话不匹配: {hello.SessionId} != {_expectedSessionId}");
        }
        if (!string.Equals(hello.PipeNonce, _pipeNonce, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("助手 pipeNonce 不匹配");
        }
        if (!string.Equals(hello.TokenUser, "SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"助手声明令牌身份非法: {hello.TokenUser}");
        }
        if (!string.IsNullOrEmpty(hello.AppVersion) && !string.Equals(hello.AppVersion, _appVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"助手版本不匹配: 助手={hello.AppVersion} 服务={_appVersion}");
        }
        ClientHello = hello;

        // 4) 发送 service_hello_ack（不含任何密钥/密码/票据）。
        var ack = new ServiceHelloAckPayload
        {
            IpcVersion = HelperPipeProtocol.CurrentVersion,
            Generation = _generation,
            Options = new HelperOptionsPayload(),
            DisplayJournalPath = _displayJournalPath,
            InputEnabled = false,
            ClipboardEnabled = false,
        };
        byte[] ackBytes = HelperPipeProtocol.EncodeJson(ack);
        var ackFrame = new HelperPipeFrame
        {
            Type = HelperMessageType.ServiceHelloAck,
            Generation = _generation,
            RequestId = 0,
            Sequence = 0,
            Payload = ackBytes,
        };
        await HelperPipeProtocol.WriteFrameAsync(_server, ackFrame, null, ct).ConfigureAwait(false);

        _connection = new HelperPipeConnection(_server, _generation, _log);
        return _connection;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            _connection = null;
        }
        if (_server is not null)
        {
            try
            {
                if (_server.IsConnected)
                {
                    _server.Disconnect();
                }
                await _server.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            _server = null;
        }
    }
}
