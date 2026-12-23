using System.Runtime.InteropServices;

namespace Mason.Code;

/// <summary>
/// Real input on Windows (computer-use.md §5): SendInput, the way a person's mouse and keyboard reach every app, after the
/// app is brought forward. Posted WM_LBUTTON* messages, the old way, are ignored by WinUI, Chromium and many apps. The
/// packing is pure (it is checked without touching the desktop); <see cref="Send"/> is the only call that injects.
/// </summary>
public static class CodeComputerInput
{
    public const uint InputMouse = 0, InputKeyboard = 1;
    public const uint MouseMove = 0x0001, LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010, MiddleDown = 0x0020, MiddleUp = 0x0040,
        Wheel = 0x0800, HorizontalWheel = 0x1000, VirtualDesk = 0x4000, Absolute = 0x8000;
    public const uint KeyExtended = 0x0001, KeyUp = 0x0002, KeyUnicode = 0x0004;
    public const int WheelDelta = 120;

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public IntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    public struct Union { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    /// <summary>Win32 INPUT: 40 bytes on 64-bit Windows, the union at offset 8.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Input { public uint Type; public Union Data; }

    /// <summary>One SendInput batch, then a pause before the next (a drag moves in steps an app can follow).</summary>
    public sealed record Segment(Input[] Inputs, int PauseMs = 0);

    /// <summary>The virtual screen in physical pixels: absolute mouse coordinates are 0–65535 across it.</summary>
    public readonly record struct VirtualScreen(int Left, int Top, int Width, int Height);

    /// <summary>A physical point as SendInput's normalised absolute coordinates over the virtual desktop.</summary>
    public static (int X, int Y) Normalize(int x, int y, VirtualScreen screen) =>
        ((int)Math.Round((x - screen.Left) * 65535.0 / Math.Max(1, screen.Width - 1)), (int)Math.Round((y - screen.Top) * 65535.0 / Math.Max(1, screen.Height - 1)));

    public static Input Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) =>
        new() { Type = InputMouse, Data = new() { Mouse = new() { Dx = dx, Dy = dy, Flags = flags, MouseData = unchecked((uint)data) } } };
    public static Input Key(ushort vk, bool up, ushort scan = 0) =>
        new() { Type = InputKeyboard, Data = new() { Keyboard = new() { Vk = vk, Scan = scan, Flags = (up ? KeyUp : 0) | (Extended(vk) ? KeyExtended : 0) } } };
    public static Input Unicode(char c, bool up) =>
        new() { Type = InputKeyboard, Data = new() { Keyboard = new() { Vk = 0, Scan = c, Flags = KeyUnicode | (up ? KeyUp : 0) } } };

    static Input MoveTo(int x, int y, VirtualScreen screen)
    {
        var (nx, ny) = Normalize(x, y, screen);
        return Mouse(MouseMove | Absolute | VirtualDesk, nx, ny);
    }

    static (uint Down, uint Up) Buttons(string button) => button switch
    {
        "right" => (RightDown, RightUp),
        "middle" => (MiddleDown, MiddleUp),
        _ => (LeftDown, LeftUp),
    };

    /// <summary>Move, hold the modifiers, press and release <paramref name="count"/> times, release the modifiers.</summary>
    public static Segment[] Click(int x, int y, string button, int count, ushort[] modifiers, VirtualScreen screen)
    {
        var (down, up) = Buttons(button);
        var inputs = new List<Input> { MoveTo(x, y, screen) };
        inputs.AddRange(modifiers.Select(m => Key(m, false)));
        for (int i = 0; i < count; i++) { inputs.Add(Mouse(down)); inputs.Add(Mouse(up)); }
        inputs.AddRange(modifiers.Reverse().Select(m => Key(m, true)));
        return [new([.. inputs])];
    }

    public static Segment[] Move(int x, int y, VirtualScreen screen) => [new([MoveTo(x, y, screen)])];
    public static Segment[] Button(int? x, int? y, bool down, VirtualScreen screen)
    {
        var inputs = new List<Input>();
        if (x is { } px && y is { } py) inputs.Add(MoveTo(px, py, screen));
        inputs.Add(Mouse(down ? LeftDown : LeftUp));
        return [new([.. inputs], 30)];
    }

    /// <summary>Press at the start, move there in eight steps an app can follow, release at the end.</summary>
    public static Segment[] Drag(int x0, int y0, int x1, int y1, VirtualScreen screen)
    {
        var segments = new List<Segment> { new([MoveTo(x0, y0, screen)], 30), new([Mouse(LeftDown)], 40) };
        for (int i = 1; i <= 8; i++) segments.Add(new([MoveTo(x0 + (x1 - x0) * i / 8, y0 + (y1 - y0) * i / 8, screen)], 15));
        segments.Add(new([Mouse(LeftUp)], 30));
        return [.. segments];
    }

