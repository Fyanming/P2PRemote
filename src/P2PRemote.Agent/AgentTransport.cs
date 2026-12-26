using System.Net;
using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;

namespace P2PRemote.Agent;

/// <summary>传输/会话建立失败的分类，映射到本机 API 错误码（§4.5）。</summary>
public sealed class AgentTransportException : Exception
{
    public AgentTransportException(string code, string message, Exception? inner = null) : base(message, inner)
    {
        Code = code;
    }

    public string Code { get; }
}

public sealed class AccountDeviceEntry
{
    public string DeviceId { get; init; } = string.Empty;
    public string? Name { get; init; }
    public bool IsCurrentDevice { get; init; }
    public string Presence { get; init; } = "unknown";
}

/// <summary>当前账号设备目录（来自 Auth GET /api/device；presence 固定 unknown，服务端无单设备在线查询）。</summary>
public interface IAccountDeviceDirectory
{
    Task<IReadOnlyList<AccountDeviceEntry>> GetDevicesAsync(CancellationToken ct = default);
}

/// <summary>基于 AuthClient 的设备目录实现（使用账号 token；不暴露给 Harness）。</summary>
public sealed class AuthAccountDeviceDirectory : IAccountDeviceDirectory, IAsyncDisposable
{
    private readonly ServerEndpoints _endpoints;
    private readonly string _accountToken;
    private readonly string _currentDeviceId;

    public AuthAccountDeviceDirectory(ServerEndpoints endpoints, string accountToken, string currentDeviceId)
    {
        _endpoints = endpoints;
        _accountToken = accountToken;
        _currentDeviceId = currentDeviceId;
    }

