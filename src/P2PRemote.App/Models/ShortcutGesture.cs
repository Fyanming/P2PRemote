namespace P2PRemote.App.Models;

/// <summary>组合键手势（修饰键 + 主键），用于快捷键录制、持久化与冲突检测。</summary>
public sealed record ShortcutGesture(bool Ctrl, bool Alt, bool Shift, bool Win, string Key)
{
    public static readonly ShortcutGesture Empty = new(false, false, false, false, string.Empty);

    public bool IsValid => !string.IsNullOrWhiteSpace(Key) && (Ctrl || Alt || Win);

    /// <summary>规范显示名（键名标准化，如 "left" → "Left"、"D1" → "1"）。</summary>
    public string Display
    {
        get
        {
            var parts = new List<string>(4);
            if (Ctrl) { parts.Add("Ctrl"); }
            if (Alt) { parts.Add("Alt"); }
            if (Shift) { parts.Add("Shift"); }
            if (Win) { parts.Add("Win"); }
            parts.Add(NormalizeKeyName(Key));
            return string.Join("+", parts);
        }
    }

    /// <summary>持久化/比较用的规范字符串（与 Display 相同，大小写不敏感比较）。</summary>
    public string Serialize() => Display;

    public static ShortcutGesture Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Empty;
        }
        bool ctrl = false, alt = false, shift = false, win = false;
        string? key = null;
        foreach (string part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                case "win" or "windows" or "meta": win = true; break;
                default: key = part; break;
            }
        }
        return key is null ? Empty : new ShortcutGesture(ctrl, alt, shift, win, key);
    }

    /// <summary>冲突检测：同一手势是否已被其它动作占用（大小写不敏感）。</summary>
    public static string? FindConflict(string gesture, IReadOnlyDictionary<string, string> actionToGesture, string selfAction)
    {
        string normalized = gesture.Trim();
        if (normalized.Length == 0)
        {
            return null;
        }
        foreach (var (action, existing) in actionToGesture)
        {
            if (!string.IsNullOrWhiteSpace(existing) &&
                !string.Equals(action, selfAction, StringComparison.Ordinal) &&
                string.Equals(existing.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
            {
                return action;
            }
        }
        return null;
    }

    public static string NormalizeKeyName(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }
        return key.Length == 1 && char.IsLetter(key[0]) ? char.ToUpperInvariant(key[0]).ToString() : key;
    }
}