    /// <summary>Wheel notches at a point: up and right are positive, one notch is 120.</summary>
    public static Segment[] Scroll(int x, int y, string direction, int amount, ushort[] modifiers, VirtualScreen screen)
    {
        var inputs = new List<Input> { MoveTo(x, y, screen) };
        inputs.AddRange(modifiers.Select(m => Key(m, false)));
        bool horizontal = direction is "left" or "right";
        int sign = direction is "up" or "right" ? 1 : -1;
        for (int i = 0; i < amount; i++) inputs.Add(Mouse(horizontal ? HorizontalWheel : Wheel, data: sign * WheelDelta));
        inputs.AddRange(modifiers.Reverse().Select(m => Key(m, true)));
        return [new([.. inputs], 20)];
    }

    /// <summary>Text as Unicode key events, so any layout types it exactly. Enter and Tab are real keys; \r is dropped.</summary>
    public static Segment[] Type(string text)
    {
        var segments = new List<Segment>();
        var batch = new List<Input>();
        foreach (var c in text)
        {
            if (c == '\r') continue;
            if (c == '\n') { batch.Add(Key(VkReturn, false)); batch.Add(Key(VkReturn, true)); }
            else if (c == '\t') { batch.Add(Key(VkTab, false)); batch.Add(Key(VkTab, true)); }
            else { batch.Add(Unicode(c, false)); batch.Add(Unicode(c, true)); }
            if (batch.Count >= 64) { segments.Add(new([.. batch], 8)); batch.Clear(); }
        }
        if (batch.Count > 0) segments.Add(new([.. batch], 8));
        return [.. segments];
    }

    /// <summary>The text in the pieces it is typed in: up to 32 characters, a Tab or Enter always the last of its piece, since
    /// what is in front, or which field, can change after one (docs/design/review-fixes.md §23).</summary>
    public static IEnumerable<string> Pieces(string text)
    {
        int begin = 0;
        for (int i = 0; i < text.Length; i++)
        {
            bool full = i - begin >= 31 && !char.IsHighSurrogate(text[i]);
            if (!full && text[i] is not ('\t' or '\n')) continue;
            yield return text[begin..(i + 1)];
            begin = i + 1;
        }
        if (begin < text.Length) yield return text[begin..];
    }

    /// <summary>Enter, Tab and Esc are how one leaves a password box; any other key would type into it.</summary>
    public static bool LeavesPasswordBox(ushort[] keys) => keys.Length > 0 && keys[^1] is VkReturn or VkTab or VkEscape;

    /// <summary>A chord: every key down in order, then up in reverse, <paramref name="repeat"/> times.</summary>
    public static Segment[] Chord(ushort[] keys, int repeat)
    {
        var segments = new List<Segment>();
        for (int r = 0; r < repeat; r++)
            segments.Add(new([.. keys.Select(k => Key(k, false)), .. keys.Reverse().Select(k => Key(k, true))], 15));
        return [.. segments];
    }

    public static Input[] Hold(ushort[] keys, bool up) => up ? keys.Reverse().Select(k => Key(k, true)).ToArray() : keys.Select(k => Key(k, false)).ToArray();

    // ---- key names (§1: the same on every platform; on Windows cmd means Ctrl) ---------------------------------------

    public const ushort VkBack = 0x08, VkTab = 0x09, VkReturn = 0x0D, VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkEscape = 0x1B, VkLWin = 0x5B;

    static readonly Dictionary<string, ushort> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = VkControl, ["control"] = VkControl, ["cmd"] = VkControl, ["command"] = VkControl, ["meta"] = VkControl,
        ["alt"] = VkMenu, ["option"] = VkMenu, ["shift"] = VkShift, ["super"] = VkLWin, ["win"] = VkLWin, ["windows"] = VkLWin,
        ["return"] = VkReturn, ["enter"] = VkReturn, ["kp_enter"] = VkReturn, ["tab"] = VkTab, ["escape"] = VkEscape, ["esc"] = VkEscape,
        ["backspace"] = VkBack, ["back_space"] = VkBack, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23,
        ["page_up"] = 0x21, ["pageup"] = 0x21, ["prior"] = 0x21, ["page_down"] = 0x22, ["pagedown"] = 0x22, ["next"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["space"] = 0x20, ["caps_lock"] = 0x14, ["capslock"] = 0x14,
        ["print"] = 0x2C, ["printscreen"] = 0x2C, ["menu"] = 0x5D, ["apps"] = 0x5D, ["pause"] = 0x13, ["num_lock"] = 0x90, ["scroll_lock"] = 0x91,
        ["minus"] = 0xBD, ["plus"] = 0xBB, ["equal"] = 0xBB, ["comma"] = 0xBC, ["period"] = 0xBE, ["slash"] = 0xBF, ["semicolon"] = 0xBA,
        ["apostrophe"] = 0xDE, ["grave"] = 0xC0, ["bracketleft"] = 0xDB, ["bracketright"] = 0xDD, ["backslash"] = 0xDC,
        ["kp_add"] = 0x6B, ["kp_subtract"] = 0x6D, ["kp_multiply"] = 0x6A, ["kp_divide"] = 0x6F, ["kp_decimal"] = 0x6E,
    };
    static readonly Dictionary<char, ushort> Punctuation = new()
    {
        [';'] = 0xBA, ['='] = 0xBB, [','] = 0xBC, ['-'] = 0xBD, ['.'] = 0xBE, ['/'] = 0xBF, ['`'] = 0xC0, ['['] = 0xDB, ['\\'] = 0xDC, [']'] = 0xDD, ['\''] = 0xDE, ['+'] = 0xBB,
    };
    static readonly HashSet<ushort> Modifiers = [VkControl, VkMenu, VkShift, VkLWin];

