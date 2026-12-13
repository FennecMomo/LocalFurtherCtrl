using System.Drawing.Drawing2D;

namespace LocalFurtherCtrl;

internal sealed partial class Home
{
    private const string WindowTitle = "LocalFurtherCtrl   ·   局域网远程桌面";
    private static readonly Color Side = Color.FromArgb(18, 39, 53);
    private static readonly Color Slate = Color.FromArgb(34, 59, 73);
    private static readonly Color Quiet = Color.FromArgb(171, 195, 206);
    private static readonly Color Mint = Color.FromArgb(119, 230, 201);
    private static readonly Color Canvas = Color.FromArgb(242, 246, 248);
    private ComboBox _net = null!, _preset = null!;
    private Button _access = null!, _restart = null!, _refresh = null!;
    private Label _address = null!, _accessState = null!, _accessHint = null!, _status = null!, _count = null!;
    private CheckBox _clipboard = null!, _files = null!, _sound = null!;
    private DeviceList _devices = null!;

    private static T Round<T>(T control, int radius) where T : Control
    {
        void ResizeCorners()
        {
            if (control.Width <= 1 || control.Height <= 1) return;
            using var shape = new GraphicsPath();
            int diameter = Math.Min(Math.Min(control.Width, control.Height), radius * 2 * control.DeviceDpi / 96);
            var r = new Rectangle(0, 0, diameter, diameter);
            shape.AddArc(r, 180, 90);
            r.X = control.Width - diameter;
            shape.AddArc(r, 270, 90);
            r.Y = control.Height - diameter;
            shape.AddArc(r, 0, 90);
            r.X = 0;
            shape.AddArc(r, 90, 90);
            shape.CloseFigure();
            control.Region = new Region(shape);
        }
        control.SizeChanged += (_, _) => ResizeCorners();
        ResizeCorners();
        return control;
    }

