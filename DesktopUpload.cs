using System.Runtime.InteropServices;
using SkiaSharp;

namespace LocalFurtherCtrl;

// The JPEG decoder owns a persistent CPU canvas. Only the changed parts of it
// need to be uploaded after the first frame.
internal sealed class DesktopUpload : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Patch(int Left, int Top, int Width, int Height);

    [DllImport("LfcVideo")] private static extern nint OpenUpload(int width, int height);
    [DllImport("LfcVideo")] private static extern unsafe bool UploadFrame(nint upload, nint window,
        nint pixels, int stride, Patch* patches, int count);
    [DllImport("LfcVideo")] private static extern void CloseUpload(nint upload);
    private nint _instance;

    public unsafe bool Present(nint window, SKBitmap canvas, Patch[] changes)
    {
        if (window == 0) return false;
        try
        {
            int area = 0;
            foreach (var patch in changes) area += patch.Width * patch.Height;
            int count = _instance == 0 || area >= canvas.Width * canvas.Height / 2 ? 0 : changes.Length;
            if (_instance == 0) _instance = OpenUpload(canvas.Width, canvas.Height);
            fixed (Patch* patches = changes)
                return _instance != 0 && UploadFrame(_instance, window, canvas.GetPixels(), canvas.RowBytes, patches, count);
        }
        catch (Exception e) when (GameVideo.Missing(e)) { return false; }
    }

    public void Dispose()
    {
        if (_instance != 0) CloseUpload(_instance);
        _instance = 0;
    }
}
