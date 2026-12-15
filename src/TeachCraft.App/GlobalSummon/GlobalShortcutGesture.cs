using System;
using System.Collections.Generic;
using System.Globalization;

namespace TeachCraft.App.GlobalSummon;

/// <summary>组合键在各平台上的按键码。三个平台各有一张表，取不到就说明这个键不通用。</summary>
public readonly record struct GlobalShortcutKeyCodes(int WindowsVirtualKey, int MacVirtualKey, int X11Keysym);

/// <summary>
/// 全局唤起的组合键。纯数据 + 纯解析：注册与冲突判定都在平台服务里，
/// 这里只负责「老师写的那串字」与「平台要的那几个码」之间的换算，因此可以单测。
///
/// 建议值是 Ctrl + Shift + K：与主窗口内嵌面板的 Ctrl+K 区分开，不强制占用它，
/// 老师可以改成任何带修饰键的组合。
/// </summary>
public sealed record GlobalShortcutGesture(
    bool Control,
    bool Shift,
    bool Alt,
    bool Meta,
    string KeyName)
{
    /// <summary>建议组合键。只在首次启用时提供，老师可以改。</summary>
    public static GlobalShortcutGesture Default { get; } = new(true, true, false, false, "K");

    /// <summary>Windows RegisterHotKey 的修饰位。</summary>
    public uint WindowsModifiers
    {
        get
        {
            uint value = 0;
            if (Alt) value |= 0x0001;
            if (Control) value |= 0x0002;
            if (Shift) value |= 0x0004;
            if (Meta) value |= 0x0008;
            return value;
        }
    }

    /// <summary>Carbon（macOS）的修饰位。</summary>
    public uint MacModifiers
    {
        get
        {
            uint value = 0;
            if (Meta) value |= 0x0100;      // cmdKey
            if (Shift) value |= 0x0200;     // shiftKey
            if (Alt) value |= 0x0800;       // optionKey
            if (Control) value |= 0x1000;   // controlKey
            return value;
        }
    }

    /// <summary>X11 的修饰位。</summary>
    public uint X11Modifiers
    {
        get
        {
            uint value = 0;
            if (Shift) value |= 0x01;    // ShiftMask
            if (Control) value |= 0x04;  // ControlMask
            if (Alt) value |= 0x08;      // Mod1Mask
            if (Meta) value |= 0x40;     // Mod4Mask
            return value;
        }
    }

    public bool HasModifier => Control || Shift || Alt || Meta;

    /// <summary>给人看的写法，例如「Ctrl + Shift + K」。</summary>
    public string Display
    {
        get
        {
            var parts = new List<string>();
            if (Control) parts.Add("Ctrl");
            if (Shift) parts.Add("Shift");
            if (Alt) parts.Add("Alt");
            if (Meta) parts.Add("Win");
            parts.Add(DisplayKeyName);
            return string.Join(" + ", parts);
        }
    }

    /// <summary>保存进设置文件的规范写法，例如「Ctrl+Shift+K」。</summary>
    public string Normalized => Display.Replace(" + ", "+", StringComparison.Ordinal);

    private string DisplayKeyName => KeyNames.TryGetValue(KeyName, out var entry) ? entry.Display : KeyName;

    public bool TryGetKeyCodes(out GlobalShortcutKeyCodes codes)
    {
        if (KeyNames.TryGetValue(KeyName, out var entry))
        {
            codes = entry.Codes;
            return true;
        }

        codes = default;
        return false;
    }

    private sealed record KeyEntry(string Display, GlobalShortcutKeyCodes Codes)
    {
        /// <summary>规范按键名（与字典键一致，例如「Space」）。</summary>
        public required string Name { get; init; }
    }

    private static readonly Dictionary<string, KeyEntry> KeyNames = BuildKeyNames();

    private static Dictionary<string, KeyEntry> BuildKeyNames()
    {
        var map = new Dictionary<string, KeyEntry>(StringComparer.OrdinalIgnoreCase);

        // 字母：Windows 大写 ASCII，macOS 用 kVK_ANSI_*（字母顺序与键盘布局相关，逐个写死），X11 用小写 keysym。
        var macLetters = new Dictionary<char, int>
        {
            ['A'] = 0x00, ['S'] = 0x01, ['D'] = 0x02, ['F'] = 0x03, ['H'] = 0x04, ['G'] = 0x05,
            ['Z'] = 0x06, ['X'] = 0x07, ['C'] = 0x08, ['V'] = 0x09, ['B'] = 0x0B, ['Q'] = 0x0C,
            ['W'] = 0x0D, ['E'] = 0x0E, ['R'] = 0x0F, ['Y'] = 0x10, ['T'] = 0x11, ['O'] = 0x1F,
            ['U'] = 0x20, ['I'] = 0x22, ['P'] = 0x23, ['L'] = 0x25, ['J'] = 0x26, ['K'] = 0x28,
            ['N'] = 0x2D, ['M'] = 0x2E,
        };

        for (var i = 0; i < 26; i++)
        {
            var letter = (char)('A' + i);
            map[letter.ToString()] = new KeyEntry(
                letter.ToString(),
                new GlobalShortcutKeyCodes(0x41 + i, macLetters[letter], 0x61 + i))
            {
                Name = letter.ToString(),
            };
        }

        var macDigits = new[] { 0x1D, 0x12, 0x13, 0x14, 0x15, 0x17, 0x16, 0x1A, 0x1C, 0x19 };
        for (var i = 0; i < 10; i++)
        {
            var digitName = i.ToString(CultureInfo.InvariantCulture);
            map[digitName] = new KeyEntry(
                digitName,
                new GlobalShortcutKeyCodes(0x30 + i, macDigits[i], 0x30 + i))
            {
                Name = digitName,
            };
        }

        var macFunction = new[] { 0x7A, 0x78, 0x63, 0x76, 0x60, 0x61, 0x62, 0x64, 0x65, 0x6D, 0x67, 0x6F };
        for (var i = 0; i < 12; i++)
        {
            var name = "F" + (i + 1).ToString(CultureInfo.InvariantCulture);
            map[name] = new KeyEntry(name, new GlobalShortcutKeyCodes(0x70 + i, macFunction[i], 0xFFBE + i))
            {
                Name = name,
            };
        }

        void Add(string name, string display, int windows, int mac, int x11) =>
            map[name] = new KeyEntry(display, new GlobalShortcutKeyCodes(windows, mac, x11)) { Name = name };

        Add("Space", "空格", 0x20, 0x31, 0x20);
        Add("Enter", "回车", 0x0D, 0x24, 0xFF0D);
        Add("Tab", "Tab", 0x09, 0x30, 0xFF09);
        Add("Up", "↑", 0x26, 0x7E, 0xFF52);
        Add("Down", "↓", 0x28, 0x7D, 0xFF54);
        Add("Left", "←", 0x25, 0x7B, 0xFF51);
        Add("Right", "→", 0x27, 0x7C, 0xFF53);
        Add("Home", "Home", 0x24, 0x73, 0xFF50);
        Add("End", "End", 0x23, 0x77, 0xFF57);
        Add("PageUp", "PageUp", 0x21, 0x74, 0xFF55);
        Add("PageDown", "PageDown", 0x22, 0x79, 0xFF56);
        Add("Insert", "Insert", 0x2D, 0x72, 0xFF63);
        Add("Delete", "Delete", 0x2E, 0x75, 0xFFFF);

        return map;
    }

    /// <summary>
    /// 解析老师写的那串字。分隔符可以是 +、＋ 或空格；修饰键与按键名都认中英文写法。
    /// 必须至少带一个修饰键：裸按键做全局热键会把老师正常打字全部抢走。
    /// </summary>
    public static bool TryParse(string? text, out GlobalShortcutGesture gesture, out string error)
    {
        gesture = Default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "请填写组合键，例如 Ctrl + Shift + K。";
            return false;
        }

        var tokens = text
            .Replace('＋', '+')
            .Split(new[] { '+', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            error = "请填写组合键，例如 Ctrl + Shift + K。";
            return false;
        }

        var control = false;
        var shift = false;
        var alt = false;
        var meta = false;
        string? keyName = null;

        foreach (var token in tokens)
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                case "控制":
                    control = true;
                    continue;
                case "shift":
                case "上档":
                    shift = true;
                    continue;
                case "alt":
                case "option":
                case "选项":
                    alt = true;
                    continue;
                case "win":
                case "super":
                case "cmd":
                case "command":
                case "meta":
                    meta = true;
                    continue;
            }

            if (keyName is not null)
            {
                error = "组合键里只能有一个主按键。";
                return false;
            }

            if (!KeyNames.TryGetValue(token, out var entry))
            {
                error = $"不认得按键「{token}」，可用字母、数字、F1–F12、空格、回车、方向键等。";
                return false;
            }

            keyName = entry.Name;
        }

        if (keyName is null)
        {
            error = "还缺一个主按键，例如 Ctrl + Shift + K 里的 K。";
            return false;
        }

        if (!control && !shift && !alt && !meta)
        {
            error = "全局热键必须带修饰键（Ctrl / Shift / Alt / Win），否则会抢走正常打字。";
            return false;
        }

        gesture = new GlobalShortcutGesture(control, shift, alt, meta, keyName);
        return true;
    }

    /// <summary>把设置里存的那串字还原成组合键；存坏了就回落到建议值。</summary>
    public static GlobalShortcutGesture ParseOrDefault(string? text) =>
        TryParse(text, out var gesture, out _) ? gesture : Default;

    public override string ToString() => Normalized;
}
