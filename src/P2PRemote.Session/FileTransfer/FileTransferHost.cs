using System.Security.Cryptography;
using P2PRemote.Transport;

namespace P2PRemote.Session.FileTransfer;

/// <summary>
/// 文件传输被控端（mux 信道 5）：目录浏览/创建、上传接收（分片/断点/覆盖确认/校验）、下载发送；
/// 所有路径经 <see cref="FileTransferPathSafety"/> 限制在 RootDirectory 内；可关闭上传/下载/整体权限。
/// </summary>
public sealed class FileTransferHost : IAsyncDisposable
{
    private sealed class DownloadTransfer
    {
        public required int TransferId;
        public required string FullPath;
        public required string RelativePath;
        public required long Size;
        public required long StartOffset;
        public long AckedBytes;
        public long SentBytes;
        public readonly AsyncPulse WindowPulse = new();
        public readonly CancellationTokenSource Cts = new();
    }

    private sealed class UploadTransfer
    {
        public required int TransferId;
        public required string FullPath;
        public required string PartPath;
        public required string RelativePath;
        public required long Size;
        public required bool Overwrite;
        public required FileStream Stream;
        public long WriteOffset;
        public long LastAckOffset;
    }

    private readonly MuxChannel _channel;
    private readonly FileTransferHostOptions _options;
    private readonly Action<string>? _log;
    private readonly SessionPauseState? _pause;
    private readonly Dictionary<int, DownloadTransfer> _downloads = new();
    private readonly Dictionary<int, UploadTransfer> _uploads = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _nextTransferId;
    private int _disposed;

    public FileTransferHost(ArqConnection connection, FileTransferHostOptions options, Action<string>? log = null, SessionPauseState? pause = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        _channel = connection.GetChannel(MuxChannelIds.FileTransfer);
        _options = options;
        _log = log;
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
        // 暂停时主动取消进行中的上传/下载，而不是阻塞接收循环。
        CleanupAll();
    }

    private ValueTask WaitPausedAsync(CancellationToken ct) =>
        _pause?.WaitWhilePausedAsync(ct) ?? ValueTask.CompletedTask;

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
                    if (message[0] == FileTransferWire.FrameData)
                    {
                        await HandleDataAsync(message, token).ConfigureAwait(false);
                    }
                    else if (message[0] == FileTransferWire.FrameControl &&
                             FileTransferWire.TryParseControl(message, out var control) && control is not null)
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
                catch (IOException ex)
                {
                    _log?.Invoke($"[file-host] I/O 错误: {ex.Message}");
                }
                catch (Exception ex)
                {
                    // 单条消息处理异常不终止接收循环，否则文件传输模块静默死亡、后续请求全部超时。
                    _log?.Invoke($"[file-host] 消息处理异常: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            CleanupAll();
        }
    }

    private async Task HandleControlAsync(FileTransferControl control, CancellationToken ct)
    {
        switch (control.Type)
        {
            case FileTransferControlTypes.List:
                await HandleListAsync(control, ct).ConfigureAwait(false);
                break;
            case FileTransferControlTypes.Mkdir:
                await HandleMkdirAsync(control, ct).ConfigureAwait(false);
                break;
            case FileTransferControlTypes.DownloadOpen:
                await HandleDownloadOpenAsync(control, ct).ConfigureAwait(false);
                break;
            case FileTransferControlTypes.UploadOpen:
                await HandleUploadOpenAsync(control, ct).ConfigureAwait(false);
                break;
            case FileTransferControlTypes.UploadCommit:
                await HandleUploadCommitAsync(control, ct).ConfigureAwait(false);
                break;
            case FileTransferControlTypes.Ack:
                HandleAck(control);
                break;
            case FileTransferControlTypes.Cancel:
                HandleCancel(control);
                break;
        }
    }

