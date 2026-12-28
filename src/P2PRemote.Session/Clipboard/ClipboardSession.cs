using System.Security.Cryptography;
using System.Text;
using P2PRemote.Transport;

namespace P2PRemote.Session.Clipboard;

/// <summary>
/// 剪贴板同步会话（mux 信道 3）：双向文本/PNG，64KiB 分片，最多 2 个并发重组，
/// 10 秒重组超时，clipboardId + SHA-256 + sourceDeviceId 去重（LRU 256 / 10 分钟），
/// 主机策略 Off/Ask/Allow（同账号默认 Allow、跨账号默认 Ask），敏感内容默认不自动发送。
/// 仅内存处理：不落盘、不记录内容日志。
/// </summary>
public sealed class ClipboardSession : IAsyncDisposable
{
    private sealed class PendingSend
    {
        public readonly TaskCompletionSource<(byte Status, string Reason)> Ack =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<byte> Complete =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Reassembly
    {
        public required Guid Id;
        public required string SourceDeviceId;
        public required ClipboardContentKind Kind;
        public required int TotalLength;
        public required int ChunkSize;
        public required int ChunkCount;
        public required byte[] ExpectedSha;
        public required int Width;
        public required int Height;
        public required bool IsSensitive;
        public required byte[] Buffer;
        public required bool[] Received;
        public int ReceivedCount;
        public long LastActivityMs;
    }

    private readonly MuxChannel _channel;
    private readonly ClipboardSessionOptions _options;
    private readonly string _sourceDeviceId;
    private readonly ClipboardDeduplicator _dedup;
    private readonly SessionPauseState? _pause;
    private readonly Dictionary<Guid, PendingSend> _pendingSends = new();
    private readonly Dictionary<Guid, Reassembly> _reassemblies = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private ClipboardHostPolicy _policy;
    private int _disposed;

    public ClipboardSession(
        ArqConnection connection,
        string sourceDeviceId,
        ClipboardSessionOptions? options = null,
        MuxChannel? channel = null,
        SessionPauseState? pause = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrEmpty(sourceDeviceId) || sourceDeviceId.Length > ClipboardLimits.MaxSourceDeviceIdChars)
        {
            throw new ArgumentException("sourceDeviceId 不能为空且不超过 64 字符", nameof(sourceDeviceId));
        }
        _channel = channel ?? connection.GetChannel(MuxChannelIds.Clipboard);
        _sourceDeviceId = sourceDeviceId;
        _options = options ?? new ClipboardSessionOptions();
        _policy = _options.Policy ?? (_options.SameAccount ? ClipboardHostPolicy.Allow : ClipboardHostPolicy.Ask);
        AllowSensitiveAutoSend = _options.AllowSensitiveAutoSend;
        _dedup = new ClipboardDeduplicator(_options.DedupCapacity, _options.DedupTtlMs, _options.TimeProvider);
        _pause = pause;
        if (_pause is not null)
        {
            _pause.Changed += OnPauseChanged;
        }
    }

    private void OnPauseChanged(bool paused)
    {
        if (!paused)
        {
            return;
        }
        List<PendingSend> pending;
        lock (_gate)
        {
            _reassemblies.Clear();
            pending = _pendingSends.Values.ToList();
        }
        foreach (PendingSend send in pending)
        {
            send.Ack.TrySetResult((ClipboardWire.AckRejected, "session_paused"));
            send.Complete.TrySetResult(ClipboardWire.CompleteTimeout);
        }
    }

    private ValueTask WaitPausedAsync(CancellationToken ct) =>
        _pause?.WaitWhilePausedAsync(ct) ?? ValueTask.CompletedTask;

    /// <summary>接收策略（主机侧；默认同账号 Allow、跨账号 Ask）。</summary>
    public ClipboardHostPolicy Policy
    {
        get => _policy;
        set => _policy = value;
    }

    /// <summary>Ask 策略时的确认回调；返回 true 接受、false 拒绝。未设置时 Ask 一律拒绝（不伪造确认）。</summary>
    public Func<ClipboardOffer, Task<bool>>? ApprovalCallback { get; set; }

    /// <summary>自动同步时是否允许发送敏感内容（默认 false）。显式 manual 发送不受此限制。</summary>
    public bool AllowSensitiveAutoSend { get; set; }

    public string SourceDeviceId => _sourceDeviceId;

    public ClipboardDeduplicator Deduplicator => _dedup;

    /// <summary>收到并校验通过的剪贴板内容（payload, sourceDeviceId）。</summary>
    public event Action<ClipboardPayload, string>? ContentReceived;

