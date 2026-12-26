using System.Net;

namespace P2PRemote.Session.PortMapping;

public static class PortMappingLimits
{
    public const int MaxMappingsPerSession = 16;
    public const int MaxStreamsPerMapping = 16;
    public const int MaxStreamsPerSession = 64;
    public const int MaxChunkBytes = 16 * 1024; // 16 KiB
    public const int StreamWindowBytes = 256 * 1024; // 256 KiB
    public const int TargetConnectTimeoutMs = 5000; // 5 秒
    public const int OpenResultTimeoutMs = 10_000;
    public const string DefaultLoopbackHost = "127.0.0.1";
}

public enum PortMappingStatus
{
    Disabled = 0,
    Listening = 1,
    Error = 2,
}

public sealed record PortMappingDefinition
{
    public string LocalHost { get; init; } = PortMappingLimits.DefaultLoopbackHost;
    public int LocalPort { get; init; }
    public string TargetHost { get; init; } = PortMappingLimits.DefaultLoopbackHost;
    public int TargetPort { get; init; }
    public bool Enabled { get; init; } = true;
    /// <summary>非回环监听/目标需显式授权；仍需对端白名单/策略允许。</summary>
    public bool ExplicitNonLoopbackAuthorization { get; init; }
    public string? Label { get; init; }
}

public sealed class PortMappingInfo
{
    public required string MappingId { get; init; }
    public required PortMappingDefinition Definition { get; init; }
    public required PortMappingStatus Status { get; init; }
    public int BoundLocalPort { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public int ActiveStreams { get; init; }
    public long TotalStreams { get; init; }
    public long BytesUp { get; init; }
    public long BytesDown { get; init; }
}

public sealed class PortMappingClientOptions
{
    public bool AllowNonLoopbackListen { get; init; }
    public IReadOnlyList<string> AllowedListenHosts { get; init; } = Array.Empty<string>();
}

public sealed class PortMappingHostOptions
{
    public bool AllowNonLoopbackTargets { get; init; }
    public IReadOnlyList<string> AllowedTargetHosts { get; init; } = Array.Empty<string>();
    public int TargetConnectTimeoutMs { get; init; } = PortMappingLimits.TargetConnectTimeoutMs;
}

public sealed class PortMappingException : Exception
{
    public PortMappingException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

public static class PortMappingAddresses
{
    public static string NormalizeHost(string? host)
    {
        string trimmed = (host ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return PortMappingLimits.DefaultLoopbackHost;
        }
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            trimmed = trimmed[1..^1];
        }
        return trimmed;
    }

    public static bool IsLoopbackHost(string? host)
    {
        string normalized = NormalizeHost(host);
        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IPAddress.TryParse(normalized, out IPAddress? address) && IPAddress.IsLoopback(address);
    }

    public static bool IsValidTargetPort(int port) => port is > 0 and <= 65535;

    public static bool IsValidListenPort(int port) => port is >= 0 and <= 65535;

    public static IPAddress ResolveListenAddress(string? host)
    {
        string normalized = NormalizeHost(host);
        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }
        if (!IPAddress.TryParse(normalized, out IPAddress? address))
        {
            throw new FormatException($"监听地址非法: {host}");
        }
        return address;
    }

    public static bool WhitelistContains(IReadOnlyList<string> whitelist, string? host)
    {
        string normalized = NormalizeHost(host);
        foreach (string item in whitelist)
        {
            if (NormalizeHost(item).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (IPAddress.TryParse(NormalizeHost(item), out IPAddress? a) &&
                IPAddress.TryParse(normalized, out IPAddress? b) &&
                a.Equals(b))
            {
                return true;
            }
        }
        return false;
    }
}
