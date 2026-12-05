using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LLMAutocorrect.Windows;

namespace LLMAutocorrect.Input;

public sealed record KeyboardInputEvent(long InputVersion, int VirtualKey, char? Character, bool Control, bool Alt, bool Shift, DateTimeOffset Timestamp);

public sealed class GlobalKeyboardHook : IDisposable
{
    private readonly NativeMethods.HookProc _callback;
    private readonly InputVersionClock _clock;
    private readonly PhysicalKeyState _physicalKeys;
    private readonly TypingProtection? _typingProtection;
    private readonly HashSet<int> _suppressedKeys = new();
    private IntPtr _hook;
    public Func<KeyboardInputEvent, bool>? InputReceived { get; set; }
    public Action<KeyboardInputEvent>? InputReplayed { get; set; }

    public GlobalKeyboardHook(InputVersionClock clock, PhysicalKeyState physicalKeys, TypingProtection? typingProtection = null)
    {
        _clock = clock;
        _physicalKeys = physicalKeys;
        _typingProtection = typingProtection;
        if (typingProtection is not null) typingProtection.Replayed = keys =>
        {
            foreach (var key in keys.Where(key => !key.IsUp && !IsModifierKey(key.VirtualKey)))
                InputReplayed?.Invoke(new(_clock.Increment(), key.VirtualKey, key.Character,
                    key.Control, key.Alt, key.Shift, DateTimeOffset.UtcNow));
        };
        _callback = HookCallback;
    }

    public void Start()
    {
        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule;
        _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WhKeyboardLl, _callback,
            NativeMethods.GetModuleHandle(module?.ModuleName), 0);
        if (_hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);
            var injected = (data.Flags & NativeMethods.LlkhfInjected) != 0 || data.ExtraInfo == NativeMethods.InjectionMarker;
            var up = wParam == NativeMethods.WmKeyUp || wParam == NativeMethods.WmSysKeyUp;
            var down = wParam == NativeMethods.WmKeyDown || wParam == NativeMethods.WmSysKeyDown;
            if (!injected && up && _suppressedKeys.Remove((int)data.VkCode))
            { _physicalKeys.KeyUp((int)data.VkCode); return new IntPtr(1); }
            if (data.ExtraInfo != NativeMethods.InjectionMarker && (up || down))
            {
                if (!injected)
                {
                    if (up) _physicalKeys.KeyUp((int)data.VkCode);
                    else _physicalKeys.KeyDown((int)data.VkCode);
                }
                if (_typingProtection?.IsActive == true)
                {
                    var controlHeld = _physicalKeys.IsPressed(NativeMethods.VkLeftControl, NativeMethods.VkRightControl, NativeMethods.VkControl);
                    var altHeld = _physicalKeys.IsPressed(NativeMethods.VkLeftMenu, NativeMethods.VkRightMenu, NativeMethods.VkMenu);
                    var shiftHeld = _physicalKeys.IsPressed(NativeMethods.VkLeftShift, NativeMethods.VkRightShift, NativeMethods.VkShift);
                    var heldCharacter = up || controlHeld || altHeld ? null : data.VkCode == 0xE7
                        ? (char?)data.ScanCode : Translate(data.VkCode, data.ScanCode, shiftHeld);
                    if (_typingProtection.Capture(new((int)data.VkCode, data.ScanCode, data.Flags, up,
                        heldCharacter, controlHeld, altHeld, shiftHeld))) return new IntPtr(1);
                }
            }
            if (!injected && (wParam == NativeMethods.WmKeyUp || wParam == NativeMethods.WmSysKeyUp))
            {
                _physicalKeys.KeyUp((int)data.VkCode);
                if (_suppressedKeys.Remove((int)data.VkCode)) return new IntPtr(1);
            }
            else if (!injected && (wParam == NativeMethods.WmKeyDown || wParam == NativeMethods.WmSysKeyDown))
            {
                _physicalKeys.KeyDown((int)data.VkCode);
                // A modifier press is part of the following shortcut, not an edit.
                // Advancing the input version here would make Alt+Down and
                // Ctrl+Right invalidate the suggestion before the second key arrives.
                if (IsModifierKey((int)data.VkCode))
                    return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
                var control = IsDown(NativeMethods.VkControl);
                var alt = IsDown(NativeMethods.VkMenu);
                var shift = IsDown(NativeMethods.VkShift);
                var character = control || alt ? null : Translate(data.VkCode, data.ScanCode);
                var nextVersion = _clock.Current + 1;
                var handled = InputReceived?.Invoke(new(nextVersion, (int)data.VkCode, character, control, alt, shift, DateTimeOffset.UtcNow)) == true;
                if (handled)
                {
                    _suppressedKeys.Add((int)data.VkCode);
                    return new IntPtr(1);
                }
                _clock.Increment();
            }
        }
        return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static bool IsDown(int key) => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0;

    internal static bool IsModifierKey(int key) =>
        key is NativeMethods.VkControl or NativeMethods.VkMenu or NativeMethods.VkShift or
            NativeMethods.VkLeftShift or NativeMethods.VkRightShift or
            NativeMethods.VkLeftControl or NativeMethods.VkRightControl or
            NativeMethods.VkLeftMenu or NativeMethods.VkRightMenu;

    private static char? Translate(uint key, uint scanCode, bool? shift = null)
    {
        var state = new byte[256];
        if (!NativeMethods.GetKeyboardState(state)) return null;
        if (shift is { } shifted) state[NativeMethods.VkShift] = shifted ? (byte)0x80 : (byte)0;
        var buffer = new StringBuilder(8);
        var count = NativeMethods.ToUnicodeEx(key, scanCode, state, buffer, buffer.Capacity, 4, NativeMethods.GetKeyboardLayout(0));
        return count == 1 ? buffer[0] : null;
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) { NativeMethods.UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }
}
