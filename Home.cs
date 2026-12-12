using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;

namespace LocalFurtherCtrl;

internal static class Theme
{
    public static readonly Color Ink = Color.FromArgb(18, 40, 53);
    public static readonly Color Muted = Color.FromArgb(76, 96, 111);
    public static readonly Color Accent = Color.FromArgb(0, 114, 98);
    public static readonly Color Stop = Color.FromArgb(177, 57, 41);
    public static Font Font(float pt, bool bold = false, string family = "Microsoft YaHei UI") =>
        new(family, pt, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);

    public static T Place<T>(Control parent, T child, int x, int y, int w, int h) where T : Control
    {
        child.SetBounds(x, y, w, h);
        parent.Controls.Add(child);
        return child;
    }

    public static Label TextAt(Control parent, string text, int x, int y, int w, int h,
        float pt = 10, bool bold = false, Color? color = null) =>
        Place(parent, new Label { Text = text, Font = Font(pt, bold), AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft, ForeColor = color ?? Ink, UseMnemonic = false }, x, y, w, h);

    public static Button Action(Control parent, string text, int x, int y, int w, int h, Color color)
    {
        var button = new Button { Text = text, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            Font = Font(10.5f, true), ForeColor = Color.White, BackColor = color, UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 0;
        return Place(parent, button, x, y, w, h);
    }
}

internal sealed class Home : Form
{
    private readonly ComboBox _net, _preset;
    private readonly Button _refresh, _share, _connect, _restart;
    private readonly TextBox _address, _password, _code;
    private readonly Label _status, _hostHint;
    private readonly CheckBox _clipboard, _files, _sound;
    private CancellationTokenSource? _running;
    private bool _closing;
    private readonly bool _admin = IsAdministrator();

    private static bool IsAdministrator()
    {
        using var user = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public Home()
    {
        SuspendLayout();
        Text = "LocalFurtherCtrl  ·  局域网直连";
        Icon = Brand.Icon;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Theme.Font(10);
        ClientSize = new Size(840, 586);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(241, 245, 247);

        var mast = Theme.Place(this, new Panel { BackColor = Theme.Ink }, 0, 0, 840, 80);
        Theme.Place(mast, new PictureBox { Image = Brand.Image, SizeMode = PictureBoxSizeMode.Zoom }, 28, 15, 50, 50);
        Theme.TextAt(mast, "LocalFurtherCtrl", 91, 11, 345, 35, 17, true, Color.White);
        Theme.TextAt(mast, "局域网远程桌面", 92, 45, 250, 23, 10, false, Color.FromArgb(169, 205, 206));
        var badge = Theme.TextAt(mast, "本地直连   /   无中转", 560, 22, 250, 36, 11, true, Color.FromArgb(128, 230, 208));
        badge.TextAlign = ContentAlignment.MiddleRight;

        Theme.TextAt(this, "本机地址", 27, 95, 94, 34, 11, true);
        _net = Choice(this, 124, 98, 572);
        _refresh = Theme.Action(this, "刷新网卡", 710, 94, 102, 35, Theme.Muted);
        _refresh.Click += (_, _) => RefreshNetworks();

        var host = Theme.Place(this, new Panel { BackColor = Color.White }, 28, 146, 384, 338);
        var client = Theme.Place(this, new Panel { BackColor = Color.White }, 428, 146, 384, 338);
        Theme.TextAt(host, "共享这台电脑", 22, 16, 205, 34, 15, true);
        var level = Theme.TextAt(host, _admin ? "管理员权限" : "普通权限", 234, 17, 126, 33, 10, true,
            _admin ? Theme.Stop : Theme.Muted);
        level.TextAlign = ContentAlignment.MiddleRight;
        Theme.TextAt(host, _admin ? "对方也能操作管理员窗口，请仅与可信设备共享。" : "对方可查看主屏并操作普通权限窗口。",
            23, 53, 348, 26, 9.5f, false, Theme.Muted);
        Theme.TextAt(host, "本次连接码", 23, 95, 330, 24, 10, true, Theme.Muted);
        var codeBox = Theme.Place(host, new Panel { BackColor = Color.FromArgb(234, 248, 245) }, 24, 126, 336, 60);
        _code = Theme.Place(codeBox, new TextBox { ReadOnly = true, BorderStyle = BorderStyle.None,
            BackColor = codeBox.BackColor, ForeColor = Theme.Accent, TextAlign = HorizontalAlignment.Center,
            Font = Theme.Font(19, true, "Consolas"), Text = "---- ---- ----", TabStop = false }, 3, 14, 330, 35);
        _hostHint = Theme.TextAt(host, "", 23, 194, 338, 62, 10, false, Theme.Muted);
        _share = Theme.Action(host, "开始共享", 24, 270, 336, 46, Theme.Ink);
        _share.Click += async (_, _) => await Toggle(true);
        _restart = Theme.Action(host, "以管理员身份重启", 186, 270, 174, 46, Theme.Muted);
        _restart.Click += (_, _) => RestartAsAdministrator();
        _restart.Visible = !_admin;

        Theme.TextAt(client, "控制另一台电脑", 22, 16, 330, 34, 15, true);
        Theme.TextAt(client, "输入对方窗口显示的本机地址和连接码。", 23, 53, 345, 26, 10, false, Theme.Muted);
        _address = Input(client, 93, "被控电脑 IPv4 地址");
        _password = Input(client, 140, "12 位连接码");
        _password.CharacterCasing = CharacterCasing.Upper;
        Theme.TextAt(client, "画面模式", 22, 203, 82, 32, 10, true, Theme.Muted);
        _preset = Choice(client, 112, 205, 248);
        _preset.Items.AddRange(["流畅  ·  1280 自动硬编", "均衡  ·  1920 自动硬编", "清晰  ·  原始尺寸 JPEG",
            "游戏 / 3D  ·  60 帧", "游戏 / 3D  ·  120 帧"]);
        _preset.SelectedIndex = 1;
        _connect = Theme.Action(client, "连接并控制", 24, 270, 336, 46, Theme.Accent);
        _connect.Click += async (_, _) => await Toggle(false);

        _clipboard = Theme.Place(this, new CheckBox { Checked = true, Text = "双向同步文字和图片",
            ForeColor = Theme.Ink }, 28, 494, 190, 32);
        _files = Theme.Place(this, new CheckBox { Checked = true, Text = "双向文件拖放",
            ForeColor = Theme.Ink }, 226, 494, 150, 32);
        _sound = Theme.Place(this, new CheckBox { Checked = true, Text = "传递被控端系统声音",
            ForeColor = Theme.Ink }, 382, 494, 190, 32);
        Theme.TextAt(this, "双方均勾选才生效，断开即停止。", 575, 494, 242, 32, 9, false, Theme.Muted);
        _status = Theme.TextAt(this, "", 27, 528, 788, 53, 10, false, Theme.Muted);
        SetBusy(null);
        Shown += (_, _) => RefreshNetworks();
        ResumeLayout(true);
    }

    private static ComboBox Choice(Control parent, int x, int y, int w) =>
        Theme.Place(parent, new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            Font = Theme.Font(11), ForeColor = Theme.Ink, BackColor = Color.White }, x, y, w, 32);

