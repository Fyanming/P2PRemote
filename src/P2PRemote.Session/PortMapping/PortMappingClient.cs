using System.Net;
using System.Net.Sockets;
using P2PRemote.Transport;

namespace P2PRemote.Session.PortMapping;

/// <summary>
/// 端口映射控制端（mux 信道 7）：本地 TCP 监听 → E2E 隧道 → 被控端连接目标。
/// 多映射管理（新增/启用/停用/删除/状态），限额 16 映射/会话、16 流/映射、64 流/会话、
/// 16KiB 分片、256KiB 流窗口；默认两端 127.0.0.1，非回环需显式授权+白名单。
/// </summary>
public sealed class PortMappingClient : IAsyncDisposable
{
    private sealed class ClientMapping
    {
        public required string MappingId;
        public required PortMappingDefinition Definition;
        public required long Order;
        public PortMappingStatus Status = PortMappingStatus.Disabled;
        public string? Error;
        public string? ErrorCode;
        public int BoundLocalPort;
        public TcpListener? Listener;
        public CancellationTokenSource? AcceptCts;
        public readonly Dictionary<int, TunnelStream> Streams = new();
        public long TotalStreams;
        public long BytesUp;
        public long BytesDown;
        public bool Registered;
    }

    private readonly MuxChannel _channel;
    private readonly PortMappingClientOptions _options;
    private readonly Action<string>? _log;
    private readonly SessionPauseState? _pause;
    private readonly Dictionary<string, ClientMapping> _mappings = new(StringComparer.Ordinal);
    private readonly Dictionary<int, TunnelStream> _streams = new();
    private readonly Dictionary<string, TaskCompletionSource<PortMappingControl>> _pendingMapRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<int, TaskCompletionSource<PortMappingControl>> _pendingStreamOpens = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextOrder;
    private int _nextStreamId;
    private int _disposed;

    public PortMappingClient(ArqConnection connection, PortMappingClientOptions? options = null, Action<string>? log = null, SessionPauseState? pause = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = connection.GetChannel(MuxChannelIds.PortMapping);
        _options = options ?? new PortMappingClientOptions();
        _log = log;
        _pause = pause;
        if (_pause is not null)
        {
            _pause.Changed += OnPauseChanged;
        }
    }

    private void OnPauseChanged(bool paused)
    {
        if (paused)
        {
            _ = CloseAllStreamsForPauseAsync();
        }
    }

