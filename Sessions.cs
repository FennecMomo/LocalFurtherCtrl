using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;

namespace LocalFurtherCtrl;

internal enum Op
{
    Start = 1, Ping, Pong, Presented, Move, Down, Up, Wheel, KeyDown, KeyUp, Release,
    UseDesktop, Relative, RelativeDown, RelativeUp, RelativeWheel
}

internal readonly record struct MessageData(Op Op, int A = 0, int B = 0, int C = 0)
{
    public ValueTask Write(Stream stream, CancellationToken ct)
    {
        byte[] bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes, (int)Op);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), A);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), B);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), C);
        return stream.WriteAsync(bytes, ct);
    }

    public static async Task<MessageData> Read(Stream stream, CancellationToken ct)
    {
        var bytes = new byte[16];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try { await stream.ReadExactlyAsync(bytes, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("对方没有响应，连接已结束。");
        }
        return new((Op)BitConverter.ToInt32(bytes), BitConverter.ToInt32(bytes, 4),
            BitConverter.ToInt32(bytes, 8), BitConverter.ToInt32(bytes, 12));
    }
}

internal static class Sessions
{
    public static async Task Run(Link link, CancellationToken ct, params Func<CancellationToken, Task>[] loops)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stop = session.Token.Register(link.Dispose);
        var jobs = loops.Select(loop => Task.Run(() => loop(session.Token))).ToArray();
        var ended = await Task.WhenAny(jobs);
        session.Cancel();
        try { await Task.WhenAll(jobs); }
        catch { /* Surface the original termination reason below. */ }
        ct.ThrowIfCancellationRequested();
        await ended;
    }

    public static async Task Host(Link link, CancellationToken ct, Func<Preset, IFrameSource>? create = null,
        Action<MessageData>? handle = null)
    {
        var first = await MessageData.Read(link.Control, ct);
        if (first.Op != Op.Start || !Enum.IsDefined((Preset)first.A)) throw new InvalidDataException("不支持的画面模式。");
        var preset = (Preset)first.A;
        using var input = new RemoteInput(preset.IsGame());
        using var window = new SemaphoreSlim(2, 2);
        var outstanding = new ConcurrentQueue<long>();
        bool useDesktop = false;
        await Run(link, ct, async token =>
        {
            int lastFrameUs = 0;
            while (true)
            {
                var data = await MessageData.Read(link.Control, token);
                switch (data.Op)
                {
                    case Op.Presented:
                    case Op.UseDesktop:
                        if (!outstanding.TryDequeue(out var start)) throw new InvalidDataException("画面回执异常。");
                        if (data.Op == Op.UseDesktop) Volatile.Write(ref useDesktop, true);
                        else lastFrameUs = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                        window.Release();
                        break;
                    case Op.Ping:
                        await (data with { Op = Op.Pong, C = lastFrameUs }).Write(link.Control, token);
                        break;
                    default:
                        (handle ?? input.Apply)(data);
                        break;
                }
            }
        }, async token =>
        {
            using var sender = new VideoSender(preset, create);
            using var clock = new FrameClock();
            while (true)
            {
                await window.WaitAsync(token);
                clock.Wait(sender.Rate);
                token.ThrowIfCancellationRequested();
                long start = Stopwatch.GetTimestamp();
                var packet = sender.Next(start, Volatile.Read(ref useDesktop));
                if (packet.IsEmpty) { window.Release(); continue; }
                outstanding.Enqueue(start);
                await link.Video.WriteAsync(packet, token);
            }
        });
    }
}

// A per-session timer avoids changing the timer resolution for other applications.
internal sealed class FrameClock : IDisposable
{
    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW")]
    private static extern SafeWaitHandle Create(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", EntryPoint = "SetWaitableTimer")]
    private static extern bool Set(SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, bool resume);
    [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject")]
    private static extern uint WaitOne(SafeWaitHandle handle, uint ms);

    private readonly SafeWaitHandle _timer = Create(0, 0, 2, 0x1F0003);
    private long _last;
    public void Wait(int fps)
    {
        long due = Stopwatch.GetElapsedTime(_last).Ticks - TimeSpan.TicksPerSecond / fps;
        if (due < 0)
        {
            if (!_timer.IsInvalid && Set(_timer, ref due, 0, 0, 0, false)) WaitOne(_timer, 30);
            else Thread.Sleep(TimeSpan.FromTicks(-due));
        }
        _last = Stopwatch.GetTimestamp();
    }
    public void Dispose() => _timer.Dispose();
}

internal sealed class ViewerSession
{
    private sealed class Item(MessageData data) { public MessageData Data = data; }
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly object _gate = new();
    private Item? _lastMove;
    private double _roundTrip = -1;
    private int _frameUs;
    public double RoundTrip => Volatile.Read(ref _roundTrip);
    public double FrameRoundTrip => Volatile.Read(ref _frameUs) / 1000d;

    // The last absolute point wins. Relative motion must retain the total distance.
    public void Send(MessageData data)
    {
        lock (_gate)
        {
            if (_lastMove != null && _lastMove.Data.Op == data.Op)
            {
                var last = _lastMove.Data;
                _lastMove.Data = data.Op == Op.Relative
                    ? new(Op.Relative, last.A + data.A, last.B + data.B) : data;
                return;
            }
            var item = new Item(data);
            _lastMove = data.Op is Op.Move or Op.Relative ? item : null;
            if (!_queue.Writer.TryWrite(item))
                _queue.Writer.TryComplete(new IOException("输入通道拥堵，连接已结束。"));
        }
    }

    public async Task Run(Link link, Preset preset, Func<SKBitmap, FrameInfo, Task> present, CancellationToken ct)
    {
        await new MessageData(Op.Start, (int)preset).Write(link.Control, ct);
        await Sessions.Run(link, ct, async token =>
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(token))
            {
                MessageData data;
                lock (_gate)
                {
                    if (item == _lastMove) _lastMove = null;
                    data = item.Data;
                }
                await data.Write(link.Control, token);
            }
        }, async token =>
        {
            while (true)
            {
                long now = Stopwatch.GetTimestamp();
                Send(new(Op.Ping, (int)now, (int)(now >> 32)));
                await Task.Delay(1000, token);
            }
        }, async token =>
        {
            while (true)
            {
                var data = await MessageData.Read(link.Control, token);
                if (data.Op != Op.Pong) continue;
                long sent = (long)data.B << 32 | (uint)data.A;
                Volatile.Write(ref _roundTrip, Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                Volatile.Write(ref _frameUs, data.C);
            }
        }, async token =>
        {
            using var decoder = new FrameDecoder(preset);
            while (true)
            {
                var frame = await decoder.Read(link.Video, token);
                if (frame == null) { Send(new(Op.UseDesktop)); continue; }
                await present(decoder.Canvas, frame.Value);
                Send(new(Op.Presented));
            }
        });
    }
}
