using System.Text;

namespace P2PRemote.Crypto;

/// <summary>
/// Punch 下发对端身份字段（§9.2.3）。发起方视角（punch）与接收方视角（incoming）字段相同，
/// 但 peer_device_id/peer_identity 与 initiator 不同，server_sig 按收件方视角重新签名。
/// </summary>
public sealed record PunchIdentityFields(
    string MessageType,
    string Session,
    string InitiatorDeviceId,
    string ResponderDeviceId,
    string InitiatorIdentity,
    string ResponderIdentity,
    bool SameOwner,
    string PeerDeviceId,
    string PeerIdentity,
    string PeerIp,
    int PeerPort,
    string RelayHost,
    int RelayPort,
    bool IsInitiator,
    bool E2e,
    long Expires,
    string SigAlg,
    string SigKeyId,
    string ServerSig);

/// <summary>
/// Punch server_sig 规范化与验签（AGENT_OPERATION_ARCH.md §9.2.4）。
/// 规范化字符串（UTF-8，'|' 分隔）：
/// PPE1|v1|&lt;type&gt;|&lt;session&gt;|&lt;initiator_device_id&gt;|&lt;responder_device_id&gt;|&lt;initiator_identity&gt;|&lt;responder_identity&gt;|&lt;same_owner&gt;|&lt;peer_device_id&gt;|&lt;peer_identity&gt;|&lt;peer_ip&gt;|&lt;peer_port&gt;|&lt;relay_host&gt;|&lt;relay_port&gt;|&lt;initiator&gt;|&lt;e2e&gt;|&lt;expires&gt;
/// </summary>
public static class PunchIdentityVerifier
{
    public const string SigAlgEd25519 = "ed25519";
    public const string Base64UrlPadded = ""; // 签名/公钥统一 base64url 无填充

    public static string BuildCanonicalString(PunchIdentityFields f)
    {
        var sb = new StringBuilder(512);
        sb.Append("PPE1|v1|");
        sb.Append(f.MessageType).Append('|');
        sb.Append(f.Session).Append('|');
        sb.Append(f.InitiatorDeviceId).Append('|');
        sb.Append(f.ResponderDeviceId).Append('|');
        sb.Append(f.InitiatorIdentity).Append('|');
        sb.Append(f.ResponderIdentity).Append('|');
        sb.Append(f.SameOwner ? "1" : "0").Append('|');
        sb.Append(f.PeerDeviceId).Append('|');
        sb.Append(f.PeerIdentity).Append('|');
        sb.Append(f.PeerIp).Append('|');
        sb.Append(f.PeerPort.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('|');
        sb.Append(f.RelayHost).Append('|');
        sb.Append(f.RelayPort.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('|');
        sb.Append(f.IsInitiator ? "true" : "false").Append('|');
        sb.Append(f.E2e ? "true" : "false").Append('|');
        sb.Append(f.Expires.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    /// <summary>用内置 Punch 公钥表（sig_key_id → base64url Ed25519 公钥）验签；未知 key_id 或验签失败返回 false。</summary>
    public static bool VerifyCanonical(PunchIdentityFields f, IReadOnlyDictionary<string, string> punchPublicKeys)
    {
        if (!string.Equals(f.SigAlg, SigAlgEd25519, StringComparison.Ordinal))
        {
            return false;
        }
        if (string.IsNullOrEmpty(f.SigKeyId) || !punchPublicKeys.TryGetValue(f.SigKeyId, out string? pubKey))
        {
            return false;
        }
        string canonical = BuildCanonicalString(f);
        byte[] message = Encoding.UTF8.GetBytes(canonical);
        return DeviceIdentity.VerifyBase64Url(pubKey, message, f.ServerSig);
    }
}
