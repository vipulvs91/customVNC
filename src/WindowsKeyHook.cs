using System;
using System.Runtime.InteropServices;

namespace CustomVnc;

// Windows opens the Start menu on the Windows key before a normal window hears about it. This hook sees
// that one key first. It ignores every other key, and it exists only while you are connected.
class WindowsKeyHook : IDisposable
{
    delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? name);

    const int LowLevelKeyboard = 13, LeftWin = 0x5b, RightWin = 0x5c, KeyDown = 0x100, SysKeyDown = 0x104;
    readonly HookProc proc;      // kept in a field so it isn't garbage collected while Windows uses it
    readonly IntPtr hook;

    // The handler gets true for down and false for up, and returns whether it used the key.
    public WindowsKeyHook(Func<bool, bool> handler)
    {
        proc = (code, message, data) =>
        {
            if (code >= 0 && Marshal.ReadInt32(data) is LeftWin or RightWin
                && handler((int)message is KeyDown or SysKeyDown)) return 1;
            return CallNextHookEx(hook, code, message, data);
        };
        hook = SetWindowsHookExW(LowLevelKeyboard, proc, GetModuleHandleW(null), 0);
    }

    public void Dispose() { if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook); }
}
