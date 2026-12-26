using System.Collections.Generic;

namespace ZJie.Services;

public static class HotkeyUtil
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModifierMask = ModAlt | ModControl | ModShift | ModWin;
    public const uint DefaultModifiers = ModControl;
    public const uint DefaultKey = 0x31;

    public static bool IsSupportedKey(uint vk) =>
        (vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A) || (vk >= 0x70 && vk <= 0x7B);

    public static string KeyName(uint vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x7B) return "F" + (vk - 0x6F);
        return "?";
    }

    public static List<string> Tokens(uint modifiers, uint vk)
    {
        var list = new List<string>();
        modifiers &= ModifierMask;
        if ((modifiers & ModControl) != 0) list.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) list.Add("Alt");
        if ((modifiers & ModShift) != 0) list.Add("Shift");
        if ((modifiers & ModWin) != 0) list.Add("Win");
        list.Add(KeyName(vk));
        return list;
    }

    public static string Format(uint modifiers, uint vk) => string.Join("+", Tokens(modifiers, vk));
}
