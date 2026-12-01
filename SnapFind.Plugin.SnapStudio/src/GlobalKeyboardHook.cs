using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace SnapFind.Plugin.SnapStudio;

public sealed class GlobalKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int RepeatGuardMs = 350;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int vKey);

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelKeyboardProc _proc;
    private IntPtr _hookId = IntPtr.Zero;
    private Action? _callback;
    private int _targetVk = 0x41;
    private bool _requireCtrl = true;
    private bool _requireShift = true;
    private bool _requireAlt;
    private int _lastFireTick;

    public GlobalKeyboardHook()
    {
        _proc = HookCallback;
    }

    public bool IsRunning => _hookId != IntPtr.Zero;

    public bool TryStart(string modifiersStr, string keyStr, Action callback)
    {
        Stop();
        _callback = callback;
        ParseModifiers(modifiersStr);
        _targetVk = ParseVirtualKey(keyStr);

        IntPtr modHandle = IntPtr.Zero;
        try
        {
            using var p = Process.GetCurrentProcess();
            using var m = p.MainModule;
            if (m != null) modHandle = GetModuleHandle(m.ModuleName);
        }
        catch { /* fallback to NULL module handle */ }

        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, modHandle, 0);
        if (_hookId == IntPtr.Zero)
        {
            _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, IntPtr.Zero, 0);
            if (_hookId == IntPtr.Zero) return false;
        }

        _lastFireTick = 0;
        return true;
    }

    public void Stop()
    {
        if (_hookId == IntPtr.Zero) return;
        IntPtr id = _hookId;
        _hookId = IntPtr.Zero;
        try { UnhookWindowsHookEx(id); } catch { }
    }

    public static string FormatHotkey(string modifiers, string key)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(modifiers))
        {
            foreach (var raw in modifiers.Split(new[] { ',', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = raw.Trim().ToLowerInvariant();
                if (p is "control" or "ctrl" && !parts.Contains("Ctrl")) parts.Add("Ctrl");
                else if (p == "shift" && !parts.Contains("Shift")) parts.Add("Shift");
                else if (p == "alt" && !parts.Contains("Alt")) parts.Add("Alt");
            }
        }
        if (!string.IsNullOrWhiteSpace(key)) parts.Add(key.Trim().ToUpperInvariant());
        return parts.Count == 0 ? "未设置" : string.Join(" + ", parts);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int vkCode = Marshal.ReadInt32(lParam);
                bool isDown = wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN;

                if (isDown && vkCode == _targetVk && IsModifierStateMatched())
                {
                    int now = Environment.TickCount;
                    if (now - _lastFireTick >= RepeatGuardMs)
                    {
                        _lastFireTick = now;
                        _callback?.Invoke();
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { /* never throw across native hook boundary */ }

        try { return CallNextHookEx(_hookId, nCode, wParam, lParam); }
        catch { return IntPtr.Zero; }
    }

    private bool IsModifierStateMatched()
    {
        bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
        bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
        bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        return ctrlDown == _requireCtrl && shiftDown == _requireShift && altDown == _requireAlt;
    }

    private void ParseModifiers(string modifiersStr)
    {
        _requireCtrl = false;
        _requireShift = false;
        _requireAlt = false;
        if (string.IsNullOrWhiteSpace(modifiersStr)) return;

        foreach (var raw in modifiersStr.Split(new[] { ',', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string p = raw.Trim().ToLowerInvariant();
            if (p is "control" or "ctrl") _requireCtrl = true;
            else if (p == "shift") _requireShift = true;
            else if (p == "alt") _requireAlt = true;
        }
    }

    private static int ParseVirtualKey(string keyStr)
    {
        if (string.IsNullOrWhiteSpace(keyStr)) return 0x41;
        string t = keyStr.Trim().ToUpperInvariant();
        if (t.Length == 1 && ((t[0] >= 'A' && t[0] <= 'Z') || (t[0] >= '0' && t[0] <= '9')))
            return t[0];
        if (t.StartsWith('F') && int.TryParse(t[1..], out int fn) && fn is >= 1 and <= 24)
            return 0x70 + (fn - 1);
        if (Enum.TryParse<Key>(keyStr, true, out var key))
        {
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk > 0) return vk;
        }
        return 0x41;
    }

    public void Dispose() => Stop();
}
