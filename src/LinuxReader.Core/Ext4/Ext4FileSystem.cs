using System.Text;

namespace LinuxReader.Core.Ext4;

public sealed class Ext4FileSystem : IDisposable
{
    private const int MaxBlockGroups = 1_048_576;
    private const long MaxDirectoryBytes = 64L * 1024 * 1024;

    private readonly Stream _stream;
    private readonly Ext4Superblock _superblock;
    private readonly List<Ext4BlockGroupDescriptor> _blockGroups;
    private readonly Ext4BlockReader _blockReader;
    private bool _disposed;

    public Ext4Superblock Superblock => _superblock;
    public uint BlockSize => _superblock.BlockSize;

    private Ext4FileSystem(Stream stream, Ext4Superblock superblock, List<Ext4BlockGroupDescriptor> blockGroups)
    {
        _stream = stream;
        _superblock = superblock;
        _blockGroups = blockGroups;
        _blockReader = new Ext4BlockReader(stream, superblock.BlockSize);
    }

    public static Ext4FileSystem Open(Stream partitionStream)
    {
        ArgumentNullException.ThrowIfNull(partitionStream);

        if (!Ext4Superblock.TryRead(partitionStream, 0, out var sb) || !sb.IsValid)
        {
            throw new InvalidOperationException("Not a valid Ext2/Ext3/Ext4 filesystem (magic mismatch).");
        }

        // Calculate number of block groups with overflow & sanity guards
        ulong numGroups64 = ((sb.BlocksCount - 1) / sb.BlocksPerGroup) + 1;
        if (numGroups64 == 0 || numGroups64 > MaxBlockGroups)
        {
            throw new InvalidDataException($"Invalid Ext4 block group count: {numGroups64}");
        }
        uint numGroups = (uint)numGroups64;
        int descSize = sb.DescriptorSize;

        // Block group descriptor table starts immediately after the superblock block
        ulong bgdtBlock = (ulong)sb.FirstDataBlock + 1;
        if (bgdtBlock > (ulong)(partitionStream.Length / sb.BlockSize))
        {
            throw new EndOfStreamException("Block group descriptor table offset is outside partition bounds.");
        }
        long bgdtOffset = (long)(bgdtBlock * sb.BlockSize);
        long bgdtBytes = (long)numGroups * descSize;
        if (bgdtBytes <= 0 || bgdtBytes > partitionStream.Length - bgdtOffset)
        {
            throw new EndOfStreamException("Unable to read entire block group descriptor table.");
        }

        byte[] bgdtBuffer = new byte[bgdtBytes];
        partitionStream.Seek(bgdtOffset, SeekOrigin.Begin);
        int read = partitionStream.Read(bgdtBuffer, 0, bgdtBuffer.Length);
        if (read < bgdtBuffer.Length)
        {
            throw new EndOfStreamException("Unable to read entire block group descriptor table.");
        }

        var blockGroups = new List<Ext4BlockGroupDescriptor>((int)numGroups);
        for (uint i = 0; i < numGroups; i++)
        {
            int offset = (int)(i * descSize);
            blockGroups.Add(Ext4BlockGroupDescriptor.Parse(bgdtBuffer, offset, descSize, i));
        }

        return new Ext4FileSystem(partitionStream, sb, blockGroups);
    }

    public Ext4Inode GetRootInode()
    {
        return GetInode(Ext4Inode.ROOT_INODE);
    }

    public Ext4Inode GetInode(uint inodeNumber)
    {
        EnsureNotDisposed();

        if (inodeNumber == 0 || inodeNumber > _superblock.InodesCount)
        {
            throw new ArgumentOutOfRangeException(nameof(inodeNumber), $"Invalid inode number: {inodeNumber}");
        }

        uint group = (inodeNumber - 1) / _superblock.InodesPerGroup;
        uint index = (inodeNumber - 1) % _superblock.InodesPerGroup;

        if (group >= _blockGroups.Count)
        {
            throw new InvalidOperationException($"Inode {inodeNumber} belongs to non-existent group {group}");
        }

        var bg = _blockGroups[(int)group];
        if (bg.InodeTableBlock > (ulong)(_stream.Length / _superblock.BlockSize))
        {
            throw new EndOfStreamException($"Inode table block {bg.InodeTableBlock} is outside partition bounds.");
        }

        long tableOffset = (long)(bg.InodeTableBlock * _superblock.BlockSize);
        long entryOffset = (long)index * _superblock.InodeSize;
        if (entryOffset < 0 || entryOffset > _stream.Length - tableOffset ||
            _superblock.InodeSize > _stream.Length - tableOffset - entryOffset)
        {
            throw new EndOfStreamException($"Inode {inodeNumber} offset is outside partition bounds.");
        }
        long offset = tableOffset + entryOffset;

        byte[] buffer = new byte[_superblock.InodeSize];
        lock (_stream)
        {
            _stream.Seek(offset, SeekOrigin.Begin);
            int r = _stream.Read(buffer, 0, _superblock.InodeSize);
            if (r < _superblock.InodeSize)
            {
                throw new EndOfStreamException($"Failed to read inode {inodeNumber} at offset {offset}");
            }
        }

        return Ext4Inode.Parse(buffer, 0, _superblock.InodeSize, inodeNumber);
    }

