using System.Security.Cryptography;
using P2PRemote.Transport;

namespace P2PRemote.Session.FileTransfer;

/// <summary>
/// 文件传输控制端（mux 信道 5）：目录浏览/创建、上传/下载（分片窗口 + 断点续传 + 取消 + 覆盖确认）。
/// 服务端路径均为相对根目录的 '/' 路径；本地路径不做根目录限制。
/// </summary>
public sealed class FileTransferClient : IAsyncDisposable
{
    private sealed class ClientDownload
    {
        public required int TransferId;
        public required string RemotePath;
        public required string PartPath;
        public required FileStream Stream;
        public required long TotalSize;
        public required IProgress<FileTransferProgress>? Progress;
        public long WrittenBytes;
        public long LastAckBytes;
        public readonly TaskCompletionSource<FileTransferControl> End =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled;
        public readonly object Gate = new();
    }

    private sealed class ClientUpload
    {
        public required int TransferId;
        public required long Size;
        public long SentBytes;
        public long AckedBytes;
        public readonly AsyncPulse WindowPulse = new();
        public readonly TaskCompletionSource<FileTransferControl> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly MuxChannel _channel;
    private readonly Action<string>? _log;
    private readonly SessionPauseState? _pause;
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<FileTransferControl>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ClientDownload> _downloads = new();
    private readonly Dictionary<int, ClientUpload> _uploads = new();
    private readonly HashSet<int> _openingDownloads = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public FileTransferClient(ArqConnection connection, Action<string>? log = null, SessionPauseState? pause = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = connection.GetChannel(MuxChannelIds.FileTransfer);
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
        List<ClientDownload> downloads;
        List<ClientUpload> uploads;
        List<TaskCompletionSource<FileTransferControl>> requests;
        lock (_gate)
        {
            downloads = _downloads.Values.ToList();
            uploads = _uploads.Values.ToList();
            requests = _pendingRequests.Values.ToList();
            _openingDownloads.Clear();
        }
        var error = new FileTransferException("session_paused", "会话已暂停，传输已取消");
        foreach (ClientDownload d in downloads)
        {
            lock (d.Gate)
            {
                d.Cancelled = true;
            }
            d.End.TrySetException(error);
        }
        foreach (ClientUpload u in uploads)
        {
            u.Result.TrySetException(error);
            u.WindowPulse.Pulse();
        }
        foreach (TaskCompletionSource<FileTransferControl> tcs in requests)
        {
            tcs.TrySetResult(new FileTransferControl { ErrorCode = "session_paused", Error = "会话已暂停" });
        }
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
                    _log?.Invoke($"[file-client] I/O 错误: {ex.Message}");
                }
                catch (Exception ex)
                {
                    // 单条消息处理异常不终止接收循环，否则文件传输模块静默死亡、后续请求全部超时。
                    _log?.Invoke($"[file-client] 消息处理异常: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            FailAllPending();
        }
    }

    public async Task<FileListResult> ListAsync(string path = "", CancellationToken ct = default)
    {
        if (_pause?.IsPaused == true)
        {
            string pausedPath = NormalizeRelative(path);
            return new FileListResult(false, pausedPath, Array.Empty<FileTransferEntry>(), "会话已暂停", "session_paused");
        }
        string normalized = NormalizeRelative(path);
        FileTransferControl response = await RequestAsync(new FileTransferControl
        {
            Type = FileTransferControlTypes.List,
            Path = normalized,
        }, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(response.Error))
        {
            return new FileListResult(false, normalized, Array.Empty<FileTransferEntry>(), response.Error, response.ErrorCode);
        }
        var entries = new List<FileTransferEntry>();
        if (response.Entries is not null)
        {
            foreach (var dto in response.Entries)
            {
                entries.Add(new FileTransferEntry(
                    dto.Name,
                    FileTransferPaths.Combine(normalized, dto.Name),
                    dto.IsDirectory,
                    dto.Size,
                    dto.ModifiedUnixMs));
            }
        }
        return new FileListResult(true, normalized, entries);
    }

