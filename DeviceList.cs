using System.Drawing.Drawing2D;

namespace LocalFurtherCtrl;

internal sealed class DeviceList : Control
{
    private readonly VScrollBar _scroll = new() { Visible = false, TabStop = false };
    private readonly Font _name = Theme.Font(10.5f, true), _normal = Theme.Font(10), _small = Theme.Font(9);
    private DevicePeer[] _peers = [];
    private int _selected = -1, _hover = -1;
    private string? _pressed;
    private static readonly Color Fog = Color.FromArgb(245, 249, 250);
    private static readonly Color Tint = Color.FromArgb(226, 247, 242);
    private static readonly Color Line = Color.FromArgb(230, 237, 239);
    public event Action<DevicePeer>? Connect;

    public DeviceList()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.Selectable | ControlStyles.ResizeRedraw |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        TabStop = true;
        Controls.Add(_scroll);
        _scroll.ValueChanged += (_, _) => { _hover = -1; Invalidate(); };
    }

    private int Px(int n) => n * DeviceDpi / 96;
    private int Header => Px(43);
    private int Row => Px(68);
    private int Capacity => Math.Max(1, (Height - Header) / Row);
    private int RightEdge => Width - (_peers.Length > Capacity ? _scroll.Width : 0);
    private int ButtonLeft => RightEdge - Px(96);

    public void SetPeers(DevicePeer[] peers)
    {
        string? selected = _selected < 0 ? null : _peers[_selected].Fingerprint;
        _peers = peers;
        _selected = Array.FindIndex(peers, p => p.Fingerprint == selected);
        _hover = -1;
        UpdateScroll();
    }

    private void UpdateScroll()
    {
        _scroll.SetBounds(Width - _scroll.Width, Header, _scroll.Width, Math.Max(1, Height - Header - Px(8)));
        _scroll.Visible = _peers.Length > Capacity;
        _scroll.Maximum = Math.Max(0, _peers.Length - 1);
        _scroll.LargeChange = Capacity;
        _scroll.Value = Math.Min(_scroll.Value, Math.Max(0, _peers.Length - Capacity));
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_scroll != null) UpdateScroll();
    }

    private int Hit(int y)
    {
        int index = (y - Header) / Row + _scroll.Value;
        return y >= Header && index < _peers.Length ? index : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = Hit(e.Y);
        if (_hover != i) { _hover = i; Invalidate(); }
        Cursor = i >= 0 && _peers[i].State == DeviceState.Ready ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        _selected = Hit(e.Y);
        if (e.Clicks == 1) _pressed = _selected < 0 ? null : _peers[_selected].Fingerprint;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !ClientRectangle.Contains(e.Location) ||
            _selected < 0 || Hit(e.Y) != _selected || _pressed != _peers[_selected].Fingerprint) return;
        if (e.Clicks >= 2 || e.X >= ButtonLeft) Launch();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && _selected >= 0 && Hit(e.Y) == _selected &&
            _pressed == _peers[_selected].Fingerprint) Launch();
    }

    private void Launch()
    {
        if (Enabled && _selected >= 0 && _peers[_selected].State == DeviceState.Ready)
        {
            _pressed = null;
            Connect?.Invoke(_peers[_selected]);
        }
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down or Keys.Enter || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_peers.Length == 0) return;
        if (e.KeyCode == Keys.Enter) { e.Handled = true; Launch(); return; }
        if (e.KeyCode is not (Keys.Up or Keys.Down)) return;
        e.Handled = true;
        _selected = Math.Clamp(_selected + (e.KeyCode == Keys.Up ? -1 : 1), 0, _peers.Length - 1);
        _scroll.Value = Math.Clamp(_scroll.Value, Math.Max(0, _selected - Capacity + 1), _selected);
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        _scroll.Value = Math.Clamp(_scroll.Value - Math.Sign(e.Delta), 0, Math.Max(0, _peers.Length - Capacity));
    }

    private static void MonitorIcon(Graphics g, Pen pen, int x, int y, int width)
    {
        int h = width * 2 / 3;
        g.DrawRectangle(pen, x, y, width, h);
        g.DrawLine(pen, x + width / 2, y + h, x + width / 2, y + h + width / 5);
        g.DrawLine(pen, x + width / 4, y + h + width / 5, x + width * 3 / 4, y + h + width / 5);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var line = new Pen(Line);
        using var shade = new SolidBrush(Fog);
        using var accent = new SolidBrush(Tint);
        using var icon = new Pen(Theme.Accent, Math.Max(1.5f, DeviceDpi / 55f)) { LineJoin = LineJoin.Round };
        void Label(string text, Font font, Color color, int x, int y, int width, int height, bool center = false)
        {
            TextRenderer.DrawText(g, text, font, new Rectangle(x, y, Math.Max(1, width), height), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | (center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left));
        }
        int address = RightEdge * 37 / 100, state = RightEdge * 65 / 100;
        g.FillRectangle(shade, 0, 0, Width, Header);
        Label("设备名称", _small, Theme.Muted, Px(20), 0, address - Px(22), Header);
        Label("局域网地址", _small, Theme.Muted, address, 0, state - address, Header);
        Label("状态", _small, Theme.Muted, state, 0, Px(80), Header);
        Label("操作", _small, Theme.Muted, ButtonLeft, 0, Px(78), Header, true);
        if (_peers.Length == 0)
        {
            int x = Width / 2, y = (Height + Header) / 2 - Px(27);
            g.FillEllipse(accent, x - Px(39), y - Px(39), Px(78), Px(78));
            MonitorIcon(g, icon, x - Px(24), y - Px(16), Px(30));
            g.FillRectangle(accent, x - Px(5), y - Px(3), Px(29), Px(19));
            MonitorIcon(g, icon, x - Px(5), y - Px(3), Px(29));
            Label("正在等待其他设备", _name, Theme.Ink, 0, y + Px(47), Width, Px(27), true);
            Label("在另一台电脑打开 LocalFurtherCtrl，并选择同一网段的网卡。", _small,
                Theme.Muted, 0, y + Px(75), Width, Px(22), true);
            return;
        }
        for (int i = _scroll.Value, top = Header; i < _peers.Length && top < Height; i++, top += Row)
        {
            var peer = _peers[i];
            bool ready = Enabled && peer.State == DeviceState.Ready;
            int cy = top + Row / 2;
            if (i == _selected || i == _hover) g.FillRectangle(i == _selected ? accent : shade, 0, top, RightEdge, Row);
            g.DrawLine(line, Px(20), top + Row - 1, RightEdge - Px(20), top + Row - 1);
            MonitorIcon(g, icon, Px(22), cy - Px(10), Px(23));
            Label(peer.Name, _name, Theme.Ink, Px(57), top, address - Px(68), Row);
            Label(peer.Address.ToString(), _normal, Theme.Muted, address, top, state - address - Px(6), Row);
            var color = peer.State == DeviceState.Ready ? Theme.Accent :
                peer.State == DeviceState.Busy ? Color.FromArgb(164, 95, 11) : Theme.Muted;
            using var dot = new SolidBrush(color);
            g.FillEllipse(dot, state + Px(3), cy - Px(4), Px(8), Px(8));
            Label(peer.StateText, _small, color, state + Px(16), top, Px(70), Row);
            Label(ready ? "连接  →" : "—", _normal, ready ? Theme.Accent : Theme.Muted, ButtonLeft, top, Px(78), Row, true);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _name.Dispose(); _normal.Dispose(); _small.Dispose(); }
        base.Dispose(disposing);
    }
}
