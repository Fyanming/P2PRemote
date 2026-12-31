using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using P2PRemote.Session.Display;

namespace P2PRemote.Media.Windows;

/// <summary>
/// RustDeskIddDriver（间接显示驱动，MS-PL 许可，源自 rustdesk-org/RustDeskIddDriver）的 Windows 互操作控制层。
/// 职责：
/// 1. 检测驱动控制接口是否就绪（SetupAPI 枚举设备接口）；
/// 2. 以软件设备（SwDeviceCreate）挂载/卸载驱动设备（句柄生命周期 = 虚拟屏生命周期，关闭即自动拔出）；
/// 3. 经 IOCTL 即插/即拔虚拟显示器（IOCTL_CHANGER_IDD_PLUG_IN / PLUG_OUT / UPDATE_MONITOR_MODE）；
/// 4. 驱动安装/卸载（UpdateDriverForPlugAndPlayDevices / DiUninstallDriver，需管理员）。
/// 驱动二进制随主程序分发：IddDriver/RustDeskIddDriver/（微软正式签名 Release：build_github_ci_sign_off）。
/// </summary>
public sealed class RustDeskIddVirtualDisplay : IDisposable
{
    private IntPtr _swDevice;
    private IntPtr _controlHandle = Native.InvalidHandleValue;
    private readonly List<uint> _pluggedConnectors = new();
    private bool _disposed;

    /// <summary>最近一次失败的可读原因（含驱动状态码翻译）。</summary>
    public string? LastError { get; private set; }

    /// <summary>软件设备是否已创建（控制接口可打开）。</summary>
    public bool IsAttached => _swDevice != IntPtr.Zero;

    /// <summary>当前由本实例插入的连接器索引（诊断/日志用）。</summary>
    public IReadOnlyList<uint> PluggedConnectors => _pluggedConnectors;

