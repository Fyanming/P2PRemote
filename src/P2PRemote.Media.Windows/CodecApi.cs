using System.Runtime.InteropServices;

namespace P2PRemote.Media.Windows;

/// <summary>
/// Media Foundation ICodecAPI 的最小互操作封装（Vortice 未提供该接口）：
/// 用于向编码器 MFT 设置码率控制（CBR/平均码率/GOP）以及请求立即关键帧。
/// </summary>
internal static unsafe class CodecApi
{
    public static readonly Guid IidCodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid CommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid MpegGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid VideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    private const ushort VariantTypeI4 = 3;
    private const ushort VariantTypeUi4 = 19;
    private const ushort VariantTypeBool = 11;

    // ICodecAPI 继承自 IUnknown：0 QueryInterface / 1 AddRef / 2 Release,
    // 3 IsSupported / 4 IsModifiable / 5 GetParameterRange / 6 GetParameterValues / 7 GetDefaultValue,
    // 8 SetValue / 9 GetValue
    private const int SlotIsSupported = 3;
    private const int SlotIsModifiable = 4;
    private const int SlotSetValue = 8;
    private const int SlotGetValue = 9;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint ulVal;
        [FieldOffset(8)] public int intVal;
        [FieldOffset(8)] public ulong ullVal;
        [FieldOffset(8)] public int boolVal;
    }

    private static IntPtr QueryCodecApi(IntPtr transformPointer, out string? error)
    {
        error = null;
        if (transformPointer == IntPtr.Zero)
        {
            error = "空接口指针";
            return IntPtr.Zero;
        }
        Guid iid = IidCodecApi;
        int hr = Marshal.QueryInterface(transformPointer, in iid, out IntPtr codecApi);
        if (hr < 0 || codecApi == IntPtr.Zero)
        {
            error = $"QueryInterface(ICodecAPI) 失败: 0x{hr:X8}";
            return IntPtr.Zero;
        }
        return codecApi;
    }

    public static bool TryIsSupported(IntPtr transformPointer, Guid api, out bool supported, out string? error)
    {
        supported = false;
        IntPtr codecApi = QueryCodecApi(transformPointer, out error);
        if (codecApi == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)vtbl[SlotIsSupported];
            Guid g = api;
            int hr = fn(codecApi, &g);
            if (hr < 0)
            {
                error = $"IsSupported 0x{hr:X8}";
                return false;
            }
            supported = hr == 0; // S_OK=0 支持；S_FALSE=1 不支持
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    public static bool TrySetUInt32(IntPtr transformPointer, Guid api, uint value, out string? error)
    {
        IntPtr codecApi = QueryCodecApi(transformPointer, out error);
        if (codecApi == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)vtbl[SlotSetValue];
            Variant variant = new() { vt = VariantTypeUi4, ulVal = value };
            Guid g = api;
            int hr = fn(codecApi, &g, &variant);
            if (hr < 0)
            {
                error = $"SetValue 0x{hr:X8}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    public static bool TrySetInt32(IntPtr transformPointer, Guid api, int value, out string? error)
    {
        IntPtr codecApi = QueryCodecApi(transformPointer, out error);
        if (codecApi == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)vtbl[SlotSetValue];
            Variant variant = new() { vt = VariantTypeI4, intVal = value };
            Guid g = api;
            int hr = fn(codecApi, &g, &variant);
            if (hr < 0)
            {
                error = $"SetValue(int) 0x{hr:X8}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    public static bool TryIsModifiable(IntPtr transformPointer, Guid api, out bool modifiable, out string? error)
    {
        modifiable = false;
        IntPtr codecApi = QueryCodecApi(transformPointer, out error);
        if (codecApi == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)vtbl[SlotIsModifiable];
            Guid g = api;
            int hr = fn(codecApi, &g);
            if (hr < 0)
            {
                error = $"IsModifiable 0x{hr:X8}";
                return false;
            }
            modifiable = hr == 0;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    public static bool TrySetBool(IntPtr transformPointer, Guid api, bool value, out string? error)
    {
        IntPtr codecApi = QueryCodecApi(transformPointer, out error);
        if (codecApi == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)vtbl[SlotSetValue];
            Variant variant = new() { vt = VariantTypeBool, boolVal = value ? -1 : 0 };
            Guid g = api;
            int hr = fn(codecApi, &g, &variant);
            if (hr < 0)
            {
                error = $"SetValue(bool) 0x{hr:X8}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    public static bool TryGetUInt32(IntPtr transformPointer, Guid api, out uint value, out string? error)
    {
        value = 0;
        IntPtr codecApi = QueryCodecApi(transformPointer, out error);
        if (codecApi == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            void** vtbl = *(void***)codecApi;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)vtbl[SlotGetValue];
            Variant variant = default;
            Guid g = api;
            int hr = fn(codecApi, &g, &variant);
            if (hr < 0)
            {
                error = $"GetValue 0x{hr:X8}";
                return false;
            }
            value = variant.vt == VariantTypeUi4 ? variant.ulVal : 0;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }
}