    public async Task CreateDirectoryAsync(string remotePath, CancellationToken ct = default)
    {
        FileTransferControl response = await RequestAsync(new FileTransferControl
        {
            Type = FileTransferControlTypes.Mkdir,
            Path = NormalizeRelative(remotePath),
        }, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(response.Error))
        {
            throw new FileTransferException(response.ErrorCode ?? "mkdir_failed", response.Error);
        }
    }

    public async Task<long> DownloadAsync(
        string remotePath,
        string localPath,
        bool overwrite = false,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        remotePath = NormalizeRelative(remotePath);
        if (_pause?.IsPaused == true)
        {
            throw new FileTransferException("session_paused", "会话已暂停，暂不能发起新下载");
        }
        string fullLocal = Path.GetFullPath(localPath);
        if (File.Exists(fullLocal) && !overwrite)
        {
            throw new FileTransferException("exists", "本地目标文件已存在，需要覆盖确认");
        }
        string? localDir = Path.GetDirectoryName(fullLocal);
        if (!string.IsNullOrEmpty(localDir))
        {
            Directory.CreateDirectory(localDir);
        }

        string partPath = fullLocal + FileTransferLimits.PartSuffix;
        long offset = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        FileTransferControl opened;
        try
        {
            opened = await OpenDownloadAsync(remotePath, offset, ct).ConfigureAwait(false);
        }
        catch (FileTransferException ex) when (ex.Code == "invalid_offset" && offset > 0)
        {
            TryDelete(partPath);
            offset = 0;
            opened = await OpenDownloadAsync(remotePath, 0, ct).ConfigureAwait(false);
        }
        int transferId = opened.TransferId ?? 0;
        long totalSize = opened.Size ?? 0;
        long acceptedOffset = opened.Offset ?? 0;
        if (transferId <= 0)
        {
            throw new FileTransferException("protocol_error", "被控端返回无效传输编号");
        }

        FileStream stream;
        if (acceptedOffset > 0 && File.Exists(partPath))
        {
            stream = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.None, FileTransferLimits.ChunkSize, FileOptions.Asynchronous);
            stream.SetLength(acceptedOffset);
            stream.Seek(acceptedOffset, SeekOrigin.Begin);
        }
        else
        {
            stream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileTransferLimits.ChunkSize, FileOptions.Asynchronous);
        }

        var state = new ClientDownload
        {
            TransferId = transferId,
            RemotePath = remotePath,
            PartPath = partPath,
            Stream = stream,
            TotalSize = totalSize,
            Progress = progress,
            WrittenBytes = acceptedOffset,
            LastAckBytes = acceptedOffset,
        };
        lock (_gate)
        {
            _downloads[transferId] = state;
            _openingDownloads.Remove(transferId);
        }
        ReportProgress(progress, FileTransferDirection.Download, remotePath, acceptedOffset, totalSize);

