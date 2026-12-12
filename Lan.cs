using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LocalFurtherCtrl;

internal sealed record Lan(IPAddress Address, IPAddress Mask, string Name)
{
    public const int Port = 47182;
    public override string ToString() => $"{Address}    ·    {Name}";

    private static bool Private(IPAddress ip) => ip.GetAddressBytes() switch
    {
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _] => true,
        _ => false
    };

    public static Lan[] Available() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses
            .Where(a => Private(a.Address) && a.PrefixLength > 0)
            .Select(a => new Lan(a.Address, a.IPv4Mask, n.Name)))
        .OrderBy(x => x.Address.GetAddressBytes()[0] == 169)
        .ThenBy(x => x.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("vEthernet"))
        .ToArray();

    public IPAddress Broadcast
    {
        get
        {
            var address = Address.GetAddressBytes();
            var mask = Mask.GetAddressBytes();
            for (int i = 0; i < address.Length; i++) address[i] |= (byte)~mask[i];
            return new IPAddress(address);
        }
    }

    public bool Contains(IPAddress peer)
    {
        if (IPAddress.IsLoopback(Address)) return peer.Equals(Address);
        if (!Private(peer) || Address.Equals(peer)) return false;
        var a = Address.GetAddressBytes();
        var b = peer.GetAddressBytes();
        var mask = Mask.GetAddressBytes();
        for (int i = 0; i < 4; i++)
            if ((a[i] & mask[i]) != (b[i] & mask[i])) return false;
        return true;
    }
}

internal sealed class Link(SslStream control, SslStream video, IPAddress peer, SslStream? exchange = null,
    SslStream? audio = null) : IDisposable
{
    public readonly SslStream Control = control;
    public readonly SslStream Video = video;
    public readonly SslStream? Exchange = exchange;
    public readonly SslStream? Audio = audio;
    public readonly IPAddress Peer = peer;

    public void Dispose()
    {
        Control.Dispose();
        Video.Dispose();
        Exchange?.Dispose();
        Audio?.Dispose();
    }

    public static string Identity(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    public static X509Certificate2 NewCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=LocalFurtherCtrl", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Windows Schannel needs a provider-backed key. Import with the default
        // lifetime so disposing the certificate releases the temporary key.
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        try { return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static async Task Expect(Stream stream, byte[] expected, CancellationToken ct)
    {
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual, ct);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new AuthenticationException("会话连接不匹配，请刷新设备列表。");
    }

    private static SslStream Wrap(TcpClient tcp, RemoteCertificateValidationCallback? verify = null)
    {
        tcp.NoDelay = true;
        return new SslStream(tcp.GetStream(), false, verify);
    }

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        return timeout;
    }

    // No typed codes. Each running instance announces its temporary TLS
    // certificate hash in this subnet. Neither side trusts a saved IP alone.
    public static async Task<Link> Listen(Lan lan, X509Certificate2 identity, Func<IPAddress,string?> lookup,
        CancellationToken ct, bool sound, int port = Lan.Port, Action<int>? ready = null)
    {
        using var listener = new TcpListener(lan.Address, port);
        listener.Start(4);
        ready?.Invoke(((IPEndPoint)listener.LocalEndpoint).Port);
        while (true)
        {
            var tcp = await listener.AcceptTcpClientAsync(ct);
            var peer = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
            if (!lan.Contains(peer)) { tcp.Dispose(); continue; }
            using var timeout = Deadline(ct);
            var token = timeout.Token;
            SslStream? control = null, video = null, exchange = null, audio = null;
            try
            {
                control = Wrap(tcp, (_, leaf, _, _) => leaf != null && Identity(leaf) == lookup(peer));
                await control.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity, ClientCertificateRequired = true, AllowTlsResume = false
                }, token);
                await Expect(control, "LFC6"u8.ToArray(), token);
                byte[] flags = new byte[1];
                await control.ReadExactlyAsync(flags, token);
                bool withAudio = sound && flags[0] == 1;
                await control.WriteAsync(new byte[] { withAudio ? (byte)1 : (byte)0 }, token);
                // Additional streams must come from the same endpoint and
                // present separate tickets delivered over mutual TLS.
                async Task<SslStream> Join()
                {
                    var ticket = RandomNumberGenerator.GetBytes(32);
                    await control.WriteAsync(ticket, token);
                    while (true)
                    {
                        var socket = await listener.AcceptTcpClientAsync(token);
                        if (!peer.Equals(((IPEndPoint)socket.Client.RemoteEndPoint!).Address))
                        { socket.Dispose(); continue; }
                        var stream = Wrap(socket);
                        try
                        {
                            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = identity }, token);
                            await Expect(stream, ticket, token);
                            await stream.WriteAsync("LFC1"u8.ToArray(), token);
                            return stream;
                        }
                        catch { stream.Dispose(); throw; }
                    }
                }
                video = await Join();
                exchange = await Join();
                if (withAudio) audio = await Join();
                return new Link(control, video, peer, exchange, audio);
            }
            catch (Exception e) when (e is IOException or SocketException or AuthenticationException or OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("Pairing: {0}", e);
                tcp.Dispose();
                audio?.Dispose();
                exchange?.Dispose();
                control?.Dispose();
                video?.Dispose();
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    public static async Task<Link> Connect(Lan lan, X509Certificate2 identity, DevicePeer device,
        CancellationToken ct, bool sound, int port = Lan.Port)
    {
        var peer = device.Address;
        if (!lan.Contains(peer)) throw new ArgumentException("请选择同一局域网的设备。");
        using var timeout = Deadline(ct);
        var token = timeout.Token;
        var tcp = new TcpClient(new IPEndPoint(lan.Address, 0));
        using var cleanup = token.Register(tcp.Dispose);
        SslStream? control = null, video = null, exchange = null, audio = null;
        try
        {
            await tcp.ConnectAsync(peer, port, token);
            control = Wrap(tcp, (_, leaf, _, _) => leaf != null && Identity(leaf) == device.Fingerprint);
            await control.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "LocalFurtherCtrl", ClientCertificates = new X509CertificateCollection { identity },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity, AllowTlsResume = false
            }, token);
            var cert = control.RemoteCertificate!;
            await control.WriteAsync("LFC6"u8.ToArray(), token);
            byte[] flags = [sound ? (byte)1 : (byte)0];
            await control.WriteAsync(flags, token);
            await control.ReadExactlyAsync(flags, token);
            bool withAudio = sound && flags[0] == 1;
            async Task<SslStream> Join()
            {
                var ticket = new byte[32];
                await control.ReadExactlyAsync(ticket, token);
                var socket = new TcpClient(new IPEndPoint(lan.Address, 0));
                SslStream? stream = null;
                try
                {
                    await socket.ConnectAsync(peer, port, token);
                    stream = Wrap(socket, (_, leaf, _, _) => cert.Equals(leaf));
                    await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "LocalFurtherCtrl" }, token);
                    await stream.WriteAsync(ticket, token);
                    await Expect(stream, "LFC1"u8.ToArray(), token);
                    return stream;
                }
                catch { stream?.Dispose(); socket.Dispose(); throw; }
            }
            video = await Join();
            exchange = await Join();
            if (withAudio) audio = await Join();
            return new Link(control, video, peer, exchange, audio);
        }
        catch
        {
            tcp.Dispose();
            audio?.Dispose();
            exchange?.Dispose();
            control?.Dispose();
            video?.Dispose();
            if (!ct.IsCancellationRequested && token.IsCancellationRequested) throw new TimeoutException("连接超时，请检查共享状态和专用网络防火墙。");
            throw;
        }
    }
}
