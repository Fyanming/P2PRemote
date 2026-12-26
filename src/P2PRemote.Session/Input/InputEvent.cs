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

/// <summary>
/// 输入事件协议（mux 信道 2）。本阶段仅定义与编解码，Win32 SendInput 注入在后续阶段接入。
/// 布局：type(1) button(1) flags(1) reserved(1) x(4 int32) y(4 int32) wheel(4 int32) scanCode(4 uint32) = 20 字节。
/// 坐标为归一化绝对坐标 [0, 65535]，对应 Win32 MOUSEEVENTF_ABSOLUTE 语义。
/// </summary>
public readonly record struct InputEvent
{
    public const int WireSize = 20;
    public const byte ChannelId = P2PRemote.Transport.MuxChannelIds.Input;

    public InputEventType Type { get; init; }
    public byte Button { get; init; }
    public byte Flags { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int WheelDelta { get; init; }
    public uint ScanCode { get; init; }

    public byte[] Serialize()
    {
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

    public static InputEvent Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length < WireSize)
        {
            throw new InvalidDataException($"输入事件长度不足: {data.Length}");
        }
        return new InputEvent
        {
            Type = (InputEventType)data[0],
            Button = data[1],
            Flags = data[2],
            X = BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            Y = BinaryPrimitives.ReadInt32LittleEndian(data[8..]),
            WheelDelta = BinaryPrimitives.ReadInt32LittleEndian(data[12..]),
            ScanCode = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
        };
    }
}
