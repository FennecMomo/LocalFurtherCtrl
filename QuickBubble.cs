using System.Drawing.Drawing2D;

namespace LocalFurtherCtrl;

// A sibling of the video control keeps the bubble out of the remote image,
// its hit testing, and the desktop's mouse capture during drag-and-drop.
internal sealed class QuickBubble : Control
{
    private readonly ContextMenuStrip _menu;
    private bool _hover, _moving;
    private Point _origin, _initial;
    private double _fractionX = 1, _fractionY = 0.27;
    private Rectangle _area;
    public bool MenuOpen => _menu.Visible;
    public bool Routing { get; set; }
    public bool Muted { get; set; }
    public bool Speaking { get; set; }

    public QuickBubble(ContextMenuStrip menu)
    {
        _menu = menu;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        Cursor = Cursors.Hand;
        AccessibleName = "快捷操作，单击展开，拖动移动";
        AccessibleRole = AccessibleRole.PushButton;
        BackColor = Theme.Ink;
    }

    public void Fit(Rectangle desktop)
    {
        int margin = Math.Max(4, DeviceDpi * 10 / 96);
        int size = Math.Max(32, DeviceDpi * 44 / 96);
        _area = new Rectangle(desktop.Left + margin, desktop.Top + margin,
            Math.Max(0, desktop.Width - size - margin * 2), Math.Max(0, desktop.Height - size - margin * 2));
        SetBounds(_area.X + (int)(_area.Width * _fractionX), _area.Y + (int)(_area.Height * _fractionY), size, size);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        using var path = new GraphicsPath();
        path.AddEllipse(0, 0, Width, Height);
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(Width / 44f, Height / 44f);
        using var fill = new SolidBrush(_hover || MenuOpen ? Theme.Accent : Theme.Ink);
        using var rim = new Pen(Routing ? Color.FromArgb(128, 230, 208) : Color.FromArgb(153, 178, 191), 1.6f);
        g.FillEllipse(fill, 0, 0, 44, 44);
        g.DrawEllipse(rim, 1.7f, 1.7f, 40.6f, 40.6f);
        for (int x = 13; x <= 31; x += 9) g.FillEllipse(Brushes.White, x - 2.4f, 19.6f, 4.8f, 4.8f);
        if (Speaking)
        {
            using var live = new SolidBrush(Color.FromArgb(255, 104, 100));
            g.FillEllipse(live, 18, 7, 8, 8);
        }
        if (Muted)
        {
            using var marker = new Pen(Color.FromArgb(255, 198, 129), 2.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(marker, 18, 31, 26, 31);
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _origin = PointToScreen(e.Location);
        _initial = Location;
        _moving = false;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Capture || e.Button != MouseButtons.Left) return;
        var p = PointToScreen(e.Location);
        int dx = p.X - _origin.X, dy = p.Y - _origin.Y;
        if (!_moving && Math.Abs(dx) < SystemInformation.DragSize.Width && Math.Abs(dy) < SystemInformation.DragSize.Height) return;
        _moving = true;
        Location = new Point(Math.Clamp(_initial.X + dx, _area.Left, _area.Right),
            Math.Clamp(_initial.Y + dy, _area.Top, _area.Bottom));
        _fractionX = (Left - _area.Left) / (double)Math.Max(1, _area.Width);
        _fractionY = (Top - _area.Top) / (double)Math.Max(1, _area.Height);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        Capture = false;
        if (_moving) return;
        bool left = _fractionX > 0.5;
        bool up = _fractionY > 0.5;
        _menu.Show(this, new Point(left ? -4 : Width + 4, up ? Height : 0),
            (left, up) switch
            {
                (true, true) => ToolStripDropDownDirection.AboveLeft,
                (true, false) => ToolStripDropDownDirection.BelowLeft,
                (false, true) => ToolStripDropDownDirection.AboveRight,
                _ => ToolStripDropDownDirection.BelowRight
            });
    }
}
