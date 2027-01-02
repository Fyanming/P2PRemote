using System.Runtime.InteropServices;

namespace P2PRemote.Media.Windows;

/// <summary>
/// WASAPI (Core Audio) COM 互操作：IMMDeviceEnumerator / IMMDevice / IAudioClient /
/// IAudioCaptureClient / IAudioRenderClient / IAudioEndpointVolume 的最小 vtable 声明。
/// 仅 Windows 运行时使用（本工程为 net10.0-windows，Linux 交叉构建只编译不执行）。
/// </summary>
internal static class WasapiInterop
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    public const int EDataFlowRender = 0;   // eRender
    public const int EDataFlowCapture = 1;  // eCapture
    public const int ERoleConsole = 0;      // eConsole

    public const int AUDCLNT_SHAREMODE_SHARED = 0;
    public const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;

    public const int HnsReferenceTimeUnit = 10_000_000; // 100ns 单位/秒

    public static void ThrowIfFailed(int hr, string context)
    {
        if (hr < 0)
        {
            // 带上下文抛出（Marshal.ThrowExceptionForHR 会丢失 context，且 E_INVALIDARG 只给英文泛化文案）。
            string detail = Marshal.GetExceptionForHR(hr)?.Message ?? string.Empty;
            throw new InvalidOperationException($"{context} 失败 (HRESULT=0x{hr:X8} {detail})");
        }
    }

    /// <summary>把 WAVEFORMATEX 写入非托管内存（调用方负责 CoTaskMemFree/释放）。</summary>
    public static IntPtr AllocFormat(in WaveFormatEx format)
    {
        IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        Marshal.StructureToPtr(format, ptr, fDeleteOld: false);
        return ptr;
    }

    public static void FreeFormat(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>读取原生 WAVEFORMATEX 前 18 字节（EXTENSIBLE 时只读公共头）。</summary>
    public static WaveFormatEx ReadFormat(IntPtr nativeFormat)
    {
        return Marshal.PtrToStructure<WaveFormatEx>(nativeFormat);
    }

    /// <summary>
    /// 获取默认输出端点的混音格式（shared mode 必须按混音格式打开）。
    /// EXTENSIBLE (0xFFFE) 头按 32bit float 混音处理（Windows 共享引擎标准输出）。
    /// </summary>
    public static (WaveFormatEx Format, IntPtr NativePtr) GetMixFormatInfo(IAudioClient client)
    {
        ThrowIfFailed(client.GetMixFormat(out IntPtr mix), "获取混音格式");
        WaveFormatEx fmt = ReadFormat(mix);
        if (fmt.FormatTag == unchecked((short)0xFFFE) && fmt.BitsPerSample == 32)
        {
            fmt.FormatTag = 3; // WAVE_FORMAT_EXTENSIBLE float32 → 按标准 float32 处理
        }
        return (fmt, mix);
    }

    /// <summary>获取默认输出端点（eRender/eConsole）。</summary>
    public static IMMDevice GetDefaultOutputDevice()
    {
        object comObject = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)
            ?? throw new InvalidOperationException("创建 MMDeviceEnumerator 失败");
        var enumerator = (IMMDeviceEnumerator)comObject;
        ThrowIfFailed(enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out IMMDevice device), "获取默认输出设备");
        return device;
    }

    /// <summary>激活默认输出设备上的 COM 接口（IID_IAudioClient 等）。</summary>
    public static T ActivateDefaultEndpoint<T>(Guid iid) where T : class
    {
        IMMDevice device = GetDefaultOutputDevice();
        ThrowIfFailed(device.Activate(ref iid, 1 /* CLSCTX_ALL */, IntPtr.Zero, out object iface), "激活音频端点");
        return (T)iface;
    }
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal sealed class MMDeviceEnumeratorComObject
{
}

/// <summary>WAVEFORMATEX（PCM s16，未扩展 18 字节）。</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatEx
{
    public short FormatTag;        // 0x0001 = PCM
    public short Channels;
    public int SamplesPerSec;
    public int AvgBytesPerSec;
    public short BlockAlign;
    public short BitsPerSample;
    public short ExtraSize;

    public static WaveFormatEx Pcm16(int sampleRate, int channels) => new()
    {
        FormatTag = 1,
        Channels = (short)channels,
        SamplesPerSec = sampleRate,
        BitsPerSample = 16,
        BlockAlign = (short)(channels * 2),
        AvgBytesPerSec = sampleRate * channels * 2,
        ExtraSize = 0,
    };

    public static WaveFormatEx Float32(int sampleRate, int channels) => new()
    {
        FormatTag = 3,
        Channels = (short)channels,
        SamplesPerSec = sampleRate,
        BitsPerSample = 32,
        BlockAlign = (short)(channels * 4),
        AvgBytesPerSec = sampleRate * channels * 4,
        ExtraSize = 0,
    };
}

