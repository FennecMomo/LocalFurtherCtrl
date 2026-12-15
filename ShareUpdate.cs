using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalFurtherCtrl;

internal sealed class ShareUpdate : IDisposable
{
    internal const string Origin = "https://share.fennecmomo.top";
    internal const string Project = "localfurtherctrl";
    private const string Prefix = "/api/updates/" + Project + "/";
    private const long MaxSize = 256L * 1024 * 1024;
    internal static readonly Version Current = Version.Parse(typeof(ShareUpdate).Assembly
        .GetName().Version!.ToString(3));

    internal record Artifact(string FileName, string Url, string Sha256, long Size,
        string? Algorithm, string? FromVersion, string? BaseSha256);
    internal record Manifest(int SchemaVersion, string Project, string Platform,
        string Channel, string Version, Artifact Full, Artifact[]? Deltas);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(Origin), Timeout = Timeout.InfiniteTimeSpan };
    private readonly string _cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalFurtherCtrl", "updates", "windows-stable");
    private readonly Action<string,int> _progress;

    private readonly Control _owner;
    internal ShareUpdate(Control owner, Action<string,int> progress) => (_owner,_progress) = (owner,progress);
    public void Dispose() => _http.Dispose();

    private static Version Parse(string value)
    {
        if (!Version.TryParse(value, out var v) || v.Build < 0 || v.Revision != -1 || v.ToString() != value)
            throw new InvalidDataException("无法识别更新版本。");
        return v;
    }

    private static bool Valid(Artifact? part, string kind) =>
        part is { Size: > 0 and <= MaxSize, Sha256: not null, Url: not null } &&
        Regex.IsMatch(part.Sha256, @"\A[a-f0-9]{64}\z") &&
        Regex.IsMatch(part.Url, @"\A" + Prefix + @"releases/[a-zA-Z0-9_-]{1,96}/" + kind + @"\z");

    private static Version Check(Manifest m)
    {
        if (m.SchemaVersion != 1 || m.Project != Project || m.Platform != "windows" || m.Channel != "stable")
            throw new InvalidDataException("更新清单与本程序不匹配。");
        return Parse(m.Version);
    }

    private async Task<Manifest?> Latest(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, Prefix + "windows/stable/latest.json");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        var data = new byte[65537];
        int n = await input.ReadAtLeastAsync(data, data.Length, false, timeout.Token);
        if (n == data.Length) throw new InvalidDataException("清单超出大小限制。");
        return JsonSerializer.Deserialize<Manifest>(data.AsSpan(0,n), Json)
            ?? throw new InvalidDataException("未收到更新清单。");
    }

    // Persist the highest required release before downloading it. Going offline,
    // killing the installer or receiving a stale manifest must not unlock Home.
    internal async Task<Manifest?> Required(CancellationToken ct)
    {
        string path = Path.Combine(_cache, "required.json");
        Manifest? pending = null;
        if (File.Exists(path))
        {
            var known = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(path, ct), Json)
                ?? throw new InvalidDataException("本地更新记录无效。");
            if (Check(known) > Current) pending = known;
            else File.Delete(path);
        }
        Manifest? latest;
        try { latest = await Latest(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        { return pending; }
        if (latest == null) return pending;
        var next = Check(latest);
        if (next <= Current || (pending != null && next < Check(pending))) return pending;
        Directory.CreateDirectory(_cache);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        // Once a new requirement is observed, finish persisting it even on window close.
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(latest, Json));
        File.Move(temp, path, true);
        return latest;
    }

    private static string Digest(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static bool Matches(string path, Artifact item) =>
        File.Exists(path) && new FileInfo(path).Length == item.Size && Digest(path) == item.Sha256;

    private async Task<JsonElement> Signal(string path, object? body, int milliseconds, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(milliseconds);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        byte[] buffer = new byte[65537];
        int n = await input.ReadAtLeastAsync(buffer,buffer.Length,false,deadline.Token);
        if (n == buffer.Length) throw new InvalidDataException();
        return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0,n));
    }

    private async Task<bool> TryMirror(Artifact item, string path, string title, long offset, CancellationToken ct)
    {
        try
        {
            var status = await Signal("/api/relay/status",null,1800,ct);
            if (status.GetProperty("online").ValueKind != JsonValueKind.True) return false;
            using var peer = new SharePeer(_owner);
            // A previous WebView2 process can take ~5 s to release the profile.
            // The separate first-data deadline starts after setting the answer.
            string first = await peer.Read(9000,ct);
            if (!first.StartsWith("Ov=0",StringComparison.Ordinal)) return false;
            var segments = item.Url.Split('/');
            var reply = await Signal("/api/relay/update",new {
                slug = Project, release = segments[^2], part = segments[^1],
                hash = item.Sha256, offset, offer = first[1..]
            },6800,ct);
            string? answer = reply.GetProperty("answer").GetString();
            if (answer?.StartsWith("v=0",StringComparison.Ordinal) != true) return false;

            // Only this worker may append. Late browser messages cannot touch the file.
            using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                if (file.Length != offset) return false;
                peer.Send(answer);
                int timeout = 5000, last = -1;
                while (true)
                {
                    string message = await peer.Read(timeout,ct);
                    ct.ThrowIfCancellationRequested();
                    if (message == "end") break;
                    if (!message.StartsWith('B')) return false;
                    byte[] bytes = Convert.FromBase64String(message[1..]);
                    if (bytes.Length == 0 || offset + bytes.Length > item.Size) return false;
                    await file.WriteAsync(bytes,ct);
                    offset += bytes.Length;
                    timeout = 15000;
                    int percent = (int)(offset*100/item.Size);
                    if (percent != last) _progress(title,last=percent);
                }
            }
            if (offset != item.Size || !Matches(path,item)) return false;
            ct.ThrowIfCancellationRequested();
            peer.Send("verified");
            if (await peer.Read(1000,ct) == "ack") await Task.Delay(150,ct);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The mirror is optional, including on machines without WebView2.
            return false;
        }
    }

    private async Task<string> Download(Artifact item, string title, CancellationToken ct)
    {
        string path = Path.Combine(_cache, item.Sha256 + ".part");
        long offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        ct.ThrowIfCancellationRequested();
        if (offset >= item.Size)
        {
            if (Matches(path,item)) return path;
            File.Delete(path);
            offset = 0;
        }
        if (await TryMirror(item,path,title,offset,ct)) return path;
        ct.ThrowIfCancellationRequested();
        offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (offset >= item.Size)
        {
            if (Matches(path,item)) return path;
            File.Delete(path);
            offset = 0;
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool resumed = await DownloadHttps(item,path,title,offset,ct);
            ct.ThrowIfCancellationRequested();
            if (Matches(path,item)) return path;
            File.Delete(path);
            if (!resumed) throw new InvalidDataException("下载文件校验失败。");
            offset = 0; // One clean HTTPS attempt after a corrupt prefix.
        }
    }

    private async Task<bool> DownloadHttps(Artifact item, string path, string title, long offset, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(HttpMethod.Get, item.Url);
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == HttpStatusCode.OK) offset = 0;
        else if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentRange?.ToString() != $"bytes {offset}-{item.Size-1}/{item.Size}")
            throw new HttpRequestException($"下载失败，服务器返回 {(int)response.StatusCode}。");
        bool resumed = offset > 0;
        using (var source = await response.Content.ReadAsStreamAsync(deadline.Token))
        using (var file = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[65536];
            int last = -1;
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                int n = await source.ReadAsync(buffer,deadline.Token);
                if (n == 0) break;
                if (offset + n > item.Size) throw new InvalidDataException("下载数据超过声明的长度。");
                await file.WriteAsync(buffer.AsMemory(0,n),ct);
                offset += n;
                int percent = (int)(offset*100/item.Size);
                if (percent != last) _progress(title,last=percent);
            }
        }
        if (offset != item.Size) throw new IOException("下载中断，下次将从断点继续。");
        return resumed;
    }

    internal static void ApplyDelta(string original, string patch, string result, long size, CancellationToken ct)
    {
        using var baseline = File.OpenRead(original);
        using var gzip = new GZipStream(File.OpenRead(patch), CompressionMode.Decompress);
        using var output = new FileStream(result, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Span<byte> data = new byte[65536];
        gzip.ReadExactly(data[..4]);
        if (!data[..4].SequenceEqual("FAD1"u8)) throw new InvalidDataException();
        while (true)
        {
            int op = gzip.ReadByte();
            if (op == 0) break;
            if (op is not (1 or 2)) throw new InvalidDataException();
            long start = 0;
            if (op == 1)
            {
                gzip.ReadExactly(data[..8]);
                start = BinaryPrimitives.ReadInt64LittleEndian(data);
            }
            gzip.ReadExactly(data[..4]);
            int length = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (length <= 0 || length > size - output.Position || start < 0 ||
                op == 1 && start > baseline.Length-length) throw new InvalidDataException();
            Stream input = op == 1 ? baseline : gzip;
            if (op == 1) baseline.Position = start;
            while (length > 0)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(length, data.Length);
                input.ReadExactly(data[..n]);
                output.Write(data[..n]);
                length -= n;
            }
        }
        if (output.Position != size || gzip.ReadByte() != -1) throw new InvalidDataException();
    }

    internal async Task<string> Prepare(Manifest m, string exe, CancellationToken ct)
    {
        // Different instances of the portable app share this download directory.
        Directory.CreateDirectory(_cache);
        using var guard = new FileStream(Path.Combine(_cache,"prepare.lock"),FileMode.OpenOrCreate,
            FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
        if (!Valid(m.Full,"full")) throw new InvalidDataException("安装包信息无效。请重新检查更新。");
        string package = Path.Combine(_cache,m.Full.Sha256+".part");
        if (Matches(package,m.Full)) return package;
        foreach (var d in m.Deltas ?? [])
        {
            if (!Valid(d,"delta") || d.Algorithm != "fad1" || d.FromVersion != Current.ToString() ||
                d.Size >= m.Full.Size || d.BaseSha256 != Digest(exe)) continue;
            string merged = Path.Combine(_cache,Guid.NewGuid().ToString("N")+".merging");
            try
            {
                var patch = await Download(d,"正在下载差分补丁",ct);
                _progress("正在合并并校验更新",-1);
                ApplyDelta(exe,patch,merged,m.Full.Size,ct);
                if (!Matches(merged,m.Full)) throw new InvalidDataException();
                File.Move(merged,package,true);
                File.Delete(patch);
                return package;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
            { _progress("补丁不可用，改为下载完整包",-1); }
            finally { File.Delete(merged); }
            break;
        }
        return await Download(m.Full,"正在下载完整更新包",ct);
    }
}
