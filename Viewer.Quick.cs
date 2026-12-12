namespace LocalFurtherCtrl;

internal sealed partial class Viewer
{
    private readonly ContextMenuStrip _quick = new();
    private readonly QuickBubble _bubble;
    private readonly RemoteShortcuts _shortcuts;
    private RemoteSound? _audio;
    private bool _routing;

    private void SetupQuickMenu()
    {
        Controls.Add(_bubble);
        _bubble.BringToFront();
        _detail.SetToolTip(_bubble, "快捷操作 · 单击展开，拖动换位置");
        _screen.SizeChanged += (_, _) => _bubble.Fit(_screen.Bounds);
        _screen.LocationChanged += (_, _) => _bubble.Fit(_screen.Bounds);
        _bubble.DpiChangedAfterParent += (_, _) => _bubble.Fit(_screen.Bounds);
        Shown += (_, _) => _bubble.Fit(_screen.Bounds);
        _quick.Font = Theme.Font(10);
        _quick.ShowCheckMargin = true;
        _quick.ShowImageMargin = false;
        _quick.ShowItemToolTips = true;
        _quick.BackColor = Color.White;
        _quick.ForeColor = Theme.Ink;
        _quick.RenderMode = ToolStripRenderMode.System;

        ToolStripMenuItem Item(string label, string hint, Action action)
        {
            var item = new ToolStripMenuItem(label) {
                ShortcutKeyDisplayString = hint, Padding = new Padding(4, 6, 6, 6)
            };
            item.Click += (_, _) => action();
            _quick.Items.Add(item);
            return item;
        }
        var sound = Item("播放被控端声音", "", () =>
        {
            if (_audio?.Available != true) return;
            _audio.SetEnabled(!_audio.Enabled);
            Notice(_audio.Enabled ? "已开启被控端声音。" : "已静音，被控电脑仍可正常播放。");
            RefreshBubble();
        });
        var route = Item("完全控制 · 快捷键交给远端", "", () =>
        {
            ReleaseKeys();
            _routing = !_routing;
            Notice(_routing ? "完全控制已开启，Shift 等组合键由远端接收。Ctrl+Alt+Delete 仍由本机处理。" : "已退出完全控制。");
            SyncRouting();
        });
        route.ToolTipText = "将 Shift、Ctrl、Alt、Win 交给远端输入法和应用。仅在远控画面获得焦点时生效。";
        _quick.Items.Add(new ToolStripSeparator());
        var manager = Item("打开远端任务管理器", "Ctrl+Shift+Esc", () =>
            SendChord((Keys.ControlKey, 0x1d), (Keys.ShiftKey, 0x2a), (Keys.Escape, 1)));
        var desktop = Item("显示远端桌面", "Win+D", () => SendChord((Keys.LWin, 0x15b), (Keys.D, 0x20)));
        var switcher = Item("切换远端窗口", "Alt+Tab", () => SendChord((Keys.Menu, 0x38), (Keys.Tab, 0xf)));
        _quick.Items.Add(new ToolStripLabel("Ctrl+Alt+Delete 由本机 Windows 处理")
        {
            Font = Theme.Font(9), ForeColor = Theme.Muted, Padding = new Padding(5, 3, 5, 6)
        });
        _quick.Items.Add(new ToolStripSeparator());
        var full = Item("进入全屏", "F11", ToggleFullScreen);
        var watch = Item("切换为只看", "F12", ToggleInput);
        var relative = Item("锁定鼠标", "F10", ToggleRelative);
        _quick.Items.Add(new ToolStripSeparator());
        Item("断开连接", "", Close).ForeColor = Theme.Stop;

        _quick.Opening += (_, _) =>
        {
            _shortcuts.Dispose();
            ReleaseKeys();
            sound.Enabled = _audio?.Available == true;
            sound.Checked = _audio?.Enabled == true;
            sound.Text = sound.Enabled ? "播放被控端声音" : "本次连接未启用声音";
            route.Enabled = manager.Enabled = desktop.Enabled = switcher.Enabled = _interactive && _screen.Ready;
            route.Checked = route.Enabled && _routing;
            watch.Text = _interactive ? "切换为只看" : "恢复控制";
            full.Text = _full ? "退出全屏" : "进入全屏";
            relative.Visible = _game;
            relative.Enabled = _interactive && _screen.Ready;
            _bubble.Invalidate();
        };
        _quick.Closed += (_, _) =>
        {
            if (!IsHandleCreated || IsDisposed || _stop.IsCancellationRequested) return;
            BeginInvoke(() =>
            {
                if (IsDisposed || _stop.IsCancellationRequested || ActiveForm != this) return;
                _screen.Focus();
                SyncRouting();
            });
        };
    }

    private void SendChord(params (Keys Key, int Scan)[] keys)
    {
        if (!_interactive || !_screen.Ready) return;
        _session.Send(new(Op.Release));
        foreach (var k in keys) _session.Send(new(Op.KeyDown, (int)k.Key, k.Scan));
        foreach (var k in keys.Reverse()) _session.Send(new(Op.KeyUp, (int)k.Key, k.Scan));
    }

    private void SyncRouting()
    {
        if (!_routing || !_interactive || !_screen.Ready || !_screen.Focused || ActiveForm != this ||
            _bubble.MenuOpen || _stop.IsCancellationRequested)
            _shortcuts.Dispose();
        else if (!_shortcuts.Begin(Handle, _screen.Handle))
        {
            _routing = false;
            Notice("无法启用系统组合键转发，可使用气泡中的远端快捷操作。");
        }
        _screen.ImeMode = _routing && _interactive ? ImeMode.Disable : ImeMode.Inherit;
        RefreshBubble();
    }

    private void RefreshBubble()
    {
        bool muted = _audio?.Enabled != true;
        bool routing = _routing && _interactive && _screen.Focused && ActiveForm == this;
        if (_bubble.Muted == muted && _bubble.Routing == routing) return;
        _bubble.Muted = muted;
        _bubble.Routing = routing;
        _bubble.Invalidate();
    }
}