        bool userCancelled = false;
        bool deletePart = false;
        try
        {
            FileTransferControl end;
            try
            {
                end = await state.End.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                userCancelled = true;
                await SendCancelAsync(transferId).ConfigureAwait(false);
                throw;
            }

            if (!string.IsNullOrEmpty(end.Error))
            {
                throw new FileTransferException(end.ErrorCode ?? "download_failed", end.Error);
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            lock (state.Gate)
            {
                if (state.WrittenBytes != totalSize)
                {
                    throw new FileTransferException("incomplete", $"下载不完整：{state.WrittenBytes}/{totalSize}");
                }
            }
            string actualHash = await ComputeFileSha256Async(partPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, (end.Sha256 ?? string.Empty).ToLowerInvariant(), StringComparison.Ordinal))
            {
                throw new FileTransferException("hash_mismatch", "下载文件 SHA-256 校验失败");
            }
            File.Move(partPath, fullLocal, overwrite: true);
            ReportProgress(progress, FileTransferDirection.Download, remotePath, totalSize, totalSize);
            return totalSize;
        }
        catch (FileTransferException ex) when (ex.Code is "hash_mismatch" or "incomplete" or "download_failed" or "io_error")
        {
            deletePart = true;
            throw;
        }
        catch (OperationCanceledException) when (userCancelled)
        {
            deletePart = true;
            throw;
        }
        catch (ConnectionClosedException)
        {
            // 连接断开保留 .part 供下次断点续传。
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _downloads.Remove(transferId);
                _openingDownloads.Remove(transferId);
            }
            lock (state.Gate)
            {
                state.Cancelled = true;
            }
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            if (deletePart)
            {
                // Windows 下必须先关闭文件句柄再删除 .part。
                TryDelete(partPath);
            }
        }
    }

    private async Task<FileTransferControl> OpenDownloadAsync(string remotePath, long offset, CancellationToken ct)
    {
        FileTransferControl response = await RequestAsync(new FileTransferControl
        {
            Type = FileTransferControlTypes.DownloadOpen,
            Path = remotePath,
            Offset = offset,
        }, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(response.Error))
        {
            throw new FileTransferException(response.ErrorCode ?? "download_open_failed", response.Error);
        }
        return response;
    }

    public async Task<long> UploadAsync(
        string localPath,
        string remoteDirectory = "",
        bool overwrite = false,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (_pause?.IsPaused == true)
        {
            throw new FileTransferException("session_paused", "会话已暂停，暂不能发起新上传");
        }
        string fullLocal = Path.GetFullPath(localPath);
        if (!File.Exists(fullLocal))
        {
            throw new FileTransferException("not_found", "本地文件不存在");
        }
        var info = new FileInfo(fullLocal);
        long size = info.Length;
        string remotePath = FileTransferPaths.Combine(remoteDirectory, info.Name);
        string sha = await ComputeFileSha256Async(fullLocal, ct).ConfigureAwait(false);

        FileTransferControl opened = await RequestAsync(new FileTransferControl
        {
            Type = FileTransferControlTypes.UploadOpen,
            Path = remotePath,
            Size = size,
            Overwrite = overwrite,
            Resume = true,
        }, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(opened.Error))
        {
            throw new FileTransferException(opened.ErrorCode ?? "upload_open_failed", opened.Error);
        }
        int transferId = opened.TransferId ?? 0;
        long offset = opened.Offset ?? 0;
        if (transferId <= 0 || offset < 0 || offset > size)
        {
            throw new FileTransferException("protocol_error", "被控端返回无效上传参数");
        }

        var state = new ClientUpload
        {
            TransferId = transferId,
            Size = size,
            SentBytes = offset,
            AckedBytes = offset,
        };
        lock (_gate)
        {
            _uploads[transferId] = state;
        }
        ReportProgress(progress, FileTransferDirection.Upload, remotePath, offset, size);

        bool userCancelled = false;
        try
        {
            await using (var stream = new FileStream(fullLocal, FileMode.Open, FileAccess.Read, FileShare.Read, FileTransferLimits.ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                stream.Seek(offset, SeekOrigin.Begin);
                byte[] buffer = new byte[FileTransferLimits.ChunkSize];
                long pos = offset;
                while (pos < size)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_pause?.IsPaused == true)
                    {
                        await SendCancelAsync(transferId).ConfigureAwait(false);
                        throw new FileTransferException("session_paused", "会话已暂停，上传已取消");
                    }
                    await WaitUploadWindowAsync(state, ct).ConfigureAwait(false);
                    int want = (int)Math.Min(buffer.Length, size - pos);
                    int n = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        throw new FileTransferException("io_error", "读取本地文件提前结束");
                    }
                    byte[] frame = FileTransferWire.BuildData(transferId, pos, buffer.AsSpan(0, n));
                    await _channel.SendAsync(frame, ct).ConfigureAwait(false);
                    pos += n;
                    lock (_gate)
                    {
                        state.SentBytes = pos;
                    }
                    ReportProgress(progress, FileTransferDirection.Upload, remotePath, pos, size);
                }
            }

            await _channel.SendAsync(FileTransferWire.BuildControl(new FileTransferControl
            {
                Type = FileTransferControlTypes.UploadCommit,
                TransferId = transferId,
                Sha256 = sha,
            }), ct).ConfigureAwait(false);

            FileTransferControl result;
            try
            {
                result = await state.Result.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                userCancelled = true;
                await SendCancelAsync(transferId).ConfigureAwait(false);
                throw;
            }
            if (!string.IsNullOrEmpty(result.Error))
            {
                throw new FileTransferException(result.ErrorCode ?? "upload_failed", result.Error);
            }
            ReportProgress(progress, FileTransferDirection.Upload, remotePath, size, size);
            return size;
        }
        catch (OperationCanceledException) when (userCancelled || ct.IsCancellationRequested)
        {
            await SendCancelAsync(transferId).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            await SendCancelAsync(transferId).ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _uploads.Remove(transferId);
            }
            state.WindowPulse.Pulse();
        }
    }

    /// <summary>上传本地文件或目录（目录递归创建远端目录并上传其中的文件，跳过符号链接）。</summary>
    public async Task UploadPathAsync(
        string localPath,
        string remoteDirectory = "",
        bool overwrite = false,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        string full = Path.GetFullPath(localPath);
        if (File.Exists(full))
        {
            await UploadAsync(full, remoteDirectory, overwrite, progress, ct).ConfigureAwait(false);
            return;
        }
        if (!Directory.Exists(full))
        {
            throw new FileTransferException("not_found", "本地路径不存在");
        }
        if (FileTransferPathSafety.IsSymbolicLinkOrReparsePoint(full))
        {
            throw new FileTransferException("symlink_not_allowed", "不允许上传符号链接目录");
        }
        string dirName = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string remoteBase = FileTransferPaths.Combine(remoteDirectory, dirName);
        await CreateDirectoryRecursiveAsync(remoteBase, ct).ConfigureAwait(false);
        foreach (string entry in Directory.EnumerateFileSystemEntries(full))
        {
            ct.ThrowIfCancellationRequested();
            if (FileTransferPathSafety.IsSymbolicLinkOrReparsePoint(entry))
            {
                continue;
            }
            if (Directory.Exists(entry))
            {
                await UploadPathAsync(entry, remoteBase, overwrite, progress, ct).ConfigureAwait(false);
            }
            else
            {
                await UploadAsync(entry, remoteBase, overwrite, progress, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>下载远端文件或目录（目录在本地递归创建并下载其中文件）。</summary>
    public async Task DownloadPathAsync(
        string remotePath,
        string localPath,
        bool overwrite = false,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        remotePath = NormalizeRelative(remotePath);
        FileListResult listing = await ListAsync(remotePath, ct).ConfigureAwait(false);
        if (!listing.Ok)
        {
            // 不是目录则按单个文件下载。
            await DownloadAsync(remotePath, localPath, overwrite, progress, ct).ConfigureAwait(false);
            return;
        }
        // list 成功：按目录处理。
        Directory.CreateDirectory(localPath);
        foreach (FileTransferEntry entry in listing.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string childLocal = Path.Combine(localPath, entry.Name);
            if (entry.IsDirectory)
            {
                await DownloadPathAsync(entry.RelativePath, childLocal, overwrite, progress, ct).ConfigureAwait(false);
            }
            else
            {
                await DownloadAsync(entry.RelativePath, childLocal, overwrite, progress, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task CreateDirectoryRecursiveAsync(string remotePath, CancellationToken ct)
    {
        string normalized = NormalizeRelative(remotePath);
        if (normalized.Length == 0)
        {
            return;
        }
        string[] segments = normalized.Split('/');
        string current = string.Empty;
        foreach (string segment in segments)
        {
            current = current.Length == 0 ? segment : $"{current}/{segment}";
            await CreateDirectoryAsync(current, ct).ConfigureAwait(false);
        }
    }

    private async Task WaitUploadWindowAsync(ClientUpload state, CancellationToken ct)
    {
        while (true)
        {
            lock (_gate)
            {
                if (state.SentBytes - state.AckedBytes < FileTransferLimits.TransferWindowBytes)
                {
                    return;
                }
            }
            await state.WindowPulse.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task HandleControlAsync(FileTransferControl control, CancellationToken ct)
    {
        switch (control.Type)
        {
            case FileTransferControlTypes.Ack:
                HandleAck(control);
                break;
            case FileTransferControlTypes.DownloadEnd:
                await HandleDownloadEndAsync(control).ConfigureAwait(false);
                break;
            case FileTransferControlTypes.UploadResult:
                await HandleUploadResultAsync(control).ConfigureAwait(false);
                break;
            default:
                if (control.Type == FileTransferControlTypes.DownloadOpened &&
                    string.IsNullOrEmpty(control.Error) &&
                    control.TransferId is int openedTransferId && openedTransferId > 0)
                {
                    lock (_gate)
                    {
                        _openingDownloads.Add(openedTransferId);
                    }
                }
                if (!string.IsNullOrEmpty(control.RequestId))
                {
                    TaskCompletionSource<FileTransferControl>? tcs;
                    lock (_gate)
                    {
                        _pendingRequests.TryGetValue(control.RequestId, out tcs);
                    }
                    tcs?.TrySetResult(control);
                }
                break;
        }
    }

    private void HandleAck(FileTransferControl control)
    {
        int transferId = control.TransferId ?? 0;
        long bytes = control.Bytes ?? 0;
        ClientUpload? upload;
        lock (_gate)
        {
            if (!_uploads.TryGetValue(transferId, out upload))
            {
                return;
            }
            if (bytes > upload.AckedBytes && bytes <= upload.Size)
            {
                upload.AckedBytes = bytes;
            }
        }
        upload?.WindowPulse.Pulse();
    }

    private async Task HandleDownloadEndAsync(FileTransferControl control)
    {
        int transferId = control.TransferId ?? 0;
        ClientDownload? download;
        lock (_gate)
        {
            _downloads.TryGetValue(transferId, out download);
        }
        if (download is not null)
        {
            download.End.TrySetResult(control);
            return;
        }
        bool opening;
        lock (_gate)
        {
            opening = _openingDownloads.Contains(transferId);
        }
        if (!opening)
        {
            return;
        }
        // download_opened 刚处理、调用方可能尚未登记下载状态；短暂等待登记。
        for (int i = 0; i < 100 && download is null; i++)
        {
            await Task.Delay(2).ConfigureAwait(false);
            lock (_gate)
            {
                _downloads.TryGetValue(transferId, out download);
                if (download is null && !_openingDownloads.Contains(transferId))
                {
                    return;
                }
            }
        }
        download?.End.TrySetResult(control);
    }

    private async Task HandleUploadResultAsync(FileTransferControl control)
    {
        int transferId = control.TransferId ?? 0;
        ClientUpload? upload;
        lock (_gate)
        {
            _uploads.TryGetValue(transferId, out upload);
        }
        if (upload is null)
        {
            for (int i = 0; i < 20 && upload is null; i++)
            {
                await Task.Delay(2).ConfigureAwait(false);
                lock (_gate)
                {
                    _uploads.TryGetValue(transferId, out upload);
                }
            }
        }
        upload?.Result.TrySetResult(control);
        if (!string.IsNullOrEmpty(control.RequestId))
        {
            TaskCompletionSource<FileTransferControl>? tcs;
            lock (_gate)
            {
                _pendingRequests.TryGetValue(control.RequestId, out tcs);
            }
            tcs?.TrySetResult(control);
        }
    }

    private async Task HandleDataAsync(byte[] frame, CancellationToken ct)
    {
        if (!FileTransferWire.TryParseData(frame, out int transferId, out long offset, out ReadOnlySpan<byte> _))
        {
            return;
        }
        int dataLen = frame.Length - 13;
        ClientDownload? download;
        lock (_gate)
        {
            _downloads.TryGetValue(transferId, out download);
        }
        if (download is null)
        {
            // 仅对正在登记（download_opened 已到、调用方尚未打开本地文件）的传输短暂等待；
            // 已取消/未知传输的数据帧立即丢弃，避免阻塞接收循环。
            bool opening;
            lock (_gate)
            {
                opening = _openingDownloads.Contains(transferId);
            }
            if (!opening)
            {
                return;
            }
            for (int i = 0; i < 150 && download is null; i++)
            {
                await Task.Delay(2, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    _downloads.TryGetValue(transferId, out download);
                    if (download is null && !_openingDownloads.Contains(transferId))
                    {
                        return;
                    }
                }
            }
        }
        if (download is null)
        {
            return;
        }
        lock (download.Gate)
        {
            if (download.Cancelled || offset != download.WrittenBytes)
            {
                download.End.TrySetException(new FileTransferException("protocol_error", "下载数据偏移不一致"));
                return;
            }
        }
        try
        {
            await download.Stream.WriteAsync(frame.AsMemory(13, dataLen), ct).ConfigureAwait(false);
            long written;
            long ackToSend = -1;
            lock (download.Gate)
            {
                download.WrittenBytes += dataLen;
                written = download.WrittenBytes;
                if (written - download.LastAckBytes >= 1024 * 1024)
                {
                    download.LastAckBytes = written;
                    ackToSend = written;
                }
            }
            ReportProgress(download.Progress, FileTransferDirection.Download, download.RemotePath, written, download.TotalSize);
            if (ackToSend >= 0)
            {
                await _channel.SendAsync(FileTransferWire.BuildControl(new FileTransferControl
                {
                    Type = FileTransferControlTypes.Ack,
                    TransferId = transferId,
                    Bytes = ackToSend,
                }), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            lock (download.Gate)
            {
                download.Cancelled = true;
            }
            download.End.TrySetException(new FileTransferException("io_error", ex.Message));
        }
    }

    private async Task<FileTransferControl> RequestAsync(FileTransferControl request, CancellationToken ct)
    {
        if (_pause?.IsPaused == true)
        {
            throw new FileTransferException("session_paused", "会话已暂停");
        }
        string requestId = Guid.NewGuid().ToString("N");
        request.RequestId = requestId;
        var tcs = new TaskCompletionSource<FileTransferControl>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pendingRequests[requestId] = tcs;
        }
        // 发送+等待整体纳入超时：发送被 mux 发送窗口阻塞（慢链路/对端不回 ACK）时也要能超时退出，
        // 否则 UI 会永远停留在"正在加载"。
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(FileTransferLimits.RequestTimeoutSeconds));
        try
        {
            await _channel.SendAsync(FileTransferWire.BuildControl(request), timeoutCts.Token).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FileTransferException("timeout", $"等待被控端响应超时（{FileTransferLimits.RequestTimeoutSeconds} 秒）");
        }
        catch (TimeoutException)
        {
            throw new FileTransferException("timeout", $"等待被控端响应超时（{FileTransferLimits.RequestTimeoutSeconds} 秒）");
        }
        finally
        {
            lock (_gate)
            {
                _pendingRequests.Remove(requestId);
            }
        }
    }

    private async Task SendCancelAsync(int transferId)
    {
        try
        {
            await _channel.SendAsync(FileTransferWire.BuildControl(new FileTransferControl
            {
                Type = FileTransferControlTypes.Cancel,
                TransferId = transferId,
            }), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void FailAllPending()
    {
        lock (_gate)
        {
            foreach (var tcs in _pendingRequests.Values)
            {
                tcs.TrySetException(new ConnectionClosedException());
            }
            _pendingRequests.Clear();
            _openingDownloads.Clear();
            foreach (var download in _downloads.Values)
            {
                download.End.TrySetException(new ConnectionClosedException());
            }
            foreach (var upload in _uploads.Values)
            {
                upload.Result.TrySetException(new ConnectionClosedException());
                upload.WindowPulse.Pulse();
            }
        }
    }

    private static void ReportProgress(IProgress<FileTransferProgress>? progress, FileTransferDirection direction, string path, long bytes, long total)
    {
        if (progress is null)
        {
            return;
        }
        try
        {
            progress.Report(new FileTransferProgress(direction, path, bytes, total));
        }
        catch
        {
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

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string NormalizeRelative(string? path) => (path ?? string.Empty).Replace('\\', '/').TrimEnd('/');

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        _disposeCts.Cancel();
        if (_pause is not null)
        {
            _pause.Changed -= OnPauseChanged;
        }
        FailAllPending();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
