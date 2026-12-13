using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using SkiaSharp;

namespace LocalFurtherCtrl;

internal sealed partial class Viewer : Form, IMessageFilter
{
    private readonly ViewerSession _session = new();
    private readonly CancellationTokenSource _stop;
    private readonly DesktopView _screen;
    private readonly Label _waiting;
    private readonly Panel _bar;
    private readonly Label _stats;
    private readonly Button _mode;
    private readonly Button _mouseMode;
    private readonly RelativeMouse _relative = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly ToolTip _detail = new();
    private readonly Stopwatch _period = new();
    private FrameInfo? _lastFrame;
    private bool _autoVideo;
    private int _updates;
    private long _bytes;
    private bool _interactive = true;
    private bool _paused;
    private bool CanControl => _interactive && _screen.Ready && !_paused;
    private bool _full;
    private bool _game;
    private FormWindowState _oldState;
    private Rectangle _oldBounds;
    private SessionShare? _share;
    private Point? _leftStart;
    private string _notice = "";
    private long _noticeUntil;

    private readonly Action _minimizeToTray;

    public Viewer(string peer, CancellationTokenSource stop, Action minimizeToTray)
    {
        _stop = stop;
        _minimizeToTray = minimizeToTray;
        Text = $"{peer}   ·   LocalFurtherCtrl   |   F11 全屏   ·   F12 切换只看";
        Icon = Brand.Icon;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.Ink;
        Size = new Size(1120, 720);
        MinimumSize = new Size(720, 430);
        WindowState = FormWindowState.Maximized;
        StartPosition = FormStartPosition.CenterScreen;
        _screen = new DesktopView { Dock = DockStyle.Fill, TabStop = true };
        Controls.Add(_screen);
        _waiting = new Label
        {
            Dock = DockStyle.Fill, Visible = false, BackColor = Theme.Ink, ForeColor = Color.White,
            Font = Theme.Font(12), TextAlign = ContentAlignment.MiddleCenter,
            Text = "连接已保持，正在等待被控端桌面恢复\r\n\r\n如有 Windows 授权提示，请在被控电脑上处理。\r\n返回桌面后画面会自动恢复。"
        };
        _screen.Controls.Add(_waiting);
        _waiting.BringToFront();
        _bar = new Panel { Dock = DockStyle.Top, Height = 50 };
        Controls.Add(_bar);
        _stats = Theme.TextAt(_bar, "正在接收第一帧…", 12, 0, 740, 50, 9.5f, false, Color.White);
        _stats.AutoEllipsis = true;
        _mouseMode = Theme.Action(_bar, "锁鼠 F10", 0, 7, 106, 36, Theme.Muted);
        _mouseMode.Visible = false;
        _mode = Theme.Action(_bar, "只看 F12", 0, 7, 106, 36, Theme.Accent);
        var expand = Theme.Action(_bar, "全屏 F11", 0, 7, 106, 36, Theme.Muted);
        var close = Theme.Action(_bar, "断开", 0, 7, 70, 36, Theme.Stop);
        _bar.Layout += (_, _) =>
        {
            int space = Math.Max(4, _bar.Height / 7);
            close.Left = _bar.Width - close.Width - space;
            expand.Left = close.Left - expand.Width - space;
            _mode.Left = expand.Left - _mode.Width - space;
            _mouseMode.Left = _mode.Left - _mouseMode.Width - space;
            _stats.Width = Math.Max(0, (_game ? _mouseMode.Left : _mode.Left) - _stats.Left - space);
        };
        _mouseMode.Click += (_, _) => ToggleRelative();
        _mode.Click += (_, _) => ToggleInput();
        expand.Click += (_, _) => ToggleFullScreen();
        close.Click += (_, _) => _stop.Cancel();
        _screen.MouseMove += (_, e) => MouseEvent(Op.Move, e);
        _screen.MouseDown += (_, e) => { _screen.Focus(); MouseEvent(Op.Down, e); };
        _screen.MouseUp += (_, e) => MouseEvent(Op.Up, e);
        _screen.MouseWheel += (_, e) => MouseEvent(Op.Wheel, e);
        _screen.EnableFileDrop(DragFiles, DropFiles);
        _shortcuts = new RemoteShortcuts(_session);
        _bubble = new QuickBubble(_quick);
        SetupQuickMenu();
        _screen.MouseCaptureChanged += (_, _) =>
        {
            if (!_screen.Capture && MouseButtons != MouseButtons.None) ReleaseKeys();
        };
        Activated += (_, _) => SyncRouting();
        Deactivate += (_, _) => { _shortcuts.Dispose(); ReleaseKeys(); };
        _screen.Resize += (_, _) => { if (_relative.Enabled) ReleaseKeys(); };
        _screen.GotFocus += (_, _) => SyncRouting();
        _screen.LostFocus += (_, _) => { _shortcuts.Dispose(); ReleaseKeys(); };
        _timer.Tick += (_, _) => UpdateStats();
    }

