using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using SkiaSharp;

namespace LocalFurtherCtrl;

// One independently coded horizontal span per changed band. Deltas are ordered
// and reliable. Backpressure is applied BEFORE capture, never by dropping a delta.
internal static class Frames
{
    internal const int Band = 128, Header = 24, MaxBytes = 64 * 1024 * 1024;
    internal static readonly ParallelOptions Workers = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 8) };
    public static SKBitmap Allocate(int w, int h) => new(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);

    public static void CheckSize(int w, int h)
    {
        if (w is < 1 or > 8192 || h is < 1 or > 8192 || (long)w * h > 16777216)
            throw new InvalidDataException("暂不支持此桌面尺寸。");
    }
}

internal sealed class FrameEncoder(Preset preset) : IDisposable
{
    private SKBitmap? _previous;
    private readonly MemoryStream _packet = new(256 * 1024);
    private readonly int _quality = preset switch { Preset.Fast => 68, Preset.Balanced => 81, _ => 92 };
    private record struct Strip(int Left, int Width, SKData Jpeg);

    private static unsafe bool Changed(nint current, nint previous, int stride, int x, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            int offset = y * stride + x * 4;
            if (!new ReadOnlySpan<byte>((void*)(current + offset), w * 4)
                .SequenceEqual(new ReadOnlySpan<byte>((void*)(previous + offset), w * 4))) return true;
        }
        return false;
    }

    public ReadOnlyMemory<byte> Encode(SKBitmap image, long start, bool dxgi)
    {
        var strips = new Strip[(image.Height + Frames.Band - 1) / Frames.Band];
        int width = image.Width, height = image.Height, stride = image.RowBytes;
        var pixels = image.GetPixels();
        var last = _previous?.GetPixels() ?? 0;
        try
        {
            Parallel.For(0, strips.Length, Frames.Workers, i =>
            {
                int y = i * Frames.Band, h = Math.Min(Frames.Band, height - y);
                int left = 0, right = width;
                nint source = pixels + y * stride, prior = last + y * stride;
                if (last != 0)
                {
                    // Scan inward in MCU-aligned tiles, comparing exact pixels.
                    const int tile = 64;
                    while (left < width && !Changed(source, prior, stride, left, Math.Min(tile, width - left), h))
                        left += tile;
                    if (left >= width) return;
                    int x = (width - 1) / tile * tile;
                    while (x > left && !Changed(source, prior, stride, x, right - x, h))
                    {
                        right = x;
                        x -= tile;
                    }
                }
                var info = new SKImageInfo(right - left, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using var view = new SKPixmap(info, source + left * 4, stride);
                strips[i] = new(left, right - left, view.Encode(SKEncodedImageFormat.Jpeg, _quality)
                    ?? throw new InvalidDataException("画面编码失败。"));
            });
            int count = strips.Count(s => s.Width != 0);
            if (count == 0) return default;
            _previous ??= Frames.Allocate(width, height);
            var current = image.GetPixelSpan();
            var previous = _previous.GetPixelSpan();

            _packet.SetLength(0);
            using var writer = new BinaryWriter(_packet, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(0); // payload length
            writer.Write(width);
            writer.Write(height);
            writer.Write(count);
            writer.Write(dxgi ? 1 : 0);
            writer.Write(0); // host time, microseconds
            for (int i = 0; i < strips.Length; i++)
            {
                var strip = strips[i];
                if (strip.Width == 0) continue;
                // Only the regions actually sent can have changed from the last snapshot.
                int top = i * Frames.Band, bottom = Math.Min(top + Frames.Band, height);
                if (strip.Width == width)
                {
                    int off = top * stride;
                    current.Slice(off, (bottom - top) * stride).CopyTo(previous[off..]);
                }
                else
                {
                    for (int row = top; row < bottom; row++)
                    {
                        int off = row * stride + strip.Left * 4;
                        current.Slice(off, strip.Width * 4).CopyTo(previous[off..]);
                    }
                }
                writer.Write(i);
                writer.Write(strip.Left);
                writer.Write(strip.Width);
                writer.Write((int)strip.Jpeg.Size);
                writer.Write(strip.Jpeg.AsSpan());
            }
            var buffer = _packet.GetBuffer();
            int length = checked((int)_packet.Length);
            BinaryPrimitives.WriteInt32LittleEndian(buffer, length - Frames.Header);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(20), (int)Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            return buffer.AsMemory(0, length);
        }
        finally
        {
            foreach (var strip in strips) strip.Jpeg?.Dispose();
            GC.KeepAlive(image);
        }
    }

    public void Dispose()
    {
        _previous?.Dispose();
        _packet.Dispose();
    }
}

internal sealed record FrameInfo(int Width, int Height, int Bytes, bool Dxgi, double HostMs,
    double ReceiveMs, double DecodeMs, bool H264, bool Direct, double PresentMs);

internal sealed class FrameDecoder(Preset mode, Func<Size, nint> surface) : IDisposable
{
    private readonly byte[] _header = new byte[Frames.Header];
    private SKBitmap? _canvas;
    private GameDecoder? _video;
    private readonly DesktopUpload _upload = new();
    private DesktopUpload.Patch[] _changes = [];
    private bool _useGpu = true;
    private bool _desktop;
    private record struct SpanInfo(int Row, int Left, int Width, int Offset, int Length);
    public SKBitmap Canvas => _canvas!;

    public async Task<FrameInfo?> Read(Stream stream, CancellationToken ct)
    {
        await stream.ReadExactlyAsync(_header, ct);
        int length = BitConverter.ToInt32(_header), width = BitConverter.ToInt32(_header, 4);
        int height = BitConverter.ToInt32(_header, 8), count = BitConverter.ToInt32(_header, 12);
        Frames.CheckSize(width, height);
        int rows = (height + Frames.Band - 1) / Frames.Band;
        int format = BitConverter.ToInt32(_header, 16);
        bool h264 = format == 2 && count == 0;
        if (length is <= 0 or > Frames.MaxBytes ||
            (_canvas != null && (_canvas.Width != width || _canvas.Height != height)) ||
            (h264 ? (!mode.UseVideo() || _desktop || length > GameVideo.Limit || width > 1920 || height > 1920)
                  : (format is not (0 or 1) || count < 1 || count > rows || (!_desktop && count != rows))))
            throw new InvalidDataException("画面数据无效。");

        long reading = Stopwatch.GetTimestamp();
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
            long start = Stopwatch.GetTimestamp();
            double receiveMs = Stopwatch.GetElapsedTime(reading, start).TotalMilliseconds;
            _canvas ??= Frames.Allocate(width, height);
            if (h264)
            {
                _video ??= new GameDecoder(mode.Rate());
                if (!_video.Decode(buffer, length, _canvas)) return null;
            }
            else
            {
                _video?.Dispose();
                _video = null;
                DecodeDesktop(buffer, length, width, height, count);
            }
            long drawing = Stopwatch.GetTimestamp();
            nint window = _useGpu ? surface(new Size(width, height)) : 0;
            if (_video != null)
            {
                var result = _video.Present(window, _canvas);
                if (result < 0) return null;
                _useGpu = result == 0;
            }
            else if (_useGpu)
                _useGpu = _upload.Present(window, _canvas, _changes);
            return new FrameInfo(width, height, length + Frames.Header, format != 0,
                BitConverter.ToInt32(_header, 20) / 1000d, receiveMs, Stopwatch.GetElapsedTime(start, drawing).TotalMilliseconds,
                h264, _useGpu, Stopwatch.GetElapsedTime(drawing).TotalMilliseconds);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void DecodeDesktop(byte[] buffer, int length, int width, int height, int count)
    {
        int rows = (height + Frames.Band - 1) / Frames.Band;
        if (_changes.Length != count) _changes = new DesktopUpload.Patch[count];
        var strips = new SpanInfo[count];
        int prev = -1, offset = 0;
        for (int i = 0; i < count; i++)
        {
            if (length - offset < 16) throw new InvalidDataException();
            int row = BitConverter.ToInt32(buffer, offset), left = BitConverter.ToInt32(buffer, offset + 4);
            int w = BitConverter.ToInt32(buffer, offset + 8), bytes = BitConverter.ToInt32(buffer, offset + 12);
            offset += 16;
            if (row <= prev || row >= rows || left < 0 || w < 1 || w > width || left > width - w ||
                (!_desktop && w != width) || bytes < 1 || bytes > length - offset) throw new InvalidDataException();
            strips[i] = new(row, left, w, offset, bytes);
            var top = row * Frames.Band;
            _changes[i] = new(left, top, w, Math.Min(height - top, Frames.Band));
            offset += bytes;
            prev = row;
        }
        if (offset != length) throw new InvalidDataException();
        _desktop = true;
        var dest = Canvas.GetPixels();
        int stride = Canvas.RowBytes;
        Parallel.ForEach(strips, Frames.Workers, s =>
        {
            using var data = SKData.CreateCopy(buffer.AsSpan(s.Offset, s.Length));
            using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("无法读取画面。");
            int y = s.Row * Frames.Band, h = Math.Min(height - y, Frames.Band);
            var info = new SKImageInfo(s.Width, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
            if (codec.Info.Width != s.Width || codec.Info.Height != h ||
                codec.GetPixels(info, dest + stride * y + 4 * s.Left, stride, SKCodecOptions.Default) != SKCodecResult.Success)
                throw new InvalidDataException("画面解码失败。");
        });
    }

    public void Dispose() { _upload.Dispose(); _video?.Dispose(); _canvas?.Dispose(); }
}
