using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalFurtherCtrl;

// This window belongs to the WinForms STA and exists only during an opted-in
// session. The listener starts without reading pre-connection clipboard data.
internal sealed class SharedClipboard : NativeWindow, IDisposable
{
    internal const int MaxBytes = 64 * 1024 * 1024;
    private const string Stamp = "LocalFurtherCtrl.Clipboard";
    private const string Png = "PNG";
    private const int Update = 0x031D;
    [DllImport("user32")] private static extern bool AddClipboardFormatListener(nint window);
    [DllImport("user32")] private static extern bool RemoveClipboardFormatListener(nint window);
    [DllImport("user32")] private static extern uint GetClipboardSequenceNumber();

    private readonly Func<bool, byte[], Task> _send;
    private readonly Action<string> _status;
    private readonly CancellationToken _ct;
    private readonly string _tag = Guid.NewGuid().ToString("N");
    private int _generation;
    private bool _writing, _disposed;
    private uint _last;

    public SharedClipboard(Func<bool,byte[],Task> send, Action<string> status, CancellationToken ct)
    {
        _send = send;
        _status = status;
        _ct = ct;
        CreateHandle(new CreateParams { Parent = new nint(-3) });
        _last = GetClipboardSequenceNumber();
        if (!AddClipboardFormatListener(Handle))
        {
            DestroyHandle();
            throw new InvalidOperationException("无法监听剪贴板。");
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == Update && !_writing && !_disposed && !_ct.IsCancellationRequested &&
            GetClipboardSequenceNumber() != _last) CopyNew(++_generation);
    }

    // Producers such as screenshot tools may hold the clipboard briefly after
    // publishing a bitmap. Only retry while this is still the newest operation.
    private async void CopyNew(int version)
    {
        try
        {
            for (int attempt = 0; attempt < 5; ++attempt)
            {
                await Task.Delay(attempt == 0 ? 25 : 55, _ct);
                if (_disposed || version != _generation) return;
                try
                {
                    var sequence = GetClipboardSequenceNumber();
                    if (sequence == _last) return;
                    var data = Clipboard.GetDataObject();
                    if (data == null) continue;
                    if (data.GetDataPresent(Stamp, false) || data.GetDataPresent(DataFormats.FileDrop)) return;
                    byte[] bytes;
                    bool image = true;
                    if (data.GetDataPresent(Png, false) && data.GetData(Png, false) is MemoryStream png && png.Length > 0)
                        bytes = png.ToArray();
                    else if (data.GetDataPresent(DataFormats.Bitmap, true) && data.GetData(DataFormats.Bitmap, true) is Image bitmap)
                    {
                        using (bitmap) bytes = await Task.Run(() => Encode(bitmap), _ct);
                    }
                    else if (data.GetData(DataFormats.UnicodeText, true) is string text && text.Length > 0)
                    {
                        bytes = Encoding.UTF8.GetBytes(text);
                        image = false;
                    }
                    else return;
                    if (_disposed || version != _generation || GetClipboardSequenceNumber() != sequence) return;
                    _last = sequence;
                    if (bytes.Length > MaxBytes) { _status("剪贴板内容超过 64 MiB，未同步。"); return; }
                    await _send(image, bytes);
                    return;
                }
                catch (ExternalException) when (attempt < 4) { }
            }
        }
        catch (Exception) when (_ct.IsCancellationRequested || _disposed) { }
        catch (Exception) { _status("本次剪贴板内容未能同步。"); }
    }

    internal static byte[] Encode(Image bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    internal static DataObject Build(bool image, byte[] bytes, string tag, out Bitmap? bitmap)
    {
        bitmap = null;
        var data = new DataObject();
        data.SetData(Stamp, false, new MemoryStream(Encoding.ASCII.GetBytes(tag)));
        if (!image) data.SetData(DataFormats.UnicodeText, true, Encoding.UTF8.GetString(bytes));
        else
        {
            if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}))
                throw new InvalidDataException();
            int w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16));
            int h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20));
            if (w <= 0 || h <= 0 || (long)w * h > 64 * 1024 * 1024) throw new InvalidDataException();
            using var stream = new MemoryStream(bytes);
            using var decoded = Image.FromStream(stream);
            bitmap = new Bitmap(decoded);
            data.SetData(Png, false, new MemoryStream(bytes));
            data.SetData(DataFormats.Bitmap, true, bitmap);
        }
        return data;
    }

    public async void Receive(bool image, byte[] bytes)
    {
        if (_disposed || _ct.IsCancellationRequested) return;
        int version = ++_generation;
        Bitmap? bitmap = null;
        try
        {
            var data = Build(image, bytes, _tag, out bitmap);
            for (int i = 0; i < 5; i++)
            {
                if (_disposed || _ct.IsCancellationRequested || _generation != version) return;
                try
                {
                    _writing = true;
                    Clipboard.SetDataObject(data, true, 0, 0);
                    _last = GetClipboardSequenceNumber();
                    return;
                }
                catch (ExternalException) when (i < 4) { }
                finally { _writing = false; }
                await Task.Delay(60, _ct);
            }
        }
        catch (Exception) when (_ct.IsCancellationRequested || _disposed) { }
        catch (Exception) { _status("剪贴板忙或格式不支持，请再复制一次。"); }
        finally { bitmap?.Dispose(); }
    }

    public void Dispose()
    {
        _disposed = true;
        ++_generation;
        if (Handle != 0) { RemoveClipboardFormatListener(Handle); DestroyHandle(); }
    }
}