    private static ComboBox Choice(Control parent, int x, int y, int width) => Theme.Place(parent,
        new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            Font = Theme.Font(10), ForeColor = Theme.Ink, BackColor = Color.White, IntegralHeight = true,
            DropDownWidth = width + 120 }, x, y, width, 30);

    private static CheckBox Option(Control parent, string title, int x, int width) =>
        Theme.Place(parent, new CheckBox { Checked = true, Text = title, Cursor = Cursors.Hand,
            ForeColor = Theme.Ink, Font = Theme.Font(10) }, x, 63, width, 33);

    private void BuildHome()
    {
        SuspendLayout();
        Text = WindowTitle;
        Icon = Brand.Icon;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Font(10);
        ClientSize = new Size(988, 606);
        MinimumSize = new Size(954, 590);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Canvas;
        const AnchorStyles right = AnchorStyles.Top | AnchorStyles.Right;
        const AnchorStyles bottom = AnchorStyles.Left | AnchorStyles.Bottom;
        const AnchorStyles stretch = AnchorStyles.Left | AnchorStyles.Right;

        var rail = Theme.Place(this, new Panel { BackColor = Side }, 0, 0, 264, 606);
        rail.Anchor = AnchorStyles.Top | bottom;
        Theme.Place(rail, new PictureBox { Image = Brand.Image, SizeMode = PictureBoxSizeMode.Zoom }, 20, 24, 46, 46);
        Theme.TextAt(rail, "LocalFurtherCtrl", 72, 22, 187, 30, 14.5f, true, Color.White);
        Theme.TextAt(rail, "局域网直连   /   0.7.0", 73, 51, 176, 22, 9, false, Quiet);
        Theme.Place(rail, new Panel { BackColor = Slate }, 24, 96, 216, 1);
        Theme.TextAt(rail, "本机设备", 25, 115, 212, 25, 9.5f, false, Quiet);
        var machine = Theme.TextAt(rail, Environment.MachineName, 23, 141, 220, 36, 14.5f, true, Color.White);
        machine.AutoEllipsis = true;
        _address = Theme.TextAt(rail, "—", 25, 178, 215, 28, 11, false, Mint);
        Theme.TextAt(rail, "当前网卡", 25, 227, 210, 24, 9.5f, false, Quiet);
        var network = Round(Theme.Place(rail, new Panel { BackColor = Color.White }, 24, 259, 216, 38), 7);
        _net = Choice(network, 8, 6, 202);
        _net.DisplayMember = nameof(Lan.Name);
        _net.DropDownWidth = 342;

        var access = Round(Theme.Place(rail, new Panel { BackColor = Slate }, 16, 325, 232, 164), 13);
        _accessState = Theme.TextAt(access, "", 15, 11, 203, 30, 11, true, Mint);
        _accessHint = Theme.TextAt(access, "", 16, 41, 200, 57, 9.5f, false, Color.FromArgb(212, 227, 231));
        _accessHint.AutoEllipsis = true;
        _access = Round(Theme.Action(access, "暂停接入", 16, 108, 200, 40, Theme.Accent), 8);
        var privilege = Theme.TextAt(rail, _admin ? "管理员权限" : "普通权限", 24, 512, 218, 25, 9.5f,
            false, _admin ? Color.FromArgb(255, 199, 133) : Quiet);
        privilege.Anchor = bottom;
        _restart = Round(Theme.Action(rail, _admin ? "当前为管理员模式" : "以管理员身份重启", 24, 544, 216, 38, Slate), 8);
        _restart.Anchor = bottom;
        _restart.ForeColor = Color.White;

        Theme.TextAt(this, "局域网设备", 293, 19, 210, 41, 18, true);
        Theme.TextAt(this, "双击设备即可连接，同一网段内自动发现。", 296, 60, 420, 24, 9.5f, false, Theme.Muted);
        _count = Theme.TextAt(this, "0 台设备", 713, 32, 112, 38, 10, true, Theme.Accent);
        _count.TextAlign = ContentAlignment.MiddleRight;
        _count.Anchor = right;
        _refresh = Round(Theme.Action(this, "刷新设备", 839, 32, 117, 38, Theme.Accent), 8);
        _refresh.Anchor = right;

        var devices = Round(Theme.Place(this, new Panel { BackColor = Color.White }, 294, 101, 662, 316), 14);
        devices.Anchor = stretch | AnchorStyles.Top | AnchorStyles.Bottom;
        _devices = new DeviceList { Dock = DockStyle.Fill, BackColor = Color.White, AccessibleName = "局域网设备列表" };
        devices.Controls.Add(_devices);

        var settings = Round(Theme.Place(this, new Panel { BackColor = Color.White }, 294, 434, 662, 112), 14);
        settings.Anchor = stretch | AnchorStyles.Bottom;
        Theme.TextAt(settings, "连接设置", 20, 12, 175, 34, 12, true);
        var quality = Theme.TextAt(settings, "画面模式", 317, 13, 75, 34, 9.5f, false, Theme.Muted);
        quality.Anchor = right;
        var preset = Round(Theme.Place(settings, new Panel { BackColor = Canvas }, 393, 12, 249, 37), 7);
        preset.Anchor = right;
        _preset = Choice(preset, 9, 5, 231);
        _preset.BackColor = Canvas;
        _preset.Items.AddRange(["流畅  ·  1280 自动硬编", "均衡  ·  1920 自动硬编", "清晰  ·  原始尺寸 JPEG",
            "游戏 / 3D  ·  60 帧", "游戏 / 3D  ·  120 帧"]);
        _preset.SelectedIndex = 1;
        _clipboard = Option(settings, "同步文字和图片", 22, 175);
        _files = Option(settings, "双向文件拖放", 222, 170);
        _sound = Option(settings, "播放被控端系统声音", 416, 201);
        _status = Theme.TextAt(this, "正在初始化本机网络…", 296, 552, 658, 46, 9.5f, false, Theme.Muted);
        _status.AutoEllipsis = true;
        _status.Anchor = stretch | AnchorStyles.Bottom;
        ResumeLayout(true);
    }

    private void Status(string message, bool error = false)
    {
        _status.Text = message;
        _status.ForeColor = error ? Theme.Stop : Theme.Muted;
    }

    private void UpdateControls()
    {
        UpdateTray();
        bool idle = _running == null;
        _net.Enabled = _refresh.Enabled = _preset.Enabled = _clipboard.Enabled = _files.Enabled = _sound.Enabled = idle;
        _devices.Enabled = idle && _discovery != null;
        _restart.Enabled = idle && !_admin;
        _access.Enabled = !idle || _discovery != null;
        _address.Text = (_net.SelectedItem as Lan)?.Address.ToString() ?? "未连接网络";
        _accessState.ForeColor = !idle ? Color.FromArgb(255, 208, 153) : _listening ? Mint : Quiet;
        _access.BackColor = idle ? Theme.Accent : Theme.Stop;
        if (!idle)
        {
            _accessState.Text = _host ? "●  正在共享本机" : "●  正在连接";
            _accessHint.Text = _host ? $"{_other} 正在控制本机。\r\n点击下方按钮可立即断开。" : _other;
            _access.Text = _host ? "断开并暂停接入" : "取消连接";
            return;
        }
        _accessState.Text = _listening ? "●  允许局域网接入" : _allow ? "○  等待网络" : "○  已暂停接入";
        _accessHint.Text = _listening
            ? _admin ? "同网段设备可直接控制本机，\r\n包括管理员权限窗口。" : "同网段运行本程序的设备\r\n均可直接控制这台电脑。"
            : _allow ? "正在准备设备发现与连接。" : "其他设备不能连接本机。\r\n你仍可以控制对方。";
        _access.Text = _allow ? "暂停接入" : "允许接入";
    }
}
