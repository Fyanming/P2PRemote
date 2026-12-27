using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace P2PRemote.Session.Clipboard;

public enum ClipboardContentKind : byte
{
    Text = 1,
    Png = 2,
}

/// <summary>被控端剪贴板接收策略。</summary>
public enum ClipboardHostPolicy
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

/// <summary>剪贴板协议硬限制（已批准规格）。</summary>
public static class ClipboardLimits
{
    public const int MaxTextBytes = 1024 * 1024; // 1 MiB
    public const int MaxPngBytes = 8 * 1024 * 1024; // 8 MiB
    public const long MaxPngPixels = 16_000_000;
    public const int MaxPngSide = 8192;
    public const int ChunkSize = 64 * 1024; // 64 KiB
    public const int MaxConcurrentReassemblies = 2;
    public const int ReassemblyTimeoutMs = 10_000;
    public const int DedupLruCapacity = 256;
    public const int DedupTtlMs = 10 * 60 * 1000;
    public const int MaxSourceDeviceIdChars = 64;
}

public sealed class ClipboardPayload
{
    public ClipboardContentKind Kind { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
    public bool IsSensitive { get; init; }

    public string? Text => Kind == ClipboardContentKind.Text ? Encoding.UTF8.GetString(Data) : null;

    public static ClipboardPayload FromText(string text, bool isSensitive = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ClipboardPayload
        {
            Kind = ClipboardContentKind.Text,
            Data = Encoding.UTF8.GetBytes(text),
            IsSensitive = isSensitive,
        };
    }

    public static ClipboardPayload FromPng(byte[] png, bool isSensitive = false)
    {
        ArgumentNullException.ThrowIfNull(png);
        ClipboardValidation.TryParsePngHeader(png, out int w, out int h, out _);
        return new ClipboardPayload
        {
            Kind = ClipboardContentKind.Png,
            Data = png,
            Width = w,
            Height = h,
            IsSensitive = isSensitive,
        };
    }
}

/// <summary>发送给主机策略确认的摘要信息（不含完整内容；敏感内容不提供文本预览）。</summary>
public sealed record ClipboardOffer(
    Guid ClipboardId,
    string SourceDeviceId,
    ClipboardContentKind Kind,
    int SizeBytes,
    int Width,
    int Height,
    bool IsSensitive,
    string? Preview);

public enum ClipboardSendStatus
{
    Sent = 0,
    Duplicate = 1,
    Rejected = 2,
    SkippedSensitive = 3,
    Invalid = 4,
}

public sealed record ClipboardSendResult(ClipboardSendStatus Status, Guid ClipboardId, string? Reason = null)
{
    public bool Ok => Status is ClipboardSendStatus.Sent or ClipboardSendStatus.Duplicate;
}

public sealed class ClipboardSessionOptions
{
    public ClipboardHostPolicy? Policy { get; init; }
    public bool SameAccount { get; init; } = true;
    /// <summary>自动同步是否允许发送敏感内容（默认 false；显式手动发送不受限）。</summary>
    public bool AllowSensitiveAutoSend { get; init; }
    public int ReassemblyTimeoutMs { get; init; } = ClipboardLimits.ReassemblyTimeoutMs;
    public int DedupCapacity { get; init; } = ClipboardLimits.DedupLruCapacity;
    public int DedupTtlMs { get; init; } = ClipboardLimits.DedupTtlMs;
    public int HandshakeTimeoutMs { get; init; } = 60_000;
    public int CompleteTimeoutMs { get; init; } = 120_000;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

public static class ClipboardValidation
{
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool TryValidate(ClipboardPayload payload, out string error, out int width, out int height)
    {
        width = payload.Width;
        height = payload.Height;
        if (payload.Data is null || payload.Data.Length == 0)
        {
            error = "内容为空";
            return false;
        }

        switch (payload.Kind)
        {
            case ClipboardContentKind.Text:
                if (payload.Data.Length > ClipboardLimits.MaxTextBytes)
                {
                    error = $"文本超过 {ClipboardLimits.MaxTextBytes} 字节上限";
                    return false;
                }
                try
                {
                    _ = StrictUtf8.GetString(payload.Data);
                }
                catch (DecoderFallbackException)
                {
                    error = "文本不是合法的 UTF-8";
                    return false;
                }
                error = string.Empty;
                return true;

            case ClipboardContentKind.Png:
                return TryValidatePng(payload.Data, out error, out width, out height);

            default:
                error = "未知剪贴板内容类型";
                return false;
        }
    }

