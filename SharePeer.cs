using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Threading.Channels;

namespace LocalFurtherCtrl;

// WebView2 is an optional WebRTC engine. It only runs the bundled script,
// never browses Share, and never receives a path, credentials or a file handle.
internal sealed class SharePeer : IDisposable
{
    private const string Page = "https://localfurtherctrl.invalid/";
    private readonly Control _owner;
    private readonly Channel<string> _messages = Channel.CreateBounded<string>(128);
    private WebView2? _view;
    private volatile bool _closed;

    internal SharePeer(Control owner)
    {
        _owner = owner;
        _owner.BeginInvoke((Action)Open);
    }

    private async void Open()
    {
        if (_closed || _owner.IsDisposed) return;
        try
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LocalFurtherCtrl", "update-webview");
            var view = _view = new WebView2 { Visible = false,
                CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = profile } };
            _owner.Controls.Add(view);
            await view.EnsureCoreWebView2Async();
            if (_closed || view.IsDisposed) return;
            var core = view.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.PermissionRequested += (_,e) => e.State = CoreWebView2PermissionState.Deny;
            core.NavigationStarting += (_,e) => e.Cancel = e.Uri != Page;
            core.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_,e) =>
            {
                if (e.Request.Uri == Page)
                    e.Response = core.Environment.CreateWebResourceResponse(
                        new MemoryStream("<!doctype html><meta charset=utf-8>"u8.ToArray()),200,"OK",
                        "Content-Type: text/html\r\nCache-Control: no-store");
                else e.Response = core.Environment.CreateWebResourceResponse(null,403,"Forbidden","");
            };
            core.ProcessFailed += (_,_) => _messages.Writer.TryComplete();
            core.WebMessageReceived += (_,e) =>
            {
                if (_closed) return;
                try
                {
                    if (e.Source != Page || !_messages.Writer.TryWrite(e.TryGetWebMessageAsString()))
                        _messages.Writer.TryComplete();
                }
                catch (Exception) { _messages.Writer.TryComplete(); }
            };
            using var script = new StreamReader(typeof(SharePeer).Assembly.GetManifestResourceStream("share-peer.js")!);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(script.ReadToEnd());
            if (!_closed) core.Navigate(Page);
        }
        catch (Exception) { _messages.Writer.TryComplete(); }
    }

    internal async Task<string> Read(int milliseconds, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(milliseconds);
        return await _messages.Reader.ReadAsync(deadline.Token);
    }

    internal void Send(string value)
    {
        _owner.BeginInvoke((Action)(() =>
        {
            if (_closed) return;
            try { _view!.CoreWebView2.PostWebMessageAsString(value); }
            catch (Exception) { _messages.Writer.TryComplete(); }
        }));
    }

    public void Dispose()
    {
        _closed = true;
        _messages.Writer.TryComplete();
        // A closing owner also disposes its child controls.
        try { _owner.BeginInvoke((Action)(() => _view?.Dispose())); }
        catch (InvalidOperationException) { }
    }
}
