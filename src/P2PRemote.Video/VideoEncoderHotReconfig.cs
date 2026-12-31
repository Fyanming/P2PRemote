using P2PRemote.Video;

namespace P2PRemote.Video;

/// <summary>
/// 编码器运行期热重配能力（可选接口）：码率经 ICodecAPI 即时生效。
/// 帧率不在流中热改（多数 MFT 不支持），由会话层在下一帧前重建编码器生效（见 IVideoSessionRenegotiation）。
/// </summary>
public interface IVideoEncoderHotReconfig
{
    /// <summary>热重配平均码率（bps）；成功返回 true 且 appliedBitsPerSecond 为编码器回读值。</summary>
    bool TrySetBitRate(int bitsPerSecond, out int appliedBitsPerSecond);
}
