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
    UseDesktop, Relative, RelativeDown, RelativeUp, RelativeWheel, Timing, InputState, PullDrop,
    DesktopPaused, Text, CursorQuery, CursorReply, VoiceInfo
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
    private sealed class Sent(long start, int generation)
    {
        public readonly long Start = start;
        public readonly int Generation = generation;
        public int WriteUs;
    }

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
        Action<MessageData>? handle = null, IProgress<bool>? inputState = null, SessionShare? share = null,
        RemoteVoice? voice = null, Func<bool>? textCursor = null)
    {
        var first = await MessageData.Read(link.Control, ct);
        if (first.Op != Op.Start || !Enum.IsDefined((Preset)first.A)) throw new InvalidDataException("不支持的画面模式。");
        var preset = (Preset)first.A;
        using var input = new RemoteInput(preset.IsGame());
        bool extended = first.B == GameVideo.Capabilities;
        int capacity = preset == Preset.Game120 ? 3 : 2;
        using var window = new SemaphoreSlim(capacity, capacity);
        var outstanding = new ConcurrentQueue<Sent>();
        bool useDesktop = false;
        int generation = 0;
        await Run(link, ct, async token =>
        {
            int lastFrameUs = 0;
            MessageData timing = default;
            bool blocked = false, paused = false, voiceRequested = false;
            MessageData lastVoice = default;
            int displayed = 0;
            Point? leftStart = null;
            while (true)
            {
                var data = await MessageData.Read(link.Control, token);
                int previous = displayed;
                bool receipt = data.Op is Op.Presented or Op.UseDesktop;
                if (receipt)
                {
                    if (!outstanding.TryDequeue(out var sent)) throw new InvalidDataException("画面回执异常。");
                    if (data.Op == Op.UseDesktop) Volatile.Write(ref useDesktop, true);
                    else
                    {
                        displayed = sent.Generation;
                        lastFrameUs = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(sent.Start).TotalMicroseconds);
                        timing = new(Op.Timing, data.A, lastFrameUs, Volatile.Read(ref sent.WriteUs));
                    }
                    window.Release();
                }
                // Only this loop writes control messages. Pings continue while
                // video is suspended, and old frame receipts cannot resume input.
                // Input can notice a short desktop switch before the capture
                // thread does. In that case it must also request a fresh frame.
                if (!DesktopSource.Active)
                    Interlocked.CompareExchange(ref generation, displayed + 1, displayed);
                bool waiting = displayed != Volatile.Read(ref generation);
                if (previous != displayed && !waiting)
                {
                    leftStart = null;
                    input.Apply(new(Op.Release));
                }
                if (waiting != paused)
                {
                    paused = waiting;
                    if (blocked)
                    {
                        blocked = false;
                        inputState?.Report(false);
                        if (first.C == 1) await new MessageData(Op.InputState).Write(link.Control, token);
                    }
                    await new MessageData(Op.DesktopPaused, paused ? 1 : 0).Write(link.Control, token);
                }
                if (receipt) continue;
                if (data.Op == Op.VoiceInfo) voiceRequested = true;
                if (voiceRequested && voice != null && data.Op is Op.VoiceInfo or Op.Ping)
                {
                    var info = new MessageData(Op.VoiceInfo, voice.Route, voice.Errors);
                    if (lastVoice != info) await info.Write(link.Control, token);
                    lastVoice = info;
                }
                switch (data.Op)
                {
                    case Op.VoiceInfo:
                        break;
                    case Op.CursorQuery:
                        bool text = !paused && !blocked && (textCursor?.Invoke() ?? RemoteInput.IsTextCursor());
                        await new MessageData(Op.CursorReply, data.A, text ? 1 : 0).Write(link.Control, token);
                        break;
                    case Op.Ping:
                        await (data with { Op = Op.Pong, C = lastFrameUs }).Write(link.Control, token);
                        if (extended && timing.Op == Op.Timing) await timing.Write(link.Control, token);
                        break;
                    default:
                        if (paused)
                        {
                            if (data.Op == Op.PullDrop) share?.SendSelection(data.C, []);
                            break;
                        }
                        if (handle != null) { handle(data); break; }
                        if (data.Op == Op.PullDrop)
                        {
                            // Keep the release ordered with preceding pointer events. Only the
                            // host can resolve the selection, at the original left-down point.
                            var point = leftStart is Point start ? ExplorerDrop.OnPrimary(start.X, start.Y) : default;
                            bool explorer = share?.Files == true && leftStart != null && ExplorerDrop.IsExplorer(point);
                            // Cancel first, even if the shell lookup later fails. Otherwise
                            // a release at the edge of the remote screen could move a file.
                            input.EndDrag(explorer);
                            leftStart = null;
                            string[] paths = explorer && input.Blocked == false ? await ExplorerDrop.Selection(point) : [];
                            token.ThrowIfCancellationRequested();
                            share?.SendSelection(data.C, paths);
                        }
                        else
                        {
                            input.Apply(data);
                            if (data.Op == Op.Down && data.C == 1)
                                leftStart = input.Blocked == false ? new Point(data.A, data.B) : null;
                            if (data.Op == Op.Release || (data.Op is Op.Up or Op.RelativeUp && data.C == 1))
                                leftStart = null;
                        }
                        if (input.Blocked is bool nowBlocked && blocked != nowBlocked)
                        {
                            blocked = nowBlocked;
                            inputState?.Report(blocked);
                            if (first.C == 1)
                                await new MessageData(Op.InputState, blocked ? 1 : 0).Write(link.Control, token);
                        }
                        break;
                }
            }
        }, async token =>
        {
            using var sender = new VideoSender(preset, create, extended);
            using var clock = new FrameClock();
            int capturing = 0;
            while (true)
            {
                await window.WaitAsync(token);
                clock.Wait(sender.Rate);
                token.ThrowIfCancellationRequested();
                int requested = Volatile.Read(ref generation);
                if (capturing != requested)
                {
                    sender.Suspend();
                    capturing = requested;
                }
                long start = Stopwatch.GetTimestamp();
                if (!sender.TryNext(start, Volatile.Read(ref useDesktop), out var packet))
                {
                    capturing = Interlocked.Increment(ref generation);
                    window.Release();
                    sender.Suspend();
                    await Task.Delay(250, token);
                    continue;
                }
                if (packet.IsEmpty) { window.Release(); continue; }
                var sent = new Sent(start, capturing);
                outstanding.Enqueue(sent);
                long write = Stopwatch.GetTimestamp();
                await link.Video.WriteAsync(packet, token);
                Volatile.Write(ref sent.WriteUs, (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(write).TotalMicroseconds));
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
    private long _next;
    public void Wait(int fps)
    {
        long interval = Stopwatch.Frequency / fps;
        long now = Stopwatch.GetTimestamp();
        if (now - _next >= interval) _next = now;
        long due = Stopwatch.GetElapsedTime(_next, now).Ticks;
        if (due < 0)
        {
            if (!_timer.IsInvalid && Set(_timer, ref due, 0, 0, 0, false)) WaitOne(_timer, 30);
            else Thread.Sleep(TimeSpan.FromTicks(-due));
        }
        // Carry sub-frame timer jitter forward rather than slowing down on every oversleep.
        _next += interval;
    }
    public void Dispose() => _timer.Dispose();
}

internal sealed record FrameTiming(int Id, FrameInfo Frame, double AckMs = 0, double WriteMs = 0);

internal sealed class ViewerSession
{
    private sealed class Item(MessageData data) { public MessageData Data = data; }
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly object _gate = new();
    private Item? _lastMove;
    private double _roundTrip = -1;
    private int _frameUs;
    private int _blocked;
    public bool InputBlocked => Volatile.Read(ref _blocked) != 0;
    public event Action<int,int>? VoiceChanged;
    private readonly FrameTiming?[] _recent = new FrameTiming?[256];
    private FrameTiming? _timing;
    public FrameTiming? Timing => Volatile.Read(ref _timing);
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

    public async Task Run(Link link, Preset preset, Func<Size, nint> surface,
        Action<SKBitmap> presentCpu, Action<FrameInfo> received, CancellationToken ct,
        IProgress<bool>? desktopPaused = null)
    {
        // Field C requests input-state notifications. Older hosts ignore it.
        await new MessageData(Op.Start, (int)preset, GameVideo.Capabilities, 1).Write(link.Control, ct);
        Send(new(Op.VoiceInfo));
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
                if (data.Op == Op.VoiceInfo) { VoiceChanged?.Invoke(data.A, data.B); continue; }
                if (data.Op == Op.DesktopPaused)
                {
                    desktopPaused?.Report(data.A != 0);
                    continue;
                }
                if (data.Op == Op.InputState)
                {
                    Volatile.Write(ref _blocked, data.A);
                    continue;
                }
                if (data.Op == Op.Timing)
                {
                    var entry = Volatile.Read(ref _recent[data.A & 255]);
                    if (entry?.Id == data.A)
                        Volatile.Write(ref _timing, entry with { AckMs = data.B / 1000d, WriteMs = data.C / 1000d });
                    continue;
                }
                if (data.Op != Op.Pong) continue;
                long sent = (long)data.B << 32 | (uint)data.A;
                Volatile.Write(ref _roundTrip, Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                Volatile.Write(ref _frameUs, data.C);
            }
        }, async token =>
        {
            using var decoder = new FrameDecoder(preset, surface);
            int id = 0;
            while (true)
            {
                var frame = await decoder.Read(link.Video, token);
                if (frame == null) { Send(new(Op.UseDesktop)); continue; }
                if (!frame.Direct)
                {
                    long drawing = Stopwatch.GetTimestamp();
                    presentCpu(decoder.Canvas);
                    frame = frame with { PresentMs = frame.PresentMs + Stopwatch.GetElapsedTime(drawing).TotalMilliseconds };
                }
                received(frame);
                ++id;
                Volatile.Write(ref _recent[id & 255], new FrameTiming(id, frame));
                Send(new(Op.Presented, id));
            }
        });
    }
}
