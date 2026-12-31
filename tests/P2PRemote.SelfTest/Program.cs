using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using P2PRemote.Session;
using P2PRemote.Session.Display;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Presence;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.SelfTest;

internal static class Program
{
    private static int _failed;
    private static readonly List<string> Failures = new();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        bool quick = args.Contains("--quick");
        Console.WriteLine("=== P2PRemote 跨平台自测 (M1 传输 / M2 合成管线 / M2c 回环) ===");
        Console.WriteLine($"运行时: {Environment.Version}, OS: {Environment.OSVersion}, 快速模式: {quick}");
        Console.WriteLine("说明: 本自测不涉及 DXGI / Media Foundation（Windows 专有，需在 Windows 上运行 P2PRemote.Client）。");
        Console.WriteLine();

        await Run("CRC32C 已知向量", TestCrc32C);
        await Run("Ed25519 RFC 8032 签名/验签", TestEd25519);
        await Run("Packet 编解码与 CRC 校验", TestPacketCodec);
        await Run("Annex-B 转换与 SPS/PPS 补齐", TestAnnexB);
        await Run("视频帧协议序列化/反序列化", TestVideoFrameProtocol);

        await Run("ARQ 握手与多信道有序传输（无丢包）", TestArqOrderedNoLoss);
        await Run("ARQ 丢包/乱序/重复下可靠传输", () => TestArqLossy(quick));
        await Run("ARQ 超大消息（> 拥塞窗口）背压与重组", TestLargeMessage);
        await Run("中继承载（RelayDatagramLink + 假中继服务）", TestRelayLoopback);
        await Run("TCP 中继承载（TcpRelayStreamLink + 假 TCP 中继服务）", TestTcpRelayLoopback);
        await Run("中继默认关闭：RelayEnabled=false 打洞失败抛 RELAY_DISABLED 且不触达中继", TestRelayDisabledNegotiator);
        await Run("合成视频管线回环（无丢包）", () => TestSyntheticPipeline(lossRate: 0, frames: quick ? 8 : 20));
        await Run("合成视频管线回环（3% 丢包 + 乱序 + 重复）", () => TestSyntheticPipeline(lossRate: 0.03, frames: quick ? 10 : 25));
        await Run("mux 信道表与并发消息原子性", FeatureTests.TestChannelTableAndConcurrentSend);
        await Run("剪贴板校验/去重/敏感识别", FeatureTests.TestClipboardValidationAndDedup);
        await Run("剪贴板会话（双向文本/PNG/策略/分片/超时/去重）", FeatureTests.TestClipboardSession);
        await Run("文件传输端到端（浏览/断点/覆盖/取消/路径安全）", FeatureTests.TestFileTransferEndToEnd);
        await Run("文件传输权限与大小/数量限额", FeatureTests.TestFileTransferLimits);
        await Run("端口映射端到端（多映射/限额/非回环授权）", FeatureTests.TestPortMappingEndToEnd);
        await Run("命令行信道 4 分帧与校验（全类型回环/非法帧/超限）", FeatureTests.TestShellWireAndFraming);
        await Run("远程命令行端到端（open/stdin/stdout/stderr/kill/重开/断连清理）", FeatureTests.TestShellSessionEndToEnd);
        await Run("远程命令行策略闸门（Off/Ask 确认与拒绝）", FeatureTests.TestShellPolicyGate);
        await Run("暂停模块语义：文件传输/端口映射拒绝新流并取消进行中、恢复可用", FeatureTests.TestModulesPauseRejectAndCancel);
        await Run("LAN 发现/TOFU/密码准入/直连（单机回环 47820）", TestLanDirectEndToEnd);
        await Run("LAN 同 device_id 双角色 + 同账号 token 直连（回归）", TestLanDualRoleSameAccountToken);
        await Run("LAN 被拒/忙/公钥不一致/策略 Off 不回退", TestLanRejections);
        await Run("LAN 发现缓存 10 分钟", TestLanCacheTtl);
        await Run("控制信道显示控制请求/回执/临时模式恢复", TestDisplayControlSession);
        await Run("控制信道编码参数重新协商（帧率/码率/截屏快照）", TestVideoRenegotiateSession);
        await Run("控制信道缩放/协商/多屏消息 ARQ 分帧完整性", TestDisplayProtocolFraming);
        await Run("首帧等待状态机（8s/15s/继续等待/失败/竞态）", FirstFrameWaitTests.TestStateMachine);
        await Run("首帧等待状态机边界/竞态/防重触发（补充）", FirstFrameWaitTests.TestEdgesAndRaces);
        await Run("输入事件协议序列化与边界校验", InputTests.TestInputEventValidation);
        await Run("输入信道 2 端到端收发与消息边界校验", InputTests.TestInputChannelEndToEnd);
        await Run("输入发送移动合并限速与顺序", InputTests.TestInputSenderCoalescing);
        await Run("输入控制端闸门/暂停释放/快捷键开关", InputTests.TestInputControllerGateAndRelease);
        await Run("输入被控端注入会话（暂停释放按键/权限/非法消息/不记内容）", InputTests.TestInputHostSession);
        await Run("输入被控端暂停释放鼠标键与晚到 keyup 处理", InputTests.TestInputHostPauseReleasesMouseAndLateKeyUp);
        await Run("中继在线信标/探测（上线可见/下线判定/快速重启/去抖与 TTL）", TestRelayPresence);
        await Run("Host 配置/策略解析与持久化", HostAgentTests.TestHostConfigAndPolicy);
        await Run("HostAgent LAN 选项携带同账号 AccountToken（回归）", HostAgentTests.TestHostAgentLanOptionsIncludeAccountToken);
        await Run("Host 会话整合端到端（视频/剪贴板/文件/端口映射/输入/显示）", HostAgentTests.TestHostSessionRunnerEndToEnd);
        await Run("开机自启控制协议扩展（client_hello/desktop_state/input.sas/error.code）", AutostartTests.TestControlProtocolExtensions);
        await Run("首帧等待状态机桌面等待态（不超时/切换/恢复）", AutostartTests.TestFirstFrameWaitDesktopState);
        await Run("助手 IPC 帧/视频/剪贴板载荷编解码与校验", AutostartTests.TestHelperPipeCodec);
        await Run("服务-助手桌面状态流转（等待→active→切换→恢复+SAS）", AutostartTests.TestHostDesktopStateFlow);
        await Run("AUTO-01 同世代桌面切换合并/active→active 恢复（新 desktop_state/hello/视频）", AutostartTests.TestCoalescedDesktopSwitchRecovery);
        await Run("旧控制端无桌面收到明确 error 后断开（不黑屏）", AutostartTests.TestLegacyClientRejectedWithoutDesktop);
        await Run("AUTO-10 DisplayControlEnabled=false 服务/策略拒绝显示控制", AutostartTests.TestDisplayControlDisabledPolicy);
        await Run("AUTO-24 旧控制端连新 Host active 兼容（hello v1、无 desktop_state 扩展）", AutostartTests.TestLegacyClientActiveCompat);
        await Run("TLS 固定：自签名 HTTPS SPKI 指纹匹配/不匹配（base64/hex）", UpdateTrustTests.TestTlsPinningSelfSignedHttps);
        await Run("清单 Ed25519 签名校验/篡改/未知 key/多 key 轮换/expires_at 过期", UpdateTrustTests.TestManifestSignatureAndExpiry);
        await Run("更新清单解析/HTTPS 强制/SemVer 比较", UpdateTests.TestManifestParsingAndHttpsOnly);
        await Run("更新包下载 SHA-256 校验失败拒绝与重试", UpdateTests.TestClientDownloadVerifyAndFailure);
        await Run("更新协调器下载重试/安装前钩子/失败恢复", UpdateTests.TestCoordinatorDownloadRetryAndInstallHook);
        await Run("AUTO-02 更新协调器服务更新联动（先服务后 GUI/失败中止恢复）", UpdateTests.TestCoordinatorServiceUpdaterIntegration);
        await Run("更新协调器强制自动安装/匿名 install_id 持久化", UpdateTests.TestCoordinatorForcedAutoInstallAndInstallId);
        await Run("强制更新下载校验失败恢复会话（先暂停再下载，失败 session.resume）", UpdateTests.TestForcedDownloadFailureRestoresSession);
        await Run("单文件自替换换位/健康确认/失败回滚", UpdateTests.TestSelfReplaceEngineHealthyAndRollback);
        await Run("单文件自替换回滚失败上报/保留证据/禁止重启坏版本", UpdateTests.TestSelfReplaceRollbackFailedNoRestart);
        await Run("跨进程更新锁与换位 journal 启动对账恢复", UpdateTests.TestUpdateLockAndJournalRecovery);
        await Run("辅助进程可信 job 校验（路径/令牌/父进程/参数白名单）", UpdateTests.TestJobSecurityValidation);
        await Run("安装预检与多会话 resume 交接（TTL/Touch/TryTakeAll）", UpdateTests.TestPrecheckAndResumeStore);
        await Run("更新健康确认参数写入与剥离", UpdateTests.TestHealthArguments);
        await Run("会话暂停/恢复（session.pause/paused/resume + 视频/输入暂停）", SessionPauseTests.TestSessionPauseResumeAndHostUpdating);
        await Run("被控端发起暂停与 downloading/applying/resume/bye 更新状态", SessionPauseTests.TestHostInitiatedPauseAndUpdatingStates);
        await Run("暂停 ack 按 resumeId 隔离/校验 Accepted/禁止假成功", SessionPauseTests.TestPauseAckResumeIdIsolation);
        await Run("被控端更新通知（session.updating + bye updating）与剪贴板暂停闸门", SessionPauseTests.TestClipboardPauseGate);
        await Run("诊断脱敏/错误码映射", DiagnosticsTests.TestMasking);
        await Run("诊断导出（zip/manifest/脱敏/排除私钥）", DiagnosticsTests.TestExporter);
        await Run("v0.2.5 LAN 状态显性提示/超时预算常量", LanV025Tests.TestLanEffectiveState);
        await Run("v0.2.5 UDP 独占绑定冲突与错误码", LanV025Tests.TestExclusiveBindConflict);
        await Run("v0.2.5 ARQ/Relay/Ask 超时错误码区分", LanV025Tests.TestTimeoutAndHostErrorMapping);
        await Run("v0.2.5 GUI 滚动文本日志与脱敏", LanV025Tests.TestRollingTextLog);
        await Run("UI 支撑：快捷键模型解析/冲突检测", UiSupportTests.TestShortcutGesture);
        await Run("UI 支撑：设备元数据本地持久化", UiSupportTests.TestDeviceLocalStore);
        await Run("UI 支撑：扩展 API 客户端（契约/鉴权/离线降级标记）", UiSupportTests.TestApiClient);
        await Run("信道 6 音频帧编解码（0x10/0x11/0x12 与非法帧拒绝）", ControlAudioTests.TestAudioWireFraming);
        await Run("JitterBuffer 防抖启动/上限丢帧/欠载统计", ControlAudioTests.TestJitterBuffer);
        await Run("信道 6 音频回传端到端（假采集源分帧/状态帧/音量元数据/停止语义）", ControlAudioTests.TestAudioHostClientLoopback);
        await Run("音频/静音/键鼠锁/隐私屏信令状态机（含看门狗强制释放与会话结束还原）", ControlAudioTests.TestControlSignalingStateMachines);
        await Run("音频/静音/键鼠锁/隐私屏策略关闭明确拒绝（不伪造成功）", ControlAudioTests.TestControlSignalingPolicyDisabled);
        await Run("键鼠锁控制器看门狗（心跳刷新保持/超时强制释放）", ControlAudioTests.TestHostInputLockControllerWatchdog);
        await Run("鼠标模式触控映射（按下/拖动/抬起→左键，悬停与滚轮丢弃）", ControlAudioTests.TestMouseModeTouchMapping);
        await Run("HostConfig 音频/静音/键鼠锁/隐私屏策略默认值与归一化", ControlAudioTests.TestHostConfigFeaturePolicies);
        await Run("RustDeskIdd 协议常量（IOCTL/GUID/能力位与 C 参考实现一致）", RustDeskIddTests.TestProtocolConstants);
        await Run("RustDeskIdd PlugIn 负载（24 字节布局/容器 GUID/状态错误码）", RustDeskIddTests.TestPlugInPayload);
        await Run("RustDeskIdd PlugOut/模式列表负载（8+12n 字节/空模式拒绝）", RustDeskIddTests.TestPlugOutAndModesPayload);

