using System.Runtime.InteropServices;

namespace P2PRemote.Media.Windows;

public sealed record VirtualDisplayOutputInfo(
    string AdapterName,
    string DeviceName,
    int Width,
    int Height,
    bool Attached,
    bool IsVirtual,
    bool IsIddCx)
{
    public override string ToString() => $"{AdapterName} / {DeviceName} {Width}x{Height} attached={Attached}";
}

public sealed record DisplayDeviceInfo(string DeviceName, string DeviceString, uint StateFlags)
{
    public bool Active => (StateFlags & 0x1) != 0;
    public bool AttachedToDesktop => (StateFlags & 0x4) != 0;
    public bool Mirroring => (StateFlags & 0x8) != 0;
    public override string ToString() => $"{DeviceString} {DeviceName} active={Active} attached={AttachedToDesktop}";
}

public sealed class VirtualDisplaySummary
{
    public bool Supported { get; init; }
    public VirtualDisplayOutputInfo? ActiveOutput { get; init; }
    public IReadOnlyList<VirtualDisplayOutputInfo> Outputs { get; init; } = Array.Empty<VirtualDisplayOutputInfo>();
    public IReadOnlyList<DisplayDeviceInfo> DisplayDevices { get; init; } = Array.Empty<DisplayDeviceInfo>();
    public IReadOnlyList<string> VirtualAdapters { get; init; } = Array.Empty<string>();
    public string AdapterNames => VirtualAdapters.Count == 0 ? "无" : string.Join("; ", VirtualAdapters);
    public string? Reason { get; init; }
}

/// <summary>
/// 检测系统已安装的虚拟显示适配器/输出（EnumDisplayDevices + DXGI 输出）。
/// 识别与状态上报；创建/启用新虚拟屏的能力由内置 RustDeskIddDriver（见 RustDeskIddVirtualDisplay）
/// 经驱动控制接口（设备接口 GUID 781EF630-…）提供，此处通过 ControlInterfacePresent 如实上报可用性。
/// </summary>
public static class VirtualDisplayDetector
{
    private static readonly string[] VirtualKeywords =
    {
        "virtual", "idd", "indirect", "gameviewer", "rustdesk", "luminal", "parsec", "displaylink", "spacedesk",
    };

    private static readonly string[] IddCxKeywords =
    {
        "idd", "indirect", "rustdeskidd", "virtual display", "gameviewer", "luminal",
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDeviceNative
    {
        public int Cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;

        public static DisplayDeviceNative Create() => new()
        {
            Cb = Marshal.SizeOf<DisplayDeviceNative>(),
            DeviceName = string.Empty,
            DeviceString = string.Empty,
            DeviceId = string.Empty,
            DeviceKey = string.Empty,
        };
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DisplayDeviceNative lpDisplayDevice, uint dwFlags);

    public static List<DisplayDeviceInfo> EnumerateDisplayDevices()
    {
        var list = new List<DisplayDeviceInfo>();
        try
        {
            for (uint i = 0; i < 32; i++)
            {
                DisplayDeviceNative device = DisplayDeviceNative.Create();
                if (!EnumDisplayDevicesW(null, i, ref device, 0))
                {
                    break;
                }
                if (string.IsNullOrWhiteSpace(device.DeviceString))
                {
                    continue;
                }
                list.Add(new DisplayDeviceInfo(device.DeviceName, device.DeviceString, device.StateFlags));
            }
        }
        catch
        {
        }
        return list;
    }

    public static VirtualDisplaySummary GetSummary()
    {
        var outputs = new List<VirtualDisplayOutputInfo>();
        var virtualAdapters = new List<string>();
        var devices = EnumerateDisplayDevices();
        var virtualDeviceByDisplayName = new Dictionary<string, DisplayDeviceInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (!device.Mirroring && IsVirtualName(device.DeviceString))
            {
                if (!virtualAdapters.Contains(device.DeviceString))
                {
                    virtualAdapters.Add(device.DeviceString);
                }
                virtualDeviceByDisplayName[device.DeviceName] = device;
            }
        }
        try
        {
            foreach (var adapter in DxgiOutputEnumerator.EnumerateAdapters())
            {
                if (IsVirtualName(adapter.Name) && !virtualAdapters.Contains(adapter.Name))
                {
                    virtualAdapters.Add(adapter.Name);
                }
            }
            foreach (var output in DxgiOutputEnumerator.EnumerateAll())
            {
                virtualDeviceByDisplayName.TryGetValue(output.DeviceName, out DisplayDeviceInfo? mappedDevice);
                string adapterName = mappedDevice?.DeviceString ?? output.AdapterName;
                bool isVirtual = mappedDevice is not null || IsVirtualName(output.AdapterName) || IsVirtualName(output.DeviceName);
                bool isIddCx = IsIddCxName(adapterName);
                bool attached = output.AttachedToDesktop || mappedDevice?.AttachedToDesktop == true;
                if (isVirtual && !virtualAdapters.Contains(adapterName))
                {
                    virtualAdapters.Add(adapterName);
                }
                outputs.Add(new VirtualDisplayOutputInfo(
                    adapterName,
                    output.DeviceName,
                    output.Width,
                    output.Height,
                    attached,
                    isVirtual,
                    isIddCx));
            }
        }
        catch
        {
        }

        // 活动虚拟输出：DXGI 输出属于虚拟适配器；若 DXGI 适配器名未被识别但显示设备被标记为虚拟且附着桌面，
        // 仅作为已安装虚拟适配器证据（不伪造活动输出），因此这里只认 DXGI 输出。
        VirtualDisplayOutputInfo? active = outputs.FirstOrDefault(o => o.IsVirtual && o.Attached && o.Width > 0 && o.Height > 0);
        bool controlPresent = RustDeskIddVirtualDisplay.IsControlInterfacePresent();
        string? reason;
        if (active is not null)
        {
            reason = null;
        }
        else if (controlPresent)
        {
            reason = "RustDeskIddDriver 控制接口就绪，可通过虚拟屏开关创建虚拟显示器";
        }
        else if (virtualAdapters.Count > 0)
        {
            reason = $"检测到虚拟显示适配器（{string.Join("; ", virtualAdapters)}）但当前无活动输出，且非 RustDeskIddDriver 可控适配器";
        }
        else
        {
            reason = "未安装虚拟显示驱动：RustDeskIddDriver 随被控端程序分发（IddDriver/RustDeskIddDriver），管理员权限下首次创建虚拟屏时自动安装";
        }
        return new VirtualDisplaySummary
        {
            Supported = virtualAdapters.Count > 0,
            ActiveOutput = active,
            Outputs = outputs,
            DisplayDevices = devices,
            VirtualAdapters = virtualAdapters,
            Reason = reason,
        };
    }

    public static bool IsVirtualName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        return VirtualKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsIddCxName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        return IddCxKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
    }
}