    private static TextBox Input(Control parent, int y, string hint)
    {
        var border = Theme.Place(parent, new Panel { BackColor = Color.FromArgb(218, 227, 231) }, 24, y, 336, 38);
        var box = Theme.Place(border, new Panel { BackColor = Color.White }, 1, 1, 334, 36);
        return Theme.Place(box, new TextBox { PlaceholderText = hint, Font = Theme.Font(11), MaxLength = 32,
            BorderStyle = BorderStyle.None, ForeColor = Theme.Ink }, 10, 6, 314, 26);
    }

    private void RefreshNetworks()
    {
        try
        {
            var previous = (_net.SelectedItem as Lan)?.Address;
            var networks = Lan.Available();
            _net.Items.Clear();
            _net.Items.AddRange(networks);
            if (networks.Length > 0) _net.SelectedIndex = Math.Max(0, Array.FindIndex(networks, n => n.Address.Equals(previous)));
            Status(networks.Length > 0 ? "共享已关闭。两台电脑需连接到同一网段，优先选择有线网卡。" : "未找到局域网 IPv4 地址，请接入网络后刷新。");
        }
        catch (Exception e) { Status(e.Message, true); }
    }

    private void Status(string text, bool error = false)
    {
        _status.Text = text;
        _status.ForeColor = error ? Theme.Stop : Theme.Muted;
    }

