namespace LocalFurtherCtrl;

internal sealed class StartupUpdate : Form
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Label _title, _detail;
    private readonly Button _retry;
    private readonly ProgressBar _bar;
    private bool _busy, _installing;
    private string? _required;

    internal StartupUpdate()
    {
        Text = "LocalFurtherCtrl  ·  启动检查";
        Icon = Brand.Icon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96,96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(486,286);
        BackColor = Color.White;
        var top = Theme.Place(this,new Panel { BackColor = Theme.Ink },0,0,486,72);
        Theme.Place(top,new PictureBox { Image = Brand.Image, SizeMode = PictureBoxSizeMode.Zoom },20,12,46,46);
        Theme.TextAt(top,"LocalFurtherCtrl",76,14,243,42,15,true,Color.White);
        Theme.TextAt(top,$"Windows   {ShareUpdate.Current}",333,15,140,42,10,false,Color.FromArgb(128,230,208));
        _title = Theme.TextAt(this,"正在检查新版本",26,87,436,35,13,true);
        _detail = Theme.TextAt(this,"",26,124,434,50,10,false,Theme.Muted);
        _bar = Theme.Place(this,new ProgressBar(),26,185,434,8);
        _retry = Theme.Action(this,"重试",345,221,115,40,Theme.Accent);
        _retry.Click += (_,_) => Check();
        var exit = Theme.Action(this,"退出",26,221,94,40,Theme.Muted);
        exit.Click += (_,_) => Close();
        Shown += (_,_) => Check();
        FormClosing += (_,e) => { if (_installing) e.Cancel = true; else _stop.Cancel(); };
        FormClosed += (_,_) => _stop.Dispose();
    }

    private void Status(string title, int percent)
    {
        _title.Text = title + (percent < 0 ? "" : $"   {percent}%");
        _bar.Style = percent < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        _bar.Value = Math.Max(0,percent);
    }

    private async void Check()
    {
        if (_busy) return;
        _busy = true;
        _retry.Visible = false;
        _detail.Text = "正在连接 share.fennecmomo.top";
        Status("正在检查新版本",-1);
        var ct = _stop.Token;
        var progress = new Progress<(string Text,int Percent)>(p =>
        {
            if (_busy && !_installing && !ct.IsCancellationRequested) Status(p.Text,p.Percent);
        });
        using var service = new ShareUpdate(this,(text,n) =>
            ((IProgress<(string,int)>)progress).Report((text,n)));
        try
        {
            var m = await Task.Run(() => service.Required(ct),ct);
            ct.ThrowIfCancellationRequested();
            if (m == null) { DialogResult = DialogResult.OK; return; }
            _required = m.Version;
            _detail.Text = $"发现 {m.Version} 版，安装后将自动重启。更新完成前无法进入远控。";
            string exe = Environment.ProcessPath ?? throw new IOException("找不到当前程序。");
            if (Path.GetFileName(exe).Equals("dotnet.exe",StringComparison.OrdinalIgnoreCase))
                throw new IOException("请使用 Windows 单文件便携版更新。");
            Status("正在核对本地版本",-1);
            var package = await Task.Run(() => service.Prepare(m,exe,ct),ct);
            ct.ThrowIfCancellationRequested();
            _installing = true;
            Status("正在验证签名并安装",-1);
            try { await Task.Run(() => WindowsUpdate.Install(exe,package,m)); }
            finally { _installing = false; }
            DialogResult = DialogResult.Cancel;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Status("",0);
            _title.Text = _required == null ? "检查未完成" : $"需要安装 {_required} 版";
            _detail.Text = ex switch
            {
                UnauthorizedAccessException => "无法写入程序目录。请将便携版放在可写目录后重试。",
                HttpRequestException or OperationCanceledException => "暂时连不上更新站。请检查网络后重试。",
                InvalidDataException => ex.Message,
                _ => "请检查网络、磁盘空间和程序目录，关闭其他实例后重试。"
            };
            _retry.Visible = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { _busy = false; }
    }
}
