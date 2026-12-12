using System.Runtime.InteropServices;

namespace LocalFurtherCtrl;

// Only handle modifiers while the opted-in remote surface owns the foreground.
// Windows does not see a local Shift tap or a local Ctrl+Shift/Alt+Shift chord.
// Ordinary key messages still go through the viewer's WinForms filter.
internal sealed class RemoteShortcuts(ViewerSession session) : IDisposable
{
    private delegate nint Procedure(int code, nint message, nint data);
    [DllImport("user32", EntryPoint = "SetWindowsHookExW")]
    private static extern nint Install(int type, Procedure proc, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint handle);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint handle, int code, nint message, nint data);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetFocus();
    [DllImport("kernel32", EntryPoint = "GetModuleHandleW")] private static extern nint CurrentModule(nint name);

    private readonly HashSet<Keys> _held = [];
    private Procedure? _callback;
    private nint _hook, _window, _screen;

    public bool Begin(nint window, nint screen)
    {
        _window = window;
        _screen = screen;
        _callback ??= Process;
        if (_hook == 0) _hook = Install(13, _callback, CurrentModule(0), 0);
        return _hook != 0;
    }

    internal static bool Modifier(Keys key) => key is Keys.LWin or Keys.RWin
        or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
        or Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
        or Keys.Menu or Keys.LMenu or Keys.RMenu;

    private nint Process(int code, nint message, nint data)
    {
        if (code == 0 && _window != 0 && GetForegroundWindow() == _window && GetFocus() == _screen)
        {
            var key = (Keys)Marshal.ReadInt32(data);
            if (Modifier(key))
            {
                int flags = Marshal.ReadInt32(data, 8);
                bool down = (flags & 0x80) == 0;
                if (down || _held.Remove(key))
                {
                    if (down && !_held.Add(key)) return 1;
                    int scan = (Marshal.ReadInt32(data, 4) & 255) | ((flags & 1) << 8);
                    session.Send(new(down ? Op.KeyDown : Op.KeyUp, (int)key, scan));
                    return 1;
                }
            }
        }
        return CallNextHookEx(_hook, code, message, data);
    }

    public void Dispose()
    {
        _window = _screen = 0;
        if (_hook != 0 && UnhookWindowsHookEx(_hook)) _hook = 0;
        _held.Clear();
    }
}
