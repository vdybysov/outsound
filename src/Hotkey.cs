using System.Runtime.InteropServices;

namespace Outsound;

/// <summary>One system-wide hotkey, delivered to a window as WM_HOTKEY.</summary>
sealed class Hotkey(IntPtr window)
{
    public const int Message = 0x0312;
    public static readonly string[] Presets = ["Alt+`", "Win+Alt+A", "Ctrl+Alt+A", "Win+Shift+B"];
    const int Id = 1;

    public bool Register(string text)
    {
        UnregisterHotKey(window, Id);
        return TryParse(text, out var modifiers, out var key) && RegisterHotKey(window, Id, modifiers | 0x4000 /* no auto-repeat */, key);
    }

    static bool TryParse(string text, out uint modifiers, out uint key)
    {
        modifiers = 0;
        key = 0;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "ALT": modifiers |= 1; break;
                case "CTRL": modifiers |= 2; break;
                case "SHIFT": modifiers |= 4; break;
                case "WIN": modifiers |= 8; break;
                case "`" or "Ё": key = 0xC0; break;
                case [>= 'A' and <= 'Z' or >= '0' and <= '9'] k: key = k[0]; break;
                case ['F', ..] k when uint.TryParse(k[1..], out var n) && n is >= 1 and <= 24: key = 0x70 + n - 1; break;
                default: return false;
            }
        }
        return key != 0;
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
}
