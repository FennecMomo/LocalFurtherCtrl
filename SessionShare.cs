using System.Text;
using System.Text.Json;

namespace LocalFurtherCtrl;

[Flags]
internal enum ShareOptions : byte { None = 0, Clipboard = 1, Files = 2 }

// A third authenticated stream carries clipboard updates and bounded file
// chunks. A slow disk never has to drain before a mouse event or frame ACK.
internal sealed class SessionShare : IAsyncDisposable
{
    private enum Kind : byte { Text, Png, Begin, Entry, Chunk, EndFile, Finish, Cancel, Reply, Unavailable }
    private sealed record Pull(int Id, Task<string?> Folder);
    private sealed record Pending(int Id, TaskCompletionSource<string> Reply);

    private const int ChunkSize = 512 * 1024;
    private const string NoFolder = "请拖到已打开的普通文件夹内或桌面上。";
    private readonly Stream _stream;
    private readonly bool _host;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _ct;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SynchronizationContext _ui;
    private readonly Action<string> _status;
    private readonly Func<Point, Task<string?>> _folder;
    private readonly SharedClipboard? _clipboard;
    private readonly Task _reader;
    private readonly bool _files;
    private int _nextId;
    private Pull? _pull;
    private Pending? _pending;
    private FileDropBatch? _receiving;
    private int _receiveId;
    private long _received, _lastReport;
    private volatile bool _disposed;
    private Task _lastReply = Task.CompletedTask;
    private Task _sending = Task.CompletedTask;
    private readonly object _gate = new();

    public bool Files => _files && !_ct.IsCancellationRequested;

    public static async Task<SessionShare?> Open(Link link, bool host, ShareOptions local,
        Action<string> status, CancellationToken ct, Func<Point, Task<string?>>? folder = null)
    {
        if (link.Exchange is not { } stream)
        {
            if (local != ShareOptions.None) status("对方版本未启用剪贴板和文件拖放，请两端都升级到 0.4.0。");
            return null;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] flags = [(byte)local];
        await stream.WriteAsync(flags, timeout.Token);
        await stream.ReadExactlyAsync(flags, timeout.Token);
        var agreed = local & (ShareOptions)flags[0];
        status(agreed switch
        {
            ShareOptions.Clipboard => "已连接，已开启双向剪贴板。",
            ShareOptions.Files => "已连接，已开启双向文件拖放。",
            ShareOptions.None => "已连接，未开启剪贴板或文件拖放。",
            _ => "已连接，已开启双向剪贴板和文件拖放。"
        });
        return agreed == ShareOptions.None ? null : new SessionShare(stream, host, agreed, status, ct, folder ?? ExplorerDrop.Folder);
    }

    private SessionShare(Stream stream, bool host, ShareOptions options, Action<string> status, CancellationToken ct,
        Func<Point, Task<string?>> folder)
    {
        _host = host;
        _stream = stream;
        _status = status;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _folder = folder;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ct = _stop.Token;
        _files = options.HasFlag(ShareOptions.Files);
        if (options.HasFlag(ShareOptions.Clipboard))
        {
            try { _clipboard = new SharedClipboard((image, bytes) => Send(image ? Kind.Png : Kind.Text, 0, bytes), status, _ct); }
            catch (Exception) { status("剪贴板监听失败，已停用本次剪贴板同步。"); }
        }
        _reader = Task.Run(Read);
    }

    private void Report(string text) => _ui.Post(_ => { if (!_ct.IsCancellationRequested) _status(text); }, null);

