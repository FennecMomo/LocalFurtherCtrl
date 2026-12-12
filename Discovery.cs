using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LocalFurtherCtrl;

internal enum DeviceState : byte { Ready, Busy, Paused, Leaving }

internal sealed record DevicePeer(IPAddress Address, string Name, string Fingerprint, DeviceState State)
{
    public string StateText => State switch
    {
        DeviceState.Ready => "可连接",
        DeviceState.Busy => "使用中",
        _ => "已暂停"
    };
}

// Peers announce only their name, state and ephemeral public certificate
// fingerprint. The socket supplies the address, never a field in the packet.
internal sealed class Discovery : IDisposable
{
    private readonly Lan _lan;
    private readonly string _fingerprint;
    private readonly UdpClient _receiver = new(AddressFamily.InterNetwork);
    private readonly UdpClient _sender = new(AddressFamily.InterNetwork);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<IPAddress,(DevicePeer Peer, long Seen)> _devices = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2500 };
    private DeviceState _state;
    private bool _disposed;
    public event Action? Changed;
    public event Action<string>? Failed;

    public Discovery(Lan lan, string fingerprint, DeviceState state)
    {
        _lan = lan;
        _fingerprint = fingerprint;
        _state = state;
        try
        {
            _receiver.Client.ExclusiveAddressUse = true;
            _receiver.Client.Bind(new IPEndPoint(IPAddress.Any, Lan.Port));
            _sender.EnableBroadcast = true;
            _sender.Client.Bind(new IPEndPoint(lan.Address, 0));
            _timer.Tick += (_, _) => Tick();
        }
        catch { Dispose(); throw; }
    }

    public void Start()
    {
        _ = Receive(_stop.Token);
        _timer.Start();
        Announce(true);
    }

    public DevicePeer[] Peers => _devices.Values.Select(v => v.Peer)
        .OrderBy(p => p.State).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(p => p.Address.ToString()).ToArray();

    public string? Lookup(IPAddress address) => _devices.TryGetValue(address, out var entry)
        && Environment.TickCount64 - entry.Seen <= 10000 ? entry.Peer.Fingerprint : null;

    private void Tick()
    {
        bool changed = false;
        foreach (var pair in _devices)
            if (Environment.TickCount64 - pair.Value.Seen > 10000)
                changed |= _devices.TryRemove(pair.Key, out _);
        if (changed) Changed?.Invoke();
        Announce();
    }

    public void SetState(DeviceState state)
    {
        _state = state;
        Announce();
    }

    internal static byte[] Encode(string name, string fingerprint, DeviceState state, bool query) =>
        Encoding.UTF8.GetBytes($"LFC6|{(query ? 1 : 0)}|{(int)state}|{fingerprint}|{name}");

    internal static DevicePeer? Decode(IPAddress sender, byte[] bytes, out bool query)
    {
        query = false;
        if (bytes.Length is < 75 or > 512) return null;
        var fields = Encoding.UTF8.GetString(bytes).Split('|');
        if (fields.Length != 5 || fields[0] != "LFC6" || fields[1] is not ("0" or "1") ||
            !byte.TryParse(fields[2], out var state) || state > (byte)DeviceState.Leaving ||
            fields[3].Length != 64 || !fields[3].All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(fields[4]) || fields[4].Length > 64 || fields[4].Any(char.IsControl)) return null;
        query = fields[1] == "1";
        return new DevicePeer(sender, fields[4], fields[3], (DeviceState)state);
    }

    public void Announce(bool query = false, IPAddress? target = null)
    {
        if (_disposed || !_sender.Client.IsBound) return;
        var bytes = Encode(Environment.MachineName, _fingerprint, _state, query);
        try { _sender.Send(bytes, bytes.Length, new IPEndPoint(target ?? _lan.Broadcast, Lan.Port)); }
        catch (SocketException) { if (_state != DeviceState.Leaving) Failed?.Invoke("发送设备状态失败，请刷新网卡。"); }
    }

    private async Task Receive(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet = await _receiver.ReceiveAsync(token); }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            catch (SocketException)
            {
                Failed?.Invoke("暂时无法接收设备状态，请检查网卡和防火墙。");
                await Task.Delay(1000);
                continue;
            }
            if (token.IsCancellationRequested) return;
            var address = packet.RemoteEndPoint.Address;
            if (!_lan.Contains(address)) continue;
            var peer = Decode(address, packet.Buffer, out bool query);
            if (peer == null || peer.Fingerprint == _fingerprint) continue;
            bool known = _devices.TryGetValue(address, out var prev);
            if (peer.State == DeviceState.Leaving)
            {
                if (known && prev.Peer.Fingerprint == peer.Fingerprint && _devices.TryRemove(address, out _))
                    Changed?.Invoke();
                continue;
            }
            _devices[address] = (peer, Environment.TickCount64);
            if (query || !known) Announce(false, address);
            if (!known || prev.Peer != peer) Changed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _state = DeviceState.Leaving;
        Announce();
        _disposed = true;
        _timer.Dispose();
        _stop.Cancel();
        _receiver.Dispose();
        _sender.Dispose();
        _stop.Dispose();
    }
}