    public int ActiveReassemblies
    {
        get
        {
            lock (_gate)
            {
                return _reassemblies.Count;
            }
        }
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var token = linked.Token;
        int sweepIntervalMs = Math.Clamp(_options.ReassemblyTimeoutMs / 4, 10, 500);
        Task sweepTask = SweepLoopAsync(sweepIntervalMs, token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                byte[]? message;
                try
                {
                    // 暂停期间保持接收循环以主动拒绝新 Offer/取消进行中，而不是只阻塞接收。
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
                catch (InvalidDataException)
                {
                    // 格式非法直接丢弃，不记录内容。
                }
            }
        }
        finally
        {
            linked.Cancel();
            try
            {
                await sweepTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 发送剪贴板内容。automatic=true 时（自动同步）敏感内容默认不发送；
    /// 显式手动发送可传 automatic=false。返回结果表示对端是否接受/去重。
    /// </summary>
    public async Task<ClipboardSendResult> SendAsync(ClipboardPayload payload, bool automatic = true, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (_pause?.IsPaused == true)
        {
            return new ClipboardSendResult(ClipboardSendStatus.Rejected, Guid.NewGuid(), "session_paused");
        }
        Guid clipboardId = Guid.NewGuid();
        if (!ClipboardValidation.TryValidate(payload, out string error, out _, out _))
        {
            return new ClipboardSendResult(ClipboardSendStatus.Invalid, clipboardId, error);
        }
        if (automatic && !AllowSensitiveAutoSend && ClipboardSensitiveDetector.IsSensitive(payload))
        {
            return new ClipboardSendResult(ClipboardSendStatus.SkippedSensitive, clipboardId, "敏感内容默认不自动发送");
        }

        byte[] sha = ClipboardValidation.ComputeSha256(payload.Data);
        byte[] offer = ClipboardWire.BuildOffer(clipboardId, _sourceDeviceId, payload, sha);
        var pending = new PendingSend();
        lock (_gate)
        {
            _pendingSends[clipboardId] = pending;
        }
        try
        {
            await _channel.SendAsync(offer, ct).ConfigureAwait(false);
            (byte Status, string Reason) ack;
            try
            {
                ack = await pending.Ack.Task
                    .WaitAsync(TimeSpan.FromMilliseconds(_options.HandshakeTimeoutMs), ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new ClipboardSendResult(ClipboardSendStatus.Rejected, clipboardId, "等待对端确认超时");
            }

            switch (ack.Status)
            {
                case ClipboardWire.AckAccepted:
                    break;
                case ClipboardWire.AckDuplicate:
                    return new ClipboardSendResult(ClipboardSendStatus.Duplicate, clipboardId, "duplicate");
                default:
                    return new ClipboardSendResult(ClipboardSendStatus.Rejected, clipboardId, ack.Reason);
            }

            int chunkSize = ClipboardLimits.ChunkSize;
            int chunkCount = (payload.Data.Length + chunkSize - 1) / chunkSize;
            for (int i = 0; i < chunkCount; i++)
            {
                if (_pause?.IsPaused == true)
                {
                    return new ClipboardSendResult(ClipboardSendStatus.Rejected, clipboardId, "session_paused");
                }
                int offset = i * chunkSize;
                int len = Math.Min(chunkSize, payload.Data.Length - offset);
                byte[] chunk = ClipboardWire.BuildChunk(clipboardId, i, payload.Data.AsSpan(offset, len));
                await _channel.SendAsync(chunk, ct).ConfigureAwait(false);
            }

            byte completeStatus;
            try
            {
                completeStatus = await pending.Complete.Task
                    .WaitAsync(TimeSpan.FromMilliseconds(_options.CompleteTimeoutMs), ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new ClipboardSendResult(ClipboardSendStatus.Rejected, clipboardId, "等待对端校验超时");
            }

            return completeStatus == ClipboardWire.CompleteOk
                ? new ClipboardSendResult(ClipboardSendStatus.Sent, clipboardId)
                : new ClipboardSendResult(ClipboardSendStatus.Rejected, clipboardId,
                    completeStatus == ClipboardWire.CompleteHashMismatch ? "hash_mismatch" : "timeout");
        }
        finally
        {
            lock (_gate)
            {
                _pendingSends.Remove(clipboardId);
            }
        }
    }

    private async Task HandleMessageAsync(byte[] message, CancellationToken ct)
    {
        if (!ClipboardWire.TryParseHeader(message, out byte type, out _, out Guid clipboardId))
        {
            return;
        }
        switch (type)
        {
            case ClipboardWire.TypeOffer:
                await HandleOfferAsync(message, ct).ConfigureAwait(false);
                break;
            case ClipboardWire.TypeChunk:
                if (_pause?.IsPaused != true)
                {
                    HandleChunk(message);
                }
                break;
            case ClipboardWire.TypeAck:
                if (ClipboardWire.TryParseAck(message, out clipboardId, out byte status, out string reason))
                {
                    PendingSend? pending;
                    lock (_gate)
                    {
                        _pendingSends.TryGetValue(clipboardId, out pending);
                    }
                    pending?.Ack.TrySetResult((status, reason));
                }
                break;
            case ClipboardWire.TypeComplete:
                if (ClipboardWire.TryParseComplete(message, out clipboardId, out byte completeStatus))
                {
                    PendingSend? pending;
                    lock (_gate)
                    {
                        _pendingSends.TryGetValue(clipboardId, out pending);
                    }
                    pending?.Complete.TrySetResult(completeStatus);
                }
                break;
            case ClipboardWire.TypeCancel:
                lock (_gate)
                {
                    _reassemblies.Remove(clipboardId);
                }
                break;
        }
    }

    private async Task HandleOfferAsync(byte[] message, CancellationToken ct)
    {
        if (!ClipboardWire.TryParseOffer(message, out var offer) || offer is null)
        {
            return;
        }
        if (_pause?.IsPaused == true)
        {
            await SendAckAsync(offer.ClipboardId, ClipboardWire.AckRejected, "session_paused", ct).ConfigureAwait(false);
            return;
        }

        string? structuralError = ValidateOfferStructure(offer);
        if (structuralError is not null)
        {
            await SendAckAsync(offer.ClipboardId, ClipboardWire.AckRejected, structuralError, ct).ConfigureAwait(false);
            return;
        }

        ClipboardHostPolicy policy = _policy;
        if (policy == ClipboardHostPolicy.Off)
        {
            await SendAckAsync(offer.ClipboardId, ClipboardWire.AckRejected, "policy_off", ct).ConfigureAwait(false);
            return;
        }
        if (policy == ClipboardHostPolicy.Ask)
        {
            var callback = ApprovalCallback;
            if (callback is null)
            {
                await SendAckAsync(offer.ClipboardId, ClipboardWire.AckRejected, "approval_required", ct).ConfigureAwait(false);
                return;
            }
            bool approved;
            try
            {
                approved = await callback(CreateOfferSummary(offer)).ConfigureAwait(false);
            }
            catch
            {
                approved = false;
            }
            if (!approved)
            {
                await SendAckAsync(offer.ClipboardId, ClipboardWire.AckRejected, "rejected", ct).ConfigureAwait(false);
                return;
            }
        }

        string shaHex = Convert.ToHexString(offer.Sha256).ToLowerInvariant();
        if (_dedup.Contains(offer.ClipboardId, shaHex, offer.SourceDeviceId))
        {
            await SendAckAsync(offer.ClipboardId, ClipboardWire.AckDuplicate, "duplicate", ct).ConfigureAwait(false);
            return;
        }

        bool haveSlot = false;
        lock (_gate)
        {
            if (_reassemblies.ContainsKey(offer.ClipboardId))
            {
                return;
            }
            if (_reassemblies.Count >= ClipboardLimits.MaxConcurrentReassemblies)
            {
                // 稍后在锁外回复 busy。
            }
            else
            {
                _reassemblies[offer.ClipboardId] = new Reassembly
            {
                Id = offer.ClipboardId,
                SourceDeviceId = offer.SourceDeviceId,
                Kind = offer.Kind,
                TotalLength = offer.TotalLength,
                ChunkSize = offer.ChunkSize,
                ChunkCount = offer.ChunkCount,
                ExpectedSha = offer.Sha256,
                Width = offer.Width,
                Height = offer.Height,
                IsSensitive = offer.IsSensitive,
                Buffer = new byte[offer.TotalLength],
                Received = new bool[offer.ChunkCount],
                LastActivityMs = NowMs(),
            };
                haveSlot = true;
            }
        }
        if (!haveSlot)
        {
            await SendAckAsync(offer.ClipboardId, ClipboardWire.AckRejected, "busy", ct).ConfigureAwait(false);
            return;
        }
        await SendAckAsync(offer.ClipboardId, ClipboardWire.AckAccepted, string.Empty, ct).ConfigureAwait(false);
    }

    private static string? ValidateOfferStructure(ClipboardWire.ParsedOffer offer)
    {
        if (offer.TotalLength <= 0)
        {
            return "empty";
        }
        if (offer.ChunkSize != ClipboardLimits.ChunkSize)
        {
            return "chunk_size";
        }
        switch (offer.Kind)
        {
            case ClipboardContentKind.Text:
                if (offer.TotalLength > ClipboardLimits.MaxTextBytes)
                {
                    return "text_too_large";
                }
                return null;
            case ClipboardContentKind.Png:
                if (offer.TotalLength > ClipboardLimits.MaxPngBytes)
                {
                    return "png_too_large";
                }
                if (offer.Width <= 0 || offer.Height <= 0 ||
                    offer.Width > ClipboardLimits.MaxPngSide || offer.Height > ClipboardLimits.MaxPngSide ||
                    (long)offer.Width * offer.Height > ClipboardLimits.MaxPngPixels)
                {
                    return "png_dimensions";
                }
                return null;
            default:
                return "unsupported_kind";
        }
    }

    private static ClipboardOffer CreateOfferSummary(ClipboardWire.ParsedOffer offer)
    {
        string preview = offer.Kind == ClipboardContentKind.Text
            ? $"文本 {offer.TotalLength} 字节"
            : $"PNG {offer.Width} × {offer.Height}，{offer.TotalLength} 字节";
        if (offer.IsSensitive)
        {
            preview = "敏感内容（不显示预览）";
        }
        return new ClipboardOffer(
            offer.ClipboardId,
            offer.SourceDeviceId,
            offer.Kind,
            offer.TotalLength,
            offer.Width,
            offer.Height,
            offer.IsSensitive,
            preview);
    }

    private void HandleChunk(byte[] message)
    {
        if (!ClipboardWire.TryParseChunk(message, out Guid clipboardId, out int chunkIndex, out ReadOnlySpan<byte> data))
        {
            return;
        }
        Reassembly? slot;
        lock (_gate)
        {
            if (!_reassemblies.TryGetValue(clipboardId, out slot))
            {
                return;
            }
            if (chunkIndex < 0 || chunkIndex >= slot.ChunkCount)
            {
                return;
            }
            if (slot.Received[chunkIndex])
            {
                return;
            }
            int expectedLen = chunkIndex == slot.ChunkCount - 1
                ? slot.TotalLength - chunkIndex * slot.ChunkSize
                : slot.ChunkSize;
            if (data.Length != expectedLen)
            {
                _reassemblies.Remove(clipboardId);
                return;
            }
            slot.Received[chunkIndex] = true;
            slot.ReceivedCount++;
            data.CopyTo(slot.Buffer.AsSpan(chunkIndex * slot.ChunkSize));
            slot.LastActivityMs = NowMs();
            if (slot.ReceivedCount < slot.ChunkCount)
            {
                return;
            }
            _reassemblies.Remove(clipboardId);
        }

        byte[] actualSha = SHA256.HashData(slot.Buffer);
        bool hashOk = CryptographicOperations.FixedTimeEquals(actualSha, slot.ExpectedSha);
        if (!hashOk)
        {
            _ = SendCompleteAsync(slot.Id, ClipboardWire.CompleteHashMismatch);
            return;
        }
        string shaHex = Convert.ToHexString(actualSha).ToLowerInvariant();
        if (_dedup.ContainsOrAdd(slot.Id, shaHex, slot.SourceDeviceId))
        {
            _ = SendCompleteAsync(slot.Id, ClipboardWire.CompleteOk);
            return;
        }
        var payload = new ClipboardPayload
        {
            Kind = slot.Kind,
            Data = slot.Buffer,
            Width = slot.Width,
            Height = slot.Height,
            IsSensitive = slot.IsSensitive,
        };
        _ = SendCompleteAsync(slot.Id, ClipboardWire.CompleteOk);
        var handlers = ContentReceived;
        if (handlers is not null)
        {
            foreach (Action<ClipboardPayload, string> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(payload, slot.SourceDeviceId);
                }
                catch
                {
                    // 回调异常不影响接收循环，也不记录剪贴板内容。
                }
            }
        }
    }

    private async Task SweepLoopAsync(int intervalMs, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                List<Guid>? expired = null;
                lock (_gate)
                {
                    long now = NowMs();
                    foreach (var kv in _reassemblies)
                    {
                        if (now - kv.Value.LastActivityMs >= _options.ReassemblyTimeoutMs)
                        {
                            (expired ??= new List<Guid>()).Add(kv.Key);
                        }
                    }
                    if (expired is not null)
                    {
                        foreach (Guid id in expired)
                        {
                            _reassemblies.Remove(id);
                        }
                    }
                }
                if (expired is not null)
                {
                    foreach (Guid id in expired)
                    {
                        await SendCompleteAsync(id, ClipboardWire.CompleteTimeout).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendCompleteAsync(Guid clipboardId, byte status)
    {
        try
        {
            await _channel.SendAsync(ClipboardWire.BuildComplete(clipboardId, status), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task SendAckAsync(Guid clipboardId, byte status, string reason, CancellationToken ct)
    {
        try
        {
            await _channel.SendAsync(ClipboardWire.BuildAck(clipboardId, status, reason), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
    }

    private long NowMs() => _options.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        if (_pause is not null)
        {
            _pause.Changed -= OnPauseChanged;
        }
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
