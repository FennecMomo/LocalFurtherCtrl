using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace LocalFurtherCtrl;

internal enum Preset { Fast, Balanced, Detail, Game60, Game120 }

internal interface IFrameSource : IDisposable
{
    bool UsingDxgi { get; }
    SKBitmap? Next();
}

internal sealed class DesktopSource : IFrameSource
{
    [DllImport("LfcCapture")] private static extern nint OpenDesktopCapture(int width, int height);
    [DllImport("LfcCapture")] private static extern int ReadDesktopFrame(nint capture, nint data, int stride, int timeout);
    [DllImport("LfcCapture")] private static extern void CloseDesktopCapture(nint capture);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    private static extern bool GetUserObjectInformation(nint desktop, int index, out int value, int size, out int needed);

    // Query only our own desktop. Never open or switch to the secure desktop.
    public static bool Active => GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()),
        6 /* UOI_IO */, out int active, sizeof(int), out _) && active != 0;

    private nint _capture;
    private readonly SKBitmap _raw;
    private readonly SKBitmap? _scaled;
    private readonly Bitmap _gdi;
    private bool _hasImage;
    public bool UsingDxgi => _capture != 0;
    public static Size Primary => new(GetSystemMetrics(0), GetSystemMetrics(1));

    public static Size Target(Preset preset, Size input)
    {
        int limit = preset switch { Preset.Fast => 1280, Preset.Detail => 8192, _ => 1920 };
        double ratio = Math.Min(1d, (double)limit / Math.Max(input.Width, input.Height));
        int Scale(int size)
        {
            int n = Math.Max(1, (int)Math.Round(size * ratio));
            return preset.UseVideo() ? Math.Max(2, n & ~1) : n;
        }
        return new Size(Scale(input.Width), Scale(input.Height));
    }

    public DesktopSource(Preset preset)
    {
        int width = GetSystemMetrics(0), height = GetSystemMetrics(1);
        Frames.CheckSize(width, height);
        _raw = Frames.Allocate(width, height);
        _gdi = new Bitmap(width, height, _raw.RowBytes, PixelFormat.Format32bppRgb, _raw.GetPixels());
        var target = Target(preset, _gdi.Size);
        if (target != _gdi.Size)
            _scaled = Frames.Allocate(target.Width, target.Height);
        try { _capture = OpenDesktopCapture(width, height); }
        catch (Exception e) when (GameVideo.Missing(e)) { }
    }

    public SKBitmap? Next()
    {
        if (GetSystemMetrics(0) != _raw.Width || GetSystemMetrics(1) != _raw.Height)
            throw new InvalidOperationException("主屏尺寸改变，请重新连接。");
        int result = UsingDxgi ? ReadDesktopFrame(_capture, _raw.GetPixels(), _raw.RowBytes, 12) : -1;
        if (result == 0 && _hasImage) return null;
        if (result < 0 && UsingDxgi)
        {
            CloseDesktopCapture(_capture);
            _capture = 0;
        }
        if (result <= 0)
        {
            using var graphics = Graphics.FromImage(_gdi);
            graphics.CopyFromScreen(0, 0, 0, 0, _gdi.Size, CopyPixelOperation.SourceCopy);
        }
        _hasImage = true;
        if (_scaled == null) return _raw;
        if (!_raw.ScalePixels(_scaled, new SKSamplingOptions(SKFilterMode.Linear)))
            throw new InvalidOperationException("无法缩放桌面。");
        return _scaled;
    }

    public void Dispose()
    {
        if (UsingDxgi) CloseDesktopCapture(_capture);
        _gdi.Dispose();
        _scaled?.Dispose();
        _raw.Dispose();
    }
}
