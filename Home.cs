using System.ComponentModel;
using System.Diagnostics;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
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


internal sealed partial class Home : Form
{
    private readonly bool _admin = IsAdministrator();
    private X509Certificate2? _identity;
    private Discovery? _discovery;
    private CancellationTokenSource? _running, _listener;
    private Task _waiting = Task.CompletedTask;
    private bool _closing, _updating, _host, _allow = true, _listening;
    private string _other = "";

    private static bool IsAdministrator()
    {
        using var user = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public Home()
    {
        BuildHome();
        _refresh.Click += (_, _) => RefreshNetworks();
        _net.SelectedIndexChanged += (_, _) => { if (!_updating) SelectNetwork(); };
        _restart.Click += (_, _) => RestartAsAdministrator();
        _sound.CheckedChanged += (_, _) => Arm();
        _devices.Connect += peer => StartSession(peer, null);
        _access.Click += (_, _) =>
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
        };
        Shown += (_, _) => RefreshNetworks();
        UpdateControls();
    }

    private void RefreshNetworks()
    {
        if (_running != null) return;
        try
        {
            _identity ??= Link.NewCertificate();
            var previous = _net.SelectedItem as Lan;
            var networks = Lan.Available();
            _updating = true;
            _net.Items.Clear();
            _net.Items.AddRange(networks);
            if (networks.Length != 0)
                _net.SelectedIndex = Math.Max(0, Array.FindIndex(networks, lan => lan.Address.Equals(previous?.Address)));
            if (_discovery != null && previous == (_net.SelectedItem as Lan))
            {
                _discovery.Announce(true);
                Status("已刷新，设备状态会自动更新。");
                if (!_listening && _allow) Arm();
            }
            else SelectNetwork();
        }
        catch (Exception ex) { Status("无法初始化网络。" + ex.Message, true); }
        finally { _updating = false; }
    }

    private void SelectNetwork()
    {
        if (_running != null || _closing) return;
        _listener?.Cancel();
        _listening = false;
        _discovery?.Dispose();
        _discovery = null;
        ShowPeers();
        UpdateControls();
        if (_net.SelectedItem is not Lan lan || _identity == null)
        {
            Status("未找到可用的局域网 IPv4 网卡，接入网络后请刷新。", true);
            return;
        }
        try
        {
            _discovery = new Discovery(lan, Link.Identity(_identity), DeviceState.Paused);
            _discovery.Changed += ShowPeers;
            _discovery.Failed += message => Status(message, true);
            _discovery.Start();
            Status("已开启自动发现，另一台电脑也需要运行新版程序。");
            Arm();
        }
        catch (SocketException ex)
        {
            Status(ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? "设备发现端口已占用，请关闭本机重复运行的程序并刷新。"
                : "无法开启局域网发现，请检查网卡后刷新。", true);
        }
    }

    private void ShowPeers()
    {
        var peers = _discovery?.Peers ?? [];
        _devices.SetPeers(peers);
        _count.Text = $"{peers.Length} 台设备";
    }

    // Serialize listener replacement so a quick adapter/setting switch cannot
    // bind the next listener before the previous one has released its socket.
    private void Arm()
    {
        _listener?.Cancel();
        _listening = false;
        UpdateControls();
        if (_discovery == null || _closing) return;
        if (_running != null || !_allow)
        {
            _discovery.SetState(_running != null ? DeviceState.Busy : DeviceState.Paused);
            return;
        }
        if (_net.SelectedItem is not Lan lan || _identity == null) return;
        var stop = _listener = new CancellationTokenSource();
        _waiting = WaitForPeer(_waiting, lan, _identity, _discovery, stop);
    }

