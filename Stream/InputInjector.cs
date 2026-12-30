using System.Runtime.InteropServices;
using System.Text.Json;

namespace Remote;

internal static class InputInjector
{
    private static readonly int InputSize = Marshal.SizeOf<Native.INPUT>();

    private static readonly Dictionary<string, ushort> KeyCodes = BuildKeyCodes();

    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E,
        0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5, 0x2C,
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(object Owner, string Code), bool> HeldKeys = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(object Owner, int Button), byte> HeldButtons = new();

    private static long _pressedAt = long.MinValue;

    public static bool PressedWithin(int ms)
    {
        long at = Interlocked.Read(ref _pressedAt);
        return at != long.MinValue && Environment.TickCount64 - at < ms;
    }

    private static void Pressed() => Interlocked.Exchange(ref _pressedAt, Environment.TickCount64);

    private static void Emit(params Native.INPUT[] inputs)
    {
        if (SecureDesktop.Active && SecureDesktop.Send(inputs))
            return;
        Native.SendInput((uint)inputs.Length, inputs, InputSize);
    }

    private static bool ChatAt(int x, int y) => !SecureDesktop.Active && ChatWindow.IsAt(x, y);

    private static bool ChatFocused() => !SecureDesktop.Active && ChatWindow.HasFocus();

    public static void ReleaseAll(object owner = null)
    {
        foreach (var held in HeldKeys.Keys.ToArray())
        {
            if (owner != null && held.Owner != owner)
                continue;
            if (HeldKeys.Keys.Any(k => k.Code == held.Code && k.Owner != held.Owner))
                HeldKeys.TryRemove(held, out _);
            else
                Key(held.Code, false, false, held.Owner);
        }
        foreach (var held in HeldButtons.Keys.ToArray())
        {
            if (owner != null && held.Owner != owner)
                continue;
            if (HeldButtons.Keys.Any(k => k.Button == held.Button && k.Owner != held.Owner))
                HeldButtons.TryRemove(held, out _);
            else
                Button(held.Button, false, held.Owner);
        }
    }

    public static bool Handle(JsonElement msg, System.Drawing.Rectangle region, object owner = null)
    {
        string type = msg.TryGetProperty("t", out JsonElement t) ? t.GetString() : null;
        switch (type)
        {
            case "move":
                Move(msg, region);
                break;
            case "rel":
                Send(Mouse(Math.Clamp(msg.GetProperty("dx").GetInt32(), -4000, 4000), Math.Clamp(msg.GetProperty("dy").GetInt32(), -4000, 4000), 0, Native.MOUSEEVENTF_MOVE));
                break;
            case "down":
            case "up":
            {
                int button = msg.GetProperty("b").GetInt32();
                (int x, int y) = msg.TryGetProperty("x", out _) ? Move(msg, region) : CursorAt();
                if (type == "down" ? ChatAt(x, y) : !HeldButtons.ContainsKey((owner, button)))
                    return type == "up";
                Button(button, type == "down", owner);
                break;
            }
            case "wheel":
                long p = Volatile.Read(ref _pointer);
                if (ChatAt((int)(p >> 32), (int)p))
                    return false;
                Wheel(msg);
                break;
            case "key":
                return Key(msg.GetProperty("code").GetString(), msg.GetProperty("down").GetBoolean(),
                    msg.TryGetProperty("raw", out JsonElement raw) && raw.ValueKind == JsonValueKind.True, owner);
            case "text":
                if (ChatFocused())
                    return false;
                Text(msg.GetProperty("s").GetString());
                break;
        }
        return true;
    }

    private static long _pointer;

