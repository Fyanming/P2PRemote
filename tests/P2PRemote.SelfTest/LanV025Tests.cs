using System.Net;
using System.Net.Sockets;
using P2PRemote.Session;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Lan;

namespace P2PRemote.SelfTest;

internal static class LanV025Tests
{
    public static Task TestLanEffectiveState()
    {
        LanEffectiveState pubAuto = LanNetworkProfile.Resolve("auto", LanAdmissionPolicy.SameAccountAndDeviceCode, LanNetworkProfileKind.Public);
        Assert(!pubAuto.Enabled, "Public+auto 应关闭 LAN");
        Assert(pubAuto.DisabledByPublicNetwork, "Public+auto 必须显性标记 DisabledByPublicNetwork");
        Assert(pubAuto.StatusText == "LAN 直连已关闭（网络位置=公用）", "Public+auto 文案不正确: " + pubAuto.StatusText);

        LanEffectiveState pubOn = LanNetworkProfile.Resolve("on", LanAdmissionPolicy.SameAccountOnly, LanNetworkProfileKind.Public);
        Assert(pubOn.Enabled && !pubOn.DisabledByPublicNetwork, "Public+on 应显式启用 LAN");
        Assert(pubOn.StatusText.Contains("已启用", StringComparison.Ordinal), "Public+on 文案不正确: " + pubOn.StatusText);

        LanEffectiveState privAuto = LanNetworkProfile.Resolve("auto", LanAdmissionPolicy.SameAccountOnly, LanNetworkProfileKind.Private);
        Assert(privAuto.Enabled, "Private+auto 应启用 LAN");
        Assert(privAuto.StatusText == "LAN 直连已启用（网络位置=专用）", "Private+auto 文案不正确: " + privAuto.StatusText);

        LanEffectiveState privOff = LanNetworkProfile.Resolve("off", LanAdmissionPolicy.SameAccountOnly, LanNetworkProfileKind.Private);
        Assert(!privOff.Enabled && !privOff.DisabledByPublicNetwork && privOff.Reason == "user_off", "显式关闭状态不正确");

        LanEffectiveState admissionOff = LanNetworkProfile.Resolve("auto", LanAdmissionPolicy.Off, LanNetworkProfileKind.Private);
        Assert(!admissionOff.Enabled && admissionOff.Reason == "admission_off", "准入 Off 状态不正确");

        Assert(LanConstants.AcceptTimeoutMs == 5000, "LAN accept 预算应为独立 5s");
        Assert(LanConstants.ArqHandshakeTimeoutMs == 5000, "ARQ 握手预算应为独立 5s");
        return Task.CompletedTask;
    }

    public static async Task TestExclusiveBindConflict()
    {
        int port = FindFreeUdpPort();
        UnifiedUdpOptions MakeOptions() => new()
        {
            BindAddress = IPAddress.Loopback,
            Port = port,
            EnableLan = true,
            LanPort = port,
            ReuseAddress = false,
            ExclusiveAddressUse = true,
        };
        await using (var first = new UnifiedUdpTransport(MakeOptions()))
        {
            bool threw = false;
            try
            {
                await using var second = new UnifiedUdpTransport(MakeOptions());
            }
            catch (LanPortInUseException ex)
            {
                threw = true;
                Assert(ex.Port == port, "冲突错误码端口不正确");
                Assert(ex.Message.Contains("47820") || ex.Message.Contains(port.ToString(), StringComparison.Ordinal), "冲突错误信息缺少端口");
            }
            Assert(threw, "UDP 独占绑定冲突未抛出 LanPortInUseException");
            Assert(DiagnosticCodes.FromException(new LanPortInUseException(port, "conflict")) == DiagnosticCodes.LanPortInUse, "端口冲突错误码映射错误");
        }
        // 释放后应可重新绑定。
        await using var third = new UnifiedUdpTransport(MakeOptions());
        Assert(third.LocalEndPoint.Port == port, "释放后重新绑定端口失败");
    }

    public static Task TestTimeoutAndHostErrorMapping()
    {
        var relayArq = new ConnectionTimeoutException(DiagnosticCodes.RelayArqTimeout, ConnectionPath.Relay, 5000, "relay arq timeout");
        Assert(DiagnosticCodes.FromException(relayArq) == DiagnosticCodes.RelayArqTimeout, "Relay ARQ 超时错误码映射错误");
        Assert(DiagnosticCodes.FromException(relayArq) != DiagnosticCodes.FirstFrameTimeout, "错误码不应混淆");
        var relayReady = new ConnectionTimeoutException(DiagnosticCodes.RelayReadyTimeout, ConnectionPath.Relay, 10000, "relay ready timeout");
        Assert(DiagnosticCodes.FromException(relayReady) == DiagnosticCodes.RelayReadyTimeout, "Relay ready 超时错误码映射错误");
        var approval = new HostErrorException("approval_timeout", "被控端确认超时");
        Assert(DiagnosticCodes.FromException(approval) == DiagnosticCodes.ApprovalTimeout, "Ask 超时错误码映射错误");
        var denied = new HostErrorException("approval_denied", "拒绝");
        Assert(DiagnosticCodes.FromException(denied) == DiagnosticCodes.ApprovalDenied, "Ask 拒绝错误码映射错误");
        var policyOff = new HostErrorException("policy_off", "策略关闭");
        Assert(DiagnosticCodes.FromException(policyOff) == "HOST_POLICY_OFF", "policy_off 错误码映射错误");
        return Task.CompletedTask;
    }

    public static Task TestRollingTextLog()
    {
        string name = "selftest-rolling-" + Guid.NewGuid().ToString("N")[..6] + ".log";
        string path = Path.Combine(RollingTextLog.Directory, name);
        try
        {
            for (int i = 0; i < 20; i++)
            {
                RollingTextLog.Write(name, $"line {i} device=123456789 password=Secret#{i} " + new string('x', 80), maxBytes: 512, maxFiles: 2);
            }
            Assert(File.Exists(path), "滚动日志未生成");
            Assert(File.Exists(path + ".1"), "滚动日志未轮转出 .1");
            Assert(!File.Exists(path + ".3"), "滚动日志历史文件数超过 maxFiles");
            string content = File.ReadAllText(path);
            Assert(!content.Contains("123456789", StringComparison.Ordinal), "滚动日志设备码未脱敏");
            Assert(!content.Contains("Secret#", StringComparison.Ordinal), "滚动日志密码未脱敏");
            Assert(new FileInfo(path).Length <= 1024, "滚动日志超过大小上限");
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(RollingTextLog.Directory, name + "*"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
        return Task.CompletedTask;
    }

    private static int FindFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