    private async Task WaitForPeer(Task previous, Lan lan, X509Certificate2 identity,
        Discovery discovery, CancellationTokenSource stop)
    {
        Link? incoming = null;
        try
        {
            await previous;
            stop.Token.ThrowIfCancellationRequested();
            incoming = await Link.Listen(lan, identity, discovery.Lookup, stop.Token, _sound.Checked, ready: _ =>
            {
                _listening = true;
                discovery.SetState(DeviceState.Ready);
                UpdateControls();
            });
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _allow = false;
            _listening = false;
            discovery.SetState(DeviceState.Paused);
            UpdateControls();
            Status(ex is SocketException ? "无法监听连接，请检查地址和端口 47182 是否已被占用。" : ex.Message, true);
        }
        finally
        {
            if (_listener == stop) _listener = null;
            stop.Dispose();
        }
        if (incoming == null) return;
        if (stop.IsCancellationRequested || _closing || _running != null || discovery != _discovery || !_allow)
        { incoming.Dispose(); return; }
        StartSession(null, incoming);
    }

    private async void StartSession(DevicePeer? device, Link? incoming)
    {
        if (_running != null || _closing || _identity == null || _net.SelectedItem is not Lan lan || _discovery == null)
        { incoming?.Dispose(); return; }
        if (device != null && (device.State != DeviceState.Ready || _discovery.Lookup(device.Address) != device.Fingerprint))
        { Status("设备当前不可连接，请等待状态更新。"); return; }

        using var cancel = _running = new CancellationTokenSource();
        _host = incoming != null;
        _other = device?.Name ?? _discovery.Peers.FirstOrDefault(d => d.Address.Equals(incoming!.Peer))?.Name
            ?? incoming!.Peer.ToString();
        var options = (_clipboard.Checked ? ShareOptions.Clipboard : ShareOptions.None)
            | (_files.Checked ? ShareOptions.Files : ShareOptions.None);
        Arm();
        try
        {
            if (incoming != null)
            {
                using var link = incoming;
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                var caption = $"{_other}（{link.Peer}）正在控制本机。";
                Text = caption + "  ·  LocalFurtherCtrl";
                await using var share = await SessionShare.Open(link, true, options, s => Status(s), cancel.Token);
                await using var sound = link.Audio == null ? null : new RemoteSound(link.Audio, true, s => Status(s), cancel.Token);
                var inputState = new Progress<bool>(blocked =>
                {
                    if (_running != cancel) return;
                    if (blocked) Status("Windows 未接收远程键鼠输入，请检查两边程序的权限等级。", true);
                    else Status(caption);
                });
                await Sessions.Host(link, cancel.Token, inputState: inputState, share: share);
            }
            else
            {
                Status($"正在连接 {_other}（{device!.Address}）…");
                _discovery.Announce(false, device.Address);
                using var link = await Link.Connect(lan, _identity, device, cancel.Token, _sound.Checked);
                cancel.Token.ThrowIfCancellationRequested();
                using var viewer = new Viewer($"{_other}  ·  {link.Peer}", cancel);
                Hide();
                viewer.Show();
                await viewer.Play(link, (Preset)_preset.SelectedIndex, options);
            }
            Status("本次连接已结束。");
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        { Status(_host && !_allow ? "已断开并暂停本机接入。" : "连接已断开。"); }
        catch (EndOfStreamException) { Status("对方已断开连接。"); }
        catch (AuthenticationException) { Status("设备身份已变化，请刷新列表后重新连接。", true); }
        catch (SocketException) { Status("暂时无法连接，请检查对方状态和局域网防火墙。", true); }
        catch (Exception ex) { Status(ex.GetBaseException().Message, true); }
        finally
        {
            _running = null;
            _host = false;
            _other = "";
            Text = WindowTitle;
            if (_closing) BeginInvoke(Close);
            else
            {
                Arm();
                if (!Visible) { Show(); Activate(); }
            }
        }
    }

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


    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        _listener?.Cancel();
        _running?.Cancel();
        if (_running != null || !_waiting.IsCompleted)
        {
            e.Cancel = true;
            if (_running == null) _ = CloseAfterListener();
        }
        base.OnFormClosing(e);
    }

    private async Task CloseAfterListener()
    {
        await _waiting;
        if (!IsDisposed && IsHandleCreated) BeginInvoke(Close);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _listener?.Cancel();
            _discovery?.Dispose();
            _identity?.Dispose();
        }
        base.Dispose(disposing);
    }
}