    public async Task<IReadOnlyList<AccountDeviceEntry>> GetDevicesAsync(CancellationToken ct = default)
    {
        await using var auth = new AuthClient(_endpoints);
        IReadOnlyList<DeviceInfo> devices = await auth.GetDevicesAsync(_accountToken, ct).ConfigureAwait(false);
        return devices.Select(d => new AccountDeviceEntry
        {
            DeviceId = d.DeviceId,
            Name = null,
            IsCurrentDevice = string.Equals(d.DeviceId, _currentDeviceId, StringComparison.Ordinal),
            Presence = "unknown",
        }).ToList();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>已建立的信道 4 连接 + Host 主动下发的 agent_hello。</summary>
public sealed class AgentTransportSession : IAsyncDisposable
{
    private readonly Func<Task> _closeAsync;

    public AgentTransportSession(IChannel4Channel channel, AgentHello hello, Func<Task>? closeAsync = null)
    {
        Channel = channel;
        Hello = hello;
        _closeAsync = closeAsync ?? (() => channel.DisposeAsync().AsTask());
    }

    public IChannel4Channel Channel { get; }
    public AgentHello Hello { get; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _closeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }
}

/// <summary>Agent 会话传输抽象（真实实现走 ConnectionNegotiator + PPE1 + 信道 4；测试可注入内存通道）。</summary>
public interface IAgentTransport : IAsyncDisposable
{
    Task<AgentTransportSession> ConnectAsync(string deviceId, CancellationToken ct = default);
}

/// <summary>
/// 真实 Agent 传输：复用 ConnectionNegotiator（Punch → 直连/中继 → PPE1 E2E → ARQ），
/// 取信道 4 并等待 Host 的 agent_hello；强制 E2E 与同账号（MVP 不开放跨账号 Agent）。
/// </summary>
public sealed class NegotiatorAgentTransport : IAgentTransport
{
    private readonly ServerEndpoints _endpoints;
    private readonly string _deviceId;
    private readonly string _deviceSecret;
    private readonly DeviceIdentity _identity;
    private readonly DeviceIdentityRegistrar _registrar;
    private readonly Action<string>? _log;

    public NegotiatorAgentTransport(
        ServerEndpoints endpoints,
        string deviceId,
        string deviceSecret,
        DeviceIdentity identity,
        DeviceIdentityRegistrar registrar,
        Action<string>? log = null)
    {
        _endpoints = endpoints;
        _deviceId = deviceId;
        _deviceSecret = deviceSecret;
        _identity = identity;
        _log = log;
        _registrar = registrar;
    }

    public async Task<AgentTransportSession> ConnectAsync(string deviceId, CancellationToken ct = default)
    {
        // Agent 始终强制 E2E（即使调用方传入本地调试 endpoints 关闭 RequireE2E，也在此强制）
        if (!_endpoints.RequireE2E)
        {
            throw new AgentTransportException("PEER_E2E_UNAVAILABLE", "Agent 操作强制要求端到端认证，但当前配置未启用 E2E");
        }
        // 被控端登记成功前拒绝 Agent 会话（fail-closed；registrar 为必填依赖，避免调用方遗忘登记检查）
        if (!_registrar.Registered)
        {
            throw new AgentTransportException("PEER_AUTH_FAILED", "本机设备身份尚未登记到认证服务（/api/device/identity），拒绝建立 Agent 会话");
        }
        var negotiator = new ConnectionNegotiator(_endpoints, new TransportOptions(), _log, _identity);
        NegotiatedConnection negotiated;
        try
        {
            negotiated = await negotiator.ConnectWithOfferAsync(_deviceId, _deviceSecret, deviceId, null, ct).ConfigureAwait(false);
        }
        catch (ConnectionAuthorizationException ex) when (ex.Failure == ConnectionAuthorizationFailure.PasswordRequired)
        {
            throw new AgentTransportException("CROSS_ACCOUNT_NOT_ALLOWED", "MVP 仅支持同账号设备的 Agent 操作，不开放跨账号", ex);
        }
        catch (PeerE2eUnavailableException ex)
        {
            throw new AgentTransportException("PEER_E2E_UNAVAILABLE", ex.Message, ex);
        }
        catch (PeerAuthenticationException ex)
        {
            throw new AgentTransportException("PEER_AUTH_FAILED", ex.Message, ex);
        }
        catch (PunchException ex) when (ex.Code == "CLIENT_VERSION_TOO_OLD")
        {
            throw new AgentTransportException("CONNECT_FAILED", $"客户端版本过低，请升级: {ex.ServerError}", ex);
        }
        catch (AgentTransportException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AgentTransportException("CONNECT_FAILED", $"连接失败: {ex.Message}", ex);
        }

        ArqConnection connection = negotiated.Connection;
        try
        {
            if (!negotiated.Offer.E2e)
            {
                throw new AgentTransportException("PEER_E2E_UNAVAILABLE", "对端未启用端到端认证（旧客户端）");
            }
            if (!negotiated.Offer.SameOwner)
            {
                throw new AgentTransportException("CROSS_ACCOUNT_NOT_ALLOWED", "目标设备与本机非同一账号，不开放跨账号 Agent 操作");
            }
            var channel = new MuxChannel4(connection.GetChannel(MuxChannelIds.Terminal), connection);
            try
            {
                using var helloTs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                helloTs.CancelAfter(TimeSpan.FromSeconds(10));
                byte[]? raw;
                try
                {
                    raw = await channel.ReceiveRawAsync(helloTs.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new AgentTransportException("CONNECT_FAILED", "等待被控端 agent_hello 超时");
                }
                if (raw is null)
                {
                    throw new AgentTransportException("CONNECT_FAILED", "连接已关闭（未收到 agent_hello）");
                }
                if (Channel4Codec.TryDeserialize(raw, out Channel4Message? firstMessage, out string? error) &&
                    firstMessage is AgentError firstError &&
                    (firstError.Code == Channel4ErrorCodes.CrossAccountNotAllowed || firstError.Code == Channel4ErrorCodes.PeerE2eUnavailable))
                {
                    throw new AgentTransportException(firstError.Code, firstError.Message);
                }
                if (firstMessage is not AgentHello hello)
                {
                    throw new AgentTransportException("CONNECT_FAILED", $"信道 4 握手无效: {error ?? "首帧不是 agent_hello"}");
                }
                if (hello.ProtocolVersion != Channel4Protocol.ProtocolVersion)
                {
                    throw new AgentTransportException("CONNECT_FAILED", $"不支持的信道 4 协议版本: {hello.ProtocolVersion}");
                }
                Func<Task> closeAsync = async () =>
                {
                    try
                    {
                        var control = new ControlChannel(connection);
                        using var byeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                        await control.SendAsync(new ControlMessage { Type = ControlMessageTypes.Bye, ProtocolVersion = ControlChannel.ProtocolVersion }, byeCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                    await connection.DisposeAsync().ConfigureAwait(false);
                };
                return new AgentTransportSession(channel, hello, closeAsync);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
