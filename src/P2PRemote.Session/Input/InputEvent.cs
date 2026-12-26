using System.Buffers.Binary;

namespace P2PRemote.Session.Input;

public enum InputEventType : byte
{
    MouseMove = 1,
    MouseButton = 2,
    MouseWheel = 3,
    KeyDown = 4,
    KeyUp = 5,
}

public enum MouseButton : byte
{
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
}

/// <summary>输入事件标志位（按事件类型解释）。</summary>
public static class InputEventFlags
{
    public const byte None = 0;

    /// <summary>MouseButton：置位=按下，清零=抬起。</summary>
    public const byte ButtonDown = 0x01;

    /// <summary>鼠标事件：坐标归一化范围覆盖整个虚拟桌面（多显示器），对应 Win32 MOUSEEVENTF_VIRTUALDESK。</summary>
    public const byte VirtualDesktop = 0x02;

    /// <summary>键盘事件：扩展扫描码（0xE0 前缀，如方向键、右 Ctrl/Alt、Win 键等）。</summary>
    public const byte ExtendedKey = 0x04;

    public const byte KnownMask = ButtonDown | VirtualDesktop | ExtendedKey;
}

/// <summary>
/// 输入事件协议（mux 信道 2）。布局固定 20 字节：
/// type(1) button(1) flags(1) reserved(1) x(4 int32) y(4 int32) wheel(4 int32) key(4 uint32) = 20 字节。
/// 鼠标坐标为归一化绝对坐标 [0, 65535]；flags 含 VirtualDesktop 时覆盖虚拟桌面（多显示器），
/// 否则覆盖主屏，语义对应 Win32 MOUSEEVENTF_ABSOLUTE / MOUSEEVENTF_VIRTUALDESK。
/// key 字段低 16 位为扫描码、高 16 位为虚拟键码（0 表示未提供），便于主机按扫描码或虚拟键注入。
/// </summary>
public readonly record struct InputEvent
{
    public const int WireSize = 20;
    public const byte ChannelId = P2PRemote.Transport.MuxChannelIds.Input;
    public const int MinCoordinate = 0;
    public const int MaxCoordinate = 65535;
    public const int MaxWheelDelta = 120 * 100;

    public InputEventType Type { get; init; }
    public byte Button { get; init; }
    public byte Flags { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int WheelDelta { get; init; }

    /// <summary>打包键值：低 16 位扫描码，高 16 位虚拟键码（见 <see cref="PackKey"/>）。</summary>
    public uint ScanCode { get; init; }

    /// <summary>扫描码（低 16 位）。</summary>
    public ushort ScanCode16 => (ushort)(ScanCode & 0xFFFF);

    /// <summary>虚拟键码（高 16 位，0 表示未提供）。</summary>
    public ushort VirtualKey => (ushort)(ScanCode >> 16);

    public bool IsButtonDown => (Flags & InputEventFlags.ButtonDown) != 0;
    public bool IsVirtualDesktop => (Flags & InputEventFlags.VirtualDesktop) != 0;
    public bool IsExtendedKey => (Flags & InputEventFlags.ExtendedKey) != 0;

    public static uint PackKey(ushort scanCode, ushort virtualKey) => scanCode | ((uint)virtualKey << 16);

    public static InputEvent MouseMove(int x, int y, bool virtualDesktop = true) => new()
    {
        Type = InputEventType.MouseMove,
        Flags = virtualDesktop ? InputEventFlags.VirtualDesktop : InputEventFlags.None,
        X = x,
        Y = y,
    };

    public static InputEvent MouseButtonEvent(MouseButton button, bool down, int x, int y, bool virtualDesktop = true) => new()
    {
        Type = InputEventType.MouseButton,
        Button = (byte)button,
        Flags = (byte)((down ? InputEventFlags.ButtonDown : 0) | (virtualDesktop ? InputEventFlags.VirtualDesktop : 0)),
        X = x,
        Y = y,
    };

    public static InputEvent MouseWheelEvent(int delta, int x, int y, bool virtualDesktop = true) => new()
    {
        Type = InputEventType.MouseWheel,
        Flags = virtualDesktop ? InputEventFlags.VirtualDesktop : InputEventFlags.None,
        X = x,
        Y = y,
        WheelDelta = delta,
    };

    public static InputEvent KeyEvent(bool down, ushort virtualKey, ushort scanCode, bool extended = false) => new()
    {
        Type = down ? InputEventType.KeyDown : InputEventType.KeyUp,
        Flags = extended ? InputEventFlags.ExtendedKey : InputEventFlags.None,
        ScanCode = PackKey(scanCode, virtualKey),
    };

    public bool TryValidate(out string? error)
    {
        if (Type is < InputEventType.MouseMove or > InputEventType.KeyUp)
        {
            error = $"未知输入事件类型: {(byte)Type}";
            return false;
        }
        if ((Flags & ~InputEventFlags.KnownMask) != 0)
        {
            error = $"未知输入标志位: 0x{Flags:X2}";
            return false;
        }

        switch (Type)
        {
            case InputEventType.MouseMove:
                if (!IsCoordinateValid(X) || !IsCoordinateValid(Y))
                {
                    error = $"鼠标坐标超出归一化范围: ({X},{Y})";
                    return false;
                }
                break;
            case InputEventType.MouseButton:
                if (Button is < (byte)MouseButton.Left or > (byte)MouseButton.X2)
                {
                    error = $"非法鼠标按键: {Button}";
                    return false;
                }
                if (!IsCoordinateValid(X) || !IsCoordinateValid(Y))
                {
                    error = $"鼠标坐标超出归一化范围: ({X},{Y})";
                    return false;
                }
                break;
            case InputEventType.MouseWheel:
                if (!IsCoordinateValid(X) || !IsCoordinateValid(Y))
                {
                    error = $"鼠标坐标超出归一化范围: ({X},{Y})";
                    return false;
                }
                if (WheelDelta == 0 || Math.Abs((long)WheelDelta) > MaxWheelDelta)
                {
                    error = $"滚轮增量非法: {WheelDelta}";
                    return false;
                }
                break;
            case InputEventType.KeyDown:
            case InputEventType.KeyUp:
                if (ScanCode16 == 0 && VirtualKey == 0)
                {
                    error = "键盘事件缺少扫描码与虚拟键码";
                    return false;
                }
                break;
        }

        error = null;
        return true;
    }

    public byte[] Serialize()
    {
        if (!TryValidate(out string? error))
        {
            throw new ArgumentException($"非法输入事件: {error}", nameof(InputEvent));
        }
        var buffer = new byte[WireSize];
        buffer[0] = (byte)Type;
        buffer[1] = Button;
        buffer[2] = Flags;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), X);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8), Y);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(12), WheelDelta);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), ScanCode);
        return buffer;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> data, out InputEvent inputEvent, out string? error)
    {
        inputEvent = default;
        if (data.Length != WireSize)
        {
            error = $"输入事件消息长度必须为 {WireSize} 字节，实际 {data.Length}";
            return false;
        }
        var parsed = new InputEvent
        {
            Type = (InputEventType)data[0],
            Button = data[1],
            Flags = data[2],
            X = BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            Y = BinaryPrimitives.ReadInt32LittleEndian(data[8..]),
            WheelDelta = BinaryPrimitives.ReadInt32LittleEndian(data[12..]),
            ScanCode = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
        };
        if (!parsed.TryValidate(out error))
        {
            return false;
        }
        inputEvent = parsed;
        return true;
    }

    public static InputEvent Deserialize(ReadOnlySpan<byte> data)
    {
        if (!TryDeserialize(data, out InputEvent parsed, out string? error))
        {
            throw new InvalidDataException(error ?? "输入事件格式非法");
        }
        return parsed;
    }

    private static bool IsCoordinateValid(int value) => value is >= MinCoordinate and <= MaxCoordinate;
}
