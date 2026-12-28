using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 助手侧管道客户端：连接服务管道，校验服务端 PID/令牌(SYSTEM)/会话 0，再发送 helper_hello 并等待 service_hello_ack。
/// </summary>
internal sealed class HelperPipeClient : IAsyncDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverPid);

    private readonly NamedPipeClientStream _stream;
    private HelperPipeConnection? _connection;
    private int _disposed;

    private HelperPipeClient(NamedPipeClientStream stream)
    {
        _stream = stream;
    }

    public HelperPipeConnection Connection => _connection ?? throw new InvalidOperationException("管道尚未完成握手");
    public ServiceHelloAckPayload? ServerAck { get; private set; }
    public int ServerPid { get; private set; }

    public static async Task<HelperPipeClient> ConnectAsync(
        string pipeName,
        int expectedServicePid,
        uint generation,
        int sessionId,
        HelperHelloPayload hello,
        TimeSpan timeout,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        int currentSession = Process.GetCurrentProcess().SessionId;
        if (currentSession == 0)
        {
            throw new InvalidOperationException("助手拒绝在 Session 0 运行");
        }
        if (hello.SessionId != currentSession)
        {
            throw new InvalidOperationException($"助手会话不匹配: 参数={hello.SessionId} 实际={currentSession}");
        }
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(hello.PipeNonce))
        {
            throw new ArgumentException("管道名/nonce 不能为空");
        }

        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await stream.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException($"连接服务管道超时（{pipeName}）");
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        try
        {
            IntPtr handle = stream.SafePipeHandle.DangerousGetHandle();
            if (!GetNamedPipeServerProcessId(handle, out uint serverPid) || serverPid == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new UnauthorizedAccessException($"无法读取管道服务端 PID（Win32 {err}）");
            }
            if (expectedServicePid > 0 && serverPid != (uint)expectedServicePid)
            {
                throw new UnauthorizedAccessException($"管道服务端 PID {serverPid} 与参数 {expectedServicePid} 不一致");
            }
            if (!WindowsSecurity.VerifySystemProcess((int)serverPid, 0, out string? securityError))
            {
                throw new UnauthorizedAccessException("管道服务端校验失败: " + securityError);
            }

            var helloFrame = new HelperPipeFrame
            {
                Type = HelperMessageType.HelperHello,
                Flags = HelperPipeFlags.None,
                Generation = generation,
                RequestId = 0,
                Sequence = 0,
                Payload = HelperPipeProtocol.EncodeJson(hello),
            };
            await HelperPipeProtocol.WriteFrameAsync(stream, helloFrame, null, timeoutCts.Token).ConfigureAwait(false);

            HelperPipeFrame? ackFrame = await HelperPipeProtocol.ReadFrameAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            if (ackFrame is null || ackFrame.Type != HelperMessageType.ServiceHelloAck)
            {
                throw new InvalidDataException($"服务首帧类型非法: {ackFrame?.Type.ToString() ?? "EOF"}");
            }
            ServiceHelloAckPayload? ack = HelperPipeProtocol.DecodeJson<ServiceHelloAckPayload>(ackFrame.Payload);
            if (ack is null || ack.IpcVersion != HelperPipeProtocol.CurrentVersion)
            {
                throw new InvalidDataException($"service_hello_ack 非法/版本不匹配: {ack?.IpcVersion}");
            }
            if (ack.Generation != generation)
            {
                throw new UnauthorizedAccessException($"service_hello_ack 世代不匹配: {ack.Generation} != {generation}");
            }
            var client = new HelperPipeClient(stream)
            {
                ServerAck = ack,
                ServerPid = (int)serverPid,
            };
            var connection = new HelperPipeConnection(stream, generation, log);
            client._connection = connection;
            connection.StartReadLoop();
            log?.Invoke($"[helper] IPC 握手完成：servicePid={serverPid} session={currentSession} generation={generation}");
            return client;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task SendAsync(HelperMessageType type, byte[]? payload = null, ulong requestId = 0,
        HelperPipeFlags flags = HelperPipeFlags.None, CancellationToken ct = default)
        => Connection.SendAsync(type, payload, requestId, flags, ct);

    public Task SendJsonAsync<T>(HelperMessageType type, T payload, ulong requestId = 0,
        HelperPipeFlags flags = HelperPipeFlags.None, CancellationToken ct = default)
        => Connection.SendJsonAsync(type, payload, requestId, flags, ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
        else
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
