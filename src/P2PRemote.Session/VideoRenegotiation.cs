using P2PRemote.Video;

namespace P2PRemote.Session;

/// <summary>video.renegotiate 请求载荷：fps/bitrateKbps 为 null 表示保持该项不变。</summary>
public sealed record VideoRenegotiateRequest(int? Fps, int? BitrateKbps);

/// <summary>video.renegotiate 回执载荷：applied* 为被控端实际生效值；失败时 Ok=false 且保持原参数。</summary>
public sealed record VideoRenegotiateResult(
    bool Ok,
    string? Error,
    int? AppliedFps,
    int? AppliedBitrateKbps);

/// <summary>
/// 视频会话编码参数重新协商能力（可选接口，本地兼容模式由 LocalHostVideoSession 实现）：
/// 码率经编码器 ICodecAPI 热重配（回读为准）；帧率不支持流中修改，加入待重建队列，
/// 在下一帧前按新帧率重建编码器生效；成功后由 Host 请求关键帧保证画面衔接。
/// 服务/助手模式暂未实现，RemoteSessionHost 如实回执失败。
/// </summary>
public interface IVideoSessionRenegotiation
{
    Task<VideoRenegotiateResult> RenegotiateAsync(VideoRenegotiateRequest request, CancellationToken ct = default);
}
