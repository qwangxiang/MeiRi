using System;
using System.Collections.Generic;
using System.Globalization;
using MeiRi.Interop;

namespace MeiRi;

/// <summary>
/// One system-wide hotkey (<c>RegisterHotKey</c>), plus a parser for the combo text kept in the
/// settings file. Parsing is deliberately forgiving: a typo in the setting must leave the app
/// running without the shortcut, never crash it.
/// </summary>
public sealed class Hotkey : IDisposable
{
    private IntPtr _hwnd;
    private int _id;

    public bool Registered { get; private set; }
    public string Reason { get; private set; } = string.Empty;
    public uint Modifiers { get; private set; }
    public uint VirtualKey { get; private set; }

    /// <summary>Registers <paramref name="combo"/>; returns false (with a reason) when it is taken.</summary>
    public bool Register(IntPtr hwnd, int id, string combo, out string reason)
    {
        Unregister();
        _hwnd = hwnd;
        _id = id;
        reason = Reason = string.Empty;
        if (!TryParse(combo, out uint modifiers, out uint vk, out reason))
        {
            Reason = reason;
            return false;
        }
        Modifiers = modifiers;
        VirtualKey = vk;
        // MOD_NOREPEAT: holding the key down must not open and close the card a hundred times
        Registered = Native.RegisterHotKey(hwnd, id, modifiers | Native.MOD_NOREPEAT, vk);
        if (!Registered)
        {
            reason = "组合键被系统或其他程序占用了";
            Reason = reason;
        }
        return Registered;
    }

    public void Unregister()
    {
        if (!Registered) return;
        try
        {
            Native.UnregisterHotKey(_hwnd, _id);
        }
        catch
        {
            // the window may already be gone
        }
        Registered = false;
    }

    public void Dispose() => Unregister();

    // ------------------------------------------------------------------ parsing

    private static readonly Dictionary<string, uint> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["space"] = 0x20,
        ["tab"] = 0x09,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["esc"] = 0x1B,
        ["escape"] = 0x1B,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["insert"] = 0x2D,
        ["delete"] = 0x2E,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["`"] = 0xC0,
        ["~"] = 0xC0,
        ["-"] = 0xBD,
        ["="] = 0xBB,
        ["["] = 0xDB,
        ["]"] = 0xDD,
        [";"] = 0xBA,
        ["'"] = 0xDE,
        [","] = 0xBC,
        ["."] = 0xBE,
        ["/"] = 0xBF,
        ["\\"] = 0xDC
    };

    public static bool TryParse(string? combo, out uint modifiers, out uint vk, out string reason)
    {
        modifiers = 0;
        vk = 0;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(combo))
        {
            reason = "没有设置组合键";
            return false;
        }
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = raw.Trim();
            if (part.Length == 0) continue;
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= Native.MOD_CONTROL;
                    continue;
                case "alt":
                    modifiers |= Native.MOD_ALT;
                    continue;
                case "shift":
                    modifiers |= Native.MOD_SHIFT;
                    continue;
                case "win":
                case "windows":
                    modifiers |= Native.MOD_WIN;
                    continue;
            }
            vk = KeyOf(part, out reason);
            if (vk == 0) return false;
        }
        if (vk == 0)
        {
            reason = "组合键里没有主键";
            return false;
        }
        if (modifiers == 0)
        {
            // a bare key would swallow that key system-wide, which is never what the setting meant
            reason = "至少需要一个 Ctrl / Alt / Shift / Win";
            return false;
        }
        return true;
    }

    private static uint KeyOf(string part, out string reason)
    {
        reason = string.Empty;
        if (part.Length == 1)
        {
            char c = char.ToUpperInvariant(part[0]);
            if (c is >= 'A' and <= 'Z') return c;
            if (c is >= '0' and <= '9') return c;
            if (Named.TryGetValue(part, out uint symbol)) return symbol;
        }
        if (Named.TryGetValue(part, out uint named)) return named;
        if (part.Length is 2 or 3 && (part[0] is 'F' or 'f')
            && int.TryParse(part.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fn)
            && fn is >= 1 and <= 24)
            return (uint)(0x70 + fn - 1);
        reason = $"看不懂这个键：{part}";
        return 0;
    }

    /// <summary>The combo as it should be shown to the user ("Ctrl+`").</summary>
    public static string Describe(string? combo) => string.IsNullOrWhiteSpace(combo) ? "未设置" : combo.Trim();
}
