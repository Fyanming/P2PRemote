using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

internal static class MftEnumerator
{
    public const uint EnumFlagHardware = 0x4;
    public const uint EnumFlagSyncMft = 0x1;
    public const uint EnumFlagAsyncMft = 0x2;
    public const uint EnumFlagSortAndFilter = 0x40;

    public static List<IMFActivate> Enumerate(Guid category, uint flags, Guid? inputSubtype = null, Guid? outputSubtype = null)
    {
        RegisterTypeInfo? input = inputSubtype is null
            ? null
            : new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = inputSubtype.Value };
        RegisterTypeInfo? output = outputSubtype is null
            ? null
            : new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = outputSubtype.Value };

        MediaFactory.MFTEnumEx(category, flags, input, output, out nint ptrs, out uint count);
        var list = new List<IMFActivate>((int)count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                nint p = Marshal.ReadIntPtr(ptrs, i * IntPtr.Size);
                if (p != 0)
                {
                    list.Add(new IMFActivate(p));
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptrs);
        }
        return list;
    }

    public static string GetFriendlyName(IMFActivate activate)
    {
        try
        {
            return activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "MFT";
        }
        catch
        {
            return "MFT";
        }
    }

    public static bool IsHardware(IMFActivate activate)
    {
        try
        {
            return activate.GetString(TransformAttributeKeys.MftEnumHardwareUrlAttribute) is { Length: > 0 };
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAsync(IMFActivate activate)
    {
        try
        {
            return activate.GetUInt32(TransformAttributeKeys.TransformAsync, out uint value).Success && value != 0;
        }
        catch
        {
            return false;
        }
    }
}