    /// <summary>Keys sent with the extended flag (arrows, navigation, Windows key, numpad divide).</summary>
    public static bool Extended(ushort vk) => vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0x2C;

    /// <summary>One key name ("ctrl", "Return", "F5", "s", "KP_7") as a virtual-key code, or null when unknown.</summary>
    public static ushort? Code(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        if (Names.TryGetValue(name, out var known)) return known;
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
            if (Punctuation.TryGetValue(name[0], out var p)) return p;
            if (name[0] == ' ') return 0x20;
            return null;
        }
        if ((name[0] is 'F' or 'f') && int.TryParse(name[1..], out var f) && f is >= 1 and <= 24) return (ushort)(0x70 + f - 1);
        if (name.StartsWith("KP_", StringComparison.OrdinalIgnoreCase) && name.Length == 4 && char.IsDigit(name[3])) return (ushort)(0x60 + name[3] - '0');
        return null;
    }

    /// <summary>"ctrl+shift+s" as key codes, modifiers first. A lone "+" or a name ending in "+" keeps the plus key.</summary>
    public static ushort[] Parse(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) throw new ArgumentException("Give a key, such as Return or ctrl+s.");
        var parts = chord.Trim() == "+" ? ["+"] : chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (chord.TrimEnd().EndsWith("++", StringComparison.Ordinal)) parts = [.. parts, "+"];
        var codes = new List<ushort>();
        foreach (var part in parts) codes.Add(Code(part) ?? throw new ArgumentException("Unknown key \"" + part + "\". Use names like ctrl, alt, shift, super, Return, Tab, Escape, F1 or a single character."));
        return [.. codes.Where(Modifiers.Contains).Distinct(), .. codes.Where(c => !Modifiers.Contains(c))];
    }

    /// <summary>Only modifier names ("ctrl", "shift+alt") for a click or scroll.</summary>
    public static ushort[] ParseModifiers(string? modifiers)
    {
        if (string.IsNullOrWhiteSpace(modifiers)) return [];
        var codes = Parse(modifiers);
        if (codes.Any(c => !Modifiers.Contains(c))) throw new ArgumentException("modifiers takes only ctrl, alt, shift and super, such as \"ctrl\" or \"shift+alt\".");
        return codes;
    }

    /// <summary>How a chord is written on the step line: Ctrl+S, Alt+F4, Enter.</summary>
    public static string Words(string chord)
    {
        static string One(string part)
        {
            var code = Code(part);
            return code switch
            {
                VkControl => "Ctrl", VkMenu => "Alt", VkShift => "Shift", VkLWin => "Win", VkReturn => "Enter", VkTab => "Tab", VkEscape => "Esc", VkBack => "Backspace",
                0x2E => "Delete", 0x20 => "Space", 0x21 => "Page Up", 0x22 => "Page Down", 0x26 => "Up", 0x28 => "Down", 0x25 => "Left", 0x27 => "Right",
                _ when part.Length == 1 => part.ToUpperInvariant(),
                _ => char.ToUpperInvariant(part[0]) + part[1..]
            };
        }
        var parts = chord.Trim() == "+" ? ["+"] : chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join("+", parts.Select(One));
    }

    // ---- the one place input reaches the desktop ---------------------------------------------------------------------

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint type);

    /// <summary>Injects the segments in order. Returns false when Windows took fewer events than sent (UIPI: a window
    /// with higher rights is in front), so the caller can say why instead of failing quietly.</summary>
    public static bool Send(IEnumerable<Segment> segments, CancellationToken ct)
    {
        foreach (var segment in segments)
        {
            ct.ThrowIfCancellationRequested();
            var inputs = segment.Inputs.Select(i =>
            {
                if (i.Type == InputKeyboard && (i.Data.Keyboard.Flags & KeyUnicode) == 0 && i.Data.Keyboard.Scan == 0)
                    i.Data.Keyboard.Scan = (ushort)MapVirtualKeyW(i.Data.Keyboard.Vk, 0);
                return i;
            }).ToArray();
            if (inputs.Length > 0 && SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length) return false;
            if (segment.PauseMs > 0) Thread.Sleep(segment.PauseMs);
        }
        return true;
    }
}