/// <summary>vtable 顺序：EnumAudioEndpoints / GetDefaultAudioEndpoint / GetDevice / Register / Unregister。</summary>
[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    [PreserveSig]
    int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
    [PreserveSig]
    int GetDevice(string id, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
    [PreserveSig]
    int RegisterEndpointNotificationCallback(IntPtr notify);
    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IntPtr notify);
}

/// <summary>vtable 顺序：Activate / OpenPropertyStore / GetId / GetState。</summary>
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(ref Guid iid, int clsContext, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    [PreserveSig]
    int OpenPropertyStore(int access, out IntPtr store);
    [PreserveSig]
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig]
    int GetState(out int state);
}

/// <summary>vtable 顺序：Initialize / GetBufferSize / GetStreamLatency / GetCurrentPadding / IsFormatSupported /
/// GetMixFormat / GetDevicePeriod / Start / Stop / Reset / SetEventHandle / GetService。</summary>
[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig]
    int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
    [PreserveSig]
    int GetBufferSize(out uint bufferFrames);
    [PreserveSig]
    int GetStreamLatency(out long latency);
    [PreserveSig]
    int GetCurrentPadding(out uint padding);
    [PreserveSig]
    int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);
    [PreserveSig]
    int GetMixFormat(out IntPtr mixFormat);
    [PreserveSig]
    int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
    [PreserveSig]
    int Start();
    [PreserveSig]
    int Stop();
    [PreserveSig]
    int Reset();
    [PreserveSig]
    int SetEventHandle(IntPtr eventHandle);
    [PreserveSig]
    int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

/// <summary>vtable 顺序：GetBuffer / ReleaseBuffer / GetNextPacketSize / Reset。</summary>
[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out IntPtr data, out uint frames, out uint flags, out long devicePosition, out long qpcPosition);
    [PreserveSig]
    int ReleaseBuffer(uint frames);
    [PreserveSig]
    int GetNextPacketSize(out uint frames);
    [PreserveSig]
    int Reset();
}

/// <summary>vtable 顺序：GetBuffer / ReleaseBuffer。</summary>
[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig]
    int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig]
    int ReleaseBuffer(uint frames, uint flags);
}

/// <summary>vtable 顺序（audiopolicy.h）：RegisterControlChangeNotify / UnregisterControlChangeNotify /
/// GetChannelCount / SetMasterVolumeLevel / SetMasterVolumeLevelScalar / GetMasterVolumeLevel /
/// GetMasterVolumeLevelScalar / SetChannelVolumeLevel / SetChannelVolumeLevelScalar / GetChannelVolumeLevel /
/// GetChannelVolumeLevelScalar / SetMute / GetMute / GetVolumeStepInfo / VolumeStepUp / VolumeStepDown /
/// QueryHardwareSupport / GetVolumeRange。</summary>
[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig]
    int RegisterControlChangeNotify(IntPtr notify);
    [PreserveSig]
    int UnregisterControlChangeNotify(IntPtr notify);
    [PreserveSig]
    int GetChannelCount(out uint channelCount);
    [PreserveSig]
    int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
    [PreserveSig]
    int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
    [PreserveSig]
    int GetMasterVolumeLevel(out float levelDb);
    [PreserveSig]
    int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig]
    int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
    [PreserveSig]
    int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
    [PreserveSig]
    int GetChannelVolumeLevel(uint channel, out float levelDb);
    [PreserveSig]
    int GetChannelVolumeLevelScalar(uint channel, out float level);
    [PreserveSig]
    int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
    [PreserveSig]
    int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    [PreserveSig]
    int GetVolumeStepInfo(out uint step, out uint stepCount);
    [PreserveSig]
    int VolumeStepUp(ref Guid eventContext);
    [PreserveSig]
    int VolumeStepDown(ref Guid eventContext);
    [PreserveSig]
    int QueryHardwareSupport(out uint hardwareSupportMask);
    [PreserveSig]
    int GetVolumeRange(out float minDb, out float maxDb, out float incrementDb);
}
