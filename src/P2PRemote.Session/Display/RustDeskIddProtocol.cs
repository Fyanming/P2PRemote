using System.Buffers.Binary;

namespace P2PRemote.Session.Display;

/// <summary>
/// RustDeskIddDriver（间接显示驱动）控制协议常量与负载构造——纯逻辑、无 P/Invoke，
/// 与 C 参考实现 rustdesk-org/RustDeskIddDriver 的 Public.h / IddController.c 一一对应（MS-PL 许可）。
/// 驱动本体与 Windows 互操作见 P2PRemote.Media.Windows（RustDeskIddController / RustDeskIddVirtualDisplay）。
/// </summary>
public static class RustDeskIddProtocol
{
    /// <summary>驱动设备接口 GUID（IddController.c GUID_DEVINTERFACE_IDD_DRIVER_DEVICE）。</summary>
    public static readonly Guid DeviceInterfaceGuid = new("781EF630-72B2-11d2-B852-00C04EAF5272");

    /// <summary>SwDeviceCreate 使用的枚举名/实例 ID/硬件 ID（INF 匹配项）。</summary>
    public const string EnumeratorName = "RustDeskIddDriver";
    public const string ParentDeviceInstance = "HTREE\\ROOT\\0";
    public const string HardwareId = "RustDeskIddDriver";
    public const string DeviceDescription = "RustDesk Idd Driver";

    /// <summary>SW_DEVICE_CAPABILITIES：Removable | SilentInstall | DriverRequired。</summary>
    public const uint SwDeviceCapabilitiesRemovable = 0x1;
    public const uint SwDeviceCapabilitiesSilentInstall = 0x2;
    public const uint SwDeviceCapabilitiesDriverRequired = 0x4;
    public const uint DefaultCapabilityFlags =
        SwDeviceCapabilitiesRemovable | SwDeviceCapabilitiesSilentInstall | SwDeviceCapabilitiesDriverRequired;

    /// <summary>SW_DEVICE_LIFETIME：句柄关闭即移除软件设备（会话结束自动还原的依据）。</summary>
    public const uint SwDeviceLifetimeHandle = 0;

    // IOCTL：CTL_CODE(IOCTL_CHANGER_BASE=0x33, fn, METHOD_BUFFERED, FILE_READ|FILE_WRITE)
    //      = (0x33 &lt;&lt; 16) | (0x3 &lt;&lt; 14) | (fn &lt;&lt; 2) | 0
    public const uint IoctlPlugIn = 0x340004;          // fn=0x1001
    public const uint IoctlPlugOut = 0x340008;         // fn=0x1002
    public const uint IoctlUpdateMonitorMode = 0x34000C; // fn=0x1003

    /// <summary>驱动返回的状态错误（Public.h）。</summary>
    public const uint StatusErrorAdapterNotInit = (3u << 30) + 11;
    public const uint StatusErrorMonitorExists = (3u << 30) + 51;
    public const uint StatusErrorMonitorNotExists = (3u << 30) + 52;
    public const uint StatusErrorMonitorInvalidParam = (3u << 30) + 53;
    public const uint StatusErrorMonitorOom = (3u << 30) + 54;
    public const uint StatusErrorIndexOor = (3u << 30) + 55;

    /// <summary>驱动内置 EDID：0=DELL S2719DGF（2560×1440 类），1=Lenovo Y27fA。</summary>
    public const int MonitorEdidDellS2719Dgf = 0;
    public const int MonitorEdidLenovoY27fa = 1;

    /// <summary>CtlPlugIn { UINT ConnectorIndex; UINT MonitorEDID; GUID ContainerId; } 固定 24 字节（4+4+16）。</summary>
    public const int PlugInPayloadSize = 24;

    public static byte[] BuildPlugInPayload(uint connectorIndex, uint monitorEdid, Guid containerId)
    {
        byte[] buffer = new byte[PlugInPayloadSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), connectorIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), monitorEdid);
        containerId.TryWriteBytes(buffer.AsSpan(8, 16));
        return buffer;
    }

    /// <summary>CtlPlugOut { UINT ConnectorIndex; } 固定 4 字节。</summary>
    public const int PlugOutPayloadSize = 4;

    public static byte[] BuildPlugOutPayload(uint connectorIndex)
    {
        byte[] buffer = new byte[PlugOutPayloadSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, connectorIndex);
        return buffer;
    }

    /// <summary>
    /// CtlMonitorModes { UINT ConnectorIndex; UINT ModeCount; { DWORD W,H,Sync }[]; }
    /// 负载 8 + 12×count 字节（考虑内存对齐： Mode 与 C 布局一致，连续 4 字节字段无填充）。
    /// </summary>
    public static byte[] BuildMonitorModesPayload(uint connectorIndex, IReadOnlyList<(uint Width, uint Height, uint Sync)> modes)
    {
        if (modes.Count == 0)
        {
            throw new ArgumentException("至少需要一个显示模式", nameof(modes));
        }
        byte[] buffer = new byte[8 + 12 * modes.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), connectorIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), (uint)modes.Count);
        for (int i = 0; i < modes.Count; i++)
        {
            int offset = 8 + 12 * i;
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), modes[i].Width);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4, 4), modes[i].Height);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 8, 4), modes[i].Sync);
        }
        return buffer;
    }

    /// <summary>将驱动 DeviceIoControl 失败的错误码翻译为可读文案（未知码原样返回）。</summary>
    public static string DescribeStatusError(uint code) => code switch
    {
        StatusErrorAdapterNotInit => "驱动适配器未初始化",
        StatusErrorMonitorExists => "该连接器已存在虚拟显示器",
        StatusErrorMonitorNotExists => "虚拟显示器不存在",
        StatusErrorMonitorInvalidParam => "虚拟显示器参数无效",
        StatusErrorMonitorOom => "驱动创建显示器内存不足",
        StatusErrorIndexOor => "连接器索引越界",
        _ => $"驱动错误 0x{code:X8}",
    };
}