    private async Task Send(Kind kind, int id, ReadOnlyMemory<byte> payload = default)
    {
        if (payload.Length > Limit(kind)) throw new InvalidDataException();
        byte[] header = new byte[9];
        header[0] = (byte)kind;
        BitConverter.TryWriteBytes(header.AsSpan(1), id);
        BitConverter.TryWriteBytes(header.AsSpan(5), payload.Length);
        await _writer.WaitAsync(_ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, _ct).ConfigureAwait(false);
            if (!payload.IsEmpty) await _stream.WriteAsync(payload, _ct).ConfigureAwait(false);
        }
        catch { _stream.Dispose(); throw; }
        finally { _writer.Release(); }
    }

    private static int Limit(Kind kind) => kind switch
    {
        Kind.Text or Kind.Png => SharedClipboard.MaxBytes,
        Kind.Entry => 256 * 1024,
        Kind.Chunk => ChunkSize,
        Kind.Begin or Kind.Reply => 1024,
        _ => 0
    };

    // The destination for a drag out is fixed locally at mouse-up. It is
    // never sent across the wire, and an unsolicited reply has no target.
    public int PreparePull(Point screenPoint)
    {
        int id = -Interlocked.Increment(ref _nextId);
        var pull = new Pull(id, _folder(screenPoint));
        Interlocked.Exchange(ref _pull, pull);
        _ = Expire(pull);
        return id;
    }

    private async Task Expire(Pull pull)
    {
        try { await Task.Delay(15000, _ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (Interlocked.CompareExchange(ref _pull, null, pull) == pull) Report("拖出文件超时，请重新拖动。");
    }

    private Pull? TakePull(int id)
    {
        var pull = Volatile.Read(ref _pull);
        return pull?.Id == id && Interlocked.CompareExchange(ref _pull, null, pull) == pull ? pull : null;
    }

    public void Push(string[] paths, int x, int y) =>
        Start(Interlocked.Increment(ref _nextId), paths, new(x, y, false));

    public void SendSelection(int id, string[] paths) => Start(id, paths, new(0, 0, true));

    private void Start(int id, string[] paths, DropOffer offer)
    {
        if (!Files || offer.Pull != _host) return;
        lock (_gate)
        {
            if (paths.Length == 0 || !_sending.IsCompleted)
            {
                if (offer.Pull) _ = TrySend(Kind.Unavailable, id);
                else Report("已有文件正在发送，请稍后再拖。");
                return;
            }
            _sending = Task.Run(() => SendBatch(id, paths, offer));
        }
    }

    private async Task TrySend(Kind kind, int id, ReadOnlyMemory<byte> payload = default)
    {
        try { await Send(kind, id, payload); }
        catch (Exception) { /* The exchange stream has closed. */ }
    }

    // One bounded chunk in flight per direction. Wait outside the write lock
    // so both endpoints can simultaneously return replies and copy data.
    private async Task Request(int id, Kind kind, ReadOnlyMemory<byte> payload = default)
    {
        var pending = new Pending(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _pending, pending);
        try
        {
            await Send(kind, id, payload);
            string error = await pending.Reply.Task.WaitAsync(TimeSpan.FromSeconds(30), _ct);
            if (error.Length != 0) throw new DropRejected(error);
        }
        finally { Volatile.Write(ref _pending, null); }
    }

    private sealed class DropRejected(string message) : IOException(message);

    private async Task SendBatch(int id, string[] paths, DropOffer offer)
    {
        try
        {
            await Request(id, Kind.Begin, JsonSerializer.SerializeToUtf8Bytes(offer));
            Report("正在复制文件…");
            long bytes = 0, last = Environment.TickCount64;
            int count = 0;
            byte[] buffer = new byte[ChunkSize];
            foreach (var (path, item) in FileDropBatch.List(paths))
            {
                _ct.ThrowIfCancellationRequested();
                await Request(id, Kind.Entry, JsonSerializer.SerializeToUtf8Bytes(item));
                ++count;
                if (item.Size < 0) continue;
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                int n;
                while ((n = await file.ReadAsync(buffer, _ct)) != 0)
                {
                    await Request(id, Kind.Chunk, buffer.AsMemory(0, n));
                    bytes += n;
                    if (Environment.TickCount64 - last < 600) continue;
                    Report($"正在发送，已复制 {bytes / 1048576d:F1} MiB…");
                    last = Environment.TickCount64;
                }
                await Request(id, Kind.EndFile);
            }
            await Request(id, Kind.Finish);
            Report($"已发送 {count} 个文件和文件夹，共 {bytes / 1048576d:F1} MiB。");
        }
        catch (Exception) when (_ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Report(ex is DropRejected ? ex.Message : "文件传输中断，请检查源文件、权限和连接。");
            await TrySend(Kind.Cancel, id);
        }
    }

    private async Task Begin(int id, DropOffer offer)
    {
        if (offer.Pull == _host || _receiving != null) throw new InvalidDataException();
        string? folder;
        if (offer.Pull)
        {
            var target = TakePull(id) ?? throw new InvalidDataException();
            folder = await target.Folder;
        }
        else
        {
            if ((uint)offer.X > 65535 || (uint)offer.Y > 65535) throw new InvalidDataException();
            folder = await _folder(ExplorerDrop.OnPrimary(offer.X, offer.Y));
        }
        _ct.ThrowIfCancellationRequested();
        if (folder == null || !Directory.Exists(folder)) throw new DropRejected(NoFolder);
        _receiving = new FileDropBatch(folder);
        _receiveId = id;
        _received = 0;
        _lastReport = Environment.TickCount64;
        Report("正在接收文件…");
    }

    private void CloseBatch()
    {
        _receiving?.Dispose();
        _receiving = null;
        _receiveId = 0;
    }

    private async Task Accept(Kind kind, int id, ReadOnlyMemory<byte> bytes)
    {
        string error = "";
        try
        {
            if (kind == Kind.Begin)
                await Begin(id, JsonSerializer.Deserialize<DropOffer>(bytes.Span) ?? throw new InvalidDataException());
            else
            {
                if (_receiving == null || _receiveId != id) throw new InvalidDataException();
                switch (kind)
                {
                    case Kind.Entry:
                        _receiving.Open(JsonSerializer.Deserialize<FileEntry>(bytes.Span) ?? throw new InvalidDataException());
                        break;
                    case Kind.Chunk:
                        await _receiving.Write(bytes, _ct);
                        _received += bytes.Length;
                        if (Environment.TickCount64 - _lastReport >= 600)
                        {
                            _lastReport = Environment.TickCount64;
                            Report($"正在接收，已复制 {_received / 1048576d:F1} MiB…");
                        }
                        break;
                    case Kind.EndFile: _receiving.Commit(); break;
                    case Kind.Finish:
                        _receiving.Complete();
                        Report($"已接收 {_receiving.Count} 项，保存至 {_receiving.Root}");
                        CloseBatch();
                        break;
                    default: throw new InvalidDataException();
                }
            }
        }
        catch (Exception ex) when (!_ct.IsCancellationRequested)
        {
            CloseBatch();
            error = ex is DropRejected ? ex.Message : "文件接收失败，请检查目标文件夹、写入权限和可用空间。";
            Report(error);
        }
        // Keep reading while the reply queues behind an outgoing screenshot.
        // Otherwise two simultaneous large clipboard writes could stall both readers.
        await _lastReply;
        _lastReply = TrySend(Kind.Reply, id, Encoding.UTF8.GetBytes(error));
    }

    private async Task Read()
    {
        try
        {
            byte[] header = new byte[9], buffer = new byte[ChunkSize];
            while (true)
            {
                await _stream.ReadExactlyAsync(header, _ct);
                Kind kind = (Kind)header[0];
                int id = BitConverter.ToInt32(header, 1);
                int size = BitConverter.ToInt32(header, 5);
                if ((uint)size > Limit(kind)) throw new InvalidDataException();
                if (kind is Kind.Text or Kind.Png)
                {
                    byte[] payload = new byte[size];
                    await _stream.ReadExactlyAsync(payload, _ct);
                    if (_clipboard != null) _ui.Post(_ => _clipboard.Receive(kind == Kind.Png, payload), null);
                    continue;
                }
                if (!Files) throw new InvalidDataException();
                var bytes = buffer.AsMemory(0, size);
                await _stream.ReadExactlyAsync(bytes, _ct);
                switch (kind)
                {
                    case Kind.Reply:
                        var pending = Volatile.Read(ref _pending);
                        if (pending?.Id == id) pending.Reply.TrySetResult(Encoding.UTF8.GetString(bytes.Span));
                        break;
                    case Kind.Unavailable:
                        if (TakePull(id) != null) Report("未取得选中文件或对方正忙，请从资源管理器或桌面重新拖出。");
                        break;
                    case Kind.Cancel:
                        if (_receiveId == id) { CloseBatch(); Report("对方中断了文件传输。"); }
                        break;
                    default: await Accept(kind, id, bytes); break;
                }
            }
        }
        catch (Exception) when (_ct.IsCancellationRequested) { }
        catch (Exception) { _ui.Post(_ => { if (!_disposed) _status("剪贴板和文件连接已中断，重新连接后可恢复。"); }, null); }
        finally
        {
            _stop.Cancel();
            _stream.Dispose();
            CloseBatch();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _clipboard?.Dispose();
        _stop.Cancel();
        _stream.Dispose();
        Task sending;
        lock (_gate) sending = _sending;
        try { await Task.WhenAll(_reader, sending); await _lastReply; }
        finally { _stop.Dispose(); }
    }
}