    private static (int X, int Y) CursorAt()
    {
        Native.CURSORINFO info = new() { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (Native.GetCursorInfo(ref info))
            Volatile.Write(ref _pointer, ((long)info.ptScreenPos.X << 32) | (uint)info.ptScreenPos.Y);
        long p = Volatile.Read(ref _pointer);
        return ((int)(p >> 32), (int)p);
    }

    private static (int X, int Y) Move(JsonElement msg, System.Drawing.Rectangle region)
    {
        System.Drawing.Rectangle v = ScreenCapture.VirtualBounds;
        double px = region.X + Math.Clamp(msg.GetProperty("x").GetDouble(), 0, 1) * (region.Width - 1);
        double py = region.Y + Math.Clamp(msg.GetProperty("y").GetDouble(), 0, 1) * (region.Height - 1);
        double x = (px - v.X) / Math.Max(1, v.Width - 1);
        double y = (py - v.Y) / Math.Max(1, v.Height - 1);
        Send(Mouse((int)Math.Round(x * 65535), (int)Math.Round(y * 65535), 0,
            Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK));
        (int ax, int ay) = ((int)Math.Round(px), (int)Math.Round(py));
        Volatile.Write(ref _pointer, ((long)ax << 32) | (uint)ay);
        return (ax, ay);
    }

    private static void Button(int button, bool down, object owner)
    {
        Pressed();
        if (down)
            HeldButtons[(owner, button)] = 0;
        else
            HeldButtons.TryRemove((owner, button), out _);
        if (button == 3 || button == 4)
        {
            Send(Mouse(0, 0, button - 2, down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP));
            return;
        }
        uint flag = button switch
        {
            0 => down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP,
            1 => down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP,
            2 => down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP,
            _ => 0,
        };
        if (flag != 0)
            Send(Mouse(0, 0, 0, flag));
    }

    private static void Wheel(JsonElement msg)
    {
        int dy = msg.TryGetProperty("dy", out JsonElement y) ? y.GetInt32() : 0;
        int dx = msg.TryGetProperty("dx", out JsonElement x) ? x.GetInt32() : 0;
        if (dy != 0)
            Send(Mouse(0, 0, -Math.Clamp(dy, -1200, 1200), Native.MOUSEEVENTF_WHEEL));
        if (dx != 0)
            Send(Mouse(0, 0, Math.Clamp(dx, -1200, 1200), Native.MOUSEEVENTF_HWHEEL));
    }

    public static bool Key(string code, bool down, bool raw = false, object owner = null)
    {
        if (code == null || !KeyCodes.TryGetValue(code, out ushort vk))
            return true;
        if (down && ChatFocused())
            return false;
        Pressed();
        if (down)
            HeldKeys[(owner, code)] = raw;
        else if (HeldKeys.TryRemove((owner, code), out bool pressedRaw))
            raw = pressedRaw;

        Send(KeyInput(code, vk, down, raw));
        return true;
    }

    public static bool Paste()
    {
        if (ChatFocused())
            return false;
        Pressed();
        Native.INPUT[] tap = { KeyInput("KeyV", 0x56, true, false), KeyInput("KeyV", 0x56, false, false) };
        if (!HeldKeys.Keys.Any(k => k.Code is "ControlLeft" or "ControlRight"))
            tap = tap.Prepend(KeyInput("ControlLeft", 0xA2, true, false)).Append(KeyInput("ControlLeft", 0xA2, false, false)).ToArray();
        Emit(tap);
        return true;
    }

    private static Native.INPUT KeyInput(string code, ushort vk, bool down, bool raw)
    {
        uint flags = down ? 0 : Native.KEYEVENTF_KEYUP;
        if (ExtendedKeys.Contains(vk) || code is "NumpadEnter" or "ControlRight" or "AltRight")
            flags |= Native.KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)Native.MapVirtualKey(vk, 0);
        bool useScan = raw && scan != 0 && !VkOnly.Contains(vk);
        if (useScan)
            flags |= Native.KEYEVENTF_SCANCODE;

        return new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            u = new Native.INPUTUNION
            {
                ki = new Native.KEYBDINPUT { wVk = useScan ? (ushort)0 : vk, wScan = scan, dwFlags = flags },
            },
        };
    }

    private static readonly HashSet<ushort> VkOnly = new()
    {
        0x13, 0x15, 0x19, 0x2C, 0x90, 0x5D, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xAB, 0xAC, 0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3,
    };

    private static void Text(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxText)
            return;

        Pressed();
        foreach (Native.INPUT[] inputs in TextInputs(text))
            Emit(inputs);
    }

    private const int MaxText = 20_000;

    public static IEnumerable<Native.INPUT[]> TextInputs(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Chunk(500).Select(CharInputs);

    private static Native.INPUT[] CharInputs(char[] text)
    {
        List<Native.INPUT> inputs = new();
        foreach (char c in text)
        {
            if (c == '\n')
            {
                inputs.Add(KeyInput("Enter", 0x0D, true, false));
                inputs.Add(KeyInput("Enter", 0x0D, false, false));
                continue;
            }
            foreach (uint up in new[] { 0u, Native.KEYEVENTF_KEYUP })
            {
                inputs.Add(new Native.INPUT
                {
                    type = Native.INPUT_KEYBOARD,
                    u = new Native.INPUTUNION
                    {
                        ki = new Native.KEYBDINPUT { wScan = c, dwFlags = Native.KEYEVENTF_UNICODE | up },
                    },
                });
            }
        }

        return inputs.ToArray();
    }

    private static Native.INPUT Mouse(int x, int y, int data, uint flags) => new()
    {
        type = Native.INPUT_MOUSE,
        u = new Native.INPUTUNION { mi = new Native.MOUSEINPUT { dx = x, dy = y, mouseData = data, dwFlags = flags } },
    };

    private static void Send(Native.INPUT input) => Emit(input);

    private static Dictionary<string, ushort> BuildKeyCodes()
    {
        Dictionary<string, ushort> map = new()
        {
            ["Backspace"] = 0x08, ["Tab"] = 0x09, ["Enter"] = 0x0D, ["NumpadEnter"] = 0x0D,
            ["ShiftLeft"] = 0xA0, ["ShiftRight"] = 0xA1, ["ControlLeft"] = 0xA2, ["ControlRight"] = 0xA3,
            ["AltLeft"] = 0xA4, ["AltRight"] = 0xA5, ["Pause"] = 0x13, ["CapsLock"] = 0x14,
            ["Escape"] = 0x1B, ["Space"] = 0x20, ["PageUp"] = 0x21, ["PageDown"] = 0x22,
            ["End"] = 0x23, ["Home"] = 0x24, ["ArrowLeft"] = 0x25, ["ArrowUp"] = 0x26,
            ["ArrowRight"] = 0x27, ["ArrowDown"] = 0x28, ["PrintScreen"] = 0x2C, ["Insert"] = 0x2D,
            ["Delete"] = 0x2E, ["MetaLeft"] = 0x5B, ["MetaRight"] = 0x5C, ["ContextMenu"] = 0x5D,
            ["NumpadMultiply"] = 0x6A, ["NumpadAdd"] = 0x6B, ["NumpadSubtract"] = 0x6D,
            ["NumpadDecimal"] = 0x6E, ["NumpadDivide"] = 0x6F, ["NumLock"] = 0x90, ["ScrollLock"] = 0x91,
            ["Semicolon"] = 0xBA, ["Equal"] = 0xBB, ["Comma"] = 0xBC, ["Minus"] = 0xBD,
            ["Period"] = 0xBE, ["Slash"] = 0xBF, ["Backquote"] = 0xC0, ["BracketLeft"] = 0xDB,
            ["Backslash"] = 0xDC, ["BracketRight"] = 0xDD, ["Quote"] = 0xDE,
            ["Lang1"] = 0x15, ["Lang2"] = 0x19, ["HangulMode"] = 0x15, ["Hanja"] = 0x19,
            ["KanaMode"] = 0x15, ["Convert"] = 0x1C, ["NonConvert"] = 0x1D, ["NumpadComma"] = 0x6C,
            ["NumpadEqual"] = 0x92, ["IntlBackslash"] = 0xE2, ["IntlRo"] = 0xC1, ["IntlYen"] = 0xDC,
            ["AudioVolumeMute"] = 0xAD, ["AudioVolumeDown"] = 0xAE, ["AudioVolumeUp"] = 0xAF,
            ["MediaTrackNext"] = 0xB0, ["MediaTrackPrevious"] = 0xB1, ["MediaStop"] = 0xB2, ["MediaPlayPause"] = 0xB3,
            ["BrowserBack"] = 0xA6, ["BrowserForward"] = 0xA7, ["BrowserRefresh"] = 0xA8, ["BrowserStop"] = 0xA9,
            ["BrowserSearch"] = 0xAA, ["BrowserFavorites"] = 0xAB, ["BrowserHome"] = 0xAC,
            ["LaunchMail"] = 0xB4, ["LaunchApp1"] = 0xB6, ["LaunchApp2"] = 0xB7, ["Sleep"] = 0x5F,
        };
        for (char c = 'A'; c <= 'Z'; c++)
            map["Key" + c] = c;
        for (int i = 0; i <= 9; i++)
        {
            map["Digit" + i] = (ushort)('0' + i);
            map["Numpad" + i] = (ushort)(0x60 + i);
        }
        for (int i = 1; i <= 24; i++)
            map["F" + i] = (ushort)(0x6F + i);
        return map;
    }
}
