namespace P2PRemote.Session.Input;

/// <summary>Win32 虚拟键码与扫描码辅助（与平台无关的常量/判断，供控制端映射与主机注入共用）。</summary>
public static class InputKeyMap
{
    public const ushort VkShift = 0x10;
    public const ushort VkControl = 0x11;
    public const ushort VkMenu = 0x12;
    public const ushort VkLShift = 0xA0;
    public const ushort VkRShift = 0xA1;
    public const ushort VkLControl = 0xA2;
    public const ushort VkRControl = 0xA3;
    public const ushort VkLMenu = 0xA4;
    public const ushort VkRMenu = 0xA5;
    public const ushort VkLWin = 0x5B;
    public const ushort VkRWin = 0x5C;

    /// <summary>Ctrl / Alt / Win 及其左右变体：用于“发送快捷键到被控端”开关的组合键判定。</summary>
    public static bool IsShortcutModifier(ushort virtualKey) => virtualKey is
        VkControl or VkLControl or VkRControl or
        VkMenu or VkLMenu or VkRMenu or
        VkLWin or VkRWin;

    public static bool IsShift(ushort virtualKey) => virtualKey is VkShift or VkLShift or VkRShift;

    /// <summary>Win32 定义的需要 KEYEVENTF_EXTENDEDKEY 的虚拟键。</summary>
    public static bool IsExtendedVirtualKey(ushort virtualKey) => virtualKey is
        0x03 or // VK_CANCEL
        0x0C or // VK_CLEAR
        0x13 or // VK_PAUSE
        0x21 or 0x22 or 0x23 or 0x24 or // PgUp/PgDn/End/Home
        0x25 or 0x26 or 0x27 or 0x28 or // Left/Up/Right/Down
        0x2C or // VK_SNAPSHOT
        0x2D or 0x2E or // Insert/Delete
        0x5B or 0x5C or 0x5D or // LWin/RWin/Apps
        0x6F or // VK_DIVIDE
        0x90 or // VK_NUMLOCK
        VkRMenu or VkRControl;
}