    public static bool TryValidatePng(byte[] png, out string error, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (png.Length > ClipboardLimits.MaxPngBytes)
        {
            error = $"PNG 超过 {ClipboardLimits.MaxPngBytes} 字节上限";
            return false;
        }
        if (!TryParsePngHeader(png, out width, out height, out error))
        {
            return false;
        }
        if (width <= 0 || height <= 0 || width > ClipboardLimits.MaxPngSide || height > ClipboardLimits.MaxPngSide)
        {
            error = $"PNG 单边超过 {ClipboardLimits.MaxPngSide} 或尺寸非法";
            return false;
        }
        if ((long)width * height > ClipboardLimits.MaxPngPixels)
        {
            error = $"PNG 像素数超过 {ClipboardLimits.MaxPngPixels}";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static bool TryParsePngHeader(byte[] png, out int width, out int height, out string error)
    {
        width = 0;
        height = 0;
        error = string.Empty;
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            error = "不是有效的 PNG";
            return false;
        }
        // 第一个块必须是 IHDR（长度 13，类型 IHDR），宽高为大端 32 位。
        uint chunkLength = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(8, 4));
        if (chunkLength != 13 || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            error = "PNG 缺少 IHDR";
            return false;
        }
        uint w = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4));
        uint h = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4));
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue)
        {
            error = "PNG 宽高非法";
            return false;
        }
        width = (int)w;
        height = (int)h;
        return true;
    }

    public static byte[] ComputeSha256(byte[] data) => SHA256.HashData(data);
}

/// <summary>敏感内容识别：调用方可直接标记 IsSensitive；自动同步时默认不发送敏感内容。</summary>
public static class ClipboardSensitiveDetector
{
    private static readonly Regex SecretAssignment = new(
        @"(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|private[_-]?key)\s*[:=]\s*\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled);

    private static readonly Regex PrivateKeyBlock = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.Compiled);

    private static readonly Regex LongDigits = new(
        @"(?:\d[ -]?){13,19}",
        RegexOptions.Compiled);

    public static bool IsSensitive(ClipboardPayload payload)
    {
        if (payload.IsSensitive)
        {
            return true;
        }
        if (payload.Kind != ClipboardContentKind.Text)
        {
            return false;
        }
        string text;
        try
        {
            text = Encoding.UTF8.GetString(payload.Data);
        }
        catch
        {
            return false;
        }
        return IsSensitiveText(text);
    }

    public static bool IsSensitiveText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        if (PrivateKeyBlock.IsMatch(text) || SecretAssignment.IsMatch(text) || Jwt.IsMatch(text))
        {
            return true;
        }
        if (text.Length <= 256)
        {
            foreach (Match match in LongDigits.Matches(text))
            {
                string digits = new(match.Value.Where(char.IsDigit).ToArray());
                if (digits.Length is >= 13 and <= 19 && PassesLuhn(digits))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool PassesLuhn(string digits)
    {
        int sum = 0;
        bool alternate = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int n = digits[i] - '0';
            if (alternate)
            {
                n *= 2;
                if (n > 9)
                {
                    n -= 9;
                }
            }
            sum += n;
            alternate = !alternate;
        }
        return sum % 10 == 0;
    }
}

/// <summary>基于 clipboardId + SHA-256 + sourceDeviceId 的去重缓存（LRU 256 条 / 10 分钟）。</summary>
public sealed class ClipboardDeduplicator
{
    private sealed class Entry
    {
        public required string Key;
        public long ExpiresAtMs;
    }

    private readonly int _capacity;
    private readonly long _ttlMs;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly object _gate = new();

    public ClipboardDeduplicator(int capacity = ClipboardLimits.DedupLruCapacity, int ttlMs = ClipboardLimits.DedupTtlMs, TimeProvider? timeProvider = null)
    {
        _capacity = Math.Max(1, capacity);
        _ttlMs = Math.Max(1, ttlMs);
        _time = timeProvider ?? TimeProvider.System;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                PurgeExpiredLocked();
                return _map.Count;
            }
        }
    }

    /// <summary>检查组合是否已存在（不插入）。</summary>
    public bool Contains(Guid clipboardId, string sha256Hex, string sourceDeviceId)
    {
        string key = $"{clipboardId:N}:{sha256Hex}:{sourceDeviceId}";
        lock (_gate)
        {
            long now = NowMs();
            PurgeExpiredLocked(now);
            return _map.ContainsKey(key);
        }
    }

    /// <summary>返回 true 表示该组合近期已处理过（重复）。未重复时插入并刷新 TTL。</summary>
    public bool ContainsOrAdd(Guid clipboardId, string sha256Hex, string sourceDeviceId)
    {
        string key = $"{clipboardId:N}:{sha256Hex}:{sourceDeviceId}";
        lock (_gate)
        {
            long now = NowMs();
            PurgeExpiredLocked(now);
            if (_map.TryGetValue(key, out var node))
            {
                node.Value.ExpiresAtMs = now + _ttlMs;
                _lru.Remove(node);
                _lru.AddFirst(node);
                return true;
            }
            var added = new LinkedListNode<Entry>(new Entry { Key = key, ExpiresAtMs = now + _ttlMs });
            _lru.AddFirst(added);
            _map[key] = added;
            while (_map.Count > _capacity)
            {
                var last = _lru.Last;
                if (last is null)
                {
                    break;
                }
                _lru.RemoveLast();
                _map.Remove(last.Value.Key);
            }
            return false;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private void PurgeExpiredLocked(long? nowOverride = null)
    {
        long now = nowOverride ?? NowMs();
        while (_lru.Last is { } last && last.Value.ExpiresAtMs <= now)
        {
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
        }
    }
}
