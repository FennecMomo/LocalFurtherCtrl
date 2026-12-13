using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace LocalFurtherCtrl;

// Rate and byte count followed by stereo PCM16. A zero header reports
// a temporarily unavailable host endpoint without closing the session.
internal static class SoundPacket
{
    public const int Header = 8, MaxBytes = 192000 / 10 * 4;

    public static byte[] Encode(int rate, ReadOnlySpan<byte> samples)
    {
        var packet = new byte[Header + samples.Length];
        BitConverter.TryWriteBytes(packet, rate);
        BitConverter.TryWriteBytes(packet.AsSpan(4), samples.Length);
        samples.CopyTo(packet.AsSpan(Header));
        return packet;
    }

    public static async Task<byte[]> Read(Stream stream, CancellationToken token)
    {
        var header = new byte[Header];
        await stream.ReadExactlyAsync(header, token);
        int rate = BitConverter.ToInt32(header), bytes = BitConverter.ToInt32(header, 4);
        if (rate == 0 && bytes == 0) return header;
        if (rate is < 8000 or > 192000 || bytes <= 0 || bytes > rate / 10 * 4 || bytes % 4 != 0)
            throw new InvalidDataException("音频数据格式无效。");
        byte[] packet = new byte[Header + bytes];
        header.CopyTo(packet, 0);
        await stream.ReadExactlyAsync(packet.AsMemory(Header), token);
        return packet;
    }
}

internal sealed class RemoteSound : IAsyncDisposable
{
    [DllImport("LfcSound")] private static extern nint OpenSound(int playbackRate, out int actualRate);
    [DllImport("LfcSound")] internal static extern void CloseSound(nint endpoint);
    [DllImport("LfcSound")] internal static extern int ReadSound(nint endpoint, [Out] byte[] samples, int maxFrames);
    [DllImport("LfcSound")] internal static extern unsafe int WriteSound(nint endpoint, byte* samples, int frames);

    private readonly Stream _stream;
    private readonly bool _host;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _ct;
    private readonly Action<string> _notice;
    private readonly SynchronizationContext _ui;
    private readonly Task _run;
    private volatile bool _enabled = true, _disposed;
    private readonly Channel<byte[]> _blocks = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

    // A voice sent to the default speakers would otherwise be looped straight back.
    public volatile bool Talking;
    public bool Available => !_ct.IsCancellationRequested;
    public bool Enabled => Available && _enabled;

    public RemoteSound(Stream stream, bool host, Action<string> notice, CancellationToken token)
    {
        _stream = stream;
        _host = host;
        _notice = notice;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _ct = _stop.Token;
        _run = Task.Run(Run);
    }

    private void Report(string text) => _ui.Post(_ => { if (!_disposed) _notice(text); }, null);

    public void SetEnabled(bool enabled)
    {
        if (_host || !Available) return;
        _enabled = enabled;
        // Wake an idle renderer so mute also flushes the device buffer.
        if (!enabled) _blocks.Writer.TryWrite([]);
        _changes.Writer.TryWrite(enabled ? (byte)1 : (byte)0);
    }

    private async Task Run()
    {
        var device = Task.Factory.StartNew(_host ? Capture : Play, _ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var read = _host ? ReadChanges() : ReadAudio();
        var write = _host ? SendAudio() : SendChanges();
        try
        {
            await Task.WhenAny(device, read, write);
            if (!_ct.IsCancellationRequested) Report("声音连接已中断，画面和键鼠仍可使用。");
        }
        finally
        {
            _stop.Cancel();
            _stream.Dispose();
            try { await Task.WhenAll(device, read, write); }
            catch (Exception) when (_ct.IsCancellationRequested) { }
        }
    }

    private async Task ReadChanges()
    {
        var state = new byte[1];
        while (true)
        {
            await _stream.ReadExactlyAsync(state, _ct);
            _enabled = state[0] == 1;
        }
    }

    private async Task SendChanges()
    {
        await foreach (byte state in _changes.Reader.ReadAllAsync(_ct))
            await _stream.WriteAsync(new byte[] { state }, _ct);
    }

    private async Task ReadAudio()
    {
        bool unavailable = false;
        while (true)
        {
            var packet = await SoundPacket.Read(_stream, _ct);
            if (!_enabled) continue;
            if (packet.Length == SoundPacket.Header)
            {
                if (!unavailable) Report("被控端暂无可用的播放设备，正在重试。");
                unavailable = true;
                _blocks.Writer.TryWrite([]);
                continue;
            }
            if (unavailable) Report("被控端声音已恢复。");
            unavailable = false;
            _blocks.Writer.TryWrite(packet);
        }
    }

    private async Task SendAudio()
    {
        await foreach (var packet in _blocks.Reader.ReadAllAsync(_ct))
            if (_enabled && !Talking) await _stream.WriteAsync(packet, _ct);
    }

    // The WASAPI client and its COM references stay on this thread even
    // when the network stalls. A bounded queue favors recent sound.
    private void Capture()
    {
        byte[] samples = new byte[SoundPacket.MaxBytes];
        bool unavailable = false;
        while (!_ct.IsCancellationRequested)
        {
            if (!_enabled || Talking) { _ct.WaitHandle.WaitOne(40); continue; }
            nint input = OpenSound(0, out int rate);
            if (input != 0)
            {
                try
                {
                    while (_enabled && !Talking && !_ct.IsCancellationRequested)
                    {
                        int frames = ReadSound(input, samples, samples.Length / 4);
                        if (frames < 0) break;
                        if (frames == 0) continue;
                        if (unavailable) Report("系统声音共享已恢复。");
                        unavailable = false;
                        _blocks.Writer.TryWrite(SoundPacket.Encode(rate, samples.AsSpan(0, frames * 4)));
                    }
                }
                finally { CloseSound(input); }
            }
            if (!_enabled || Talking || _ct.IsCancellationRequested) continue;
            if (!unavailable) Report("系统声音暂时不可用，正在重试。");
            unavailable = true;
            _blocks.Writer.TryWrite(SoundPacket.Encode(0, []));
            _ct.WaitHandle.WaitOne(2000);
        }
    }

    private unsafe void Play()
    {
        nint output = 0;
        int rate = 0;
        bool unavailable = false;
        try
        {
            while (!_ct.IsCancellationRequested)
            {
                var packet = _blocks.Reader.ReadAsync(_ct).AsTask().GetAwaiter().GetResult();
                int next = packet.Length == 0 ? 0 : BitConverter.ToInt32(packet);
                if (output != 0 && (!_enabled || next != rate))
                {
                    CloseSound(output);
                    output = 0;
                }
                if (!_enabled || next == 0) continue;
                if (output == 0) output = OpenSound(next, out rate);
                int offset = SoundPacket.Header;
                while (output != 0 && _enabled && !_ct.IsCancellationRequested && offset < packet.Length)
                {
                    int n;
                    fixed (byte* data = &packet[offset])
                        n = WriteSound(output, data, (packet.Length - offset) / 4);
                    if (n < 0) { CloseSound(output); output = 0; break; }
                    offset += n * 4;
                }
                if (output == 0)
                {
                    if (!unavailable) Report("本机声音输出不可用，正在重试。");
                    unavailable = true;
                    _ct.WaitHandle.WaitOne(1500);
                }
                else if (unavailable) { Report("本机声音输出已恢复。"); unavailable = false; }
            }
        }
        finally { if (output != 0) CloseSound(output); }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _stop.Cancel();
        _stream.Dispose();
        try { await _run; }
        finally { _stop.Dispose(); }
    }
}
