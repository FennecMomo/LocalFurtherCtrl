namespace LocalFurtherCtrl;

internal sealed record DropOffer(int X, int Y, bool Pull);
internal sealed record FileEntry(string Name, long Size);

// Only the destination computer resolves the folder. Entries contain relative
// names, and children may only use directories created for this drop.
internal sealed class FileDropBatch(string destination) : IDisposable
{
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = Path.GetFullPath(destination)
    };
    private FileStream? _stream;
    private string? _temporary, _final;
    private long _remaining;
    public int Count { get; private set; }
    public string Root => _folders[""];

    public static IEnumerable<(string Path, FileEntry Item)> List(IEnumerable<string> sources)
    {
        var top = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in sources)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (string.IsNullOrWhiteSpace(name)) throw new IOException("不能传输整个驱动器。");
            string leaf = name;
            for (int n = 2; !top.Add(leaf); n++) leaf = Suffix(name, n);
            foreach (var item in Walk(path, leaf)) yield return item;
        }
    }

    private static IEnumerable<(string, FileEntry)> Walk(string source, string name)
    {
        var attributes = File.GetAttributes(source);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("无法复制链接或重解析点。");
        if ((attributes & FileAttributes.Directory) == 0)
        {
            yield return (source, new(name, new FileInfo(source).Length));
            yield break;
        }
        yield return (source, new(name, -1));
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
            foreach (var child in Walk(path, name + "/" + Path.GetFileName(path))) yield return child;
    }

    private static string Suffix(string leaf, int n) =>
        $"{Path.GetFileNameWithoutExtension(leaf)} ({n}){Path.GetExtension(leaf)}";

    private static string Free(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        var candidate = fullPath;
        for (int n = 2; File.Exists(candidate) || Directory.Exists(candidate); n++)
            candidate = Path.Combine(Path.GetDirectoryName(fullPath)!, Suffix(name, n));
        return candidate;
    }

    public void Open(FileEntry entry)
    {
        if (_stream != null || entry.Size < -1 || string.IsNullOrEmpty(entry.Name)) throw new InvalidDataException();
        int separator = entry.Name.LastIndexOf('/');
        string parent = separator < 0 ? "" : entry.Name[..separator];
        string leaf = entry.Name[(separator + 1)..];
        if (separator == 0 || !_folders.TryGetValue(parent, out var directory) ||
            string.IsNullOrWhiteSpace(leaf) || leaf.EndsWith('.') || leaf.EndsWith(' ') ||
            leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (parent.Length != 0 && File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException("文件名或目标目录无效。");
        string output = Free(Path.Combine(directory, leaf));
        if (entry.Size == -1)
        {
            _folders.Add(entry.Name, Directory.CreateDirectory(output).FullName);
            Count++;
            return;
        }
        var temp = Path.Combine(directory, $".lfc-{Guid.NewGuid():N}.part");
        _stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        _temporary = temp;
        _final = output;
        _remaining = entry.Size;
    }

    public async ValueTask Write(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (_stream == null || bytes.Length > _remaining) throw new InvalidDataException();
        await _stream.WriteAsync(bytes, token);
        _remaining -= bytes.Length;
    }

    public void Commit()
    {
        if (_stream == null || _remaining != 0) throw new InvalidDataException("未完整接收文件。");
        _stream.Dispose();
        _stream = null;
        File.Move(_temporary!, Free(_final!));
        _temporary = _final = null;
        Count++;
    }

    public void Complete()
    {
        if (_stream != null || Count == 0) throw new InvalidDataException("文件传输未完成。");
    }

    public void Dispose()
    {
        try { _stream?.Dispose(); }
        finally
        {
            if (_temporary != null)
                try { File.Delete(_temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