    public List<Ext4Item> ListDirectory(Ext4Inode dirInode, string parentPath = "")
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(dirInode);

        if (!dirInode.IsDirectory)
        {
            throw new InvalidOperationException($"Inode {dirInode.InodeNumber} is not a directory.");
        }

        var extents = _blockReader.GetExtents(dirInode);
        using var dirStream = new Ext4FileStream(_stream, _superblock.BlockSize, dirInode, extents);

        if (dirStream.Length < 0 || dirStream.Length > MaxDirectoryBytes)
        {
            throw new InvalidDataException($"Directory inode {dirInode.InodeNumber} size ({dirStream.Length} bytes) exceeds safety limit.");
        }

        byte[] dirData = new byte[dirStream.Length];
        int read = dirStream.Read(dirData, 0, dirData.Length);

        var entries = Ext4DirectoryReader.ParseEntries(dirData);
        var items = new List<Ext4Item>();

        string cleanParent = parentPath.TrimEnd('/');

        foreach (var entry in entries)
        {
            // Skip self and parent directory navigation entries in listing
            if (entry.Name == "." || entry.Name == "..")
            {
                continue;
            }

            try
            {
                var childInode = GetInode(entry.InodeNumber);
                string itemPath = $"{cleanParent}/{entry.Name}";

                string? symlinkTarget = null;
                if (childInode.IsSymlink)
                {
                    symlinkTarget = ReadSymlinkTarget(childInode);
                }

                items.Add(new Ext4Item
                {
                    Name = entry.Name,
                    FullPath = itemPath,
                    InodeNumber = entry.InodeNumber,
                    Inode = childInode,
                    SymlinkTarget = symlinkTarget
                });
            }
            catch
            {
                // Gracefully ignore corrupt child inodes
            }
        }

