using P2PRemote.Session.Display;

namespace P2PRemote.SelfTest;

/// <summary>RustDeskIddProtocol（虚拟屏驱动控制协议，纯逻辑）测试。</summary>
internal static class RustDeskIddTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static Task TestProtocolConstants()
    {
        // IOCTL 与 C 参考实现 Public.h 一致：CTL_CODE(0x33, fn, METHOD_BUFFERED, READ|WRITE)
        Assert(RustDeskIddProtocol.IoctlPlugIn == 0x340004u, "IOCTL_PLUG_IN 应为 0x340004");
        Assert(RustDeskIddProtocol.IoctlPlugOut == 0x340008u, "IOCTL_PLUG_OUT 应为 0x340008");
        Assert(RustDeskIddProtocol.IoctlUpdateMonitorMode == 0x34000Cu, "IOCTL_UPDATE_MONITOR_MODE 应为 0x34000C");

        // 设备接口 GUID 与 IddController.c 一致
        Assert(RustDeskIddProtocol.DeviceInterfaceGuid.ToString() == "781ef630-72b2-11d2-b852-00c04eaf5272",
            "DeviceInterfaceGuid 应为 781EF630-72B2-11d2-B852-00C04EAF5272");
        Assert(RustDeskIddProtocol.HardwareId == "RustDeskIddDriver", "HardwareId 应与 INF 匹配");
        Assert(RustDeskIddProtocol.DefaultCapabilityFlags == 0x7u, "能力位应为 Removable|SilentInstall|DriverRequired");
        Assert(RustDeskIddProtocol.SwDeviceLifetimeHandle == 0u, "默认生命周期应为 Handle");
        return Task.CompletedTask;
    }

    public static Task TestPlugInPayload()
    {
        Guid container = new("00112233-4455-6677-8899-aabbccddeeff");
        byte[] payload = RustDeskIddProtocol.BuildPlugInPayload(3, 1, container);
        Assert(payload.Length == RustDeskIddProtocol.PlugInPayloadSize && payload.Length == 24, "CtlPlugIn 应为 24 字节（4+4+16）");
        Assert(BitConverter.ToUInt32(payload, 0) == 3u, "ConnectorIndex 偏移 0");
        Assert(BitConverter.ToUInt32(payload, 4) == 1u, "MonitorEDID 偏移 4");
        byte[] guidBytes = new byte[16];
        container.TryWriteBytes(guidBytes.AsSpan());
        for (int i = 0; i < 16; i++)
        {
            Assert(payload[8 + i] == guidBytes[i], $"ContainerId 字节 {i} 不一致");
        }

        // 状态错误码翻译覆盖全部已知码
        Assert(RustDeskIddProtocol.DescribeStatusError(RustDeskIddProtocol.StatusErrorAdapterNotInit).Contains("未初始化"), "AdapterNotInit 文案");
        Assert(RustDeskIddProtocol.DescribeStatusError(RustDeskIddProtocol.StatusErrorMonitorExists).Contains("已存在"), "MonitorExists 文案");
        Assert(RustDeskIddProtocol.DescribeStatusError(RustDeskIddProtocol.StatusErrorMonitorNotExists).Contains("不存在"), "MonitorNotExists 文案");
        Assert(RustDeskIddProtocol.DescribeStatusError(RustDeskIddProtocol.StatusErrorIndexOor).Contains("越界"), "IndexOor 文案");
        Assert(RustDeskIddProtocol.DescribeStatusError(0xDEAD).Contains("0x"), "未知码应原样带 0x 前缀");
        return Task.CompletedTask;
    }

    public static Task TestPlugOutAndModesPayload()
    {
        byte[] plugOut = RustDeskIddProtocol.BuildPlugOutPayload(5);
        Assert(plugOut.Length == 4, "CtlPlugOut 应为 4 字节");
        Assert(BitConverter.ToUInt32(plugOut, 0) == 5u, "ConnectorIndex 偏移 0");

        byte[] modes = RustDeskIddProtocol.BuildMonitorModesPayload(2, new (uint, uint, uint)[]
        {
            (2560u, 1440u, 60u),
            (1920u, 1080u, 144u),
        });
        Assert(modes.Length == 8 + 12 * 2, "CtlMonitorModes 负载应为 8+12×n 字节");
        Assert(BitConverter.ToUInt32(modes, 0) == 2u, "ConnectorIndex");
        Assert(BitConverter.ToUInt32(modes, 4) == 2u, "ModeCount");
        Assert(BitConverter.ToUInt32(modes, 8) == 2560u, "W0");
        Assert(BitConverter.ToUInt32(modes, 12) == 1440u, "H0");
        Assert(BitConverter.ToUInt32(modes, 16) == 60u, "Sync0");
        Assert(BitConverter.ToUInt32(modes, 20) == 1920u, "W1");
        Assert(BitConverter.ToUInt32(modes, 24) == 1080u, "H1");
        Assert(BitConverter.ToUInt32(modes, 28) == 144u, "Sync1");

        bool threw = false;
        try
        {
            RustDeskIddProtocol.BuildMonitorModesPayload(0, Array.Empty<(uint, uint, uint)>());
        }
        catch (ArgumentException)
        {
            threw = true;
        }
        Assert(threw, "空模式列表应抛 ArgumentException");
        return Task.CompletedTask;
    }
}
