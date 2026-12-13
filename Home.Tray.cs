namespace LocalFurtherCtrl;

internal sealed partial class Home
{
    private readonly NotifyIcon _tray = new() { Icon = Brand.Icon, Text = "LocalFurtherCtrl" };
    private readonly ContextMenuStrip _trayMenu = new();
    private Viewer? _viewer;
    private bool _inTray;

    private void SetupTray()
    {
        var open = _trayMenu.Items.Add("打开主窗口", null, (_, _) => RestoreTray());
        var access = _trayMenu.Items.Add("暂停接入", null, (_, _) => ToggleAccess());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("退出 LocalFurtherCtrl", null, (_, _) => ExitProgram());
        _trayMenu.Opening += (_, _) =>
        {
            open.Text = _viewer == null ? "打开主窗口" : "返回远控画面";
            access.Text = _running == null ? (_allow ? "暂停接入" : "允许接入")
                : _host ? "断开并暂停接入" : _viewer == null ? "取消连接" : "断开连接";
            access.Enabled = _access.Enabled && !_closing;
        };
        _tray.ContextMenuStrip = _trayMenu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreTray(); };
        _tray.BalloonTipClicked += (_, _) => RestoreTray();
        _tray.Visible = true;
    }

    private void ToggleAccess()
    {
        if (_running != null)
        {
            if (_host) _allow = false;
            _running.Cancel();
            return;
        }
        _allow = !_allow;
        Status(_allow ? "允许同网段运行本程序的设备连接本机。" : "已暂停本机接入，仍可连接其他设备。");
        Arm();
    }

    private void UpdateTray()
    {
        string status = _running != null ? (_host ? $"{_other} 正在控制本机" : $"远控 · {_other}")
            : _listening ? "允许局域网接入" : _allow ? "等待网络" : "已暂停接入";
        _tray.Text = $"LocalFurtherCtrl · {status}";
    }

    private void MinimizeToTray()
    {
        _inTray = true;
        (_viewer as Form ?? this).Hide();
        string hint = _running != null ? "当前连接仍在保持。" : _listening ? "仍允许局域网接入。" : "";
        _tray.ShowBalloonTip(2500, "LocalFurtherCtrl 已收起", hint + "单击图标恢复，右键可退出程序。", ToolTipIcon.Info);
    }

    private void RestoreTray()
    {
        if (_closing) return;
        _inTray = false;
        Form window = _viewer as Form ?? this;
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Show();
        window.Activate();
        _viewer?.FocusRemote();
    }

    private void ExitProgram()
    {
        _closing = true;
        Close();
    }
}