    public async Task Play(Link link, Preset preset, ShareOptions options)
    {
        _game = preset.IsGame();
        _autoVideo = preset.UseVideo();
        _mouseMode.Visible = _game;
        if (_game) Text += "   ·   F10 锁定 / 释放鼠标";
        await using var share = await SessionShare.Open(link, false, options, Notice, _stop.Token);
        _share = share;
        await using var audio = link.Audio == null ? null : new RemoteSound(link.Audio, false, Notice, _stop.Token);
        _audio = audio;
        await using var voice = new RemoteVoice(link.Video, false, null, Notice, _stop.Token);
        _voice = voice;
        var progress = new Progress<(int Route, int Errors)>(result =>
        {
            if (_voice == null) return;
            _voiceRoute = result.Route;
            if (result.Errors != _voiceErrors || result.Route == 0)
            {
                _voiceErrors = result.Errors;
                _voice.SetEnabled(false);
                if (result.Errors > 0) Notice("被控电脑无法接收麦克风，请检查输出设备。");
            }
            RefreshBubble();
        });
        _session.VoiceChanged += (route, errors) => ((IProgress<(int,int)>)progress).Report((route, errors));
        VisibleChanged += (_, _) => { if (!Visible) _voice?.SetEnabled(false); };
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) _voice?.SetEnabled(false); };
        RefreshBubble();
        Application.AddMessageFilter(this);
        _period.Start();
        _timer.Start();
        _screen.Focus();
        try
        {
            await _session.Run(link, preset, size =>
            {
                _stop.Token.ThrowIfCancellationRequested();
                nint handle = _screen.SurfaceHandle;
                if (handle != 0) return handle;
                return (nint)Invoke(() => _screen.PrepareSurface(size));
            }, bitmap =>
            {
                _stop.Token.ThrowIfCancellationRequested();
                // Only the GDI compatibility path has to wait for WinForms painting.
                Invoke(() =>
                {
                    if (IsDisposed || _stop.IsCancellationRequested) return;
                    _screen.Present(bitmap);
                });
            }, frame =>
            {
                // The screen normally gets focus before it has a usable image.
                // Activate the user's routing preference once the first frame is displayed.
                if (Interlocked.Exchange(ref _lastFrame, frame) == null && !_stop.IsCancellationRequested)
                    BeginInvoke(() => { if (!IsDisposed && !_stop.IsCancellationRequested) SyncRouting(); });
                Interlocked.Increment(ref _updates);
                Interlocked.Add(ref _bytes, frame.Bytes);
            }, _stop.Token, new Progress<bool>(SetDesktopPaused));
        }
        finally
        {
            _routing = false;
            _shortcuts.Dispose();
            _audio = null;
            _voice = null;
            _share = null;
            _relative.Dispose();
            Application.RemoveMessageFilter(this);
            _timer.Stop();
        }
    }

    private void SetDesktopPaused(bool paused)
    {
        if (IsDisposed || _stop.IsCancellationRequested) return;
        _paused = paused;
        if (paused) { ReleaseKeys(); _voice?.SetEnabled(false); }
        _waiting.Visible = paused;
        _mouseMode.Enabled = _interactive && !paused;
        SyncRouting();
        UpdateStats();
    }

    private void Notice(string text)
    {
        if (IsDisposed || _stop.IsCancellationRequested) return;
        _notice = text;
        _noticeUntil = Environment.TickCount64 + 4000;
        if (!_paused && !_session.InputBlocked) _stats.Text = text;
    }

    private void UpdateStats()
    {
        RefreshBubble();
        if (_paused)
        {
            _stats.ForeColor = Color.FromArgb(255, 198, 129);
            _stats.Text = "连接正常 · 画面和远程键鼠已暂停";
            _detail.SetToolTip(_stats, _waiting.Text);
            return;
        }
        var latest = Volatile.Read(ref _lastFrame);
        if (latest == null) return;
        double seconds = _period.Elapsed.TotalSeconds;
        _period.Restart();
        int updates = Interlocked.Exchange(ref _updates, 0);
        long bytes = Interlocked.Exchange(ref _bytes, 0);
        if (_session.InputBlocked)
        {
            _stats.ForeColor = Color.FromArgb(255, 198, 129);
            _stats.Text = "被控端未接收键鼠输入，请检查目标窗口是否以管理员身份运行。";
            _detail.SetToolTip(_stats, "若目标程序需要管理员权限，请在被控电脑停止共享，以管理员身份重启远控后重新连接。");
            return;
        }
        _stats.ForeColor = Color.White;
        if (Environment.TickCount64 < _noticeUntil)
        {
            _stats.Text = _notice;
            _detail.SetToolTip(_stats, _notice);
            return;
        }
        var sample = _session.Timing;
        if (sample?.Frame.H264 != latest.H264 || sample?.Frame.Direct != latest.Direct) sample = null;
        var f = sample?.Frame ?? latest;
        var ping = _session.RoundTrip;
        string rtt = ping >= 0 ? $"{ping:F1} ms" : "…";
        string rate = updates == 0 ? "无更新" : $"{updates / seconds:F0} 帧/秒";
        double receipt = sample?.AckMs ?? _session.FrameRoundTrip;
        string ack = receipt > 0 ? $"{receipt:F1}" : "…";
        string mode = f.H264 ? "H.264" : _autoVideo ? "回退 JPEG" : "桌面 JPEG";
        double mbps = bytes * 8e-6 / seconds;
        string traffic = mbps < 0.1 ? $"{mbps * 1000:F1} kbps" : $"{mbps:F1} Mbps";
        string write = sample == null ? "…" : $"{sample.WriteMs:F1}";
        _stats.Text = $"{mode} / {(f.Direct ? "GPU" : "GDI")}   {rate}   往返 {rtt}   回执 {ack} ms   主机 {f.HostMs:F1}   写 {write}   收 {f.ReceiveMs:F1}   解 {f.DecodeMs:F1}   绘 {f.PresentMs:F1} ms   {traffic}   {f.Width}×{f.Height}";
        string detail = sample == null ? "等待匹配回执，暂显最近一帧" : $"已确认的第 {sample.Id} 帧";
        _detail.SetToolTip(_stats, _stats.Text + $"\r\n{detail}，{(f.Dxgi ? "DXGI" : "GDI")} 采集，{f.Bytes / 1024d:F1} KiB。" +
            "\r\n主机含取帧等待。写与收为两端读写耗时，可能重叠。绘为提交显示耗时，不含屏幕响应。");
    }

    private void ToggleInput()
    {
        ReleaseKeys();
        _interactive = !_interactive;
        _mouseMode.Enabled = _interactive && !_paused;
        _mode.Text = _interactive ? "只看 F12" : "控制 F12";
        _screen.Cursor = _interactive ? Cursors.Default : Cursors.No;
        _screen.Focus();
        SyncRouting();
    }

    private void ToggleFullScreen()
    {
        ReleaseKeys();
        _full = !_full;
        if (_full)
        {
            var bounds = Screen.FromControl(this).Bounds;
            _oldState = WindowState;
            _oldBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            _bar.Hide();
            Bounds = bounds;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _oldBounds;
            WindowState = _oldState;
            _bar.Show();
        }
        _screen.Focus();
        SyncRouting();
    }

    private void ReleaseKeys()
    {
        _leftStart = null;
        _session.Send(new(Op.Release));
        if (!_relative.Enabled) return;
        _relative.Dispose();
        _mouseMode.Text = "锁鼠 F10";
        _mouseMode.BackColor = Theme.Muted;
        _bubble.Visible = true;
    }

    private void ToggleRelative()
    {
        if (!_game || !CanControl || ActiveForm != this) return;
        bool enter = !_relative.Enabled;
        ReleaseKeys();
        _screen.Focus();
        if (!enter) return;
        Point center = _screen.PointToScreen(new Point(_screen.Width / 2, _screen.Height / 2));
        if (!_relative.Begin(Handle, center))
        {
            MessageBox.Show(this, "无法接收相对鼠标输入，仍可使用普通指针。", "LocalFurtherCtrl");
            return;
        }
        _mouseMode.Text = "释放 F10";
        _mouseMode.BackColor = Theme.Stop;
        _bubble.Visible = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x00FF && _relative.Enabled && ActiveForm == this)
            _relative.Forward(m.LParam, _session);
        base.WndProc(ref m);
    }

    public bool PreFilterMessage(ref Message m)
    {
        if (ActiveForm != this || _bubble.MenuOpen || m.Msg is not (0x100 or 0x101 or 0x104 or 0x105)) return false;
        bool down = m.Msg is 0x100 or 0x104;
        var key = (Keys)(int)m.WParam;
        if (key is Keys.F11 or Keys.F12 || (_game && key == Keys.F10))
        {
            if (down && ((long)m.LParam & (1L << 30)) == 0)
            {
                if (key == Keys.F10) ToggleRelative();
                else if (key == Keys.F11) ToggleFullScreen();
                else ToggleInput();
            }
            return true;
        }
        if (!CanControl || !_screen.Focused) return false;
        _session.Send(new(down ? Op.KeyDown : Op.KeyUp, (int)key, (int)((long)m.LParam >> 16) & 0x1ff));
        return true;
    }

    private bool CanDrop => CanControl && !_relative.Enabled && _share?.Files == true;

    private static Point NormalizePoint(Point p, Rectangle rect) => new(
        (int)Math.Clamp((p.X - rect.X) * 65535L / Math.Max(1, rect.Width - 1), 0, 65535),
        (int)Math.Clamp((p.Y - rect.Y) * 65535L / Math.Max(1, rect.Height - 1), 0, 65535));

    private void DragFiles(object? sender, DragEventArgs e)
    {
        e.Effect = CanDrop && (e.AllowedEffect & DragDropEffects.Copy) != 0 &&
            _screen.ImageBounds.Contains(_screen.PointToClient(new Point(e.X, e.Y))) &&
            e.Data?.GetDataPresent(DataFormats.FileDrop, false) == true ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void DropFiles(object? sender, DragEventArgs e)
    {
        DragFiles(sender, e);
        if (e.Effect == DragDropEffects.None) return;
        if (e.Data?.GetData(DataFormats.FileDrop, false) is not string[] { Length: > 0 } paths)
        { e.Effect = DragDropEffects.None; return; }
        var p = NormalizePoint(_screen.PointToClient(new Point(e.X, e.Y)), _screen.ImageBounds);
        _share!.Push(paths, p.X, p.Y);
    }

    private void MouseEvent(Op op, MouseEventArgs e)
    {
        if (!CanControl || ActiveForm != this) return;
        Rectangle rect = _screen.ImageBounds;
        if (rect.Width < 1 || rect.Height < 1) return;
        if (!rect.Contains(e.Location) && op != Op.Up && !(op == Op.Move && _screen.Capture)) return;
        int value = op == Op.Wheel ? e.Delta : e.Button switch
        {
            MouseButtons.Left => 1, MouseButtons.Right => 2, MouseButtons.Middle => 3, _ => 0
        };
        if (_relative.Enabled)
        {
            if (op != Op.Move)
                _session.Send(new(op switch { Op.Down => Op.RelativeDown, Op.Up => Op.RelativeUp, _ => Op.RelativeWheel }, C: value));
            return;
        }
        if (CanDrop)
        {
            if (op == Op.Down && value == 1) _leftStart = e.Location;
            if (_leftStart != null && op == Op.Move && !rect.Contains(e.Location)) return;
            if (op == Op.Up && value == 1 && _leftStart is Point start)
            {
                _leftStart = null;
                var distance = SystemInformation.DragSize;
                if (!_screen.ClientRectangle.Contains(e.Location) &&
                    (Math.Abs(e.X - start.X) >= distance.Width || Math.Abs(e.Y - start.Y) >= distance.Height))
                {
                    int id = _share!.PreparePull(_screen.PointToScreen(e.Location));
                    _session.Send(new(Op.PullDrop, C: id));
                    return;
                }
            }
        }
        var p = NormalizePoint(e.Location, rect);
        _session.Send(new(op, p.X, p.Y, value));
    }

    public void FocusRemote()
    {
        _screen.Focus();
        SyncRouting();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_stop.IsCancellationRequested)
        {
            e.Cancel = true;
            _shortcuts.Dispose();
            ReleaseKeys();
            _minimizeToTray();
            return;
        }
        _routing = false;
        _shortcuts.Dispose();
        _relative.Dispose();
        _stop.Cancel();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _shortcuts.Dispose(); _quick.Dispose(); _relative.Dispose(); _timer.Dispose(); _detail.Dispose(); }
        base.Dispose(disposing);
    }
}