    private async Task CloseAllStreamsForPauseAsync()
    {
        List<TunnelStream> streams;
        lock (_gate)
        {
            streams = _streams.Values.ToList();
            foreach (var open in _pendingStreamOpens.Values)
            {
                open.TrySetResult(new PortMappingControl { Ok = false, ErrorCode = "session_paused", Error = "会话已暂停" });
            }
            _pendingStreamOpens.Clear();
        }
        foreach (TunnelStream stream in streams)
        {
            try
            {
                await stream.CloseLocalAsync(sendClose: true, "session_paused").ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private ValueTask WaitPausedAsync(CancellationToken ct) =>
        _pause?.WaitWhilePausedAsync(ct) ?? ValueTask.CompletedTask;

    public event Action? Changed;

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
                if (message is null)
                {
                    break;
                }
                if (message.Length == 0)
                {
                    continue;
                }
                try
                {
                    if (message[0] == PortMappingWire.FrameData)
                    {
                        if (PortMappingWire.TryParseData(message, out int streamId, out int offset, out int length))
                        {
                            TunnelStream? stream;
                            lock (_gate)
                            {
                                _streams.TryGetValue(streamId, out stream);
                            }
                            if (stream is not null)
                            {
                                await stream.HandleIncomingDataAsync(message, offset, length, token).ConfigureAwait(false);
                            }
                        }
                    }
                    else if (message[0] == PortMappingWire.FrameControl &&
                             PortMappingWire.TryParseControl(message, out var control) && control is not null)
                    {
                        await HandleControlAsync(control, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
            }
        }
        finally
        {
            FailPending();
            await CloseAllAsync().ConfigureAwait(false);
        }
    }

    public IReadOnlyList<PortMappingInfo> GetMappings()
    {
        lock (_gate)
        {
            return _mappings.Values
                .OrderBy(m => m.Order)
                .Select(ToInfoLocked)
                .ToList();
        }
    }

    private static PortMappingInfo ToInfoLocked(ClientMapping m) => new()
    {
        MappingId = m.MappingId,
        Definition = m.Definition,
        Status = m.Status,
        BoundLocalPort = m.BoundLocalPort,
        Error = m.Error,
        ErrorCode = m.ErrorCode,
        ActiveStreams = m.Streams.Count,
        TotalStreams = m.TotalStreams,
        BytesUp = m.BytesUp,
        BytesDown = m.BytesDown,
    };

    public async Task<PortMappingInfo> AddMappingAsync(PortMappingDefinition definition, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        string localHost = PortMappingAddresses.NormalizeHost(definition.LocalHost);
        string targetHost = PortMappingAddresses.NormalizeHost(definition.TargetHost);
        if (!PortMappingAddresses.IsValidListenPort(definition.LocalPort))
        {
            throw new PortMappingException("invalid_local_port", "本地监听端口非法");
        }
        if (!PortMappingAddresses.IsValidTargetPort(definition.TargetPort))
        {
            throw new PortMappingException("invalid_target_port", "目标端口非法");
        }
        if (!PortMappingAddresses.IsLoopbackHost(localHost))
        {
            if (!definition.ExplicitNonLoopbackAuthorization)
            {
                throw new PortMappingException("non_loopback_not_authorized", "非回环监听需显式授权");
            }
            if (!_options.AllowNonLoopbackListen)
            {
                throw new PortMappingException("non_loopback_disabled", "本端未允许非回环监听");
            }
            if (!PortMappingAddresses.WhitelistContains(_options.AllowedListenHosts, localHost))
            {
                throw new PortMappingException("listen_not_whitelisted", "监听地址不在白名单中");
            }
        }
        if (!PortMappingAddresses.IsLoopbackHost(targetHost) && !definition.ExplicitNonLoopbackAuthorization)
        {
            throw new PortMappingException("non_loopback_not_authorized", "非回环目标需显式授权");
        }

        var normalizedDefinition = new PortMappingDefinition
        {
            LocalHost = localHost,
            LocalPort = definition.LocalPort,
            TargetHost = targetHost,
            TargetPort = definition.TargetPort,
            Enabled = definition.Enabled,
            ExplicitNonLoopbackAuthorization = definition.ExplicitNonLoopbackAuthorization,
            Label = definition.Label,
        };

        lock (_gate)
        {
            if (_mappings.Count >= PortMappingLimits.MaxMappingsPerSession)
            {
                throw new PortMappingException("mapping_limit", $"映射数量超过上限 {PortMappingLimits.MaxMappingsPerSession}");
            }
        }

        string mappingId = Guid.NewGuid().ToString("N");
        PortMappingControl result = await RegisterMappingAsync(mappingId, normalizedDefinition, ct).ConfigureAwait(false);
        var mapping = new ClientMapping
        {
            MappingId = mappingId,
            Definition = normalizedDefinition,
            Order = Interlocked.Increment(ref _nextOrder),
        };
        if (result.Ok != true)
        {
            mapping.Status = PortMappingStatus.Error;
            mapping.Error = result.Error ?? "被控端拒绝映射";
            mapping.ErrorCode = result.ErrorCode ?? "rejected";
            lock (_gate)
            {
                _mappings[mappingId] = mapping;
            }
            RaiseChanged();
            return GetSnapshot(mappingId)!;
        }

        mapping.Registered = true;
        lock (_gate)
        {
            _mappings[mappingId] = mapping;
        }
        if (normalizedDefinition.Enabled)
        {
            StartListener(mapping);
        }
        else
        {
            mapping.Status = PortMappingStatus.Disabled;
        }
        RaiseChanged();
        return GetSnapshot(mappingId)!;
    }

    public async Task<PortMappingInfo?> SetEnabledAsync(string mappingId, bool enabled, CancellationToken ct = default)
    {
        ClientMapping? mapping;
        lock (_gate)
        {
            _mappings.TryGetValue(mappingId, out mapping);
        }
        if (mapping is null)
        {
            return null;
        }
        if (enabled)
        {
            PortMappingControl result = await RegisterMappingAsync(mappingId, mapping.Definition with { Enabled = true }, ct).ConfigureAwait(false);
            if (result.Ok != true)
            {
                lock (_gate)
                {
                    mapping.Status = PortMappingStatus.Error;
                    mapping.Error = result.Error ?? "被控端拒绝映射";
                    mapping.ErrorCode = result.ErrorCode ?? "rejected";
                }
                RaiseChanged();
                return GetSnapshot(mappingId);
            }
            mapping.Registered = true;
            StartListener(mapping);
        }
        else
        {
            StopListener(mapping);
            await CloseStreamsOfMappingAsync(mappingId, "mapping_disabled").ConfigureAwait(false);
            lock (_gate)
            {
                mapping.Status = PortMappingStatus.Disabled;
                mapping.Error = null;
                mapping.ErrorCode = null;
            }
            try
            {
                await SendControlAsync(new PortMappingControl
                {
                    Type = PortMappingControlTypes.MapUpdate,
                    MappingId = mappingId,
                    Enabled = false,
                }, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        RaiseChanged();
        return GetSnapshot(mappingId);
    }

    public async Task<bool> RemoveMappingAsync(string mappingId, CancellationToken ct = default)
    {
        ClientMapping? mapping;
        lock (_gate)
        {
            if (!_mappings.Remove(mappingId, out mapping))
            {
                return false;
            }
        }
        StopListener(mapping);
        await CloseStreamsOfMappingAsync(mappingId, "mapping_removed").ConfigureAwait(false);
        try
        {
            await SendControlAsync(new PortMappingControl
            {
                Type = PortMappingControlTypes.MapUnregister,
                MappingId = mappingId,
            }, ct).ConfigureAwait(false);
        }
        catch
        {
        }
        RaiseChanged();
        return true;
    }

    private async Task<PortMappingControl> RegisterMappingAsync(string mappingId, PortMappingDefinition definition, CancellationToken ct)
    {
        string requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<PortMappingControl>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pendingMapRequests[requestId] = tcs;
        }
        try
        {
            await SendControlAsync(new PortMappingControl
            {
                Type = PortMappingControlTypes.MapRegister,
                RequestId = requestId,
                MappingId = mappingId,
                TargetHost = definition.TargetHost,
                TargetPort = definition.TargetPort,
                Enabled = definition.Enabled,
                NonLoopbackAuthorized = definition.ExplicitNonLoopbackAuthorization,
            }, ct).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new PortMappingControl { Ok = false, ErrorCode = "timeout", Error = "等待被控端响应超时" };
        }
        finally
        {
            lock (_gate)
            {
                _pendingMapRequests.Remove(requestId);
            }
        }
    }

    private void StartListener(ClientMapping mapping)
    {
        if (mapping.Listener is not null)
        {
            mapping.Status = PortMappingStatus.Listening;
            return;
        }
        try
        {
            IPAddress address = PortMappingAddresses.ResolveListenAddress(mapping.Definition.LocalHost);
            var listener = new TcpListener(address, mapping.Definition.LocalPort);
            listener.Start(64);
            mapping.Listener = listener;
            mapping.BoundLocalPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            mapping.AcceptCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            mapping.Status = PortMappingStatus.Listening;
            mapping.Error = null;
            mapping.ErrorCode = null;
            CancellationToken token = mapping.AcceptCts.Token;
            _ = Task.Run(() => AcceptLoopAsync(mapping, listener, token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            mapping.Listener = null;
            mapping.AcceptCts = null;
            mapping.Status = PortMappingStatus.Error;
            mapping.Error = ex.Message;
            mapping.ErrorCode = "listen_failed";
            _log?.Invoke($"[portmap] 监听 {mapping.Definition.LocalHost}:{mapping.Definition.LocalPort} 失败: {ex.Message}");
        }
    }

    private static void StopListener(ClientMapping mapping)
    {
        try
        {
            mapping.AcceptCts?.Cancel();
        }
        catch
        {
        }
        try
        {
            mapping.Listener?.Stop();
        }
        catch
        {
        }
        mapping.Listener = null;
        mapping.AcceptCts?.Dispose();
        mapping.AcceptCts = null;
        mapping.BoundLocalPort = 0;
    }

    private async Task AcceptLoopAsync(ClientMapping mapping, TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }
            HandleAccepted(mapping, client);
        }
    }

    private void HandleAccepted(ClientMapping mapping, TcpClient client)
    {
        int streamId;
        TunnelStream stream;
        var openTcs = new TaskCompletionSource<PortMappingControl>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            bool stillActive = _mappings.TryGetValue(mapping.MappingId, out ClientMapping? current) &&
                               ReferenceEquals(current, mapping) &&
                               mapping.Listener is not null &&
                               mapping.Status == PortMappingStatus.Listening;
            if (_pause?.IsPaused == true || !stillActive ||
                mapping.Streams.Count >= PortMappingLimits.MaxStreamsPerMapping ||
                _streams.Count >= PortMappingLimits.MaxStreamsPerSession)
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                }
                _log?.Invoke($"[portmap] 映射 {mapping.MappingId} 会话暂停或流数量超限，拒绝新连接");
                return;
            }
            streamId = Interlocked.Increment(ref _nextStreamId);
            try
            {
                client.NoDelay = true;
            }
            catch
            {
            }
            stream = new TunnelStream(
                streamId,
                mapping.MappingId,
                client,
                SendDataFrameAsync,
                SendControlAsync,
                OnStreamClosedAsync,
                onBytesSent: bytes => AddBytes(mapping, up: true, bytes),
                onBytesReceived: bytes => AddBytes(mapping, up: false, bytes),
                _disposeCts.Token);
            mapping.Streams[streamId] = stream;
            mapping.TotalStreams++;
            _streams[streamId] = stream;
            _pendingStreamOpens[streamId] = openTcs;
        }
        RaiseChanged();
        _ = Task.Run(() => OpenAndRunStreamAsync(mapping, stream, streamId, openTcs), CancellationToken.None);
    }

    private async Task OpenAndRunStreamAsync(ClientMapping mapping, TunnelStream stream, int streamId, TaskCompletionSource<PortMappingControl> openTcs)
    {
        try
        {
            await SendControlAsync(new PortMappingControl
            {
                Type = PortMappingControlTypes.StreamOpen,
                MappingId = mapping.MappingId,
                StreamId = streamId,
            }, stream.CancellationToken).ConfigureAwait(false);
            PortMappingControl result = await openTcs.Task
                .WaitAsync(TimeSpan.FromMilliseconds(PortMappingLimits.OpenResultTimeoutMs), stream.CancellationToken)
                .ConfigureAwait(false);
            if (result.Ok != true)
            {
                _log?.Invoke($"[portmap] stream {streamId} 打开失败: {result.ErrorCode} {result.Error}");
                await stream.CloseLocalAsync(sendClose: false, "open_failed").ConfigureAwait(false);
                return;
            }
            await stream.ReadLocalLoopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await stream.CloseLocalAsync(sendClose: false, "cancelled").ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log?.Invoke($"[portmap] stream {streamId} 等待打开结果超时");
            await stream.CloseLocalAsync(sendClose: false, "open_timeout").ConfigureAwait(false);
        }
        catch (ConnectionClosedException)
        {
            await stream.CloseLocalAsync(sendClose: false, "connection").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[portmap] stream {streamId} 异常: {ex.Message}");
            await stream.CloseLocalAsync(sendClose: true, "error").ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _pendingStreamOpens.Remove(streamId);
            }
        }
    }

    private async Task HandleControlAsync(PortMappingControl control, CancellationToken ct)
    {
        switch (control.Type)
        {
            case PortMappingControlTypes.MapResult:
                if (!string.IsNullOrEmpty(control.RequestId))
                {
                    TaskCompletionSource<PortMappingControl>? mapTcs;
                    lock (_gate)
                    {
                        _pendingMapRequests.TryGetValue(control.RequestId, out mapTcs);
                    }
                    mapTcs?.TrySetResult(control);
                }
                break;
            case PortMappingControlTypes.StreamOpenResult:
                if (control.StreamId is int openStreamId)
                {
                    TaskCompletionSource<PortMappingControl>? openTcs;
                    lock (_gate)
                    {
                        _pendingStreamOpens.TryGetValue(openStreamId, out openTcs);
                    }
                    openTcs?.TrySetResult(control);
                }
                break;
            case PortMappingControlTypes.StreamWindow:
                if (control.StreamId is int windowStreamId)
                {
                    TunnelStream? stream;
                    lock (_gate)
                    {
                        _streams.TryGetValue(windowStreamId, out stream);
                    }
                    stream?.OnRemoteWindow(control.Credit ?? 0);
                }
                break;
            case PortMappingControlTypes.StreamClose:
                if (control.StreamId is int closeStreamId)
                {
                    TunnelStream? stream;
                    lock (_gate)
                    {
                        _streams.TryGetValue(closeStreamId, out stream);
                    }
                    if (stream is not null)
                    {
                        await stream.HandleRemoteCloseAsync(control.Reason).ConfigureAwait(false);
                    }
                }
                break;
        }
    }

    private void AddBytes(ClientMapping mapping, bool up, int bytes = 0)
    {
        lock (_gate)
        {
            if (up)
            {
                mapping.BytesUp += bytes;
            }
            else
            {
                mapping.BytesDown += bytes;
            }
        }
    }

    private async ValueTask OnStreamClosedAsync(TunnelStream stream)
    {
        lock (_gate)
        {
            if (_streams.TryGetValue(stream.StreamId, out TunnelStream? current) && ReferenceEquals(current, stream))
            {
                _streams.Remove(stream.StreamId);
            }
            if (_mappings.TryGetValue(stream.MappingId, out ClientMapping? mapping))
            {
                if (mapping.Streams.TryGetValue(stream.StreamId, out TunnelStream? mapped) && ReferenceEquals(mapped, stream))
                {
                    mapping.Streams.Remove(stream.StreamId);
                }
            }
            _pendingStreamOpens.Remove(stream.StreamId);
        }
        RaiseChanged();
        await ValueTask.CompletedTask;
    }

    private async Task CloseStreamsOfMappingAsync(string mappingId, string reason)
    {
        List<TunnelStream> targets;
        lock (_gate)
        {
            targets = _streams.Values.Where(s => s.MappingId == mappingId).ToList();
        }
        foreach (TunnelStream stream in targets)
        {
            try
            {
                await stream.CloseLocalAsync(sendClose: true, reason).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task CloseAllAsync()
    {
        List<ClientMapping> mappings;
        List<TunnelStream> streams;
        lock (_gate)
        {
            mappings = _mappings.Values.ToList();
            streams = _streams.Values.ToList();
            _streams.Clear();
            foreach (ClientMapping mapping in mappings)
            {
                mapping.Streams.Clear();
            }
        }
        foreach (ClientMapping mapping in mappings)
        {
            StopListener(mapping);
        }
        foreach (TunnelStream stream in streams)
        {
            try
            {
                await stream.CloseLocalAsync(sendClose: false, "shutdown").ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private void FailPending()
    {
        lock (_gate)
        {
            foreach (var tcs in _pendingMapRequests.Values)
            {
                tcs.TrySetException(new ConnectionClosedException());
            }
            _pendingMapRequests.Clear();
            foreach (var tcs in _pendingStreamOpens.Values)
            {
                tcs.TrySetException(new ConnectionClosedException());
            }
            _pendingStreamOpens.Clear();
        }
    }

    private PortMappingInfo? GetSnapshot(string mappingId)
    {
        lock (_gate)
        {
            return _mappings.TryGetValue(mappingId, out ClientMapping? mapping) ? ToInfoLocked(mapping) : null;
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
        }
    }

    private async ValueTask SendDataFrameAsync(int streamId, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_pause?.IsPaused == true)
        {
            throw new OperationCanceledException("session_paused");
        }
        byte[] frame = PortMappingWire.BuildData(streamId, data.Span);
        await _channel.SendAsync(frame, ct).ConfigureAwait(false);
    }

    private async ValueTask SendControlAsync(PortMappingControl control, CancellationToken ct)
    {
        await _channel.SendAsync(PortMappingWire.BuildControl(control), ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _disposeCts.Cancel();
        if (_pause is not null)
        {
            _pause.Changed -= OnPauseChanged;
        }
        FailPending();
        await CloseAllAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
    }
}
