using System.Net;

namespace P2PRemote.Session.Lan;

public sealed record LanPeerInfo(
    string DeviceId,
    IPEndPoint EndPoint,
    string PublicKeyBase64,
    LanAdmissionPolicy Policy,
    bool Busy,
    DateTimeOffset SeenAt);

/// <summary>LAN 发现结果缓存（默认 10 分钟），同一设备再次连接时可直接复用端点/公钥免广播等待。</summary>
public sealed class LanPeerCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LanPeerInfo> _peers = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;

    public LanPeerCache(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? LanConstants.CacheTtl;
    }

    public static LanPeerCache Shared { get; } = new();

    public bool TryGet(string deviceId, out LanPeerInfo info, DateTimeOffset? now = null)
    {
        DateTimeOffset current = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (_peers.TryGetValue(deviceId, out LanPeerInfo? existing))
            {
                if (current - existing.SeenAt <= _ttl)
                {
                    info = existing;
                    return true;
                }
                _peers.Remove(deviceId);
            }
        }
        info = null!;
        return false;
    }

    public void Put(LanPeerInfo info)
    {
        lock (_gate)
        {
            if (info.PublicKeyBase64.Length == 0)
            {
                _peers.Remove(info.DeviceId);
            }
            else
            {
                _peers[info.DeviceId] = info;
            }
        }
    }

    public void Remove(string deviceId)
    {
        lock (_gate)
        {
            _peers.Remove(deviceId);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _peers.Clear();
        }
    }
}
