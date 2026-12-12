using System.Runtime.InteropServices;

namespace LocalFurtherCtrl;

// Foreground-only raw mouse deltas. WinForms still handles presses and wheel
// events. The pointer is confined only while the user explicitly enables F10.
internal sealed class RelativeMouse : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Device
    {
        public ushort Page, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct RawMouse
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(24)] public ushort Flags;
        [FieldOffset(36)] public int X;
        [FieldOffset(40)] public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(ref Device device, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint handle, uint command, out RawMouse data, ref uint size, uint header);

    private Point _position;
    public bool Enabled { get; private set; }

    public bool Begin(nint window, Point center)
    {
        if (Enabled) return true;
        var device = new Device { Page = 1, Usage = 2, Target = window };
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<Device>())) return false;
        _position = Cursor.Position;
        Enabled = true;
        Cursor.Hide();
        Cursor.Clip = new Rectangle(center.X, center.Y, 1, 1);
        return true;
    }

    public void Forward(nint handle, ViewerSession session)
    {
        uint bytes = 48;
        if (!Enabled || GetRawInputData(handle, 0x10000003, out var mouse, ref bytes, 24) != 48) return;
        if (mouse.Type != 0 || (mouse.Flags & 1) != 0 || (mouse.X == 0 && mouse.Y == 0)) return;
        session.Send(new(Op.Relative, mouse.X, mouse.Y));
    }

    public void Dispose()
    {
        if (!Enabled) return;
        Enabled = false;
        var device = new Device { Page = 1, Usage = 2, Flags = 1 };
        RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<Device>());
        Cursor.Clip = Rectangle.Empty;
        Cursor.Position = _position;
        Cursor.Show();
    }
}
