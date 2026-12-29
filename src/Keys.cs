using Avalonia.Input;

namespace CustomVnc;

// RFB names keys with "keysyms". Apple's server reads Alt as Command and Meta as Option.
static class Keys
{
    public const uint Shift = 0xffe1, Control = 0xffe3, Command = 0xffe9, Option = 0xffe7, Return = 0xff0d, Tab = 0xff09;

    // Returns 0 if the key isn't a modifier.
    public static uint Modifier(Key key, bool onMac, bool swapCtrlAndWin)
    {
        switch (key)
        {
            case Key.LeftShift: case Key.RightShift: return Shift;
            case Key.LeftAlt: case Key.RightAlt: return Option;
            case Key.LeftCtrl: case Key.RightCtrl: return !onMac && swapCtrlAndWin ? Command : Control;
            case Key.LWin: case Key.RWin: return !onMac && swapCtrlAndWin ? Control : Command;
        }
        return 0;
    }

    // Returns 0 if the key doesn't type or do anything the remote computer would understand.
    // symbol is the text the key gives on the user's keyboard layout, if any.
    public static uint Lookup(Key key, PhysicalKey physical, string? symbol, bool shift, bool shortcut)
    {
        switch (key)
        {
            case Key.Back: return 0xff08;
            case Key.Tab: return Tab;
            case Key.Enter: return Return;
            case Key.Escape: return 0xff1b;
            case Key.Delete: return 0xffff;
            case Key.Home: return 0xff50;
            case Key.Left: return 0xff51;
            case Key.Up: return 0xff52;
            case Key.Right: return 0xff53;
            case Key.Down: return 0xff54;
            case Key.PageUp: return 0xff55;
            case Key.PageDown: return 0xff56;
            case Key.End: return 0xff57;
            case Key.Insert: return 0xff63;
            case Key.Space: return 0x20;
            case Key.CapsLock: case Key.NumLock: case Key.Scroll: return 0;   // already part of symbol
        }
        if (key >= Key.F1 && key <= Key.F20) return 0xffbe + (uint)(key - Key.F1);
        if (key >= Key.NumPad0 && key <= Key.NumPad9) return 0xffb0 + (uint)(key - Key.NumPad0);
        if (key >= Key.Multiply && key <= Key.Divide) return 0xffaa + (uint)(key - Key.Multiply);

        // In a shortcut the symbol can be missing or changed (Option+A gives å on a Mac), so use the bare key.
        if (!shortcut && !string.IsNullOrEmpty(symbol) && symbol[0] >= ' ' && symbol[0] != 127) return FromChar(symbol[0]);
        if (key >= Key.A && key <= Key.Z) return (uint)((shift ? 'A' : 'a') + (key - Key.A));
        string? qwerty = physical.ToQwertyKeySymbol(shift);
        return string.IsNullOrEmpty(qwerty) ? 0 : FromChar(qwerty[0]);
    }

    public static uint FromChar(char c)
    {
        if (c == '\n' || c == '\r') return Return;
        if (c == '\t') return Tab;
        return c < 32 ? 0 : c < 256 ? c : 0x01000000u | c;
    }

    public static bool NeedsShift(char c) => c is >= 'A' and <= 'Z' || "~!@#$%^&*()_+{}|:\"<>?".Contains(c);
}