        // Sort: directories first, then alphabetical
        items.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return items;
    }

    public List<Ext4Item> ListDirectory(string path)
    {
        var inode = ResolvePath(path);
        if (inode == null)
        {
            throw new DirectoryNotFoundException($"Directory not found: {path}");
        }
        return ListDirectory(inode, path);
    }

    public List<Ext4Item> Search(
        string basePath,
        string query,
        bool recursive,
        int maxResults = 2000,
        CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        if (maxResults <= 0) return new List<Ext4Item>();

        var startInode = ResolvePath(basePath);
        if (startInode == null || !startInode.IsDirectory)
        {
            throw new DirectoryNotFoundException($"Directory not found: {basePath}");
        }

        string normalizedStart = string.IsNullOrWhiteSpace(basePath) ? "/" : basePath;
        string trimmedQuery = query?.Trim() ?? string.Empty;

        if (!recursive)
        {
            var items = ListDirectory(startInode, normalizedStart);
            return string.IsNullOrEmpty(trimmedQuery)
                ? items.Take(maxResults).ToList()
                : items.Where(i => i.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)).Take(maxResults).ToList();
        }

        var results = new List<Ext4Item>();
        var queue = new Queue<(Ext4Inode Inode, string Path)>();
        var visited = new HashSet<uint>();

        if (visited.Add(startInode.InodeNumber))
        {
            queue.Enqueue((startInode, normalizedStart));
        }

        while (queue.Count > 0 && results.Count < maxResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (dirInode, dirPath) = queue.Dequeue();

            List<Ext4Item> children;
            try
            {
                children = ListDirectory(dirInode, dirPath);
            }
            catch
            {
                continue;
            }

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(trimmedQuery) ||
                    child.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(child);
                    if (results.Count >= maxResults) break;
                }

                if (child.IsDirectory && visited.Add(child.InodeNumber))
                {
                    queue.Enqueue((child.Inode, child.FullPath));
                }
            }
        }

        return results;
    }

    public Ext4Inode? ResolvePath(string path)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return GetRootInode();
        }

        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = GetRootInode();

        foreach (var segment in segments)
        {
            if (!current.IsDirectory)
            {
                return null;
            }

            var children = ListDirectory(current);
            var match = children.FirstOrDefault(c => string.Equals(c.Name, segment, StringComparison.Ordinal));
            if (match == null)
            {
                return null;
            }

            current = match.Inode;
        }

        return current;
    }

    public Stream OpenFile(Ext4Inode fileInode)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(fileInode);

        var extents = _blockReader.GetExtents(fileInode);
        return new Ext4FileStream(_stream, _superblock.BlockSize, fileInode, extents);
    }

    public Stream OpenFile(string path)
    {
        var inode = ResolvePath(path);
        if (inode == null || !inode.IsRegularFile)
        {
            throw new FileNotFoundException($"File not found: {path}", path);
        }

        return OpenFile(inode);
    }

    public string ReadSymlinkTarget(Ext4Inode symlinkInode)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(symlinkInode);

        if (!symlinkInode.IsSymlink)
        {
            return string.Empty;
        }

        // Fast symlink: path length < 60 bytes stored directly in BlockData
        if (symlinkInode.Size < 60)
        {
            int len = (int)Math.Min((ulong)symlinkInode.BlockData.Length, symlinkInode.Size);
            return Encoding.UTF8.GetString(symlinkInode.BlockData, 0, len);
        }

        // Slow symlink: read from file stream
        using var s = OpenFile(symlinkInode);
        using var reader = new StreamReader(s, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Safely extracts a file from the Linux filesystem to the Windows destination.
    /// Preserves original modification timestamps. Strictly read-only on the source.
    /// </summary>
    public void ExtractFile(Ext4Inode fileInode, string destinationWindowsPath)
        => ExtractFile(fileInode, destinationWindowsPath, bytesCopiedProgress: null, CancellationToken.None);

    public void ExtractFile(
        Ext4Inode fileInode,
        string destinationWindowsPath,
        IProgress<long>? bytesCopiedProgress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(fileInode);
        ArgumentNullException.ThrowIfNull(destinationWindowsPath);

        string? dir = Path.GetDirectoryName(destinationWindowsPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        try
        {
            using (var sourceStream = OpenFile(fileInode))
            using (var destStream = new FileStream(destinationWindowsPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[64 * 1024];
                long totalCopied = 0;
                int read;
                while ((read = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    destStream.Write(buffer, 0, read);
                    totalCopied += read;
                    bytesCopiedProgress?.Report(totalCopied);
                }
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (File.Exists(destinationWindowsPath)) File.Delete(destinationWindowsPath);
            }
            catch
            {
                // Ignore cleanup failure
            }
            throw;
        }

        // Set modification time
        try
        {
            File.SetLastWriteTimeUtc(destinationWindowsPath, fileInode.ModificationTime.UtcDateTime);
        }
        catch
        {
            // Ignore if OS does not allow setting time on certain destinations
        }
    }

    /// <summary>
    /// Safely extracts an entire directory hierarchy into a Windows folder.
    /// </summary>
    public void ExtractDirectory(
        Ext4Inode dirInode,
        string destinationWindowsFolder,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(dirInode);
        ArgumentNullException.ThrowIfNull(destinationWindowsFolder);

        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(destinationWindowsFolder))
        {
            Directory.CreateDirectory(destinationWindowsFolder);
        }

        var items = ListDirectory(dirInode);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destPath = Path.Combine(destinationWindowsFolder, Ext4TransferPlan.SanitizeWindowsName(item.Name));

            if (item.IsDirectory)
            {
                progress?.Report($"Creating directory {item.Name}...");
                ExtractDirectory(item.Inode, destPath, progress, cancellationToken);
            }
            else if (item.IsRegularFile)
            {
                progress?.Report($"Extracting {item.Name} ({item.FormattedSize})...");
                ExtractFile(item.Inode, destPath, bytesCopiedProgress: null, cancellationToken);
            }
        }
    }

    public void ExtractTransferPlan(
        Ext4TransferPlan plan,
        string destinationRootFolder,
        IProgress<Ext4TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destinationRootFolder);

        string fullRoot = Path.GetFullPath(destinationRootFolder);
        Directory.CreateDirectory(fullRoot);

        ulong completedFileBytes = 0;
        int totalEntries = plan.Entries.Count;

        for (int i = 0; i < totalEntries; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = plan.Entries[i];
            string destPath = EnsurePathInsideRoot(fullRoot, entry.RelativePath);

            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(destPath);
                progress?.Report(new Ext4TransferProgress(i + 1, totalEntries, completedFileBytes, plan.TotalBytes, entry.FileName));
            }
            else
            {
                ulong baseBytes = completedFileBytes;
                ulong lastReportedBytes = baseBytes;
                IProgress<long>? fileProgress = progress == null
                    ? null
                    : new DirectProgress<long>(copied =>
                    {
                        ulong current = baseBytes + (ulong)copied;
                        if (current - lastReportedBytes >= 256 * 1024)
                        {
                            lastReportedBytes = current;
                            progress.Report(new Ext4TransferProgress(i + 1, totalEntries, current, plan.TotalBytes, entry.FileName));
                        }
                    });

                ExtractFile(entry.SourceItem.Inode, destPath, fileProgress, cancellationToken);
                completedFileBytes += entry.Size;
                progress?.Report(new Ext4TransferProgress(i + 1, totalEntries, completedFileBytes, plan.TotalBytes, entry.FileName));
            }
        }
    }

    /// <summary>
    /// Streams all entries in <paramref name="plan"/> directly into a ZIP archive without staging temporary files.
    /// Removes the partial archive if canceled.
    /// </summary>
    public void ExtractTransferPlanToZip(
        Ext4TransferPlan plan,
        string destinationZipPath,
        IProgress<Ext4TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destinationZipPath);

        string? dir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        try
        {
            using var zipStream = new FileStream(destinationZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var archive = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: false);

            ulong completedFileBytes = 0;
            int totalEntries = plan.Entries.Count;
            byte[] buffer = new byte[64 * 1024];

            for (int i = 0; i < totalEntries; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = plan.Entries[i];
                string zipEntryName = ValidateAndNormalizeZipPath(entry.RelativePath);

                if (entry.IsDirectory)
                {
                    if (!zipEntryName.EndsWith('/'))
                        zipEntryName += "/";
                    var dirEntry = archive.CreateEntry(zipEntryName);
                    dirEntry.LastWriteTime = ClampZipTimestamp(entry.ModificationTime);
                    progress?.Report(new Ext4TransferProgress(i + 1, totalEntries, completedFileBytes, plan.TotalBytes, entry.FileName));
                }
                else
                {
                    var fileEntry = archive.CreateEntry(zipEntryName, System.IO.Compression.CompressionLevel.Optimal);
                    fileEntry.LastWriteTime = ClampZipTimestamp(entry.ModificationTime);

                    ulong baseBytes = completedFileBytes;
                    ulong lastReportedBytes = baseBytes;

                    using (var sourceStream = OpenFile(entry.SourceItem.Inode))
                    using (var entryStream = fileEntry.Open())
                    {
                        long copied = 0;
                        int read;
                        while ((read = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            entryStream.Write(buffer, 0, read);
                            copied += read;
                            ulong current = baseBytes + (ulong)copied;
                            if (progress != null && current - lastReportedBytes >= 256 * 1024)
                            {
                                lastReportedBytes = current;
                                progress.Report(new Ext4TransferProgress(i + 1, totalEntries, current, plan.TotalBytes, entry.FileName));
                            }
                        }
                    }

                    completedFileBytes += entry.Size;
                    progress?.Report(new Ext4TransferProgress(i + 1, totalEntries, completedFileBytes, plan.TotalBytes, entry.FileName));
                }
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (File.Exists(destinationZipPath)) File.Delete(destinationZipPath);
            }
            catch
            {
                // Ignore cleanup failure
            }
            throw;
        }
    }

    private static string EnsurePathInsideRoot(string fullRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException($"Blocked unsafe extraction path: '{relativePath}'");
        }

        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Blocked path traversal attempt: '{relativePath}'");
        }

        return combined;
    }

    private static string ValidateAndNormalizeZipPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException($"Blocked unsafe ZIP entry path: '{relativePath}'");
        }

        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s == ".." || s == "."))
        {
            throw new InvalidDataException($"Blocked unsafe ZIP entry path: '{relativePath}'");
        }

        return string.Join('/', segments);
    }

    private static DateTimeOffset ClampZipTimestamp(DateTimeOffset value)
    {
        var min = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var max = new DateTimeOffset(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private void EnsureNotDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Ext4FileSystem));
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
