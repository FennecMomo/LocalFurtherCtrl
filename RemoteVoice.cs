using System.Runtime.InteropServices;
using System.Threading.Channels;
using static LocalFurtherCtrl.RemoteSound;

namespace LocalFurtherCtrl;

// Video only travels host -> viewer. Use the other direction of the same
// authenticated full-duplex stream for microphone PCM, independent of mute.
// No microphone device is opened by the receiver, or before a local opt-in.
internal sealed class RemoteVoice : IAsyncDisposable
{
    [DllImport("LfcSound")] private static extern int VoiceRoute();
    [DllImport("LfcSound")] private static extern nint OpenVoice(int playbackRate, int route, out int actualRate);

    public const int Cable = 1, Speakers = 2;
    private readonly Stream _stream;
    private readonly RemoteSound? _sound;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _ct;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _run;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Action<string> _notice;
    private readonly SynchronizationContext? _context;
    private volatile bool _disposed;
    private volatile int _route, _errors;
    private int _generation;
    public bool Enabled => (Volatile.Read(ref _generation) & 1) != 0 && !_ct.IsCancellationRequested;
    public int Route => _ct.IsCancellationRequested ? 0 : _route;
    public int Errors => _errors;

    public RemoteVoice(Stream stream, bool host, RemoteSound? sound, Action<string> notice, CancellationToken ct)
    {
        _stream = stream;
        _sound = sound;
        _notice = notice;
        _context = SynchronizationContext.Current;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ct = _stop.Token;
        _run = Task.Run(() => Run(host));
    }

    private void Report(string message)
    {
        if (_context == null) _notice(message);
        else _context.Post(_ => { if (!_disposed) _notice(message); }, null);
    }

    public void SetEnabled(bool value)
    {
        if (value == Enabled || _ct.IsCancellationRequested) return;
        Interlocked.Increment(ref _generation);
        _wake.Set();
    }

    private async Task Run(bool host)
    {
        if (host)
        {
            try { _route = VoiceRoute(); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                Report("声音组件未更新，本次无法接收麦克风。");
                return;
            }
        }
        var device = Task.Factory.StartNew(host ? Render : Capture, _ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var transfer = host ? Receive() : Send();
        try { await Task.WhenAny(device, transfer); }
        finally
        {
            _stop.Cancel();
            try { await Task.WhenAll(device, transfer); }
            catch (Exception) when (_ct.IsCancellationRequested) { }
            if (!_disposed) Report("麦克风通道已关闭。");
        }
    }

    private async Task Receive()
    {
        while (true) _queue.Writer.TryWrite(await SoundPacket.Read(_stream, _ct));
    }

    private async Task Send()
    {
        await foreach (var packet in _queue.Reader.ReadAllAsync(_ct))
            if (Enabled || packet.Length == SoundPacket.Header) await _stream.WriteAsync(packet, _ct);
    }

    private void Capture()
    {
        byte[] samples = new byte[SoundPacket.MaxBytes];
        WaitHandle[] events = [_ct.WaitHandle, _wake];
        while (!_ct.IsCancellationRequested)
        {
            int current = Volatile.Read(ref _generation);
            if ((current & 1) == 0) { WaitHandle.WaitAny(events); continue; }
            nint input = OpenVoice(0, 0, out int rate);
            try
            {
                while (input != 0 && current == Volatile.Read(ref _generation) && !_ct.IsCancellationRequested)
                {
                    int frames = ReadSound(input, samples, samples.Length / 4);
                    if (frames < 0) break;
                    if (frames > 0 && current == Volatile.Read(ref _generation))
                        _queue.Writer.TryWrite(SoundPacket.Encode(rate, samples.AsSpan(0, frames * 4)));
                }
            }
            finally
            {
                if (input != 0) CloseSound(input);
                _queue.Writer.TryWrite(SoundPacket.Encode(0, []));
            }
            if (!_ct.IsCancellationRequested && Interlocked.CompareExchange(ref _generation, current+1, current) == current)
                Report("无法读取本机麦克风，请检查默认录音设备和麦克风权限。");
        }
    }

    private unsafe void Render()
    {
        nint output = 0;
        int rate = 0;
        bool failed = false;
        void Close()
        {
            if (output != 0) CloseSound(output);
            output = 0;
            if (_sound != null) _sound.Talking = false;
        }
        try
        {
            while (!_ct.IsCancellationRequested)
            {
                var packet = _queue.Reader.ReadAsync(_ct).AsTask().GetAwaiter().GetResult();
                int next = BitConverter.ToInt32(packet);
                if (next == 0)
                {
                    Close();
                    failed = false;
                    Report("主控端麦克风已关闭。");
                    continue;
                }
                if (failed || _route == 0) continue;
                if (next != rate) Close();
                if (output == 0)
                {
                    output = OpenVoice(next, _route, out rate);
                    if (_sound != null) _sound.Talking = output != 0 && _route == Speakers;
                    if (output != 0) Report(_route == Cable ? "主控麦克风已接入 CABLE Input。" : "正在外放主控端语音，暂停回传系统声音。");
                }
                for (int offset = SoundPacket.Header; output != 0 && offset < packet.Length && !_ct.IsCancellationRequested;)
                {
                    int n;
                    fixed (byte* data = &packet[offset]) n = WriteSound(output, data, (packet.Length - offset) / 4);
                    if (n < 0) { Close(); break; }
                    offset += n * 4;
                }
                if (output == 0)
                {
                    failed = true;
                    _errors++;
                    Report("麦克风接收设备不可用，请检查设备后重新连接。");
                }
            }
        }
        finally { Close(); }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _stop.Cancel();
        try { await _run; }
        finally { _wake.Dispose(); _stop.Dispose(); }
    }
}
