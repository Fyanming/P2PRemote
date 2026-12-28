using System.Net.Sockets;
using P2PRemote.Transport;

namespace P2PRemote.Session.PortMapping;

/// <summary>
/// 端口映射被控端（mux 信道 7）：接收映射登记/启停/删除，按授权与白名单校验目标，
/// 处理 stream_open → 连接目标 TCP（5 秒超时）→ 双向隧穿；限额 16 映射/会话、
/// 16 流/映射、64 流/会话、16KiB 分片、256KiB 流窗口。
/// </summary>
public sealed class PortMappingHost : IAsyncDisposable
{
    private sealed class HostMapping
    {
        public required string MappingId;
        public required string TargetHost;
        public required int TargetPort;
        public bool Enabled;
        public required bool NonLoopbackAuthorized;
    }

    private readonly MuxChannel _channel;
    private readonly PortMappingHostOptions _options;
    private readonly Action<string>? _log;
    private readonly SessionPauseState? _pause;
    private readonly Dictionary<string, HostMapping> _mappings = new(StringComparer.Ordinal);
    private readonly Dictionary<int, TunnelStream> _streams = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public PortMappingHost(ArqConnection connection, PortMappingHostOptions? options = null, Action<string>? log = null, SessionPauseState? pause = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = connection.GetChannel(MuxChannelIds.PortMapping);
        _options = options ?? new PortMappingHostOptions();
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

    public int ActiveStreamCount
    {
        get
        {
            lock (_gate)
            {
                return _streams.Count;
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
            await CloseAllAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleControlAsync(PortMappingControl control, CancellationToken ct)
    {
        switch (control.Type)
        {
            case PortMappingControlTypes.MapRegister:
                await HandleMapRegisterAsync(control, ct).ConfigureAwait(false);
                break;
            case PortMappingControlTypes.MapUpdate:
                await HandleMapUpdateAsync(control, ct).ConfigureAwait(false);
                break;
            case PortMappingControlTypes.MapUnregister:
                await HandleMapUnregisterAsync(control, ct).ConfigureAwait(false);
                break;
            case PortMappingControlTypes.StreamOpen:
                await HandleStreamOpenAsync(control, ct).ConfigureAwait(false);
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

    private async Task HandleMapRegisterAsync(PortMappingControl control, CancellationToken ct)
    {
        var response = new PortMappingControl
        {
            Type = PortMappingControlTypes.MapResult,
            RequestId = control.RequestId,
            MappingId = control.MappingId,
        };
        string mappingId = control.MappingId ?? string.Empty;
        if (mappingId.Length == 0 || mappingId.Length > 64)
        {
            response.Ok = false;
            response.ErrorCode = "invalid_mapping";
            response.Error = "映射编号非法";
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!PortMappingAddresses.IsValidTargetPort(control.TargetPort ?? 0))
        {
            response.Ok = false;
            response.ErrorCode = "invalid_target_port";
            response.Error = "目标端口非法";
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        string targetHost = PortMappingAddresses.NormalizeHost(control.TargetHost);
        bool loopback = PortMappingAddresses.IsLoopbackHost(targetHost);
        bool authorized = control.NonLoopbackAuthorized ?? false;
        if (!loopback)
        {
            if (!authorized)
            {
                response.Ok = false;
                response.ErrorCode = "non_loopback_not_authorized";
                response.Error = "非回环目标需显式授权";
                await SendControlAsync(response, ct).ConfigureAwait(false);
                return;
            }
            if (!_options.AllowNonLoopbackTargets)
            {
                response.Ok = false;
                response.ErrorCode = "non_loopback_disabled";
                response.Error = "被控端未允许非回环目标";
                await SendControlAsync(response, ct).ConfigureAwait(false);
                return;
            }
            if (!PortMappingAddresses.WhitelistContains(_options.AllowedTargetHosts, targetHost))
            {
                response.Ok = false;
                response.ErrorCode = "target_not_whitelisted";
                response.Error = "目标不在被控端白名单中";
                await SendControlAsync(response, ct).ConfigureAwait(false);
                return;
            }
        }

        bool existing;
        bool accepted = true;
        lock (_gate)
        {
            existing = _mappings.TryGetValue(mappingId, out HostMapping? existingMapping);
            if (!existing && _mappings.Count >= PortMappingLimits.MaxMappingsPerSession)
            {
                response.Ok = false;
                response.ErrorCode = "mapping_limit";
                response.Error = $"映射数量超过上限 {PortMappingLimits.MaxMappingsPerSession}";
                accepted = false;
            }
            else if (existing)
            {
                existingMapping!.TargetHost = targetHost;
                existingMapping.TargetPort = control.TargetPort ?? 0;
                existingMapping.Enabled = control.Enabled ?? true;
                existingMapping.NonLoopbackAuthorized = authorized;
            }
            else if (accepted)
            {
                _mappings[mappingId] = new HostMapping
                {
                    MappingId = mappingId,
                    TargetHost = targetHost,
                    TargetPort = control.TargetPort ?? 0,
                    Enabled = control.Enabled ?? true,
                    NonLoopbackAuthorized = authorized,
                };
            }
        }
        if (accepted)
        {
            response.Ok = true;
        }
        await SendControlAsync(response, ct).ConfigureAwait(false);
    }

    private async Task HandleMapUpdateAsync(PortMappingControl control, CancellationToken ct)
    {
        string mappingId = control.MappingId ?? string.Empty;
        bool disable = false;
        lock (_gate)
        {
            if (_mappings.TryGetValue(mappingId, out HostMapping? mapping))
            {
                mapping.Enabled = control.Enabled ?? mapping.Enabled;
                disable = !mapping.Enabled;
            }
        }
        if (disable)
        {
            await CloseStreamsOfMappingAsync(mappingId, "mapping_disabled").ConfigureAwait(false);
        }
    }

    private async Task HandleMapUnregisterAsync(PortMappingControl control, CancellationToken ct)
    {
        string mappingId = control.MappingId ?? string.Empty;
        lock (_gate)
        {
            _mappings.Remove(mappingId);
        }
        await CloseStreamsOfMappingAsync(mappingId, "mapping_removed").ConfigureAwait(false);
    }

    private async Task HandleStreamOpenAsync(PortMappingControl control, CancellationToken ct)
    {
        int streamId = control.StreamId ?? 0;
        string mappingId = control.MappingId ?? string.Empty;
        var failure = new PortMappingControl
        {
            Type = PortMappingControlTypes.StreamOpenResult,
            StreamId = streamId,
            Ok = false,
        };

        HostMapping? mapping;
        if (_pause?.IsPaused == true)
        {
            failure.ErrorCode = "session_paused";
            failure.Error = "会话已暂停，暂不接受新流";
            await SendControlAsync(failure, ct).ConfigureAwait(false);
            return;
        }
        lock (_gate)
        {
            if (!_mappings.TryGetValue(mappingId, out mapping))
            {
                failure.ErrorCode = "mapping_not_found";
                failure.Error = "映射不存在";
            }
            else if (!mapping.Enabled)
            {
                failure.ErrorCode = "mapping_disabled";
                failure.Error = "映射已停用";
            }
            else if (_streams.ContainsKey(streamId))
            {
                failure.ErrorCode = "protocol_error";
                failure.Error = "流编号重复";
            }
            else if (_streams.Count >= PortMappingLimits.MaxStreamsPerSession)
            {
                failure.ErrorCode = "session_stream_limit";
                failure.Error = "会话流数量已达上限";
            }
            else
            {
                int perMapping = CountStreamsOfMappingLocked(mappingId);
                if (perMapping >= PortMappingLimits.MaxStreamsPerMapping)
                {
                    failure.ErrorCode = "mapping_stream_limit";
                    failure.Error = "映射流数量已达上限";
                }
            }
        }
        if (failure.ErrorCode is not null || mapping is null)
        {
            await SendControlAsync(failure, ct).ConfigureAwait(false);
            return;
        }

        var client = new TcpClient();
        string? connectErrorCode = null;
        string? connectError = null;
        try
        {
            client.NoDelay = true;
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(_options.TargetConnectTimeoutMs);
            await client.ConnectAsync(mapping.TargetHost, mapping.TargetPort, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            connectErrorCode = "connect_timeout";
            connectError = $"连接目标超时（{_options.TargetConnectTimeoutMs} ms）";
        }
        catch (SocketException ex)
        {
            connectErrorCode = "connect_failed";
            connectError = ex.Message;
        }
        catch (Exception ex)
        {
            connectErrorCode = "connect_failed";
            connectError = ex.Message;
        }
        if (connectErrorCode is not null)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
            }
            failure.ErrorCode = connectErrorCode;
            failure.Error = connectError;
            await SendControlAsync(failure, ct).ConfigureAwait(false);
            return;
        }

        TunnelStream stream;
        lock (_gate)
        {
            if (!_mappings.TryGetValue(mappingId, out HostMapping? current) || !current.Enabled)
            {
                client.Dispose();
                failure.ErrorCode = "mapping_disabled";
                failure.Error = "映射已停用";
                _ = SendControlAsync(failure, ct);
                return;
            }
            if (_streams.ContainsKey(streamId) || _streams.Count >= PortMappingLimits.MaxStreamsPerSession ||
                CountStreamsOfMappingLocked(mappingId) >= PortMappingLimits.MaxStreamsPerMapping)
            {
                client.Dispose();
                failure.ErrorCode = "stream_limit";
                failure.Error = "流数量已达上限";
                _ = SendControlAsync(failure, ct);
                return;
            }
            stream = new TunnelStream(
                streamId,
                mappingId,
                client,
                SendDataFrameAsync,
                SendControlAsync,
                OnStreamClosedAsync,
                onBytesSent: null,
                onBytesReceived: null,
                ct);
            _streams[streamId] = stream;
        }

        await SendControlAsync(new PortMappingControl
        {
            Type = PortMappingControlTypes.StreamOpenResult,
            StreamId = streamId,
            Ok = true,
        }, ct).ConfigureAwait(false);
        _ = Task.Run(() => stream.ReadLocalLoopAsync(), CancellationToken.None);
    }

    private async ValueTask OnStreamClosedAsync(TunnelStream stream)
    {
        lock (_gate)
        {
            if (_streams.TryGetValue(stream.StreamId, out TunnelStream? current) && ReferenceEquals(current, stream))
            {
                _streams.Remove(stream.StreamId);
            }
        }
        await ValueTask.CompletedTask;
    }

    private int CountStreamsOfMappingLocked(string mappingId)
    {
        int count = 0;
        foreach (TunnelStream stream in _streams.Values)
        {
            if (stream.MappingId == mappingId)
            {
                count++;
            }
        }
        return count;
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
        List<TunnelStream> streams;
        lock (_gate)
        {
            streams = _streams.Values.ToList();
            _streams.Clear();
            _mappings.Clear();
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
        await CloseAllAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
    }
}