    private void SetBusy(bool? host)
    {
        _clipboard.Enabled = _files.Enabled = _sound.Enabled = host == null;
        _net.Enabled = _refresh.Enabled = _address.Enabled = _password.Enabled = _preset.Enabled = host == null;
        bool offerRestart = !_admin && host == null;
        _restart.Visible = offerRestart;
        _share.Width = (offerRestart ? _restart.Left - Math.Max(6, _restart.Height / 5) : _restart.Right) - _share.Left;
        _share.Enabled = host != false;
        _connect.Enabled = host != true;
        _share.Text = host == true ? "停止共享" : "开始共享";
        _share.BackColor = host == true ? Theme.Stop : Theme.Ink;
        _connect.Text = host == false ? "取消连接" : "连接并控制";
        _connect.BackColor = host == false ? Theme.Stop : Theme.Accent;
        if (host == null)
        {
            _code.Text = "---- ---- ----";
            _hostHint.Text = _admin
                ? "开启后，把上方的 IPv4 地址和连接码\r\n告诉对方。断开后自动停止共享。"
                : "一般操作直接开始共享。若要控制管理员窗口，\r\n请先在本机以管理员身份重启本程序。";
        }
    }

    // Only offered from the idle local window. No session, credentials or
    // connection arguments are carried into the new process.
    private void RestartAsAdministrator()
    {
        if (_admin || _running != null) return;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            Status("请从被控电脑右键单击 LocalFurtherCtrl.exe，选择「以管理员身份运行」。", true);
            return;
        }
        try
        {
            using var elevated = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe)!
            });
            if (elevated != null) Close();
            else Status("未能重新启动，仍为普通权限。", true);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            Status("已取消管理员启动，仍可使用普通权限共享。");
        }
        catch (Exception e) { Status($"未能重新启动。{e.Message}", true); }
    }

    private async Task Toggle(bool host)
    {
        if (_running != null) { _running.Cancel(); return; }
        if (_net.SelectedItem is not Lan lan) { Status("请先选择本机网卡。", true); return; }

        using var cancel = _running = new CancellationTokenSource();
        var options = (_clipboard.Checked ? ShareOptions.Clipboard : ShareOptions.None)
            | (_files.Checked ? ShareOptions.Files : ShareOptions.None);
        SetBusy(host);
        try
        {
            if (host)
            {
                var code = Link.GenerateCode();
                _code.Text = $"{code[..4]} {code[4..8]} {code[8..]}";
                _hostHint.Text = $"本机地址   {lan.Address}\r\n连接码仅供本次使用，可选中复制。";
                using var link = await Link.Listen(lan, code, s => Status(s), cancel.Token, sound: _sound.Checked);
                _code.Text = link.Peer.ToString();
                _hostHint.Text = $"{link.Peer} 正在控制本机。\r\n系统声音共享{(link.Audio != null ? "已开启" : "已关闭")}，可随时停止共享。";
                await using var share = await SessionShare.Open(link, true, options, s => Status(s), cancel.Token);
                await using var sound = link.Audio == null ? null : new RemoteSound(link.Audio, true, s => Status(s), cancel.Token);
                var inputState = new Progress<bool>(blocked =>
                {
                    if (_running != cancel) return;
                    if (blocked) Status("Windows 未接收远程键鼠输入，请检查当前窗口与被控端的权限等级。", true);
                    else Status("正在共享主屏和键鼠。关闭此窗口也会断开连接。");
                });
                await Sessions.Host(link, cancel.Token, inputState: inputState, share: share);
            }
            else
            {
                if (!IPAddress.TryParse(_address.Text.Trim(), out var target) || target.AddressFamily != AddressFamily.InterNetwork)
                    throw new ArgumentException("请输入被控电脑的 IPv4 地址，例如 192.168.1.12。");
                Status($"正在连接 {target} …");
                using var link = await Link.Connect(lan, target, Link.CleanCode(_password.Text), cancel.Token, sound: _sound.Checked);
                _password.Clear();
                using var viewer = new Viewer(link.Peer.ToString(), cancel);
                Hide();
                viewer.Show();
                await viewer.Play(link, (Preset)_preset.SelectedIndex, options);
            }
        }
        catch (Exception) when (cancel.IsCancellationRequested) { Status("已断开，共享已关闭。"); }
        catch (EndOfStreamException) { Status("对方已断开，共享已关闭。"); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
        { Status($"端口 {Lan.Port} 已被占用，请检查是否已经开启共享。", true); }
        catch (SocketException) { Status("无法连接，请检查所选网卡、对方共享状态和专用网络防火墙。", true); }
        catch (Exception e) { Status(e.GetBaseException().Message, true); }
        finally
        {
            _running = null;
            SetBusy(null);
            if (_closing) BeginInvoke(Close);
            else if (!Visible) { Show(); Activate(); }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_running != null)
        {
            e.Cancel = true;
            _closing = true;
            _running.Cancel();
        }
        base.OnFormClosing(e);
    }
}
