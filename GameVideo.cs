using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace LocalFurtherCtrl;

internal static class GameVideo
{
    public const int Limit = 4 * 1024 * 1024;
    public const int Capabilities = 1; // desktop H.264 and paired frame timings
    public static bool IsGame(this Preset mode) => mode is Preset.Game60 or Preset.Game120;
    public static bool UseVideo(this Preset mode) => mode != Preset.Detail;
    public static int Rate(this Preset mode) => mode == Preset.Game120 ? 120 : 60;
    public static int Bitrate(this Preset mode) => mode switch
    {
        Preset.Fast => 6_000_000, Preset.Balanced => 12_000_000,
        Preset.Game60 => 20_000_000, _ => 32_000_000
    };

    [DllImport("LfcVideo")] public static extern int OpenVideoEncoder(int width, int height, int fps, int bitrate, out nint instance);
    [DllImport("LfcVideo")] public static extern unsafe int EncodeDesktop(nint instance, byte* data, int capacity, out int length);
    [DllImport("LfcVideo")] public static extern void CloseEncoder(nint instance);
    [DllImport("LfcVideo")] public static extern int StartDecoder(int width, int height, int fps, out nint instance);
    [DllImport("LfcVideo")] public static extern int DecodeVideo(nint instance, byte[] data, int length);
    [DllImport("LfcVideo")] public static extern int PresentVideo(nint instance, nint window, nint pixels, int stride);
    [DllImport("LfcVideo")] public static extern void CloseDecoder(nint instance);

    public static bool Missing(Exception e) => e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;
}

// A session may switch once from H.264 to a complete JPEG desktop frame.
// The dimensions stay fixed and the next JPEG is always a full refresh.
internal sealed class VideoSender : IDisposable
{
    private const int AccessLost = unchecked((int)0x887A0026); // DXGI_ERROR_ACCESS_LOST
    private readonly Preset _mode;
    private readonly Func<Preset, IFrameSource>? _create;
    private bool _allowVideo, _retriedVideo;
    private FrameEncoder? _jpeg;
    private IFrameSource? _source;
    private nint _encoder;
    private byte[]? _packet;

    public int Rate => _encoder == 0 ? 60 : _mode.Rate();

    public VideoSender(Preset mode, Func<Preset, IFrameSource>? create, bool desktopVideo)
    {
        _mode = mode;
        _create = create;
        _allowVideo = create == null && mode.UseVideo() && (mode.IsGame() || desktopVideo);
    }

    private void OpenVideo()
    {
        var target = DesktopSource.Target(_mode, DesktopSource.Primary);
        try
        {
            int hr = GameVideo.OpenVideoEncoder(target.Width, target.Height, _mode.Rate(), _mode.Bitrate(), out _encoder);
            if (hr < 0) { Trace.TraceWarning("StartEncoder: {0:X8}", hr); return; }
            _packet = new byte[Frames.Header + GameVideo.Limit];
            BitConverter.TryWriteBytes(_packet.AsSpan(4), target.Width);
            BitConverter.TryWriteBytes(_packet.AsSpan(8), target.Height);
            // Zero strips and format 2 identify one complete H.264 access unit.
            BitConverter.TryWriteBytes(_packet.AsSpan(16), 2);
        }
        catch (Exception e) when (GameVideo.Missing(e)) { Trace.TraceWarning("{0}", e.Message); }
    }

    // False means the capture needs to be reopened. An empty successful
    // packet just means the desktop has not changed.
    public unsafe bool TryNext(long start, bool forceDesktop, out ReadOnlyMemory<byte> packet)
    {
        packet = default;
        if (!DesktopSource.Active) { _retriedVideo = false; return false; }
        if (forceDesktop) _allowVideo = false;
        if (_allowVideo && _encoder == 0 && _source == null) OpenVideo();
        if (_encoder != 0)
        {
            if (!forceDesktop)
            {
                fixed (byte* buffer = _packet!)
                {
                    int hr = GameVideo.EncodeDesktop(_encoder, buffer + Frames.Header, GameVideo.Limit, out int length);
                    if (hr >= 0)
                    {
                        if (length == 0) return true;
                        _retriedVideo = false;
                        BitConverter.TryWriteBytes(_packet, length);
                        BitConverter.TryWriteBytes(_packet.AsSpan(20), (int)Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                        packet = _packet.AsMemory(0, Frames.Header + length);
                        return true;
                    }
                    Trace.TraceWarning("EncodeDesktop: {0:X8}", hr);
                    // A desktop switch can invalidate DXGI between the check
                    // above and AcquireNextFrame. Reopen once before falling back.
                    if (hr == AccessLost && !_retriedVideo) { _retriedVideo = true; return false; }
                }
            }
            CloseVideo();
            if (!DesktopSource.Active) return false;
        }
        _source ??= _create?.Invoke(_mode) ?? new DesktopSource(_mode);
        SKBitmap? image;
        try { image = _source.Next(); }
        catch (Win32Exception) { return false; } // CopyFromScreen during desktop transition
        catch (InvalidOperationException) when (!DesktopSource.Active) { return false; }
        if (image == null) return true;
        _jpeg ??= new FrameEncoder(_mode.IsGame() ? Preset.Balanced : _mode);
        packet = _jpeg.Encode(image, start, _source.UsingDxgi);
        // The receiver cannot switch back to H.264 after accepting JPEG.
        _allowVideo = false;
        return true;
    }

    private void CloseVideo()
    {
        if (_encoder != 0) GameVideo.CloseEncoder(_encoder);
        _encoder = 0;
        _packet = null;
    }

    public void Suspend()
    {
        CloseVideo();
        _source?.Dispose();
        _source = null;
        _jpeg?.Dispose(); // the next JPEG must be a complete refresh
        _jpeg = null;
    }

    public void Dispose() => Suspend();
}

internal sealed class GameDecoder(int fps) : IDisposable
{
    private nint _decoder;
    private bool _failed;
    public bool Decode(byte[] data, int length, SKBitmap canvas)
    {
        if (_failed) return false;
        try
        {
            int hr = _decoder == 0 ? GameVideo.StartDecoder(canvas.Width, canvas.Height, fps, out _decoder) : 0;
            if (hr >= 0) hr = GameVideo.DecodeVideo(_decoder, data, length);
            if (hr >= 0) return true;
            Trace.TraceWarning("Game decoder: {0:X8}", hr);
        }
        catch (Exception e) when (GameVideo.Missing(e)) { Trace.TraceWarning("{0}", e.Message); }
        _failed = true;
        Dispose();
        return false;
    }

    public int Present(nint window, SKBitmap bitmap)
    {
        int hr = GameVideo.PresentVideo(_decoder, window, bitmap.GetPixels(), bitmap.RowBytes);
        if (hr < 0) { _failed = true; Dispose(); }
        return hr;
    }

    public void Dispose()
    {
        if (_decoder != 0) GameVideo.CloseDecoder(_decoder);
        _decoder = 0;
    }
}