    /// <summary>驱动控制接口是否就绪（设备接口枚举到且可打开）。</summary>
    public static bool IsControlInterfacePresent()
    {
        try
        {
            return !string.IsNullOrEmpty(GetControlDevicePath());
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前进程是否具备管理员权限（决定能否静默安装驱动）。</summary>
    public static bool IsProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>随主程序分发的驱动 INF 路径（不存在返回 null）。</summary>
    public static string? GetBundledDriverInfPath()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "IddDriver", "RustDeskIddDriver", "RustDeskIddDriver.inf");
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 安装驱动（等价 RustDeskIddApp "i"：UpdateDriverForPlugAndPlayDevices，INSTALLFLAG_FORCE）。
    /// 需要管理员权限；成功返回 rebootRequired。失败时 LastError/异常消息给出可读原因。
    /// </summary>
    public static bool InstallDriver(string fullInfPath, out bool rebootRequired, out string? error)
    {
        rebootRequired = false;
        error = null;
        if (!IsProcessElevated())
        {
            error = "安装显示驱动需要管理员权限（请以管理员身份运行被控端，或用管理员终端执行 pnputil /add-driver <inf> /install）";
            return false;
        }
        try
        {
            if (!Native.UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, RustDeskIddProtocol.HardwareId, fullInfPath, Native.InstallFlagForce, out rebootRequired))
            {
                int err = Marshal.GetLastWin32Error();
                error = $"UpdateDriverForPlugAndPlayDevices 失败（Win32 错误 0x{err:X}：{new Win32Exception(err).Message}）";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"安装驱动异常：{ex.Message}";
            return false;
        }
    }

    /// <summary>卸载驱动（DiUninstallDriver，需管理员）。</summary>
    public static bool UninstallDriver(string fullInfPath, out bool rebootRequired, out string? error)
    {
        rebootRequired = false;
        error = null;
        if (!IsProcessElevated())
        {
            error = "卸载显示驱动需要管理员权限";
            return false;
        }
        try
        {
            if (!Native.DiUninstallDriverW(IntPtr.Zero, fullInfPath, 0, out rebootRequired))
            {
                int err = Marshal.GetLastWin32Error();
                error = $"DiUninstallDriver 失败（Win32 错误 0x{err:X}：{new Win32Exception(err).Message}）";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"卸载驱动异常：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 创建软件设备并打开驱动控制接口（等价 RustDeskIddApp "c"）。
    /// 软件设备生命周期绑定到本实例：Dispose/进程退出即移除设备并自动拔出虚拟屏（会话结束自动还原）。
    /// </summary>
    public static RustDeskIddVirtualDisplay Attach(TimeSpan? attachTimeout = null)
    {
        RustDeskIddVirtualDisplay instance = new();
        try
        {
            instance.AttachCore(attachTimeout ?? TimeSpan.FromSeconds(10));
            return instance;
        }
        catch
        {
            instance.Dispose();
            throw;
        }
    }

    private RustDeskIddVirtualDisplay()
    {
    }

    private void AttachCore(TimeSpan timeout)
    {
        using ManualResetEventSlim created = new(false);
        _createCallback = CreationCallback;
        _createTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Native.SW_DEVICE_CREATE_INFO createInfo = new()
        {
            CbSize = (uint)Marshal.SizeOf<Native.SW_DEVICE_CREATE_INFO>(),
            InstanceId = RustDeskIddProtocol.HardwareId,
            HardwareIds = RustDeskIddProtocol.HardwareId + "\0",
            CompatibleIds = RustDeskIddProtocol.HardwareId + "\0",
            DeviceDescription = RustDeskIddProtocol.DeviceDescription,
            CapabilityFlags = RustDeskIddProtocol.DefaultCapabilityFlags,
        };

        int hr = Native.SwDeviceCreate(
            RustDeskIddProtocol.EnumeratorName,
            RustDeskIddProtocol.ParentDeviceInstance,
            ref createInfo,
            0,
            IntPtr.Zero,
            _createCallback,
            IntPtr.Zero,
            out _swDevice);
        if (hr < 0)
        {
            LastError = $"SwDeviceCreate 失败（HRESULT 0x{hr:X8}）";
            throw new InvalidOperationException(LastError);
        }

        if (!_createTcs.Task.Wait(timeout))
        {
            LastError = "等待软件设备创建超时（驱动可能未安装或被拒绝加载）";
            throw new InvalidOperationException(LastError);
        }
        int hrResult = Volatile.Read(ref _createHr);
        if (hrResult < 0)
        {
            LastError = $"软件设备创建失败（HRESULT 0x{hrResult:X8}）";
            throw new InvalidOperationException(LastError);
        }
        // 句柄生命周期：本实例关闭时移除软件设备并自动拔出显示器
        Native.SwDeviceSetLifetime(_swDevice, RustDeskIddProtocol.SwDeviceLifetimeHandle);

        // 打开控制接口（设备栈就绪可能需要重试）
        _controlHandle = OpenControlHandle(retries: 5, delayMs: 300);
        if (_controlHandle == Native.InvalidHandleValue || _controlHandle == IntPtr.Zero)
        {
            string reason = LastError ?? "未知原因";
            throw new InvalidOperationException($"打开驱动控制接口失败：{reason}");
        }
    }

    private void CreationCallback(IntPtr hSwDevice, int hrCreateResult, IntPtr pContext, string? pszDeviceInstanceId)
    {
        Volatile.Write(ref _createHr, hrCreateResult);
        _createTcs?.TrySetResult(true);
    }

    private IntPtr OpenControlHandle(int retries, int delayMs)
    {
        for (int i = 0; ; i++)
        {
            string? devicePath = GetControlDevicePath();
            if (!string.IsNullOrEmpty(devicePath))
            {
                IntPtr handle = Native.CreateFileW(devicePath, Native.GenericRead | Native.GenericWrite, 0, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
                if (handle != Native.InvalidHandleValue && handle != IntPtr.Zero)
                {
                    return handle;
                }
                int err = Marshal.GetLastWin32Error();
                LastError = $"CreateFile({devicePath}) 失败（Win32 错误 0x{err:X}：{new Win32Exception(err).Message}）";
            }
            else
            {
                LastError = "未枚举到 RustDeskIddDriver 设备接口";
            }
            if (i >= retries)
            {
                return Native.InvalidHandleValue;
            }
            Thread.Sleep(delayMs);
        }
    }

    /// <summary>插入虚拟显示器（等价 RustDeskIddApp "p"；edid 见 RustDeskIddProtocol.MonitorEdid*）。</summary>
    public bool PlugIn(uint connectorIndex, uint monitorEdid = RustDeskIddProtocol.MonitorEdidDellS2719Dgf, int retries = 3)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] payload = RustDeskIddProtocol.BuildPlugInPayload(connectorIndex, monitorEdid, Guid.NewGuid());
        for (int i = 0; ; i++)
        {
            if (Native.DeviceIoControl(_controlHandle, RustDeskIddProtocol.IoctlPlugIn, payload, (uint)payload.Length, null, 0, out _, IntPtr.Zero))
            {
                if (!_pluggedConnectors.Contains(connectorIndex))
                {
                    _pluggedConnectors.Add(connectorIndex);
                }
                LastError = null;
                return true;
            }
            int err = Marshal.GetLastWin32Error();
            LastError = $"DeviceIoControl(PLUG_IN) 失败（Win32 错误 0x{err:X}：{new Win32Exception(err).Message}）";
            if (i >= retries)
            {
                return false;
            }
            Thread.Sleep(500);
        }
    }

    /// <summary>拔出虚拟显示器（等价 RustDeskIddApp "P"）。</summary>
    public bool PlugOut(uint connectorIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] payload = RustDeskIddProtocol.BuildPlugOutPayload(connectorIndex);
        if (Native.DeviceIoControl(_controlHandle, RustDeskIddProtocol.IoctlPlugOut, payload, (uint)payload.Length, null, 0, out _, IntPtr.Zero))
        {
            _pluggedConnectors.Remove(connectorIndex);
            LastError = null;
            return true;
        }
        int err = Marshal.GetLastWin32Error();
        LastError = $"DeviceIoControl(PLUG_OUT) 失败（Win32 错误 0x{err:X}：{new Win32Exception(err).Message}）";
        return false;
    }

    /// <summary>更新虚拟显示器模式列表（等价 RustDeskIddApp "m"）。</summary>
    public bool UpdateMonitorModes(uint connectorIndex, IReadOnlyList<(uint Width, uint Height, uint Sync)> modes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] payload = RustDeskIddProtocol.BuildMonitorModesPayload(connectorIndex, modes);
        if (Native.DeviceIoControl(_controlHandle, RustDeskIddProtocol.IoctlUpdateMonitorMode, payload, (uint)payload.Length, null, 0, out _, IntPtr.Zero))
        {
            LastError = null;
            return true;
        }
        int err = Marshal.GetLastWin32Error();
        LastError = $"DeviceIoControl(UPDATE_MONITOR_MODE) 失败（Win32 错误 0x{err:X}：{new Win32Exception(err).Message}）";
        return false;
    }

    /// <summary>SetupAPI 枚举驱动设备接口路径（控制接口 GUID 命中即视为驱动已加载）。</summary>
    public static string? GetControlDevicePath()
    {
        Guid classGuid = RustDeskIddProtocol.DeviceInterfaceGuid;
        IntPtr deviceInfoSet = Native.SetupDiGetClassDevsW(ref classGuid, null, IntPtr.Zero, Native.DigcfPresent | Native.DigcfDeviceinterface);
        if (deviceInfoSet == Native.InvalidHandleValue || deviceInfoSet == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            Native.SP_DEVICE_INTERFACE_DATA ifaceData = new() { CbSize = (uint)Marshal.SizeOf<Native.SP_DEVICE_INTERFACE_DATA>() };
            Guid ifaceGuid = RustDeskIddProtocol.DeviceInterfaceGuid;
            if (!Native.SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref ifaceGuid, 0, ref ifaceData))
            {
                return null;
            }
            uint required = 0;
            Native.SetupDiGetDeviceInterfaceDetailW(deviceInfoSet, ref ifaceData, IntPtr.Zero, 0, ref required, IntPtr.Zero);
            if (required == 0)
            {
                return null;
            }
            IntPtr buffer = Marshal.AllocHGlobal((int)required);
            try
            {
                // SP_DEVICE_INTERFACE_DETAIL_DATA_W：首字段 cbSize（x64=8 / x86=6，Unicode 版惯例值）
                uint cbSize = IntPtr.Size == 8 ? 8u : 6u;
                Marshal.WriteInt32(buffer, (int)cbSize);
                if (!Native.SetupDiGetDeviceInterfaceDetailW(deviceInfoSet, ref ifaceData, buffer, required, ref required, IntPtr.Zero))
                {
                    return null;
                }
                // DevicePath 紧跟 cbSize 之后（offset 4，wchar 数组）
                return Marshal.PtrToStringUni(buffer + 4);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = Native.SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    /// <summary>Dispose：尽力拔出已插入显示器并移除软件设备（设备移除本身也会带下显示器，此处为双保险）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            foreach (uint connector in _pluggedConnectors.ToArray())
            {
                if (_controlHandle != Native.InvalidHandleValue && _controlHandle != IntPtr.Zero)
                {
                    byte[] payload = RustDeskIddProtocol.BuildPlugOutPayload(connector);
                    _ = Native.DeviceIoControl(_controlHandle, RustDeskIddProtocol.IoctlPlugOut, payload, (uint)payload.Length, null, 0, out _, IntPtr.Zero);
                }
            }
            _pluggedConnectors.Clear();
        }
        catch
        {
        }
        if (_controlHandle != Native.InvalidHandleValue && _controlHandle != IntPtr.Zero)
        {
            _ = Native.CloseHandle(_controlHandle);
            _controlHandle = Native.InvalidHandleValue;
        }
        if (_swDevice != IntPtr.Zero)
        {
            try
            {
                _ = Native.SwDeviceSetLifetime(_swDevice, RustDeskIddProtocol.SwDeviceLifetimeHandle);
            }
            catch
            {
            }
            Native.SwDeviceClose(_swDevice);
            _swDevice = IntPtr.Zero;
        }
    }

    // SW_DEVICE_CREATE 回调委托必须保持存活（P/Invoke 跨回调），实例生命周期内不得被 GC
    private Native.SW_DEVICE_CREATE_CALLBACK _createCallback = default!;
    private TaskCompletionSource<bool>? _createTcs;
    private int _createHr;

    private static class Native
    {
        public const uint InstallFlagForce = 0x1;
        public const uint DigcfPresent = 0x2;
        public const uint DigcfDeviceinterface = 0x10;
        public const uint GenericRead = 0x80000000;
        public const uint GenericWrite = 0x40000000;
        public const uint OpenExisting = 3;
        public static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SW_DEVICE_CREATE_INFO
        {
            public uint CbSize;
            [MarshalAs(UnmanagedType.LPWStr)] public string InstanceId;
            [MarshalAs(UnmanagedType.LPWStr)] public string HardwareIds;
            [MarshalAs(UnmanagedType.LPWStr)] public string CompatibleIds;
            [MarshalAs(UnmanagedType.LPWStr)] public string DeviceDescription;
            public uint CapabilityFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public uint CbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate void SW_DEVICE_CREATE_CALLBACK(IntPtr hSwDevice, int hrCreateResult, IntPtr pContext, string? pszDeviceInstanceId);

        [DllImport("swdevice.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int SwDeviceCreate(
            string pszEnumeratorName,
            string pszParentDeviceInstance,
            ref SW_DEVICE_CREATE_INFO createInfo,
            ushort cPropertyCount,
            IntPtr pProperties,
            SW_DEVICE_CREATE_CALLBACK callback,
            IntPtr pContext,
            out IntPtr phSwDevice);

        [DllImport("swdevice.dll", SetLastError = true)]
        public static extern int SwDeviceSetLifetime(IntPtr hSwDevice, uint lifetime);

        [DllImport("swdevice.dll")]
        public static extern void SwDeviceClose(IntPtr hSwDevice);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, ref uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll")]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(IntPtr hDevice, uint ioControlCode, byte[]? inBuffer, uint inBufferSize, byte[]? outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwndParent, string hardwareId, string fullInfPath, uint installFlags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool DiUninstallDriverW(IntPtr hwndParent, string fullInfPath, uint uninstallFlags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);
    }
}
