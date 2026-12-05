using System;
using Godot;

namespace VoiceWish;

/// <summary>
/// 一个组合键（例如 Ctrl+Alt+3）。
/// 默认全部带 Ctrl+Alt，避免和游戏自己的 F 键、数字键、字母键冲突。
/// </summary>
internal readonly struct Hotkey
{
    public readonly bool Ctrl;
    public readonly bool Alt;
    public readonly bool Shift;
    public readonly Key Key;
    public readonly string Text;

    private Hotkey(bool ctrl, bool alt, bool shift, Key key, string text)
    {
        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
        Key = key;
        Text = text;
    }

    public static readonly Hotkey None = new(false, false, false, Key.None, "（未设置）");

    public bool IsDown()
    {
        if (Key == Key.None) return false;
        if (!Input.IsPhysicalKeyPressed(Key)) return false;
        if (Ctrl != Input.IsPhysicalKeyPressed(Godot.Key.Ctrl)) return false;
        if (Alt != Input.IsPhysicalKeyPressed(Godot.Key.Alt)) return false;
        if (Shift != Input.IsPhysicalKeyPressed(Godot.Key.Shift)) return false;
        return true;
    }

    public override string ToString() => Text;

    /// <summary>解析 "Ctrl+Alt+3" 这种写法；解析不出来给 None。</summary>
    public static Hotkey Parse(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return None;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return None;

        var ctrl = false;
        var alt = false;
        var shift = false;
        Key key = Godot.Key.None;

        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    ctrl = true;
                    continue;
                case "alt":
                    alt = true;
                    continue;
                case "shift":
                    shift = true;
                    continue;
            }

            if (!TryParseKey(part, out key)) return None;
        }

        if (key == Godot.Key.None) return None;

        var label = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + KeyName(key);
        return new Hotkey(ctrl, alt, shift, key, label);
    }

    private static bool TryParseKey(string token, out Key key)
    {
        key = Godot.Key.None;
        var t = token.Trim();
        if (t.Length == 1)
        {
            var ch = char.ToUpperInvariant(t[0]);
            if (ch >= 'A' && ch <= 'Z') { key = Godot.Key.A + (ch - 'A'); return true; }
            if (ch >= '0' && ch <= '9') { key = Godot.Key.Key0 + (ch - '0'); return true; }
            return false;
        }

        if (t.StartsWith("F", StringComparison.OrdinalIgnoreCase) && int.TryParse(t.AsSpan(1), out var fn) && fn >= 1 && fn <= 12)
        {
            key = Godot.Key.F1 + (fn - 1);
            return true;
        }

        switch (t.ToLowerInvariant())
        {
            case "space": key = Godot.Key.Space; return true;
            case "tab": key = Godot.Key.Tab; return true;
            case "enter": key = Godot.Key.Enter; return true;
            case "backspace": key = Godot.Key.Backspace; return true;
            case "up": key = Godot.Key.Up; return true;
            case "down": key = Godot.Key.Down; return true;
            case "left": key = Godot.Key.Left; return true;
            case "right": key = Godot.Key.Right; return true;
        }

        return false;
    }

    private static string KeyName(Key key)
    {
        if (key >= Godot.Key.A && key <= Godot.Key.Z) return ((char)('A' + (key - Godot.Key.A))).ToString();
        if (key >= Godot.Key.Key0 && key <= Godot.Key.Key9) return ((char)('0' + (key - Godot.Key.Key0))).ToString();
        if (key >= Godot.Key.F1 && key <= Godot.Key.F12) return "F" + (key - Godot.Key.F1 + 1);
        return key.ToString();
    }
}

/// <summary>当前生效的快捷键。配置里改了字符串后重新 Load() 即可。</summary>
internal static class Hotkeys
{
    public static Hotkey Panel { get; private set; } = Hotkey.Parse("Ctrl+Alt+1");
    public static Hotkey Listen { get; private set; } = Hotkey.Parse("Ctrl+Alt+2");
    public static Hotkey Clear { get; private set; } = Hotkey.Parse("Ctrl+Alt+3");
    public static Hotkey Undo { get; private set; } = Hotkey.Parse("Ctrl+Alt+4");
    public static Hotkey Stats { get; private set; } = Hotkey.Parse("Ctrl+Alt+5");

    public static void Load()
    {
        Panel = Hotkey.Parse(Wish.WishConfig.HotkeyPanel);
        Listen = Hotkey.Parse(Wish.WishConfig.HotkeyListen);
        Clear = Hotkey.Parse(Wish.WishConfig.HotkeyClear);
        Undo = Hotkey.Parse(Wish.WishConfig.HotkeyUndo);
        Stats = Hotkey.Parse(Wish.WishConfig.HotkeyStats);
        Log.Info($"快捷键：面板={Panel} 监听={Listen} 清空={Clear} 撤销={Undo} 清统计={Stats}");
    }
}
