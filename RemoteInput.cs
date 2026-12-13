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
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size, Flags;
        public nint Handle;
        public Point Position;
    }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern nint LoadCursor(nint module, nint id);
    private static readonly nint IBeam = LoadCursor(0, 32513);

    // Only the cursor shape is reported. No window contents or selected text.
    public static bool IsTextCursor()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref info) && IBeam != 0 && info.Handle == IBeam && (info.Flags & 1) != 0;
    }

    private readonly Dictionary<int, int> _keys = [];
    private readonly HashSet<int> _buttons = [];

    // One wire message can position the pointer and also press a button.
    // Keep any failure for that whole message. An ignored message makes
    // no statement about whether Windows currently accepts input.
    private bool? _accepted;
    public bool? Blocked => !_accepted;

    private bool Send(Input input)
    {
        bool ok = SendInput(1, ref input, 40) == 1;
        _accepted = (_accepted ?? true) && ok;
        return ok;
    }

    private bool Key(int key, int scan, bool down)
    {
        // Bit 8 records an extended key such as right Ctrl or the arrow keys.
        uint flags = ((scan & 0x100) != 0 ? 1u : 0u) | (down ? 0u : 2u);
        bool physical = game && (scan & 255) != 0 && key != (int)Keys.Pause;
        return Send(new Input { Type = 1, Key = physical ? (ushort)0 : (ushort)key,
            Scan = (ushort)(scan & 255), KeyFlags = flags | (physical ? 8u : 0u) });
    }

    private bool Button(int button, bool down)
    {
        uint flag = button switch { 1 => 2, 2 => 8, 3 => 32, _ => 0 };
        return flag != 0 && Send(new Input { MouseFlags = down ? flag : flag << 1 });
    }

    public void Apply(MessageData data)
    {
        _accepted = null;
        switch (data.Op)
        {
            case Op.Text:
                // A mobile IME commits Unicode text, without changing the PC clipboard.
                if (!System.Text.Rune.TryCreate(data.A, out var rune) || System.Text.Rune.IsControl(rune)) break;
                Span<char> chars = stackalloc char[2];
                int length = rune.EncodeToUtf16(chars);
                for (int i = 0; i < length; i++)
                {
                    if (!Send(new Input { Type = 1, Scan = chars[i], KeyFlags = 4 })) break;
                    Send(new Input { Type = 1, Scan = chars[i], KeyFlags = 6 });
                }
                break;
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
                {
                    bool positioned = Send(new Input { X = Math.Clamp(data.A, 0, 65535),
                        Y = Math.Clamp(data.B, 0, 65535), MouseFlags = 0x8001 });
                    if (!positioned && data.Op != Op.Up) return;
                }
                if (data.Op is Op.Wheel or Op.RelativeWheel)
                    Send(new Input { Data = data.C, MouseFlags = 0x0800 });
                if (data.Op is Op.Down or Op.Up or Op.RelativeDown or Op.RelativeUp && data.C is >= 1 and <= 3)
                {
                    bool down = data.Op is Op.Down or Op.RelativeDown;
                    if (!down && !_buttons.Contains(data.C)) return;
                    if (!Button(data.C, down)) return;
                    if (down) _buttons.Add(data.C);
                    else _buttons.Remove(data.C);
                }
                break;
            case Op.KeyDown:
            case Op.KeyUp:
                if (data.A is < 8 or > 254) break;
                bool pressed = data.Op == Op.KeyDown;
                int id = data.A | (data.B & 511) << 8;
                if (!pressed && !_keys.ContainsKey(id)) return;
                if (!Key(data.A, data.B, pressed)) return;
                if (pressed) _keys[id] = data.B;
                else _keys.Remove(id);
                break;
            case Op.Release:
                Release();
                break;
        }
    }

    public void EndDrag(bool cancelExplorerDrag)
    {
        _accepted = null;
        if (!_buttons.Contains(1)) return;
        if (cancelExplorerDrag)
        {
            // Cancel Explorer's local move before releasing the captured button.
            if (Key((int)Keys.Escape, 1, true)) Key((int)Keys.Escape, 1, false);
        }
        if (Button(1, false)) _buttons.Remove(1);
    }

    private void Release()
    {
        foreach (var (id, scan) in _keys.ToArray())
            if (Key(id & 255, scan, false)) _keys.Remove(id);
        foreach (int button in _buttons.ToArray())
            if (Button(button, false)) _buttons.Remove(button);
    }

    public void Dispose() => Release();
}