internal sealed class DesktopView : Control
{
    // Keep mouse hit testing, letterbox bars and control focus on the parent.
    // DXGI owns the child surface, which must not be repainted through GDI.
    private sealed class Surface : Control
    {
        public Surface()
        {
            SetStyle(ControlStyles.Selectable, false);
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint, true);
            TabStop = false;
            Visible = false;
        }
        protected override void OnPaint(PaintEventArgs e) { }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84) { m.Result = -1; return; } // HTTRANSPARENT
            base.WndProc(ref m);
        }
    }

    private readonly Surface _surface = new();
    private Size _sourceSize;
    private nint _surfaceHandle;
    public nint SurfaceHandle => Volatile.Read(ref _surfaceHandle);
    private SKBitmap? _pixels;
    private Bitmap? _image;
    public bool Ready => !_sourceSize.IsEmpty;

    public DesktopView()
    {
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Controls.Add(_surface);
        _surface.HandleCreated += (_, _) => Volatile.Write(ref _surfaceHandle, _surface.Handle);
        _surface.HandleDestroyed += (_, _) => Volatile.Write(ref _surfaceHandle, 0);
        Resize += (_, _) => { if (Ready) _surface.Bounds = ImageBounds; };
    }

    public void EnableFileDrop(DragEventHandler over, DragEventHandler drop)
    {
        foreach (Control target in new Control[] { this, _surface })
        {
            target.AllowDrop = true;
            target.DragEnter += over;
            target.DragOver += over;
            target.DragDrop += drop;
        }
    }

    public nint PrepareSurface(Size size)
    {
        _sourceSize = size;
        _surface.Bounds = ImageBounds;
        _surface.Show();
        return _surface.Handle;
    }

    public Rectangle ImageBounds
    {
        get
        {
            if (!Ready) return Rectangle.Empty;
            double scale = Math.Min((double)Width / _sourceSize.Width, (double)Height / _sourceSize.Height);
            int w = (int)Math.Round(_sourceSize.Width * scale), h = (int)Math.Round(_sourceSize.Height * scale);
            return new((Width - w) / 2, (Height - h) / 2, w, h);
        }
    }

    public void Present(SKBitmap image)
    {
        if (_image == null)
        {
            _surface.Hide();
            _sourceSize = new Size(image.Width, image.Height);
            _pixels = Frames.Allocate(image.Width, image.Height);
            _image = new Bitmap(image.Width, image.Height, _pixels.RowBytes, PixelFormat.Format32bppRgb, _pixels.GetPixels());
        }
        image.GetPixelSpan().CopyTo(_pixels!.GetPixelSpan());
        Invalidate();
        Update();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_image == null) { g.Clear(Ready ? Color.Black : Theme.Ink); return; }
        var rect = ImageBounds;
        using (var bars = new Region(ClientRectangle))
        {
            bars.Exclude(rect);
            g.FillRegion(Brushes.Black, bars);
        }
        if (_image.Size == rect.Size) g.DrawImageUnscaled(_image, rect.Location);
        else
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_image, rect, 0, 0, _image.Width, _image.Height, GraphicsUnit.Pixel);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _image?.Dispose(); _pixels?.Dispose(); }
        base.Dispose(disposing);
    }
}