    private async Task HandleListAsync(FileTransferControl control, CancellationToken ct)
    {
        FileTransferControl response = new()
        {
            Type = FileTransferControlTypes.ListResult,
            RequestId = control.RequestId,
            Path = NormalizeRelative(control.Path),
        };
        if (_pause?.IsPaused == true)
        {
            SetError(response, "session_paused", "会话已暂停，暂不接受新请求");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!_options.Enabled)
        {
            SetError(response, "disabled", "文件传输未启用");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!FileTransferPathSafety.TryResolve(_options.RootDirectory, control.Path, _options.MaxPathDepth, out string full, out string errorCode))
        {
            SetError(response, errorCode, ErrorMessage(errorCode));
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!Directory.Exists(full))
        {
            SetError(response, "not_directory", "目标目录不存在");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }

        string relativeBase = NormalizeRelative(control.Path);
        var entries = new List<FileTransferEntryDto>();
        long listStartMs = Environment.TickCount64;
        int skipped = 0;
        try
        {
            foreach (FileSystemInfo info in new DirectoryInfo(full).EnumerateFileSystemInfos())
            {
                if (entries.Count >= _options.MaxListingEntries)
                {
                    SetError(response, "too_many_entries", $"目录项超过上限 {_options.MaxListingEntries}");
                    await SendControlAsync(response, ct).ConfigureAwait(false);
                    return;
                }
                string name;
                bool isDir;
                long size = 0;
                long modifiedUnixMs = 0;
                try
                {
                    if (FileTransferPathSafety.IsSymbolicLinkOrReparsePoint(info.FullName))
                    {
                        skipped++;
                        continue;
                    }
                    name = info.Name;
                    isDir = info is DirectoryInfo;
                    if (!isDir && info is FileInfo file)
                    {
                        try
                        {
                            size = file.Length;
                        }
                        catch
                        {
                            size = 0;
                        }
                    }
                    modifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    // 单个条目失效（被删除/占用/无权限）跳过即可，不能让整个目录列表失败。
                    skipped++;
                    continue;
                }
                entries.Add(new FileTransferEntryDto
                {
                    Name = name,
                    IsDirectory = isDir,
                    Size = size,
                    ModifiedUnixMs = modifiedUnixMs,
                });
            }
        }
        catch (UnauthorizedAccessException)
        {
            SetError(response, "access_denied", "无权限读取目录");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        entries.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        _log?.Invoke($"[file-host] 列目录 {relativeBase}: {entries.Count} 项（跳过 {skipped}），{Environment.TickCount64 - listStartMs}ms");
        response.Entries = entries;
        await SendControlAsync(response, ct).ConfigureAwait(false);
    }

    private async Task HandleMkdirAsync(FileTransferControl control, CancellationToken ct)
    {
        var response = new FileTransferControl
        {
            Type = FileTransferControlTypes.MkdirResult,
            RequestId = control.RequestId,
            Path = NormalizeRelative(control.Path),
        };
        if (_pause?.IsPaused == true)
        {
            SetError(response, "session_paused", "会话已暂停，暂不接受新请求");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!_options.Enabled || !_options.AllowMkdir)
        {
            SetError(response, "disabled", "目录创建未启用");
        }
        else if (!FileTransferPathSafety.TryResolve(_options.RootDirectory, control.Path, _options.MaxPathDepth, out string full, out string errorCode))
        {
            SetError(response, errorCode, ErrorMessage(errorCode));
        }
        else if (File.Exists(full))
        {
            SetError(response, "file_exists", "同名文件已存在");
        }
        else if (!Directory.Exists(full))
        {
            string? parent = Path.GetDirectoryName(full);
            if (parent is null || !Directory.Exists(parent))
            {
                SetError(response, "parent_not_found", "上级目录不存在");
            }
            else
            {
                try
                {
                    Directory.CreateDirectory(full);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SetError(response, "mkdir_failed", ex.Message);
                }
            }
        }
        await SendControlAsync(response, ct).ConfigureAwait(false);
    }

    private async Task HandleDownloadOpenAsync(FileTransferControl control, CancellationToken ct)
    {
        var response = new FileTransferControl
        {
            Type = FileTransferControlTypes.DownloadOpened,
            RequestId = control.RequestId,
            Path = NormalizeRelative(control.Path),
        };
        if (_pause?.IsPaused == true)
        {
            SetError(response, "session_paused", "会话已暂停，暂不接受新下载");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!_options.Enabled || !_options.AllowDownload)
        {
            SetError(response, "disabled", "下载未启用");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!FileTransferPathSafety.TryResolve(_options.RootDirectory, control.Path, _options.MaxPathDepth, out string full, out string errorCode))
        {
            SetError(response, errorCode, ErrorMessage(errorCode));
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (Directory.Exists(full))
        {
            SetError(response, "is_directory", "目标是目录");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!File.Exists(full))
        {
            SetError(response, "not_found", "文件不存在");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }

        long size;
        try
        {
            size = new FileInfo(full).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetError(response, "access_denied", ex.Message);
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (size > _options.MaxFileSizeBytes)
        {
            SetError(response, "too_large", $"文件超过上限 {_options.MaxFileSizeBytes} 字节");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        long requestedOffset = control.Offset ?? 0;
        if (requestedOffset < 0 || requestedOffset > size)
        {
            SetError(response, "invalid_offset", "断点偏移非法");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }

        DownloadTransfer transfer;
        lock (_gate)
        {
            if (_downloads.Count + _uploads.Count >= _options.MaxConcurrentTransfers)
            {
                SetError(response, "busy", "并发传输数已达上限");
                transfer = null!;
            }
            else
            {
                transfer = new DownloadTransfer
                {
                    TransferId = ++_nextTransferId,
                    FullPath = full,
                    RelativePath = response.Path ?? string.Empty,
                    Size = size,
                    StartOffset = requestedOffset,
                    AckedBytes = requestedOffset,
                    SentBytes = requestedOffset,
                };
                _downloads[transfer.TransferId] = transfer;
                response.TransferId = transfer.TransferId;
                response.Size = size;
                response.Offset = requestedOffset;
            }
        }
        if (transfer is null)
        {
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        await SendControlAsync(response, ct).ConfigureAwait(false);
        _ = Task.Run(() => SendDownloadAsync(transfer, ct), CancellationToken.None);
    }

    private async Task SendDownloadAsync(DownloadTransfer transfer, CancellationToken connectionCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(connectionCt, transfer.Cts.Token);
        var ct = linked.Token;
        try
        {
            await using var stream = new FileStream(
                transfer.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileTransferLimits.ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[FileTransferLimits.ChunkSize];

            // 计算整文件摘要：断点续传时先补读前缀。
            long prefix = transfer.StartOffset;
            if (prefix > 0)
            {
                long remaining = prefix;
                while (remaining > 0)
                {
                    int want = (int)Math.Min(buffer.Length, remaining);
                    int n = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        throw new IOException("读取文件前缀提前结束");
                    }
                    hasher.AppendData(buffer, 0, n);
                    remaining -= n;
                }
            }

            long pos = transfer.StartOffset;
            while (pos < transfer.Size)
            {
                if (_pause?.IsPaused == true)
                {
                    throw new OperationCanceledException("session_paused");
                }
                await WaitSendWindowAsync(transfer, ct).ConfigureAwait(false);
                int want = (int)Math.Min(buffer.Length, transfer.Size - pos);
                int n = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    throw new IOException("读取文件提前结束");
                }
                hasher.AppendData(buffer, 0, n);
                byte[] frame = FileTransferWire.BuildData(transfer.TransferId, pos, buffer.AsSpan(0, n));
                await _channel.SendAsync(frame, ct).ConfigureAwait(false);
                pos += n;
                lock (_gate)
                {
                    transfer.SentBytes = pos;
                }
            }

            string sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            await SendControlAsync(new FileTransferControl
            {
                Type = FileTransferControlTypes.DownloadEnd,
                TransferId = transfer.TransferId,
                Sha256 = sha,
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (_pause?.IsPaused == true)
            {
                try
                {
                    await SendControlAsync(new FileTransferControl
                    {
                        Type = FileTransferControlTypes.DownloadEnd,
                        TransferId = transfer.TransferId,
                        ErrorCode = "session_paused",
                        Error = "会话已暂停，下载已取消",
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        catch (ConnectionClosedException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[file-host] 下载 {transfer.TransferId} 失败: {ex.Message}");
            try
            {
                await SendControlAsync(new FileTransferControl
                {
                    Type = FileTransferControlTypes.DownloadEnd,
                    TransferId = transfer.TransferId,
                    ErrorCode = "io_error",
                    Error = ex.Message,
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            lock (_gate)
            {
                _downloads.Remove(transfer.TransferId);
            }
            transfer.Cts.Dispose();
        }
    }

    private async Task WaitSendWindowAsync(DownloadTransfer transfer, CancellationToken ct)
    {
        while (true)
        {
            lock (_gate)
            {
                if (transfer.SentBytes - transfer.AckedBytes < FileTransferLimits.TransferWindowBytes)
                {
                    return;
                }
            }
            await transfer.WindowPulse.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task HandleUploadOpenAsync(FileTransferControl control, CancellationToken ct)
    {
        var response = new FileTransferControl
        {
            Type = FileTransferControlTypes.UploadOpened,
            RequestId = control.RequestId,
            Path = NormalizeRelative(control.Path),
        };
        if (_pause?.IsPaused == true)
        {
            SetError(response, "session_paused", "会话已暂停，暂不接受新上传");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!_options.Enabled || !_options.AllowUpload)
        {
            SetError(response, "disabled", "上传未启用");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        string? fileName = FileTransferPaths.FileName(control.Path ?? string.Empty);
        if (string.IsNullOrEmpty(fileName))
        {
            SetError(response, "invalid_path", "缺少文件名");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (!FileTransferPathSafety.TryResolve(_options.RootDirectory, control.Path, _options.MaxPathDepth, out string full, out string errorCode))
        {
            SetError(response, errorCode, ErrorMessage(errorCode));
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (Directory.Exists(full))
        {
            SetError(response, "is_directory", "目标是目录");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        long size = control.Size ?? -1;
        if (size < 0)
        {
            SetError(response, "invalid_size", "文件大小非法");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        if (size > _options.MaxFileSizeBytes)
        {
            SetError(response, "too_large", $"文件超过上限 {_options.MaxFileSizeBytes} 字节");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        string? parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent))
        {
            SetError(response, "parent_not_found", "上级目录不存在");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        bool overwrite = control.Overwrite ?? false;
        if (File.Exists(full) && !overwrite)
        {
            SetError(response, "exists", "目标文件已存在，需要覆盖确认");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }

        string partPath = full + FileTransferLimits.PartSuffix;
        if (FileTransferPathSafety.IsSymbolicLinkOrReparsePoint(partPath))
        {
            SetError(response, "symlink_not_allowed", "临时文件位置为符号链接");
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }

        long offset = 0;
        try
        {
            bool resume = control.Resume ?? true;
            if (resume && File.Exists(partPath))
            {
                long partLength = new FileInfo(partPath).Length;
                if (partLength >= 0 && partLength <= size)
                {
                    offset = partLength;
                }
                else
                {
                    File.Delete(partPath);
                }
            }
            else if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetError(response, "access_denied", ex.Message);
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            if (_downloads.Count + _uploads.Count >= _options.MaxConcurrentTransfers)
            {
                SetError(response, "busy", "并发传输数已达上限");
            }
            else
            {
                FileStream? stream = null;
                try
                {
                    stream = offset > 0
                        ? new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.None, FileTransferLimits.ChunkSize, FileOptions.Asynchronous)
                        : new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileTransferLimits.ChunkSize, FileOptions.Asynchronous);
                    if (offset > 0)
                    {
                        stream.SetLength(offset);
                        stream.Seek(offset, SeekOrigin.Begin);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SetError(response, "write_failed", ex.Message);
                    try
                    {
                        stream?.Dispose();
                    }
                    catch
                    {
                    }
                    stream = null;
                }

                if (stream is not null)
                {
                    var transfer = new UploadTransfer
                    {
                        TransferId = ++_nextTransferId,
                        FullPath = full,
                        PartPath = partPath,
                        RelativePath = response.Path ?? string.Empty,
                        Size = size,
                        Overwrite = overwrite,
                        Stream = stream,
                        WriteOffset = offset,
                        LastAckOffset = offset,
                    };
                    _uploads[transfer.TransferId] = transfer;
                    response.TransferId = transfer.TransferId;
                    response.Offset = offset;
                }
            }
        }
        await SendControlAsync(response, ct).ConfigureAwait(false);
    }

    private async Task HandleDataAsync(byte[] frame, CancellationToken ct)
    {
        if (!FileTransferWire.TryParseData(frame, out int transferId, out long offset, out ReadOnlySpan<byte> _))
        {
            return;
        }
        int dataLen = frame.Length - 13;
        UploadTransfer? transfer;
        lock (_gate)
        {
            _uploads.TryGetValue(transferId, out transfer);
        }
        if (transfer is null)
        {
            return;
        }
        if (offset != transfer.WriteOffset || offset + dataLen > transfer.Size)
        {
            await FailUploadAsync(transfer, "protocol_error", "上传分片偏移不一致或超出文件大小", ct).ConfigureAwait(false);
            return;
        }
        try
        {
            await transfer.Stream.WriteAsync(frame.AsMemory(13, dataLen), ct).ConfigureAwait(false);
            transfer.WriteOffset += dataLen;
            if (transfer.WriteOffset - transfer.LastAckOffset >= 1024 * 1024 || transfer.WriteOffset >= transfer.Size)
            {
                transfer.LastAckOffset = transfer.WriteOffset;
                await SendControlAsync(new FileTransferControl
                {
                    Type = FileTransferControlTypes.Ack,
                    TransferId = transferId,
                    Bytes = transfer.WriteOffset,
                }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await FailUploadAsync(transfer, "write_failed", ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleUploadCommitAsync(FileTransferControl control, CancellationToken ct)
    {
        int transferId = control.TransferId ?? 0;
        UploadTransfer? transfer;
        lock (_gate)
        {
            _uploads.TryGetValue(transferId, out transfer);
            if (transfer is not null)
            {
                _uploads.Remove(transferId);
            }
        }
        var response = new FileTransferControl
        {
            Type = FileTransferControlTypes.UploadResult,
            TransferId = transferId,
            Path = transfer?.RelativePath,
        };
        if (transfer is null)
        {
            response.ErrorCode = "not_found";
            response.Error = "上传会话不存在";
            await SendControlAsync(response, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            await transfer.Stream.FlushAsync(ct).ConfigureAwait(false);
            await transfer.Stream.DisposeAsync().ConfigureAwait(false);
            if (transfer.WriteOffset != transfer.Size)
            {
                DeletePart(transfer.PartPath);
                response.ErrorCode = "incomplete";
                response.Error = "上传数据不完整";
            }
            else
            {
                string actual = await ComputeFileSha256Async(transfer.PartPath, ct).ConfigureAwait(false);
                string expected = (control.Sha256 ?? string.Empty).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    DeletePart(transfer.PartPath);
                    response.ErrorCode = "hash_mismatch";
                    response.Error = "文件校验失败";
                }
                else if (!transfer.Overwrite && File.Exists(transfer.FullPath))
                {
                    DeletePart(transfer.PartPath);
                    response.ErrorCode = "exists";
                    response.Error = "目标文件已存在，需要覆盖确认";
                }
                else
                {
                    File.Move(transfer.PartPath, transfer.FullPath, overwrite: true);
                    response.Error = null;
                    response.ErrorCode = null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeletePart(transfer.PartPath);
            response.ErrorCode = "io_error";
            response.Error = ex.Message;
        }
        await SendControlAsync(response, ct).ConfigureAwait(false);
    }

    private async Task FailUploadAsync(UploadTransfer transfer, string code, string message, CancellationToken ct)
    {
        lock (_gate)
        {
            _uploads.Remove(transfer.TransferId);
        }
        try
        {
            await transfer.Stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        DeletePart(transfer.PartPath);
        await SendControlAsync(new FileTransferControl
        {
            Type = FileTransferControlTypes.UploadResult,
            TransferId = transfer.TransferId,
            Path = transfer.RelativePath,
            ErrorCode = code,
            Error = message,
        }, ct).ConfigureAwait(false);
    }

    private void HandleAck(FileTransferControl control)
    {
        int transferId = control.TransferId ?? 0;
        long bytes = control.Bytes ?? 0;
        DownloadTransfer? transfer;
        lock (_gate)
        {
            if (!_downloads.TryGetValue(transferId, out transfer))
            {
                return;
            }
            if (bytes > transfer.AckedBytes && bytes <= transfer.Size)
            {
                transfer.AckedBytes = bytes;
            }
        }
        transfer?.WindowPulse.Pulse();
    }

    private void HandleCancel(FileTransferControl control)
    {
        int transferId = control.TransferId ?? 0;
        DownloadTransfer? download;
        lock (_gate)
        {
            if (_downloads.Remove(transferId, out download))
            {
            }
        }
        if (download is not null)
        {
            try
            {
                download.Cts.Cancel();
            }
            catch
            {
            }
            download.WindowPulse.Pulse();
            return;
        }
        UploadTransfer? upload;
        lock (_gate)
        {
            if (_uploads.Remove(transferId, out upload))
            {
            }
        }
        if (upload is not null)
        {
            try
            {
                upload.Stream.Dispose();
            }
            catch
            {
            }
            DeletePart(upload.PartPath);
        }
    }

    private void CleanupAll()
    {
        List<DownloadTransfer> downloads;
        List<UploadTransfer> uploads;
        lock (_gate)
        {
            downloads = _downloads.Values.ToList();
            uploads = _uploads.Values.ToList();
            _downloads.Clear();
            _uploads.Clear();
        }
        foreach (var d in downloads)
        {
            try
            {
                d.Cts.Cancel();
            }
            catch
            {
            }
            d.WindowPulse.Pulse();
        }
        foreach (var u in uploads)
        {
            try
            {
                u.Stream.Dispose();
            }
            catch
            {
            }
            // 连接断开保留 .p2premote-part 供断点续传（显式取消才删除）。
        }
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            int n = await fs.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            hasher.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static void DeletePart(string partPath)
    {
        try
        {
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }
        }
        catch
        {
        }
    }

    private static string NormalizeRelative(string? path)
    {
        return (path ?? string.Empty).Replace('\\', '/').Trim('/');
    }

    private static void SetError(FileTransferControl response, string code, string message)
    {
        response.ErrorCode = code;
        response.Error = message;
    }

    private static string ErrorMessage(string code) => code switch
    {
        "no_root" => "被控端未配置可访问目录",
        "root_missing" => "被控端根目录不存在",
        "invalid_root" => "被控端根目录非法",
        "absolute_path" => "不允许绝对路径",
        "path_traversal" => "不允许目录穿越",
        "path_escape" => "路径越界",
        "symlink_not_allowed" => "不允许符号链接",
        "invalid_segment" => "路径段非法",
        "invalid_path" => "路径非法",
        "segment_too_long" => "文件名过长",
        "path_too_deep" => "路径层级过深",
        _ => code,
    };

    private async Task SendControlAsync(FileTransferControl control, CancellationToken ct)
    {
        await _channel.SendAsync(FileTransferWire.BuildControl(control), ct).ConfigureAwait(false);
    }

    private void UnsubscribePause()
    {
        if (_pause is not null)
        {
            _pause.Changed -= OnPauseChanged;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        _disposeCts.Cancel();
        UnsubscribePause();
        CleanupAll();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
