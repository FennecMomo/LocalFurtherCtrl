using System.Runtime.InteropServices;

namespace LocalFurtherCtrl;

internal sealed class RemoteInput(bool game) : IDisposable
{
    // Win64 INPUT layout. Only normal desktop mouse and keyboard input is used.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint KeyFlags;
    }

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref Input input, int size);
    private readonly Dictionary<int, int> _keys = [];
    private readonly HashSet<int> _buttons = [];

    private static void Send(Input input) => SendInput(1, ref input, 40);

    private void Key(int key, int scan, bool down)
    {
        // Bit 8 records an extended key such as right Ctrl or the arrow keys.
        uint flags = ((scan & 0x100) != 0 ? 1u : 0u) | (down ? 0u : 2u);
        bool physical = game && (scan & 255) != 0 && key != (int)Keys.Pause;
        Send(new Input { Type = 1, Key = physical ? (ushort)0 : (ushort)key,
            Scan = (ushort)(scan & 255), KeyFlags = flags | (physical ? 8u : 0u) });
    }

    private static void Button(int button, bool down)
    {
        uint flag = button switch { 1 => 2, 2 => 8, 3 => 32, _ => 0 };
        if (flag != 0) Send(new Input { MouseFlags = down ? flag : flag << 1 });
    }

    public void Apply(MessageData data)
    {
        switch (data.Op)
        {
            case Op.Relative:
                Send(new Input { X = data.A, Y = data.B, MouseFlags = 0x0001 });
                break;
            case Op.Move:
            case Op.Down:
            case Op.Up:
            case Op.Wheel:
            case Op.RelativeDown:
            case Op.RelativeUp:
            case Op.RelativeWheel:
                if (data.Op is Op.Move or Op.Down or Op.Up or Op.Wheel)
                    Send(new Input { X = Math.Clamp(data.A, 0, 65535), Y = Math.Clamp(data.B, 0, 65535), MouseFlags = 0x8001 });
                if (data.Op is Op.Wheel or Op.RelativeWheel)
                    Send(new Input { Data = data.C, MouseFlags = 0x0800 });
                if (data.Op is Op.Down or Op.Up or Op.RelativeDown or Op.RelativeUp && data.C is >= 1 and <= 3)
                {
                    bool down = data.Op is Op.Down or Op.RelativeDown;
                    if (down) _buttons.Add(data.C);
                    else if (!_buttons.Remove(data.C)) return;
                    Button(data.C, down);
                }
                break;
            case Op.KeyDown:
            case Op.KeyUp:
                if (data.A is < 8 or > 254) break;
                bool pressed = data.Op == Op.KeyDown;
                int id = data.A | (data.B & 511) << 8;
                if (pressed) _keys[id] = data.B;
                else if (!_keys.Remove(id)) return;
                Key(data.A, data.B, pressed);
                break;
            case Op.Release:
                Release();
                break;
        }
    }

    private void Release()
    {
        foreach (var (id, scan) in _keys) Key(id & 255, scan, false);
        foreach (int button in _buttons) Button(button, false);
        _keys.Clear();
        _buttons.Clear();
    }

    public void Dispose() => Release();
}