        Console.WriteLine();
        if (_failed == 0)
        {
            Console.WriteLine("全部自测通过。");
            return 0;
        }
        Console.WriteLine($"失败 {_failed} 项:");
        foreach (var f in Failures)
        {
            Console.WriteLine("  - " + f);
        }
        return 1;
    }

    private static async Task Run(string name, Func<Task> test)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await test();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static async Task TestCrc32C()
    {
        uint crc = Crc32C.Compute("123456789"u8);
        Assert(crc == 0xE3069283u, $"CRC32C 向量错误: {crc:X8}");
        Assert(Crc32C.Compute(ReadOnlySpan<byte>.Empty) == 0u, "空数据 CRC 应为 0");
        await Task.CompletedTask;
    }

    private static async Task TestEd25519()
    {
        byte[] seed1 = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        byte[] pub1 = Ed25519.GetPublicKey(seed1);
        Assert(Convert.ToHexString(pub1).Equals("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", StringComparison.OrdinalIgnoreCase),
            $"Ed25519 公钥向量1不匹配: {Convert.ToHexString(pub1)}");
        byte[] sig1 = Ed25519.Sign(seed1, ReadOnlySpan<byte>.Empty);
        Assert(Convert.ToHexString(sig1).Equals("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b", StringComparison.OrdinalIgnoreCase),
            $"Ed25519 签名向量1不匹配: {Convert.ToHexString(sig1)}");
        Assert(Ed25519.Verify(pub1, ReadOnlySpan<byte>.Empty, sig1), "Ed25519 验签向量1失败");

        byte[] seed2 = Convert.FromHexString("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb");
        byte[] pub2 = Ed25519.GetPublicKey(seed2);
        Assert(Convert.ToHexString(pub2).Equals("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c", StringComparison.OrdinalIgnoreCase),
            $"Ed25519 公钥向量2不匹配: {Convert.ToHexString(pub2)}");
        byte[] msg = { 0x72 };
        byte[] sig2 = Ed25519.Sign(seed2, msg);
        Assert(Convert.ToHexString(sig2).Equals("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00", StringComparison.OrdinalIgnoreCase),
            $"Ed25519 签名向量2不匹配: {Convert.ToHexString(sig2)}");
        Assert(Ed25519.Verify(pub2, msg, sig2), "Ed25519 验签向量2失败");

        byte[] tampered = (byte[])sig2.Clone();
        tampered[10] ^= 0x01;
        Assert(!Ed25519.Verify(pub2, msg, tampered), "篡改签名未被拒绝");
        Assert(!Ed25519.Verify(pub2, new byte[] { 0x73 }, sig2), "错误消息未被拒绝");
        Assert(!Ed25519.Verify(pub1, msg, sig2), "错误公钥未被拒绝");
        await Task.CompletedTask;
    }

    private static async Task TestPacketCodec()
    {
        byte[] payload = new byte[1000];
        new Random(1).NextBytes(payload);
        byte[] packet = PacketCodec.BuildDataPacket(0x11223344, MuxChannelIds.Video, 7, PacketFlags.FirstFragment | PacketFlags.LastFragment, payload);
        Assert(packet.Length == TransportConstants.HeaderSize + payload.Length, "包长度错误");
        Assert(PacketCodec.TryParse(packet, out var header, out var parsed), "解析有效包失败");
        Assert(header.Type == PacketType.Data && header.Channel == MuxChannelIds.Video && header.Seq == 7, "包头字段错误");
        Assert(header.SessionId == 0x11223344, "sessionId 错误");
        Assert(parsed.SequenceEqual(payload), "负载不一致");

        byte[] corrupt = (byte[])packet.Clone();
        corrupt[100] ^= 0x5A;
        Assert(!PacketCodec.TryParse(corrupt, out _, out _), "损坏包未被 CRC 拒绝");

        byte[] truncated = packet[..^1];
        Assert(!PacketCodec.TryParse(truncated, out _, out _), "截断包未被拒绝");

        byte[] badMagic = (byte[])packet.Clone();
        badMagic[0] = 0;
        Assert(!PacketCodec.TryParse(badMagic, out _, out _), "错误魔数未被拒绝");

        bool tooLargeRejected = false;
        try
        {
            PacketCodec.BuildDataPacket(1, 0, 0, PacketFlags.None, new byte[TransportConstants.MaxPayloadSize + 1]);
        }
        catch (ArgumentOutOfRangeException)
        {
            tooLargeRejected = true;
        }
        Assert(tooLargeRejected, "超长分片应被拒绝");
        await Task.CompletedTask;
    }

    private static async Task TestAnnexB()
    {
        byte[] sps = { 0x67, 0x42, 0x00, 0x1E, 0xAA };
        byte[] pps = { 0x68, 0xCE, 0x3C, 0x80 };
        byte[] idr = { 0x65, 0x88, 0x84, 0x01, 0x02 };
        byte[] avcc = BuildAvcc(sps, pps, idr);

        Assert(AnnexB.LooksLikeAvcc(avcc), "应识别为 AVCC");
        byte[] annex = AnnexB.ToAnnexB(avcc);
        Assert(AnnexB.HasStartCode(annex), "转换后应为 Annex-B");
        Assert(AnnexB.ContainsIdr(annex), "应检测到 IDR");
        Assert(AnnexB.ContainsNalType(annex, 7) && AnnexB.ContainsNalType(annex, 8), "应包含 SPS/PPS");
        Assert(!AnnexB.LooksLikeAvcc(annex), "Annex-B 不应识别为 AVCC");

        // 仅 IDR、缺少 SPS/PPS 的关键帧，需要从 sequence header 补齐。
        byte[] idrOnly = BuildAvcc(idr);
        byte[] sequenceHeader = BuildAvcc(sps, pps);
        byte[] normalized = AnnexB.Normalize(idrOnly, sequenceHeader, keyFrame: true);
        Assert(AnnexB.ContainsNalType(normalized, 7) && AnnexB.ContainsNalType(normalized, 8) && AnnexB.ContainsIdr(normalized),
            "关键帧未补齐 SPS/PPS");

        // 非关键帧不补参数集。
        byte[] pFrame = BuildAvcc(new byte[] { 0x41, 0x9A, 0x01 });
        byte[] normalizedP = AnnexB.Normalize(pFrame, sequenceHeader, keyFrame: false);
        Assert(!AnnexB.ContainsNalType(normalizedP, 7), "非关键帧不应补 SPS");

        // Annex-B 输入本身已含 SPS/PPS，不应重复补齐。
        byte[] already = AnnexB.Normalize(annex, sequenceHeader, keyFrame: true);
        Assert(already.Length == annex.Length, "已有 SPS/PPS 时不应重复前置");
        await Task.CompletedTask;
    }

    private static byte[] BuildAvcc(params byte[][] nals)
    {
        using var ms = new MemoryStream();
        foreach (var nal in nals)
        {
            byte[] len = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)nal.Length);
            ms.Write(len);
            ms.Write(nal);
        }
        return ms.ToArray();
    }

    private static async Task TestVideoFrameProtocol()
    {
        var frame = new EncodedVideoFrame
        {
            Codec = VideoCodec.H264,
            Flags = VideoFrameFlags.KeyFrame,
            Width = 3840,
            Height = 2160,
            Sequence = 42,
            PtsUs = 123_456_789,
            Payload = new byte[] { 0, 0, 0, 1, 0x65, 1, 2, 3 },
        };
        byte[] wire = VideoFrameProtocol.Serialize(frame);
        var parsed = VideoFrameProtocol.Deserialize(wire);
        Assert(parsed.Width == 3840 && parsed.Height == 2160 && parsed.Sequence == 42 && parsed.PtsUs == 123_456_789, "帧头字段错误");
        Assert(parsed.Codec == VideoCodec.H264 && parsed.IsKeyFrame && parsed.Payload.SequenceEqual(frame.Payload), "帧负载/标志错误");

        bool rejected = false;
        try
        {
            VideoFrameProtocol.Deserialize(wire[..^2]);
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }
        Assert(rejected, "截断的视频帧应被拒绝");
        await Task.CompletedTask;
    }

    private static async Task TestArqOrderedNoLoss()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);

        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;
        Assert(client.IsConnected && server.IsConnected, "连接未建立");

        const int count = 100;
        var sendTask = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                byte[] payload = MakePayload(i, 100 + (i * 137) % 4000);
                await client.SendMessageAsync(MuxChannelIds.Control, payload);
            }
            // 信道 1 同时发大一点的消息
            for (int i = 0; i < 5; i++)
            {
                await client.SendMessageAsync(MuxChannelIds.Video, MakePayload(10_000 + i, 60_000 + i * 10_000));
            }
        });

        for (int i = 0; i < count; i++)
        {
            byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Control).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert(msg is not null, "信道 0 消息为空");
            Assert(msg!.SequenceEqual(MakePayload(i, 100 + (i * 137) % 4000)), $"信道 0 第 {i} 条消息不一致");
        }
        for (int i = 0; i < 5; i++)
        {
            byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert(msg is not null && msg.SequenceEqual(MakePayload(10_000 + i, 60_000 + i * 10_000)), $"信道 1 第 {i} 条大消息不一致");
        }
        await sendTask.WaitAsync(TimeSpan.FromSeconds(10));

        var stats = client.Stats;
        Assert(stats.MessagesSent == count + 5, $"MessagesSent 计数错误: {stats.MessagesSent}");
        Assert(stats.RttMs >= 0, "RTT 异常");
        Assert(stats.InvalidPackets == 0, "出现无效包");
        // 反向发一条，确认双向可用
        await server.SendMessageAsync(MuxChannelIds.Control, "ping-back"u8.ToArray());
        byte[]? back = await client.ReceiveMessageAsync(MuxChannelIds.Control).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert(back is not null && Encoding.UTF8.GetString(back) == "ping-back", "反向消息失败");
    }

    private static byte[] MakePayload(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task TestArqLossy(bool quick)
    {
        const double loss = 0.08, dup = 0.03, reorder = 0.05;
        await using var serverInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverInner.LocalEndPoint!);
        await using var serverLink = new LossyDatagramLink(serverInner, loss, dup, reorder, seed: 11);
        await using var clientLink = new LossyDatagramLink(clientInner, loss, dup, reorder, seed: 23);

        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        int count = quick ? 80 : 200;
        var received = new List<byte[]>(count);

        var senderTask = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                int size = i % 7 == 0 ? 45_000 : 300 + (i * 97) % 2500;
                await client.SendMessageAsync(MuxChannelIds.Control, MakePayload(i, size));
                if (i % 10 == 0)
                {
                    await client.SendMessageAsync(MuxChannelIds.Video, MakePayload(50_000 + i, 8_000 + i * 113));
                }
            }
        });

        // 两个信道并发接收，验证互不阻塞
        var controlReceiver = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Control).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                Assert(msg is not null, $"丢包场景信道 0 第 {i} 条为空");
                int size = i % 7 == 0 ? 45_000 : 300 + (i * 97) % 2500;
                Assert(msg!.SequenceEqual(MakePayload(i, size)), $"丢包场景信道 0 第 {i} 条不一致");
            }
        });
        var videoReceiver = Task.Run(async () =>
        {
            for (int i = 0; i < count; i += 10)
            {
                byte[]? msg = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                Assert(msg is not null && msg.SequenceEqual(MakePayload(50_000 + i, 8_000 + i * 113)), $"丢包场景信道 1 第 {i} 条不一致");
            }
        });

        await Task.WhenAll(senderTask, controlReceiver, videoReceiver).WaitAsync(TimeSpan.FromSeconds(60));

        var stats = client.Stats;
        var serverStats = server.Stats;
        Console.WriteLine($"       client: sent={stats.PacketsSent} retrans={stats.Retransmits} (fast={stats.FastRetransmits}, timeout={stats.Timeouts}) nackRx={stats.NacksReceived} dupRx={stats.DuplicatePackets} oooRx={stats.OutOfOrderPackets} cwnd={stats.Cwnd:F0} rtt={stats.RttMs:F1}ms");
        Console.WriteLine($"       server: recv={serverStats.PacketsReceived} nackTx={serverStats.NacksSent} dupRx={serverStats.DuplicatePackets} oooRx={serverStats.OutOfOrderPackets} msgs={serverStats.MessagesReceived}");
        Assert(stats.Retransmits > 0, "人为丢包下应发生重传");
        Assert(stats.InvalidPackets == 0 && serverStats.InvalidPackets == 0, "出现 CRC/格式无效包");
        Assert(clientLink.Dropped > 0, "模拟链路未丢包");
    }

    private static async Task TestLargeMessage()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        // 3 MB > MaxUnackedPerChannel(2048 分片 * 1168B ≈ 2.39MB)，强制触发发送端背压等待 ACK。
        const int size = 3 * 1024 * 1024;
        byte[] payload = MakePayload(7, size);
        var sw = Stopwatch.StartNew();
        var sendTask = client.SendMessageAsync(MuxChannelIds.Video, payload).AsTask();
        byte[]? received = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await sendTask.WaitAsync(TimeSpan.FromSeconds(30));
        sw.Stop();
        Assert(received is not null && received.Length == size, $"大消息长度错误: {received?.Length}");
        Assert(received!.SequenceEqual(payload), "大消息内容不一致");
        Console.WriteLine($"       3MB 消息经 1168B 分片传输并重组耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static async Task TestRelayLoopback()
    {
        await using var relay = new FakeRelayServer();
        string session = "selftest-" + Guid.NewGuid().ToString("N");
        await using var clientInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var serverInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new RelayDatagramLink(clientInner, relay.EndPoint, session, "111111111");
        await using var serverLink = new RelayDatagramLink(serverInner, relay.EndPoint, session, "222222222");

        var readyTask = Task.WhenAll(
            clientLink.WaitReadyAsync(TimeSpan.FromSeconds(5)),
            serverLink.WaitReadyAsync(TimeSpan.FromSeconds(5)));
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await readyTask;
        // 中继链路两侧都不知道对端地址，ARQ 通过中继收到握手包即可建立连接。
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        byte[] payload = MakePayload(99, 70_000);
        await client.SendMessageAsync(MuxChannelIds.Video, payload);
        byte[]? received = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert(received is not null && received.SequenceEqual(payload), "中继链路消息不一致");
        Assert(relay.ForwardedPackets > 0, "假中继未转发任何数据");
        Console.WriteLine($"       假中继注册端点数={relay.RegisteredEndpoints} 转发包数={relay.ForwardedPackets}");
    }

    private static async Task TestTcpRelayLoopback()
    {
        await using var relay = new FakeTcpRelayServer();
        string session = "selftest-tcp-" + Guid.NewGuid().ToString("N");
        await using var clientInner = await TcpRelayStreamLink.ConnectAsync(relay.EndPoint, TimeSpan.FromSeconds(5));
        await using var serverInner = await TcpRelayStreamLink.ConnectAsync(relay.EndPoint, TimeSpan.FromSeconds(5));
        await using var clientLink = new RelayDatagramLink(clientInner, relay.EndPoint, session, "111111111");
        await using var serverLink = new RelayDatagramLink(serverInner, relay.EndPoint, session, "222222222");

        var readyTask = Task.WhenAll(
            clientLink.WaitReadyAsync(TimeSpan.FromSeconds(5)),
            serverLink.WaitReadyAsync(TimeSpan.FromSeconds(5)));
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await readyTask;
        await using var client = await ArqConnection.ConnectAsync(clientLink);
        await using var server = await acceptTask;

        byte[] payload = MakePayload(98, 70_000);
        await client.SendMessageAsync(MuxChannelIds.Video, payload);
        byte[]? received = await server.ReceiveMessageAsync(MuxChannelIds.Video).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert(received is not null && received.SequenceEqual(payload), "TCP 中继链路消息不一致");
        Assert(relay.ForwardedPackets > 0, "假 TCP 中继未转发任何数据");
        Assert(clientLink.IsInitiatorSide is not null && serverLink.IsInitiatorSide is not null,
            "TCP 中继状态帧 initiator 未解析");
        Assert(clientLink.IsInitiatorSide != serverLink.IsInitiatorSide, "TCP 中继两侧 initiator 判定应互斥");
        Console.WriteLine($"       假 TCP 中继注册连接数={relay.RegisteredConnections} 转发帧数={relay.ForwardedPackets}");
    }

    /// <summary>
    /// 中继默认关闭（RelayEnabled=false）：直连探测失败时必须抛 RelayDisabledException（错误码 RELAY_DISABLED），
    /// 且全程不向假中继端点发送任何数据包；HostConfig.allow_relay 默认 false。
    /// </summary>
    private static async Task TestRelayDisabledNegotiator()
    {
        Assert(!new P2PRemote.Session.Host.HostConfig().AllowRelay, "HostConfig.allow_relay 默认应为 false");
        Assert(new ConnectionNegotiator() is not null, "ConnectionNegotiator 默认构造应可用");

        // 假中继端点：本地 UDP socket 监听并统计收包数，测试结束时必须为 0。
        using var relaySock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        relaySock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var relayEp = (IPEndPoint)relaySock.LocalEndPoint!;
        int relayPackets = 0;
        long relayPacketsTotal = 0;
        var relayRecvTask = Task.Run(async () =>
        {
            byte[] buf = new byte[2048];
            try
            {
                while (true)
                {
                    int n = await relaySock.ReceiveAsync(buf, SocketFlags.None);
                    if (n > 0)
                    {
                        Interlocked.Increment(ref relayPackets);
                        Interlocked.Add(ref relayPacketsTotal, 1);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
        });

        var endpoints = new ServerEndpoints
        {
            AuthHost = "127.0.0.1",
            AuthPort = 1,
            PunchHost = "127.0.0.1",
            PunchPort = 1,
            RelayHost = relayEp.Address.ToString(),
            RelayPort = relayEp.Port,
            RelayTcpHost = "127.0.0.1",
            RelayTcpPort = 1,
        };
        // offer 无对端直连端点（offer_has_no_peer_endpoint 分支）：默认（RelayEnabled=false）必须直接失败，不进入中继建立。
        var offer = new PunchOffer(
            "selftest-relay-disabled",
            PeerEndPoint: new IPEndPoint(IPAddress.Loopback, 1),
            RelayEndPoint: relayEp,
            IsInitiator: true,
            SameOwner: true,
            RelayTcpEndPoint: new IPEndPoint(IPAddress.Loopback, 1));

        await using var transport = new UnifiedUdpTransport(new UnifiedUdpOptions { EnableLan = false });
        var punchLink = transport.CreatePunchLink(endpoints.PunchEndPoint);
        await using var punch = new PunchClient(punchLink, endpoints, "000000001", "selftest-secret", log: null, diagRole: "controller", diagSession: "selftest");

        RelayDisabledException? disabled = null;
        try
        {
            await using var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log: null, relayEnabled: false);
            await negotiator.EstablishAsync(transport, punch, offer, initiator: true, "000000001", CancellationToken.None, () => { });
        }
        catch (RelayDisabledException ex)
        {
            disabled = ex;
        }
        Assert(disabled is not null, "RelayEnabled=false 时直连不可用应抛 RelayDisabledException");
        Assert(RelayDisabledException.Code == "RELAY_DISABLED", "错误码应为 RELAY_DISABLED");
        Assert(disabled!.Message.Contains("中继已禁用", StringComparison.Ordinal), $"用户可见文案应含“中继已禁用”: {disabled.Message}");
        await Task.Delay(200); // 留出假中继接收窗口，确认零触达
        Assert(Interlocked.Read(ref relayPacketsTotal) == 0, $"中继端点不应收到任何数据包（实际 {Interlocked.Read(ref relayPacketsTotal)}）");
        relaySock.Dispose();
        await relayRecvTask;
    }

    private static async Task TestSyntheticPipeline(double lossRate, int frames)
    {
        CreatePipelineOptions(out var options);
        await using var serverInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientInner = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverInner.LocalEndPoint!);
        bool lossy = lossRate > 0;
        await using IDatagramLink serverLink = lossy ? new LossyDatagramLink(serverInner, lossRate, 0.01, 0.02, seed: 101) : serverInner;
        await using IDatagramLink clientLink = lossy ? new LossyDatagramLink(clientInner, lossRate, 0.01, 0.02, seed: 202) : clientInner;

        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var verifyingRenderer = new VerifyingRenderer(frames);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        verifyingRenderer.OnCompleted = () => cts.Cancel();

        var host = new RemoteSessionHost(hostConn, source, encoder, msg => Console.WriteLine("       " + msg));
        var controller = new RemoteSessionController(controllerConn, decoder, verifyingRenderer, msg => Console.WriteLine("       " + msg));

        var controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        // 让 controller 先发出 start_video；host 等收到 start_video 后才开始采集发送。
        await Task.Delay(50);
        var hostTask = Task.Run(() => host.RunAsync(cts.Token));

        ControllerSessionStats controllerStats;
        try
        {
            await controllerTask.WaitAsync(TimeSpan.FromSeconds(60));
            controllerStats = await controllerTask;
        }
        finally
        {
            cts.Cancel();
        }
        HostSessionStats hostStats;
        try
        {
            hostStats = await hostTask.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (OperationCanceledException)
        {
            throw new Exception("被控端未能在取消后退出");
        }

        Console.WriteLine($"       host: captured={hostStats.FramesCaptured} encoded={hostStats.FramesEncoded} key={hostStats.KeyFrames} {hostStats.Fps:F1}fps {hostStats.BitrateMbps:F2}Mbps encoder={hostStats.Encoder}");
        Console.WriteLine($"       ctrl: recv={controllerStats.FramesReceived} decoded={controllerStats.FramesDecoded} rendered={controllerStats.FramesRendered} err={controllerStats.DecodeErrors} {controllerStats.Fps:F1}fps {controllerStats.BitrateMbps:F2}Mbps decode={controllerStats.AverageDecodeMs:F3}ms");
        var hostTransport = hostConn.Stats;
        var ctrlTransport = controllerConn.Stats;
        Console.WriteLine($"       transport(host): retrans={hostTransport.Retransmits} timeout={hostTransport.Timeouts} cwnd={hostTransport.Cwnd:F0} rtt={hostTransport.RttMs:F1}ms maxUnackedMode");
        Console.WriteLine($"       transport(ctrl): msgs={ctrlTransport.MessagesReceived} invalid={ctrlTransport.InvalidPackets}");

        Assert(controllerStats.DecodeErrors == 0, $"解码错误 {controllerStats.DecodeErrors} 次: {controllerStats.LastError}");
        Assert(controllerStats.FramesRendered == frames, $"渲染帧数 {controllerStats.FramesRendered} != {frames}");
        Assert(verifyingRenderer.VerifiedFrames == frames, "校验帧数不足");
        Assert(verifyingRenderer.LastSequence == (uint)(frames - 1), $"最后帧序号错误: {verifyingRenderer.LastSequence}");
        Assert(hostStats.FramesEncoded >= frames, $"编码帧数不足: {hostStats.FramesEncoded}");
        Assert(controllerStats.FramesReceived == frames, "接收帧数与渲染帧数不一致");
        if (lossy)
        {
            long retrans = hostTransport.Retransmits + ctrlTransport.Retransmits;
            Assert(retrans > 0, "丢包场景未发生重传");
            Assert(hostTransport.InvalidPackets == 0 && ctrlTransport.InvalidPackets == 0, "传输层出现无效包");
        }
    }

    private sealed class FakeLanVerifier : ILanAdmissionVerifier
    {
        public bool AllowPassword { get; set; } = true;
        public bool AllowSameAccount { get; set; } = true;
        public int Calls;
        public int SameAccountCalls;
        public string? LastSameAccountToken;
        public Task<LanAdmissionDecision> VerifySameAccountAsync(string controllerDeviceId, string accountToken, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            Interlocked.Increment(ref SameAccountCalls);
            LastSameAccountToken = accountToken;
            return Task.FromResult(AllowSameAccount ? LanAdmissionDecision.Allow : LanAdmissionDecision.Deny("auth_failed", "账号不一致"));
        }
        public Task<LanAdmissionDecision> VerifyPasswordAsync(string controllerDeviceId, string password, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(AllowPassword && password == "Pass123456" ? LanAdmissionDecision.Allow : LanAdmissionDecision.Deny("auth_failed", "密码错误"));
        }
    }

    private static ServerEndpoints UnreachableEndpoints() => new()
    {
        AuthHost = "127.0.0.1",
        AuthPort = 9,
        PunchHost = "127.0.0.1",
        PunchPort = 9,
        RelayHost = "127.0.0.1",
        RelayPort = 9,
    };

    private static string TempPath(string name) => Path.Combine(Path.GetTempPath(), "p2p-selftest-" + Guid.NewGuid().ToString("N"), name);

    private static async Task TestLanDirectEndToEnd()
    {
        const int port = 47820;
        const string hostId = "111111111";
        const string guestId = "222222222";
        string hostTrustPath = TempPath("host-trust.json");
        string guestTrustPath = TempPath("guest-trust.json");
        var hostIdentity = LanIdentity.Create(hostId);
        var guestIdentity = LanIdentity.Create(guestId);
        var hostTrust = new LanTrustStore(hostTrustPath);
        var guestTrust = new LanTrustStore(guestTrustPath);
        var verifier = new FakeLanVerifier();
        var cache = new LanPeerCache();
        var hostLogs = new List<string>();
        var guestLogs = new List<string>();
        var guestProgress = new List<ConnectionProgress>();
        object logGate = new();
        Action<string> hostLog = msg => { lock (logGate) hostLogs.Add(msg); };
        Action<string> guestLog = msg => { lock (logGate) guestLogs.Add(msg); };
        Action<ConnectionProgress> guestProgressHandler = progress => { lock (logGate) guestProgress.Add(progress); };

        var hostLan = new LanDirectOptions
        {
            Enabled = true,
            BindAddress = IPAddress.Parse("127.0.0.1"),
            Port = port,
            AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
            Identity = hostIdentity,
            TrustStore = hostTrust,
            Verifier = verifier,
            IncludeLoopbackInterfaces = true,
            DeviceName = "selftest-host",
        };
        var guestLan = new LanDirectOptions
        {
            Enabled = true,
            BindAddress = IPAddress.Parse("127.0.0.2"),
            Port = port,
            AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
            Identity = guestIdentity,
            TrustStore = guestTrust,
            Cache = cache,
            ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), port) },
            IncludeLoopbackInterfaces = true,
            DeviceName = "selftest-guest",
        };

        var endpoints = UnreachableEndpoints();
        await using var hostNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), hostLog, hostLan);
        await using var guestNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), guestLog, guestLan, guestProgressHandler);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostTask = Task.Run(async () =>
        {
            // AcceptAsync 先启动 LAN 监听，再并发 Punch 注册。
            await Task.Delay(150, cts.Token);
            hostReady.TrySetResult();
            return await hostNegotiator.AcceptAsync(hostId, "secret-host", cts.Token);
        });
        await hostReady.Task;
        ArqConnection? guestConn = null;
        ArqConnection? hostConn = null;
        try
        {
            guestConn = await guestNegotiator.ConnectAsync(guestId, "secret-guest", hostId, "Pass123456", cts.Token);
            hostConn = await hostTask.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
            Assert(verifier.Calls > 0, "被控端未调用准入校验器");
            Assert(hostLogs.Any(m => m.Contains("LAN 直连成功", StringComparison.Ordinal)), "被控端日志缺少 LAN 直连成功");
            Assert(guestLogs.Any(m => m.Contains("LAN 直连成功", StringComparison.Ordinal)), "控制端日志缺少 LAN 直连成功");
            Assert(!guestLogs.Any(m => m.Contains("打洞注册成功", StringComparison.Ordinal)), "LAN 成功后不应再走 WAN 打洞注册");
            lock (logGate)
            {
                Assert(guestNegotiator.LastPathKind == ConnectionPath.LanDirect, $"LastPathKind 应为 LanDirect，实际 {guestNegotiator.LastPathKind}");
                Assert(guestProgress.Count >= 2, $"控制端应收到连接进度，实际 {guestProgress.Count}");
                Assert(guestProgress.Any(p => p.Stage == ConnectionStage.Direct && p.CandidatePath == ConnectionPath.LanDirect
                    && p.Detail.Contains("局域网", StringComparison.Ordinal)), "缺少 LAN 直连进度");
                for (int i = 1; i < guestProgress.Count; i++)
                {
                    Assert(guestProgress[i].Sequence > guestProgress[i - 1].Sequence, "连接进度序号应单调递增");
                }
                Assert(guestProgress.All(p => p.ConfirmedPath is null), "协商进度不应伪造 ConfirmedPath");
            }
            Assert(hostTrust.TryGetPinned(guestId, out _), "被控端未 TOFU 固定控制端公钥");
            Assert(guestTrust.TryGetPinned(hostId, out _), "控制端未 TOFU 固定被控端公钥");

            // 控制信道收发验证（LAN 直连 ARQ）。
            var guestControl = guestConn.GetChannel(MuxChannelIds.Control);
            var hostControl = hostConn.GetChannel(MuxChannelIds.Control);
            await guestControl.SendAsync(Encoding.UTF8.GetBytes("LAN_HELLO"));
            byte[]? received = await hostControl.ReceiveAsync(cts.Token);
            Assert(received is not null && Encoding.UTF8.GetString(received) == "LAN_HELLO", "LAN 控制信道消息不一致");
            await hostControl.SendAsync(Encoding.UTF8.GetBytes("LAN_ACK"));
            byte[]? ack = await guestControl.ReceiveAsync(cts.Token);
            Assert(ack is not null && Encoding.UTF8.GetString(ack) == "LAN_ACK", "LAN 控制信道 ACK 不一致");

            // 广播+组播端点配置检查 + 缓存命中（第二次发现应 <300ms 且不发查询等待）。
            var probeTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.2"),
                Port = 0,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = port,
            });
            await using (probeTransport)
            {
                var eps = probeTransport.BuildDiscoveryEndPoints();
                Assert(eps.Any(ep => ep.Address.Equals(IPAddress.Parse(LanConstants.MulticastGroup)) && ep.Port == port), "发现端点缺少组播 239.255.42.99");
                Assert(eps.Any(ep => ep.Address.Equals(IPAddress.Broadcast) && ep.Port == port), "发现端点缺少广播 255.255.255.255");
            }
            Assert(cache.TryGet(hostId, out var cachedInfo), "LAN 发现结果未写入缓存");
            Assert(cachedInfo.EndPoint.Port == port, "缓存端点端口错误");
        }
        finally
        {
            if (guestConn is not null)
            {
                await guestConn.DisposeAsync();
            }
            if (hostConn is not null)
            {
                await hostConn.DisposeAsync();
            }
            cts.Cancel();
        }
        try
        {
            await hostTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
    }

    private static async Task TestLanDualRoleSameAccountToken()
    {
        const int localPort = 47840;
        const int targetPort = 47840;
        const string localId = "555555555";
        const string targetId = "666666666";
        const string localSecret = "secret-local";
        const string targetSecret = "secret-target";
        const string accountToken = "same-account-token-dual-role";

        var localIdentity = LanIdentity.Create(localId);
        var targetIdentity = LanIdentity.Create(targetId);
        var localTrust = new LanTrustStore(TempPath("dual-local-trust.json"));
        var localCache = new LanPeerCache();
        var targetTrust = new LanTrustStore(TempPath("dual-target-trust.json"));
        var targetVerifier = new FakeLanVerifier();
        var logs = new List<string>();
        object logGate = new();
        Action<string> log = msg => { lock (logGate) logs.Add(msg); };

        // 模拟 HostAgent 先以被控端身份创建常驻端点（Host 选项通常先于控制端选项创建，且其 Verifier 非空）。
        var hostOptions = new LanDirectOptions
        {
            Enabled = true,
            BindAddress = IPAddress.Parse("127.0.0.1"),
            Port = localPort,
            AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
            Identity = localIdentity,
            TrustStore = localTrust,
            Cache = localCache,
            Verifier = new FakeLanVerifier(),
            DeviceName = "dual-host",
            ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.2"), targetPort) },
            IncludeLoopbackInterfaces = true,
            ReuseAddress = true,
            MulticastLoopback = true,
        };
        // 控制端自己的 LAN 选项带同账号 token；双角色同 device_id 共用同一常驻端点。
        var clientOptions = new LanDirectOptions
        {
            Enabled = true,
            BindAddress = IPAddress.Parse("127.0.0.1"),
            Port = localPort,
            AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
            Identity = localIdentity,
            TrustStore = localTrust,
            Cache = localCache,
            AccountToken = accountToken,
            DeviceName = "dual-client",
            ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.2"), targetPort) },
            IncludeLoopbackInterfaces = true,
            ReuseAddress = true,
            MulticastLoopback = true,
            DiscoveryWindowMs = 400,
        };
        var targetLan = new LanDirectOptions
        {
            Enabled = true,
            BindAddress = IPAddress.Parse("127.0.0.2"),
            Port = targetPort,
            AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
            Identity = targetIdentity,
            TrustStore = targetTrust,
            Verifier = targetVerifier,
            DeviceName = "dual-target",
            IncludeLoopbackInterfaces = true,
            ReuseAddress = true,
            MulticastLoopback = true,
        };

        var endpoints = UnreachableEndpoints();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var targetNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log, targetLan);
        LocalDeviceEndpoint? endpointHost = null;
        LocalDeviceEndpoint? endpointClient = null;
        ArqConnection? clientConn = null;
        ArqConnection? targetConn = null;
        ConnectionNegotiator? localHostNegotiator = null;
        Task<ArqConnection>? localAcceptTask = null;
        try
        {
            // 1) 先以被控端身份占用本机常驻端点，并同时开启入站监听（模拟 App 内置 HostAgent 与远端控制同进程）。
            endpointHost = LocalDeviceEndpointRegistry.Acquire(localId, localSecret, endpoints, hostOptions, log);
            localHostNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log, hostOptions);
            localAcceptTask = localHostNegotiator.AcceptOnEndpointAsync(
                endpointHost, localId, localSecret, cts.Token, TimeSpan.FromSeconds(10));

            // 2) 目标设备（另一 device_id）以被控端身份在局域网监听。
            Task<ArqConnection> targetTask = targetNegotiator.AcceptAsync(targetId, targetSecret, cts.Token);
            await Task.Delay(150, cts.Token);

            // 3) 同一 device_id 控制端再次 Acquire：必须复用同一端点并合并控制端 token/DeviceName。
            endpointClient = LocalDeviceEndpointRegistry.Acquire(localId, localSecret, endpoints, clientOptions, log);
            Assert(ReferenceEquals(endpointHost, endpointClient), "同 device_id 双角色应复用同一常驻端点");

            var clientNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log, clientOptions);
            try
            {
                clientConn = await clientNegotiator.ConnectOnEndpointAsync(
                    endpointClient, localId, localSecret, targetId, connectionPassword: null, cts.Token);
                targetConn = await targetTask.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
            }
            catch
            {
                lock (logGate)
                {
                    Console.WriteLine("  [dual-role logs]\n    " + string.Join("\n    ", logs));
                }
                throw;
            }

            Assert(clientNegotiator.LastPathKind == ConnectionPath.LanDirect,
                $"同账号应走 LAN 直连，实际 {clientNegotiator.LastPathKind}/{clientNegotiator.LastPath}");
            Assert(clientNegotiator.LastAuthMode == LanConstants.AuthToken,
                $"同账号 LAN 认证方式应为 token，实际 {clientNegotiator.LastAuthMode}");
            Assert(targetNegotiator.LastPathKind == ConnectionPath.LanDirect, "被控端应确认 LAN 直连");
            Assert(Volatile.Read(ref targetVerifier.SameAccountCalls) == 1,
                $"被控端 token 准入校验次数应为 1，实际 {targetVerifier.SameAccountCalls}");
            Assert(targetVerifier.LastSameAccountToken == accountToken, "被控端未收到控制端同账号 token");
            Assert(endpointClient.LanOptions is { } merged &&
                   merged.AccountToken == accountToken &&
                   merged.DeviceName == "dual-client" &&
                   merged.Verifier is not null,
                "共用端点合并选项应保留控制端 token/DeviceName 与被控端 Verifier");
            lock (logGate)
            {
                Assert(!logs.Any(m => m.Contains("跳过 LAN 凭据发送", StringComparison.Ordinal)),
                    "不应因缺少 token 跳过 LAN 凭据并回退 WAN");
            }

            // 4) 双角色同一 socket 上控制信道收发正常。
            var clientControl = clientConn.GetChannel(MuxChannelIds.Control);
            var targetControl = targetConn.GetChannel(MuxChannelIds.Control);
            await clientControl.SendAsync(Encoding.UTF8.GetBytes("DUAL_LAN_HELLO"));
            byte[]? received = await targetControl.ReceiveAsync(cts.Token);
            Assert(received is not null && Encoding.UTF8.GetString(received) == "DUAL_LAN_HELLO", "LAN 控制信道消息不一致");
        }
        finally
        {
            cts.Cancel();
            if (clientConn is not null)
            {
                await clientConn.DisposeAsync();
            }
            if (targetConn is not null)
            {
                await targetConn.DisposeAsync();
            }
            if (localAcceptTask is not null)
            {
                try
                {
                    await localAcceptTask.WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch
                {
                }
            }
            if (endpointClient is not null)
            {
                LocalDeviceEndpointRegistry.Release(endpointClient, log);
            }
            if (endpointHost is not null)
            {
                LocalDeviceEndpointRegistry.Release(endpointHost, log);
            }
        }
    }

    private static async Task TestLanRejections()
    {
        const int hostPort = 47830;
        const int guestPort = 47831;
        const string hostId = "333333333";
        const string guestId = "444444444";

        // 1) SameAccountOnly 策略拒绝密码连接：被控端返回 reject(policy)，控制端不得回退 WAN。
        {
            var hostIdentity = LanIdentity.Create(hostId);
            var guestIdentity = LanIdentity.Create(guestId);
            var hostTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.1"),
                Port = hostPort,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = hostPort,
            });
            var guestTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.2"),
                Port = guestPort,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = guestPort,
                ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), hostPort) },
            });
            await using (hostTransport)
            await using (guestTransport)
            {
                var verifier = new FakeLanVerifier();
                var hostOpts = new LanDirectOptions
                {
                    Enabled = true,
                    AdmissionPolicy = LanAdmissionPolicy.SameAccountOnly,
                    Identity = hostIdentity,
                    TrustStore = new LanTrustStore(TempPath("h")),
                    Verifier = verifier,
                };
                var guestOpts = new LanDirectOptions
                {
                    Enabled = true,
                    AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
                    Identity = guestIdentity,
                    TrustStore = new LanTrustStore(TempPath("g")),
                    Cache = new LanPeerCache(),
                    ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), hostPort) },
                    AccountToken = null,
                };
                using var hostCts = new CancellationTokenSource();
                var listener = new LanHostListener(hostTransport, hostOpts, hostIdentity);
                Task<LanAcceptResult?> listenerTask = listener.WaitForConnectionAsync(hostCts.Token);
                var client = new LanDiscoveryClient(guestTransport, guestOpts, guestIdentity);
                var peer = await client.DiscoverAsync(hostId, allowCache: false, CancellationToken.None);
                Assert(peer is not null, "未发现 LAN 目标");
                var sw = Stopwatch.StartNew();
                bool rejected = false;
                string reason = string.Empty;
                try
                {
                    await client.ConnectAsync(peer!, "Pass123456", new TransportOptions(), CancellationToken.None);
                }
                catch (LanRejectedException ex)
                {
                    rejected = true;
                    reason = ex.Reason;
                }
                Assert(rejected && reason == "policy", $"SameAccountOnly 应拒绝密码模式（reason={reason}）");
                Assert(sw.ElapsedMilliseconds < 1500, $"被拒后耗时过长（{sw.ElapsedMilliseconds}ms），可能发生了回退");
                hostCts.Cancel();
                try { await listenerTask; } catch { }
            }
        }

        // 2) 忙：lan.reply busy=true → 控制端抛出 busy，不回退。
        {
            var hostIdentity = LanIdentity.Create(hostId);
            var guestIdentity = LanIdentity.Create(guestId);
            var hostTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.1"),
                Port = 47832,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = 47832,
            });
            var guestTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.2"),
                Port = 47833,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = 47833,
                ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47832) },
            });
            await using (hostTransport)
            await using (guestTransport)
            {
                var hostOpts = new LanDirectOptions
                {
                    Enabled = true,
                    AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
                    Identity = hostIdentity,
                    TrustStore = new LanTrustStore(TempPath("h2")),
                    Verifier = new FakeLanVerifier(),
                };
                var guestOpts = new LanDirectOptions
                {
                    Enabled = true,
                    Identity = guestIdentity,
                    TrustStore = new LanTrustStore(TempPath("g2")),
                    Cache = new LanPeerCache(),
                    ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47832) },
                };
                using var hostCts = new CancellationTokenSource();
                var listener = new LanHostListener(hostTransport, hostOpts, hostIdentity, null, isBusy: () => true);
                Task<LanAcceptResult?> listenerTask = listener.WaitForConnectionAsync(hostCts.Token);
                var client = new LanDiscoveryClient(guestTransport, guestOpts, guestIdentity);
                bool busy = false;
                string reason = string.Empty;
                try
                {
                    await client.DiscoverAsync(hostId, allowCache: false, CancellationToken.None);
                }
                catch (LanRejectedException ex)
                {
                    busy = ex.Reason == "busy";
                    reason = ex.Reason;
                }
                Assert(busy, $"忙设备应返回 busy（reason={reason}）");
                hostCts.Cancel();
                try { await listenerTask; } catch { }
            }
        }

        // 3) 公钥不一致（TOFU mismatch）：发现阶段即拒绝，不发送密码/不调用被控端准入。
        {
            var hostIdentity = LanIdentity.Create(hostId);
            var guestIdentity = LanIdentity.Create(guestId);
            var guestTrust = new LanTrustStore(TempPath("g3"));
            var wrongKey = Convert.ToBase64String(Ed25519.GetPublicKey(Ed25519.GenerateSeed()));
            guestTrust.VerifyOrPin(hostId, wrongKey); // 预固定错误公钥
            var hostTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.1"),
                Port = 47834,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = 47834,
            });
            var guestTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.2"),
                Port = 47835,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = 47835,
                ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47834) },
            });
            await using (hostTransport)
            await using (guestTransport)
            {
                var verifier = new FakeLanVerifier();
                var hostOpts = new LanDirectOptions
                {
                    Enabled = true,
                    AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
                    Identity = hostIdentity,
                    TrustStore = new LanTrustStore(TempPath("h3")),
                    Verifier = verifier,
                };
                var guestOpts = new LanDirectOptions
                {
                    Enabled = true,
                    Identity = guestIdentity,
                    TrustStore = guestTrust,
                    Cache = new LanPeerCache(),
                    ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47834) },
                };
                using var hostCts = new CancellationTokenSource();
                var listener = new LanHostListener(hostTransport, hostOpts, hostIdentity);
                Task<LanAcceptResult?> listenerTask = listener.WaitForConnectionAsync(hostCts.Token);
                var client = new LanDiscoveryClient(guestTransport, guestOpts, guestIdentity);
                bool mismatch = false;
                try
                {
                    await client.DiscoverAsync(hostId, allowCache: false, CancellationToken.None);
                }
                catch (LanSecurityException ex)
                {
                    mismatch = ex.Reason == "trust_mismatch";
                }
                Assert(mismatch, "公钥不一致应抛出 trust_mismatch");
                await Task.Delay(120);
                Assert(verifier.Calls == 0, "公钥校验失败后仍向被控端发送了凭据");
                hostCts.Cancel();
                try { await listenerTask; } catch { }
            }
        }

        // 4) Off 策略：不回复 lan.query，发现窗口 800ms 后返回 null（不回退逻辑由上层决定）。
        {
            var hostIdentity = LanIdentity.Create(hostId);
            var guestIdentity = LanIdentity.Create(guestId);
            var hostTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.1"),
                Port = 47836,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = 47836,
            });
            var guestTransport = new UnifiedUdpTransport(new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Parse("127.0.0.2"),
                Port = 47837,
                EnableLan = true,
                IncludeLoopbackInterfaces = true,
                LanPort = 47837,
                ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47836) },
            });
            await using (hostTransport)
            await using (guestTransport)
            {
                var hostOpts = new LanDirectOptions
                {
                    Enabled = true,
                    AdmissionPolicy = LanAdmissionPolicy.Off,
                    Identity = hostIdentity,
                    TrustStore = new LanTrustStore(TempPath("h4")),
                    Verifier = new FakeLanVerifier(),
                };
                var guestOpts = new LanDirectOptions
                {
                    Enabled = true,
                    Identity = guestIdentity,
                    TrustStore = new LanTrustStore(TempPath("g4")),
                    Cache = new LanPeerCache(),
                    ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.1"), 47836) },
                    DiscoveryWindowMs = 400,
                };
                using var hostCts = new CancellationTokenSource();
                var listener = new LanHostListener(hostTransport, hostOpts, hostIdentity);
                Task<LanAcceptResult?> listenerTask = listener.WaitForConnectionAsync(hostCts.Token);
                var client = new LanDiscoveryClient(guestTransport, guestOpts, guestIdentity);
                var sw = Stopwatch.StartNew();
                var peer = await client.DiscoverAsync(hostId, allowCache: false, CancellationToken.None);
                Assert(peer is null, "Off 策略不应回复 lan.reply");
                Assert(sw.ElapsedMilliseconds >= 350 && sw.ElapsedMilliseconds < 1500, $"发现窗口耗时异常: {sw.ElapsedMilliseconds}ms");
                hostCts.Cancel();
                try { await listenerTask; } catch { }
            }
        }
    }

    private static async Task TestLanCacheTtl()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new LanPeerCache(TimeSpan.FromMinutes(10));
        var info = new LanPeerInfo("123456789", new IPEndPoint(IPAddress.Parse("192.168.1.10"), 47820), "AAAA", LanAdmissionPolicy.SameAccountAndDeviceCode, false, now);
        cache.Put(info);
        Assert(cache.TryGet("123456789", out var hit, now + TimeSpan.FromMinutes(9)) && hit.EndPoint.Port == 47820, "9 分钟内应命中缓存");
        Assert(!cache.TryGet("123456789", out _, now + TimeSpan.FromMinutes(11)), "超过 10 分钟缓存应失效");
        await Task.CompletedTask;
    }

    private sealed class FakeDisplayController : IHostDisplayController
    {
        private readonly object _gate = new();
        public DisplayState State { get; private set; } = new()
        {
            Width = 320,
            Height = 180,
            RefreshHz = 60,
            ScalePercent = 100,
            VirtualDisplaySupported = true,
            VirtualDisplayActive = false,
        };
        public int RestoreCalls;
        public int ModeCalls;
        public int MonitorOffCalls;
        public int ScaleCalls;
        public int SwitchCalls;
        public int CurrentCaptureMonitorIndex;

        public Task<DisplayState> GetStateAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                return Task.FromResult(Clone(State));
            }
        }

        public Task<DisplayOperationResult> SetModeAsync(int width, int height, int? refreshHz, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (width != 640 || height != 360)
                {
                    return Task.FromResult(new DisplayOperationResult(false, "不支持的模式", Clone(State)));
                }
                State.Width = width;
                State.Height = height;
                State.RefreshHz = refreshHz ?? 60;
                State.ModeTemporary = true;
                ModeCalls++;
                return Task.FromResult(new DisplayOperationResult(true, null, Clone(State)));
            }
        }

        public Task<DisplayOperationResult> SetScaleAsync(int scalePercent, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (scalePercent is < 100 or > 300)
                {
                    return Task.FromResult(new DisplayOperationResult(false, $"缩放档位无效（{scalePercent}）", Clone(State)));
                }
                State.ScalePercent = scalePercent;
                State.ScaleSource = "fake_readback";
                ScaleCalls++;
                return Task.FromResult(new DisplayOperationResult(true, null, Clone(State)));
            }
        }

        public Task<IReadOnlyList<DisplayMonitor>> ListMonitorsAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                IReadOnlyList<DisplayMonitor> monitors = new[]
                {
                    new DisplayMonitor
                    {
                        Index = 0, DeviceName = "\\\\.\\DISPLAY1", FriendlyName = "Fake Monitor 0",
                        IsPrimary = true, Active = true, IsCurrentCaptureTarget = CurrentCaptureMonitorIndex == 0,
                        Width = 320, Height = 180, RefreshHz = 60, ScalePercent = State.ScalePercent,
                    },
                    new DisplayMonitor
                    {
                        Index = 1, DeviceName = "\\\\.\\DISPLAY2", FriendlyName = "Fake Monitor 1",
                        IsPrimary = false, Active = true, IsCurrentCaptureTarget = CurrentCaptureMonitorIndex == 1,
                        Width = 256, Height = 144, RefreshHz = 60, ScalePercent = 100,
                    },
                };
                return Task.FromResult(monitors);
            }
        }

        public Task<DisplayOperationResult> SwitchMonitorAsync(int monitorIndex, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (monitorIndex is not (0 or 1))
                {
                    return Task.FromResult(new DisplayOperationResult(false, $"未找到显示器 #{monitorIndex}", Clone(State)));
                }
                CurrentCaptureMonitorIndex = monitorIndex;
                SwitchCalls++;
                State.DisplayName = monitorIndex == 0 ? "\\\\.\\DISPLAY1" : "\\\\.\\DISPLAY2";
                return Task.FromResult(new DisplayOperationResult(true, null, Clone(State)));
            }
        }

        public Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                State.Width = 320;
                State.Height = 180;
                State.RefreshHz = 60;
                State.ModeTemporary = false;
                State.MonitorOff = false;
                State.ScalePercent = 100;
                State.ScaleSource = null;
                RestoreCalls++;
                return Task.FromResult(new DisplayOperationResult(true, null, Clone(State)));
            }
        }

        public Task<DisplayOperationResult> SetMonitorOffAsync(bool off, CancellationToken ct = default)
        {
            lock (_gate)
            {
                State.MonitorOff = off;
                MonitorOffCalls++;
                return Task.FromResult(new DisplayOperationResult(true, null, Clone(State)));
            }
        }

        public Task<DisplayOperationResult> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (enabled && !State.VirtualDisplaySupported)
                {
                    return Task.FromResult(new DisplayOperationResult(false, "未检测到虚拟显示适配器", Clone(State)));
                }
                State.VirtualDisplayActive = enabled;
                return Task.FromResult(new DisplayOperationResult(true, null, Clone(State)));
            }
        }

        public ValueTask DisposeAsync()
        {
            if (State.ModeTemporary || State.MonitorOff)
            {
                RestoreAsync().GetAwaiter().GetResult();
            }
            return ValueTask.CompletedTask;
        }

        private static DisplayState Clone(DisplayState s) => new()
        {
            Width = s.Width,
            Height = s.Height,
            RefreshHz = s.RefreshHz,
            ScalePercent = s.ScalePercent,
            ScaleSource = s.ScaleSource,
            MonitorOff = s.MonitorOff,
            VirtualDisplayActive = s.VirtualDisplayActive,
            VirtualDisplaySupported = s.VirtualDisplaySupported,
            VirtualDisplayReason = s.VirtualDisplayReason,
            VirtualDisplayName = s.VirtualDisplayName,
            ModeTemporary = s.ModeTemporary,
            DisplayName = s.DisplayName,
            CaptureSource = s.CaptureSource,
        };
    }

    private static async Task TestDisplayControlSession()
    {
        CreatePipelineOptions(out VideoPipelineOptions options);
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        var display = new FakeDisplayController();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new RemoteSessionHost(hostConn, source, encoder, null, new RemoteSessionHostOptions
        {
            DisplayControl = display,
            RestoreDisplayOnExit = true,
        });
        var controller = new RemoteSessionController(controllerConn, decoder, renderer);
        using var helloSignal = new ManualResetEventSlim(false);
        ControlMessage? helloEventMessage = null;
        controller.HostHelloReceived += msg =>
        {
            helloEventMessage = msg;
            helloSignal.Set();
        };
        var controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        await Task.Delay(50);
        var hostTask = Task.Run(() => host.RunAsync(cts.Token));

        // 等待 hello 到达并携带初始显示状态。
        var sw = Stopwatch.StartNew();
        while (controller.HostHello is null && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(20);
        }
        Assert(controller.HostHello is not null, "未收到被控端 hello");
        Assert(controller.HostHello!.Display is not null && controller.HostHello.Display.Width == 320, "hello 未携带初始显示状态");
        Assert(helloSignal.Wait(TimeSpan.FromSeconds(2)), "HostHelloReceived 事件未触发");
        Assert(helloEventMessage?.Type == ControlMessageTypes.Hello, "HostHelloReceived 事件消息类型错误");

        var modeResult = await controller.SetDisplayModeAsync(640, 360, 60, cts.Token);
        Assert(modeResult.Ok == true, $"临时分辨率应用失败: {modeResult.ErrorText}");
        Assert(modeResult.Display is not null && modeResult.Display.Width == 640 && modeResult.Display.Height == 360, "分辨率回执状态错误");
        Assert(display.ModeCalls == 1 && display.State.ModeTemporary, "被控端未应用临时模式");

        var badMode = await controller.SetDisplayModeAsync(1234, 567, null, cts.Token);
        Assert(badMode.Ok == false && !string.IsNullOrEmpty(badMode.ErrorText), "不支持的分辨率应返回明确失败");

        var offResult = await controller.SetMonitorOffAsync(true, cts.Token);
        Assert(offResult.Ok == true && offResult.Display!.MonitorOff, "关闭显示器回执失败");
        var onResult = await controller.SetMonitorOffAsync(false, cts.Token);
        Assert(onResult.Ok == true && !onResult.Display!.MonitorOff, "重新点亮显示器回执失败");

        var virtualResult = await controller.SetVirtualDisplayAsync(true, cts.Token);
        Assert(virtualResult.Ok == true && virtualResult.Display!.VirtualDisplayActive, "虚拟屏回执失败");

        var scaleResult = await controller.SetDisplayScaleAsync(150, cts.Token);
        Assert(scaleResult.Ok == true, $"被控端屏幕缩放应成功应用并回执: {scaleResult.ErrorText}");
        Assert(scaleResult.Display is not null && scaleResult.Display.ScalePercent == 150, "缩放回执应携带被控端回读值 150%");
        Assert(display.ScaleCalls == 1 && display.State.ScalePercent == 150, "被控端未实际应用缩放");

        // 多屏列表与切换（display.request/list_monitors + set_monitor）。
        var monitorsResult = await controller.ListHostMonitorsAsync(cts.Token);
        Assert(monitorsResult.Ok == true && monitorsResult.Monitors is { Length: 2 }, "被控端应上报 2 块显示器");
        Assert(monitorsResult.Monitors![0].IsPrimary && monitorsResult.Monitors[1].DeviceName == "\\\\.\\DISPLAY2", "显示器列表内容错误");
        var switchResult = await controller.SetHostMonitorAsync(1, cts.Token);
        Assert(switchResult.Ok == true && display.SwitchCalls == 1 && display.CurrentCaptureMonitorIndex == 1, "切换采集显示器回执失败");
        var badSwitch = await controller.SetHostMonitorAsync(9, cts.Token);
        Assert(badSwitch.Ok == false && (badSwitch.ErrorText ?? string.Empty).Contains("未找到", StringComparison.Ordinal), "未知显示器应返回明确失败");

        // 会话结束：被控端应自动恢复临时显示模式。
        cts.Cancel();
        try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        Assert(display.RestoreCalls >= 1, "会话结束未调用显示恢复");
        Assert(!display.State.ModeTemporary && display.State.Width == 320 && display.State.Height == 180 && !display.State.MonitorOff && display.State.ScalePercent == 100,
            $"会话结束显示状态未恢复: {display.State.Width}x{display.State.Height} temp={display.State.ModeTemporary} off={display.State.MonitorOff} scale={display.State.ScalePercent}");
    }

    /// <summary>video.renegotiate 端到端：帧率经下一帧重建编码器生效、码率热重配回读、非法档位失败回退。</summary>
    private static async Task TestVideoRenegotiateSession()
    {
        CreatePipelineOptions(out VideoPipelineOptions options);
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;

        await using var source = new SyntheticVideoSource(options);
        await using var encoder = new SyntheticVideoEncoder(options);
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        var hostLogs = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new RemoteSessionHost(hostConn, source, encoder, msg =>
        {
            lock (hostLogs)
            {
                hostLogs.Add(msg);
            }
        }, new RemoteSessionHostOptions
        {
            // 提供编码器工厂：帧率重新协商走下一帧重建编码器路径。
            EncoderFactory = format => new SyntheticVideoEncoder(format is { Width: > 0, Height: > 0 }
                ? new VideoPipelineOptions { Width = format.Width, Height = format.Height, FrameRate = format.FrameRate, BitRate = 2_000_000, KeyFrameInterval = 30 }
                : new VideoPipelineOptions()),
        });
        var controller = new RemoteSessionController(controllerConn, decoder, renderer);
        var controllerTask = Task.Run(() => controller.RunAsync(cts.Token));
        await Task.Delay(50);
        var hostTask = Task.Run(() => host.RunAsync(cts.Token));

        var sw = Stopwatch.StartNew();
        while (controller.HostHello is null && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(20);
        }
        Assert(controller.HostHello is not null, "未收到被控端 hello");

        // 码率热重配：成功并回读实际生效值。
        var bitrateResult = await controller.SendVideoRenegotiateAsync(bitrateKbps: 1500, ct: cts.Token);
        Assert(bitrateResult.Ok == true, $"码率热重配失败: {bitrateResult.ErrorText}");
        Assert(bitrateResult.AppliedBitrateKbps is int ab && ab == 1500, $"码率回读不一致: {bitrateResult.AppliedBitrateKbps}");

        // 帧率重新协商：下一帧前重建编码器生效，回执携带目标 fps。
        var fpsResult = await controller.SendVideoRenegotiateAsync(fps: 30, ct: cts.Token);
        Assert(fpsResult.Ok == true, $"帧率协商失败: {fpsResult.ErrorText}");
        Assert(fpsResult.AppliedFps == 30, $"帧率回执错误: {fpsResult.AppliedFps}");
        sw.Restart();
        string? fpsLog = null;
        while (sw.ElapsedMilliseconds < 5000)
        {
            lock (hostLogs)
            {
                fpsLog = hostLogs.FirstOrDefault(l => l.Contains("帧率重新协商为 30", StringComparison.Ordinal));
            }
            if (fpsLog is not null)
            {
                break;
            }
            await Task.Delay(20);
        }
        Assert(fpsLog is not null, "被控端未按新帧率重建编码器（无日志）");

        // 非法帧率：被控端拒绝且不改变参数。
        var badFps = await controller.SendVideoRenegotiateAsync(fps: 500, ct: cts.Token);
        Assert(badFps.Ok == false && (badFps.ErrorText ?? string.Empty).Contains("帧率无效", StringComparison.Ordinal), "非法帧率应返回明确失败");

        // 截屏快照：流建立后取一帧解码 NV12 快照（尺寸与 hello 一致）。
        sw.Restart();
        VideoFrameSnapshot? snapshot = null;
        while (snapshot is null && sw.ElapsedMilliseconds < 8000)
        {
            snapshot = await controller.CaptureLatestFrameAsync(TimeSpan.FromMilliseconds(500), cts.Token);
        }
        Assert(snapshot is not null, "截屏快照未在流内取得");
        Assert(snapshot!.Width == 320 && snapshot.Height == 180 && snapshot.Nv12.Length == 320 * 180 * 3 / 2,
            $"截屏快照尺寸/负载错误: {snapshot.Width}x{snapshot.Height} len={snapshot.Nv12.Length}");

        cts.Cancel();
        try { await controllerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        try { await hostTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    /// <summary>控制信道新消息经 ARQ 分帧/重组后字段无损（缩放请求、协商请求、多屏列表回执）。</summary>
    private static async Task TestDisplayProtocolFraming()
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        var acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var hostConn = await ArqConnection.ConnectAsync(clientLink);
        await using var controllerConn = await acceptTask;
        var hostControl = new ControlChannel(hostConn);
        var clientControl = new ControlChannel(controllerConn);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await hostControl.SendAsync(new ControlMessage
        {
            Type = ControlMessageTypes.DisplayRequest,
            RequestId = "42",
            Action = DisplayActions.SetScale,
            ScalePercent = 125,
        }, cts.Token);
        await hostControl.SendAsync(new ControlMessage
        {
            Type = ControlMessageTypes.VideoRenegotiate,
            RequestId = "43",
            TargetFps = 30,
            BitrateKbps = 8000,
        }, cts.Token);
        await hostControl.SendAsync(new ControlMessage
        {
            Type = ControlMessageTypes.DisplayResult,
            RequestId = "44",
            Action = DisplayActions.ListMonitors,
            Ok = true,
            Monitors = new[]
            {
                new DisplayMonitor { Index = 0, DeviceName = "\\\\.\\DISPLAY1", IsPrimary = true, Active = true, Width = 2560, Height = 1600, RefreshHz = 60, ScalePercent = 150 },
                new DisplayMonitor { Index = 1, DeviceName = "\\\\.\\DISPLAY2", Active = true, ScalePercent = 100 },
            },
        }, cts.Token);

        ControlMessage? scaleMsg = await clientControl.ReceiveAsync(cts.Token);
        ControlMessage? renegotiateMsg = await clientControl.ReceiveAsync(cts.Token);
        ControlMessage? monitorsMsg = await clientControl.ReceiveAsync(cts.Token);
        Assert(scaleMsg is not null
            && scaleMsg.Type == ControlMessageTypes.DisplayRequest
            && scaleMsg.Action == DisplayActions.SetScale
            && scaleMsg.ScalePercent == 125
            && scaleMsg.RequestId == "42", "缩放请求经 ARQ 分帧后字段损坏");
        Assert(renegotiateMsg is not null
            && renegotiateMsg.Type == ControlMessageTypes.VideoRenegotiate
            && renegotiateMsg.TargetFps == 30
            && renegotiateMsg.BitrateKbps == 8000, "协商请求经 ARQ 分帧后字段损坏");
        Assert(monitorsMsg is not null
            && monitorsMsg.Type == ControlMessageTypes.DisplayResult
            && monitorsMsg.Monitors is { Length: 2 }, "多屏列表回执经 ARQ 分帧后丢失");
        Assert(monitorsMsg.Monitors![0].ScalePercent == 150
            && monitorsMsg.Monitors[0].IsPrimary
            && monitorsMsg.Monitors[1].DeviceName == "\\\\.\\DISPLAY2", "多屏列表字段损坏");
    }

    private static async Task TestRelayPresence()
    {
        await using var relay = new FakeRelayServer();
        await using var dateServer = new FakeDateServer();
        var endpoints = new ServerEndpoints
        {
            RelayHost = "127.0.0.1",
            RelayPort = relay.EndPoint.Port,
            AuthHost = "127.0.0.1",
            AuthPort = dateServer.Port,
        };
        const string hostId = "555555555";
        await using var probe = new PresenceProbeClient(endpoints);

        // 1) 上线可见耗时
        var beacon = new PresenceBeacon(endpoints, hostId);
        var sw = Stopwatch.StartNew();
        beacon.Start();
        bool online = false;
        while (sw.ElapsedMilliseconds < 4000)
        {
            if (await probe.ProbeAsync(hostId, TimeSpan.FromMilliseconds(700)))
            {
                online = true;
                break;
            }
        }
        Assert(online, "信标启动后探测未上线");
        long onlineMs = sw.ElapsedMilliseconds;
        Console.WriteLine($"       presence: 信标启动→探测在线耗时 {onlineMs}ms（含 Auth Date 校准，单次探测超时 700ms）");

        // 2) 稳定在线探测
        for (int i = 0; i < 3; i++)
        {
            Assert(await probe.ProbeAsync(hostId, TimeSpan.FromMilliseconds(700)), $"在线稳定探测失败 #{i}");
        }

        // 3) 去抖/TTL 逻辑：单次或两次失败不转离线，连续 3 次才离线；超过 TTL 未确认降级为未知
        var stab = new PresenceStabilizer(offlineThreshold: 3, onlineTtl: TimeSpan.FromSeconds(15));
        var t0 = DateTimeOffset.UtcNow;
        Assert(stab.OnProbe(true, t0, false) == PresenceChange.Online, "首次成功应转在线");
        Assert(stab.OnProbe(false, t0.AddSeconds(1), true) == PresenceChange.None, "单次失败不应转离线");
        Assert(stab.OnProbe(false, t0.AddSeconds(2), true) == PresenceChange.None, "两次失败不应转离线");
        Assert(stab.OnProbe(true, t0.AddSeconds(3), true) == PresenceChange.Online, "抖动后恢复应在线");
        Assert(stab.OnProbe(false, t0.AddSeconds(4), true) == PresenceChange.None, "抖动 1");
        Assert(stab.OnProbe(false, t0.AddSeconds(5), true) == PresenceChange.None, "抖动 2");
        Assert(stab.OnProbe(true, t0.AddSeconds(6), true) == PresenceChange.Online, "抖动恢复");
        Assert(stab.OnProbe(false, t0.AddSeconds(7), true) == PresenceChange.None, "连续失败 1");
        Assert(stab.OnProbe(false, t0.AddSeconds(8), true) == PresenceChange.None, "连续失败 2");
        Assert(stab.OnProbe(false, t0.AddSeconds(9), true) == PresenceChange.Offline, "连续 3 次失败应转离线");
        var stale = new PresenceStabilizer(3, TimeSpan.FromSeconds(15));
        Assert(stale.OnProbe(true, t0, false) == PresenceChange.Online, "TTL 准备失败");
        Assert(stale.OnProbe(false, t0.AddSeconds(16), true) == PresenceChange.Unknown, "超过 TTL 未确认应降级为未知");
        Assert(stab.OnProbe(true, t0.AddSeconds(30), true) == PresenceChange.Online, "离线后成功探测应自动恢复在线");
        // 中继不可达：绝不累计离线失败；连续两次无法判定降级为 Unknown
        var unknownStab = new PresenceStabilizer(3, TimeSpan.FromSeconds(15));
        Assert(unknownStab.OnProbe(true, t0, false) == PresenceChange.Online, "Unknown 用例准备失败");
        Assert(unknownStab.OnProbeUnknown(t0.AddSeconds(1), currentlyOnline: true, currentlyKnown: true) == PresenceChange.None, "单次中继不可达不应立即变化");
        Assert(unknownStab.OnProbeUnknown(t0.AddSeconds(2), currentlyOnline: true, currentlyKnown: true) == PresenceChange.Unknown, "连续两次中继不可达应降级 Unknown");
        Assert(unknownStab.Failures == 0, $"中继不可达不应累计离线失败，实际 {unknownStab.Failures}");
        Assert(unknownStab.OnProbeUnknown(t0.AddSeconds(3), currentlyOnline: false, currentlyKnown: false) == PresenceChange.None, "已 Unknown 应保持 Unknown");
        var unknownFromOffline = new PresenceStabilizer(3, TimeSpan.FromSeconds(15));
        unknownFromOffline.ConfirmOffline(t0);
        Assert(unknownFromOffline.OnProbeUnknown(t0.AddSeconds(1), false, true) == PresenceChange.None, "单次不可达暂不变");
        Assert(unknownFromOffline.OnProbeUnknown(t0.AddSeconds(2), false, true) == PresenceChange.Unknown, "离线状态遇中继不可达也应回到 Unknown");

        // 4) 下线判定耗时（中继可达但目标无应答 → Offline）
        await beacon.DisposeAsync();
        sw.Restart();
        PresenceProbeOutcome offlineOutcome = await probe.ProbeWithOutcomeAsync(hostId, TimeSpan.FromMilliseconds(700));
        long offlineProbeMs = sw.ElapsedMilliseconds;
        Assert(offlineOutcome == PresenceProbeOutcome.Offline, $"信标停止后应判 Offline，实际 {offlineOutcome}");
        Assert(!await probe.ProbeAsync(hostId, TimeSpan.FromMilliseconds(700)), "信标停止后 ProbeAsync 仍返回在线");
        Console.WriteLine($"       presence: 信标停止→单次探测判离线 {offlineProbeMs}ms；连续 {stab.OfflineThreshold} 次失败≈{offlineProbeMs * stab.OfflineThreshold}ms");

        // 4.1) 中继不可达时不误判为离线（返回 Unknown），等待探测网络恢复
        var unreachable = new ServerEndpoints
        {
            RelayHost = "127.0.0.1",
            RelayPort = 9,
            AuthHost = "127.0.0.1",
            AuthPort = dateServer.Port,
        };
        await using var probeUnreachable = new PresenceProbeClient(unreachable);
        PresenceProbeOutcome unreachableOutcome = await probeUnreachable.ProbeWithOutcomeAsync(hostId, TimeSpan.FromMilliseconds(400));
        Assert(unreachableOutcome == PresenceProbeOutcome.Unknown, $"中继不可达应返回 Unknown，实际 {unreachableOutcome}");
        Console.WriteLine("       presence: 中继不可达→返回 Unknown（不误判离线）");

        // 4.2) 已在线后中继不可达：连续探测均为 Unknown，绝不转 Offline，最终降级 Unknown（检测中）
        {
            await using var relay2 = new FakeRelayServer();
            await using var dateServer2 = new FakeDateServer();
            var ep2 = new ServerEndpoints
            {
                RelayHost = "127.0.0.1",
                RelayPort = relay2.EndPoint.Port,
                AuthHost = "127.0.0.1",
                AuthPort = dateServer2.Port,
            };
            await using var probe2 = new PresenceProbeClient(ep2);
            var beaconOnline = new PresenceBeacon(ep2, "666666666");
            beaconOnline.Start();
            bool ok = await WaitProbeOnlineAsync(probe2, "666666666", 4000);
            Assert(ok, "中继断开用例：应先在线");
            var stateStab = new PresenceStabilizer(3, TimeSpan.FromSeconds(15));
            stateStab.ConfirmOnline(DateTimeOffset.UtcNow);
            DevicePresenceState state = DevicePresenceState.Online;
            await relay2.DisposeAsync();
            var tNow = DateTimeOffset.UtcNow;
            bool sawOffline = false;
            bool sawOnlineAgain = false;
            for (int i = 0; i < 3; i++)
            {
                PresenceProbeOutcome outcome = await probe2.ProbeWithOutcomeAsync("666666666", TimeSpan.FromMilliseconds(400));
                Assert(outcome != PresenceProbeOutcome.Offline, $"在线后中继不可达被判 Offline（第 {i} 次）");
                if (outcome == PresenceProbeOutcome.Online)
                {
                    sawOnlineAgain = true;
                }
                PresenceChange change = stateStab.OnProbeUnknown(
                    tNow.AddSeconds(i),
                    currentlyOnline: state == DevicePresenceState.Online,
                    currentlyKnown: state != DevicePresenceState.Unknown);
                if (change == PresenceChange.Offline)
                {
                    sawOffline = true;
                    state = DevicePresenceState.Offline;
                }
                else if (change == PresenceChange.Online)
                {
                    state = DevicePresenceState.Online;
                }
                else if (change == PresenceChange.Unknown)
                {
                    state = DevicePresenceState.Unknown;
                }
            }
            Assert(!sawOffline, "在线后中继不可达不应转离线");
            Assert(state == DevicePresenceState.Unknown, $"在线后中继不可达最终应保持 Unknown，实际 {state}");
            Console.WriteLine($"       presence: 在线后中继不可达→保持/降级 Unknown（never Offline，onlineAgain={sawOnlineAgain}）");
            await beaconOnline.DisposeAsync();
        }

        // 5) 同时间桶快速重启（旧信标残留一侧）→ 时间桶轮换后应自愈
        var beacon2 = new PresenceBeacon(endpoints, hostId);
        sw.Restart();
        beacon2.Start();
        bool restartOnline = await WaitProbeOnlineAsync(probe, hostId, 10_000);
        Assert(restartOnline, "快速重启后信标未能恢复在线");
        Console.WriteLine($"       presence: 快速重启恢复在线耗时 {sw.ElapsedMilliseconds}ms（时间桶 {RelayPresenceProtocol.BucketMs}ms）");
        await beacon2.DisposeAsync();

        // 6) 时钟偏移容忍：两端本地时钟不同，但均通过 Auth HTTP Date 校准到同一 server-now
        int skewCase = 0;
        foreach ((double beaconOffset, double probeOffset) in new[] { (7.6, 0.0), (-7.6, 0.0), (30.0, 0.0), (-30.0, 0.0) })
        {
            skewCase++;
            string skewDeviceId = "70000000" + skewCase.ToString(CultureInfo.InvariantCulture);
            await TestPresenceClockSkewAsync(relay, dateServer, endpoints, skewDeviceId, beaconOffset, probeOffset, expectOnline: true);
        }
        // 6.1) Auth 不可达（未校准）时，当前桶+下一桶覆盖仍可容忍 ±1 桶（约 3 秒）偏差
        {
            await using var relay3 = new FakeRelayServer();
            var epUncal = new ServerEndpoints
            {
                RelayHost = "127.0.0.1",
                RelayPort = relay3.EndPoint.Port,
                AuthHost = "127.0.0.1",
                AuthPort = 9,
            };
            await TestPresenceClockSkewAsync(relay3, null, epUncal, "888888888", 2.0, 0.0, expectOnline: true);
        }
    }

    private enum DevicePresenceState
    {
        Unknown,
        Online,
        Offline,
    }

    private static async Task TestPresenceClockSkewAsync(
        FakeRelayServer relay,
        FakeDateServer? dateServer,
        ServerEndpoints endpoints,
        string deviceId,
        double beaconOffsetSeconds,
        double probeOffsetSeconds,
        bool expectOnline)
    {
        await using var probe = new PresenceProbeClient(
            endpoints,
            null,
            () => DateTimeOffset.UtcNow.AddSeconds(probeOffsetSeconds));
        var beacon = new PresenceBeacon(
            endpoints,
            deviceId,
            null,
            () => DateTimeOffset.UtcNow.AddSeconds(beaconOffsetSeconds));
        var sw = Stopwatch.StartNew();
        beacon.Start();
        bool online = false;
        while (sw.ElapsedMilliseconds < 6000)
        {
            if (await probe.ProbeAsync(deviceId, TimeSpan.FromMilliseconds(700)))
            {
                online = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert(online == expectOnline, $"时钟偏移 beacon={beaconOffsetSeconds:+0.0;-0.0}s probe={probeOffsetSeconds:+0.0;-0.0}s 探测结果 {online}，预期 {expectOnline}");
        if (expectOnline)
        {
            Assert(sw.ElapsedMilliseconds < 5000, $"时钟偏移 {beaconOffsetSeconds}s 下发现在线耗时过长: {sw.ElapsedMilliseconds}ms");
            // 连续探测保持在线
            for (int i = 0; i < 2; i++)
            {
                Assert(await probe.ProbeAsync(deviceId, TimeSpan.FromMilliseconds(700)), $"时钟偏移 {beaconOffsetSeconds}s 下后续探测掉线 #{i}");
            }
            Console.WriteLine($"       presence: 时钟偏移 beacon={beaconOffsetSeconds:+0.0;-0.0}s probe={probeOffsetSeconds:+0.0;-0.0}s → 发现耗时 {sw.ElapsedMilliseconds}ms（校准={probe.ClockCalibrated} offset={probe.ClockOffset.TotalMilliseconds:F0}ms）");
        }
        await beacon.DisposeAsync();
        await Task.Delay(100);
    }

    private static async Task<bool> WaitProbeOnlineAsync(PresenceProbeClient probe, string deviceId, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (await probe.ProbeAsync(deviceId, TimeSpan.FromMilliseconds(700)))
            {
                return true;
            }
            await Task.Delay(100);
        }
        return false;
    }

    private static void CreatePipelineOptions(out VideoPipelineOptions options)
    {
        options = new VideoPipelineOptions { Width = 320, Height = 180, FrameRate = 60, KeyFrameInterval = 30, BitRate = 8_000_000 };
    }

    private sealed class VerifyingRenderer : IVideoRenderer
    {
        private readonly int _target;
        private long _verified;
        public Action? OnCompleted { get; set; }
        public long VerifiedFrames => Interlocked.Read(ref _verified);
        public uint LastSequence { get; private set; }
        public string Name => "SyntheticPatternVerifier";

        public VerifyingRenderer(int target) => _target = target;

        public void Render(DecodedVideoFrame frame)
        {
            if (frame.Width != 320 || frame.Height != 180)
            {
                throw new InvalidDataException($"渲染帧分辨率错误: {frame.Width}x{frame.Height}");
            }
            byte[] expected = SyntheticPayload.GenerateNv12(frame.Sequence, frame.Width, frame.Height);
            if (frame.YStride != frame.Width || frame.UvStride != frame.Width)
            {
                throw new InvalidDataException("NV12 行跨度错误");
            }
            if (!expected.AsSpan().SequenceEqual(frame.Nv12))
            {
                throw new InvalidDataException($"渲染帧 seq={frame.Sequence} 像素校验失败");
            }
            long n = Interlocked.Increment(ref _verified);
            LastSequence = frame.Sequence;
            if (n >= _target)
            {
                OnCompleted?.Invoke();
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>测试用：对发送方向按概率丢包/重复/乱序的 UDP 链路装饰器。</summary>
    private sealed class LossyDatagramLink : IDatagramLink
    {
        private readonly IDatagramLink _inner;
        private readonly double _drop, _dup, _reorder;
        private readonly Random _random;
        private readonly object _gate = new();
        private long _dropped, _duplicated, _reordered, _sent;

        public LossyDatagramLink(IDatagramLink inner, double drop, double dup, double reorder, int seed)
        {
            _inner = inner;
            _drop = drop;
            _dup = dup;
            _reorder = reorder;
            _random = new Random(seed);
        }

        public long Dropped => Interlocked.Read(ref _dropped);
        public long Duplicated => Interlocked.Read(ref _duplicated);
        public long Reordered => Interlocked.Read(ref _reordered);
        public long Sent => Interlocked.Read(ref _sent);

        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

        public EndPoint? RemoteEndPoint
        {
            get => _inner.RemoteEndPoint;
            set => _inner.RemoteEndPoint = value;
        }

        public ChannelReader<ReceivedDatagram> Incoming => _inner.Incoming;

        public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        {
            double a, b, c;
            lock (_gate)
            {
                a = _random.NextDouble();
                b = _random.NextDouble();
                c = _random.NextDouble();
            }
            Interlocked.Increment(ref _sent);
            if (a < _drop)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            byte[] copy = datagram.ToArray();
            await _inner.SendAsync(copy, ct).ConfigureAwait(false);
            if (b < _dup)
            {
                Interlocked.Increment(ref _duplicated);
                await _inner.SendAsync(copy, ct).ConfigureAwait(false);
            }
            if (c < _reorder)
            {
                Interlocked.Increment(ref _reordered);
                int delayMs;
                lock (_gate)
                {
                    delayMs = 2 + _random.Next(8);
                }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    try
                    {
                        await _inner.SendAsync(copy, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                });
            }
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    /// <summary>测试用假 Auth HTTP 时间源：任意请求返回带 RFC 1123 Date 头的响应，用于在线状态时钟校准测试。</summary>
    private sealed class FakeDateServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public FakeDateServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleAsync(client));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    var buffer = new byte[1024];
                    // 读到请求头结束即可
                    int total = 0;
                    while (total < buffer.Length)
                    {
                        int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), _cts.Token).ConfigureAwait(false);
                        if (n <= 0)
                        {
                            break;
                        }
                        total += n;
                        if (total >= 4 && buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8) >= 0)
                        {
                            break;
                        }
                    }
                    string date = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);
                    const string body = "{\"ok\":true,\"protocol\":2}";
                    string head = "HTTP/1.1 200 OK\r\n" +
                                  $"Date: {date}\r\n" +
                                  "Content-Type: application/json; charset=utf-8\r\n" +
                                  $"Content-Length: {body.Length}\r\n" +
                                  "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(body), _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>测试用假中继：按线上协议（0x01 注册 / 0x02 数据 / 0x03 状态）转发原始 payload。</summary>
    private sealed class FakeRelayServer : IAsyncDisposable
    {
        private sealed class SessionState
        {
            public IPEndPoint? A;
            public IPEndPoint? B;
        }

        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Dictionary<string, SessionState> _sessions = new();
        private int _disposed;
        public long ForwardedPackets;
        public int RegisteredEndpoints;

        public FakeRelayServer()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
            _loop = Task.Run(LoopAsync);
        }

        public IPEndPoint EndPoint { get; }

        private async Task LoopAsync()
        {
            byte[] buffer = new byte[4096];
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token).ConfigureAwait(false);
                    var span = buffer.AsSpan(0, result.ReceivedBytes);
                    if (span.Length == 0)
                    {
                        continue;
                    }
                    var source = (IPEndPoint)result.RemoteEndPoint;
                    if (span[0] == 1)
                    {
                        Register(span[1..], source);
                    }
                    else if (span[0] == 2)
                    {
                        Forward(span, source);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                }
            }
        }

        private void Register(ReadOnlySpan<byte> jsonSpan, IPEndPoint source)
        {
            string? session;
            try
            {
                using var doc = JsonDocument.Parse(jsonSpan.ToArray());
                session = doc.RootElement.TryGetProperty("session", out var s) ? s.GetString() : null;
            }
            catch (JsonException)
            {
                return;
            }
            if (string.IsNullOrEmpty(session))
            {
                return;
            }

            SessionState state;
            bool initiator;
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(session, out state!))
                {
                    state = new SessionState();
                    _sessions[session] = state;
                }
                if (state.A is not null && state.A.Equals(source))
                {
                    initiator = true;
                }
                else if (state.B is not null && state.B.Equals(source))
                {
                    initiator = false;
                }
                else if (state.A is null)
                {
                    state.A = source;
                    initiator = true;
                    RegisteredEndpoints++;
                }
                else
                {
                    state.B = source;
                    initiator = false;
                    RegisteredEndpoints++;
                }
                int ready = (state.A is null ? 0 : 1) + (state.B is null ? 0 : 1);
                byte[] replyJson = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    ok = true,
                    ready,
                    initiator,
                });
                byte[] reply = new byte[1 + replyJson.Length];
                reply[0] = 3;
                replyJson.CopyTo(reply, 1);
                _socket.SendTo(reply, SocketFlags.None, source);
            }
        }

        private void Forward(ReadOnlySpan<byte> span, IPEndPoint source)
        {
            if (span.Length < 3)
            {
                return;
            }
            int sLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(1, 2));
            if (span.Length < 3 + sLen)
            {
                return;
            }
            string session = Encoding.UTF8.GetString(span.Slice(3, sLen));
            byte[] payload = span[(3 + sLen)..].ToArray();
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(session, out var state) || state.A is null || state.B is null)
                {
                    return;
                }
                IPEndPoint? target = null;
                if (state.A.Equals(source))
                {
                    target = state.B;
                }
                else if (state.B.Equals(source))
                {
                    target = state.A;
                }
                if (target is not null)
                {
                    _socket.SendTo(payload, SocketFlags.None, target);
                    Interlocked.Increment(ref ForwardedPackets);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _cts.Cancel();
            _socket.Dispose();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// 假 TCP 中继服务：按 relay-server.js TCP 监听实现（[u16 BE 帧长] 分帧；0x01 注册 / 0x02 数据；
    /// 回 0x03 JSON；转发 0x04 + payload），用于 SelfTest 验证 TcpRelayStreamLink。
    /// </summary>
    private sealed class FakeTcpRelayServer : IAsyncDisposable
    {
        private sealed class ClientState
        {
            public TcpClient Client = null!;
            public NetworkStream Stream = null!;
            public string? Session;
            public bool SideA;
        }

        private sealed class SessionState
        {
            public ClientState? A;
            public ClientState? B;
        }

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly List<ClientState> _clients = new();
        private readonly Dictionary<string, SessionState> _sessions = new();
        private int _disposed;
        public long ForwardedPackets;
        public int RegisteredConnections;

        public FakeTcpRelayServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            EndPoint = (IPEndPoint)_listener.LocalEndpoint;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public IPEndPoint EndPoint { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                client.NoDelay = true;
                var state = new ClientState { Client = client, Stream = client.GetStream() };
                lock (_clients)
                {
                    _clients.Add(state);
                }
                _ = Task.Run(() => ClientLoopAsync(state));
            }
        }

        private async Task ClientLoopAsync(ClientState state)
        {
            byte[] header = new byte[2];
            byte[] buffer = new byte[ushort.MaxValue];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await ReadExactAsync(state.Stream, header).ConfigureAwait(false);
                    int bodyLength = BinaryPrimitives.ReadUInt16BigEndian(header);
                    if (bodyLength == 0)
                    {
                        continue;
                    }
                    await ReadExactAsync(state.Stream, buffer.AsMemory(0, bodyLength)).ConfigureAwait(false);
                    HandleFrame(state, buffer.AsSpan(0, bodyLength));
                }
            }
            catch
            {
                // 连接结束：立即释放侧别（比 UDP 120s 空闲更快回收）。
            }
            finally
            {
                Release(state);
            }
        }

        private void HandleFrame(ClientState state, ReadOnlySpan<byte> body)
        {
            if (body.IsEmpty)
            {
                return;
            }
            byte type = body[0];
            if (type == 1)
            {
                Register(state, body[1..]);
            }
            else if (type == 2)
            {
                Forward(state, body);
            }
        }

        private void Register(ClientState state, ReadOnlySpan<byte> jsonSpan)
        {
            string? session;
            try
            {
                using var doc = JsonDocument.Parse(jsonSpan.ToArray());
                session = doc.RootElement.TryGetProperty("session", out var s) ? s.GetString() : null;
            }
            catch (JsonException)
            {
                return;
            }
            if (string.IsNullOrEmpty(session))
            {
                return;
            }
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(session, out var st))
                {
                    st = new SessionState();
                    _sessions[session] = st;
                }
                if (ReferenceEquals(st.A, state))
                {
                    // 重复注册：不重新分配侧别。
                }
                else if (st.A is null)
                {
                    st.A = state;
                    state.SideA = true;
                    RegisteredConnections++;
                }
                else if (!ReferenceEquals(st.B, state))
                {
                    st.B = state;
                    state.SideA = false;
                    RegisteredConnections++;
                }
                state.Session = session;
                int ready = (st.A is null ? 0 : 1) + (st.B is null ? 0 : 1);
                bool initiator = state.SideA;
                byte[] replyJson = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, ready, initiator });
                WriteFrame(state, new byte[] { 3 }.Concat(replyJson).ToArray());
            }
        }

        private void Forward(ClientState state, ReadOnlySpan<byte> body)
        {
            if (body.Length < 3 || state.Session is null)
            {
                return;
            }
            int sLen = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(1, 2));
            if (body.Length < 3 + sLen)
            {
                return;
            }
            string session = Encoding.UTF8.GetString(body.Slice(3, sLen));
            byte[] payload = body[(3 + sLen)..].ToArray();
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(session, out var st))
                {
                    return;
                }
                ClientState? target = st.A is not null && ReferenceEquals(st.A, state) ? st.B :
                                      st.B is not null && ReferenceEquals(st.B, state) ? st.A : null;
                if (target is null)
                {
                    return;
                }
                byte[] forwarded = new byte[1 + payload.Length];
                forwarded[0] = 4;
                payload.CopyTo(forwarded, 1);
                WriteFrame(target, forwarded);
                Interlocked.Increment(ref ForwardedPackets);
            }
        }

        private static void WriteFrame(ClientState state, byte[] body)
        {
            byte[] frame = new byte[2 + body.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)body.Length);
            body.CopyTo(frame, 2);
            try
            {
                state.Stream.Write(frame);
                state.Stream.Flush();
            }
            catch
            {
            }
        }

        private void Release(ClientState state)
        {
            lock (_sessions)
            {
                if (state.Session is not null && _sessions.TryGetValue(state.Session, out var st))
                {
                    if (ReferenceEquals(st.A, state))
                    {
                        st.A = null;
                    }
                    if (ReferenceEquals(st.B, state))
                    {
                        st.B = null;
                    }
                }
            }
            try
            {
                state.Client.Close();
            }
            catch
            {
            }
            lock (_clients)
            {
                _clients.Remove(state);
            }
        }

        private static async Task ReadExactAsync(NetworkStream stream, Memory<byte> target)
        {
            int total = 0;
            while (total < target.Length)
            {
                int read = await stream.ReadAsync(target[total..]).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("EOF");
                }
                total += read;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }
            lock (_clients)
            {
                foreach (var c in _clients)
                {
                    try
                    {
                        c.Client.Close();
                    }
                    catch
                    {
                    }
                }
            }
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }
}
