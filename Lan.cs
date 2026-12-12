using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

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
        .SelectMany(n => n.GetIPProperties().UnicastAddresses
            .Where(a => Private(a.Address) && a.PrefixLength > 0)
            .Select(a => new Lan(a.Address, a.IPv4Mask, n.Name)))
        .OrderBy(x => x.Address.GetAddressBytes()[0] == 169)
        .ThenBy(x => x.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("vEthernet"))
        .ToArray();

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
    // Advertise support inside the authenticated challenge. Older viewers
    // answer with role 1 and still join just the control and video streams.
    private static ReadOnlySpan<byte> ExchangeMarker => "LFC-X01!"u8;
    private static ReadOnlySpan<byte> AudioMarker => "AU01"u8;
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

    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public static string GenerateCode() => RandomNumberGenerator.GetString(Alphabet, 12);
    public static string CleanCode(string text) =>
        text.Trim().Replace("-", "").Replace(" ", "").ToUpperInvariant();

    private static X509Certificate2 NewCertificate()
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

    // Additional sockets are pinned to the same certificate and each requires
    // its own random ticket delivered over the authenticated control channel.
    private static byte[] Proof(string code, X509Certificate cert, byte[] nonce, byte role)
    {
        byte[] binding = [.. "LFC1"u8, role, .. cert.GetCertHash(HashAlgorithmName.SHA256), .. nonce];
        return HMACSHA256.HashData(Encoding.ASCII.GetBytes(code), binding);
    }

    private static async Task Expect(Stream stream, byte[] expected, CancellationToken ct)
    {
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual, ct);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new AuthenticationException("连接码不匹配，请核对被控电脑显示的连接码。");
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

    public static async Task<Link> Listen(Lan lan, string code, Action<string> status,
        CancellationToken ct, int port = Lan.Port, Action<int>? ready = null, bool sound = false)
    {
        using var cert = NewCertificate();
        using var listener = new TcpListener(lan.Address, port);
        listener.Start(4);
        ready?.Invoke(((IPEndPoint)listener.LocalEndpoint).Port);
        status("已开启共享，等待另一台电脑连接。");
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
                control = Wrap(tcp);
                await control.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
                var nonce = RandomNumberGenerator.GetBytes(32);
                ExchangeMarker.CopyTo(nonce);
                if (sound) AudioMarker.CopyTo(nonce.AsSpan(ExchangeMarker.Length));
                await control.WriteAsync(nonce, token);
                var answer = new byte[32];
                await control.ReadExactlyAsync(answer, token);
                // Role pairs 1/2, 3/4, 5/6 cover basic, exchange and exchange+audio.
                bool withAudio = sound && CryptographicOperations.FixedTimeEquals(answer, Proof(code, cert, nonce, 5));
                bool sharing = withAudio || CryptographicOperations.FixedTimeEquals(answer, Proof(code, cert, nonce, 3));
                if (!sharing && !CryptographicOperations.FixedTimeEquals(answer, Proof(code, cert, nonce, 1)))
                    throw new AuthenticationException("连接码不匹配，请核对被控电脑显示的连接码。");
                await control.WriteAsync(Proof(code, cert, nonce, (byte)(withAudio ? 6 : sharing ? 4 : 2)), token);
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
                            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
                            await Expect(stream, ticket, token);
                            await stream.WriteAsync("LFC1"u8.ToArray(), token);
                            return stream;
                        }
                        catch { stream.Dispose(); throw; }
                    }
                }
                video = await Join();
                if (sharing) exchange = await Join();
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
                status("配对未完成，仍在等待连接。请核对地址和连接码。");
            }
        }
    }

    public static async Task<Link> Connect(Lan lan, IPAddress peer, string code,
        CancellationToken ct, int port = Lan.Port, bool sound = false)
    {
        if (!lan.Contains(peer)) throw new ArgumentException("请选择与目标在同一网段的网卡。");
        if (code.Length != 12 || code.Any(c => !Alphabet.Contains(c))) throw new ArgumentException("请输入完整的 12 位连接码。");
        using var timeout = Deadline(ct);
        var token = timeout.Token;
        var tcp = new TcpClient(new IPEndPoint(lan.Address, 0));
        using var cleanup = token.Register(tcp.Dispose);
        SslStream? control = null, video = null, exchange = null, audio = null;
        try
        {
            await tcp.ConnectAsync(peer, port, token);
            // No data other than the certificate-bound proof is sent until the peer proves the code.
            control = Wrap(tcp, (_, cert, _, _) => cert != null);
            await control.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "LocalFurtherCtrl" }, token);
            var cert = control.RemoteCertificate!;
            var nonce = new byte[32];
            await control.ReadExactlyAsync(nonce, token);
            bool sharing = nonce.AsSpan().StartsWith(ExchangeMarker);
            bool withAudio = sound && sharing && nonce.AsSpan(ExchangeMarker.Length).StartsWith(AudioMarker);
            byte role = (byte)(withAudio ? 5 : sharing ? 3 : 1);
            await control.WriteAsync(Proof(code, cert, nonce, role), token);
            try { await Expect(control, Proof(code, cert, nonce, (byte)(role + 1)), token); }
            catch (IOException) { throw new AuthenticationException("配对失败，请核对连接码。"); }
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
            if (sharing) exchange = await Join();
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
