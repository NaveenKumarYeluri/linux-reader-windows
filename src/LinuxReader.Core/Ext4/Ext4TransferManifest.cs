using System.Text;

namespace LinuxReader.Core.Ext4;

public sealed record Ext4TransferEntry(
    string RelativePath,
    string FileName,
    Ext4Item SourceItem,
    bool IsDirectory,
    ulong Size,
    DateTimeOffset CreationTime,
    DateTimeOffset AccessTime,
    DateTimeOffset ModificationTime);

public sealed record Ext4TransferProgress(
    int ProcessedEntries,
    int TotalEntries,
    ulong CopiedBytes,
    ulong TotalBytes,
    string CurrentName);

public sealed class Ext4TransferPlan
{
    public const int ShellMaxRelativePathLength = 259;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public IReadOnlyList<Ext4TransferEntry> Entries { get; }
    public IReadOnlyList<string> SkippedItems { get; }
    public int FileCount { get; }
    public int DirectoryCount { get; }
    public ulong TotalBytes { get; }

    public IReadOnlyList<string> GetTopLevelRelativePaths()
    {
        return Entries
            .Select(e => e.RelativePath)
            .Where(p => !p.Contains('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private Ext4TransferPlan(
        IReadOnlyList<Ext4TransferEntry> entries,
        IReadOnlyList<string> skippedItems,
        int fileCount,
        int directoryCount,
        ulong totalBytes)
    {
        Entries = entries;
        SkippedItems = skippedItems;
        FileCount = fileCount;
        DirectoryCount = directoryCount;
        TotalBytes = totalBytes;
    }

    public static Ext4TransferPlan Build(
        Ext4FileSystem fileSystem,
        IEnumerable<Ext4Item> selectedItems,
        string? rootFallbackName = null,
        int maxRelativePathLength = ShellMaxRelativePathLength)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(selectedItems);

        var entries = new List<Ext4TransferEntry>();
        var skipped = new List<string>();
        var rootUsedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int fileCount = 0;
        int directoryCount = 0;
        ulong totalBytes = 0;

        foreach (var rawItem in selectedItems)
        {
            if (rawItem == null) continue;

            var item = rawItem;
            if (item.IsSymlink)
            {
                var resolved = TryResolveSymlink(fileSystem, item);
                if (resolved == null)
                {
                    skipped.Add($"{item.Name} (broken or external symlink)");
                    continue;
                }
                item = resolved;
            }

            if (!item.IsDirectory && !item.IsRegularFile)
            {
                skipped.Add($"{item.Name} ({item.FileTypeName})");
                continue;
            }

            string rawName = (string.IsNullOrWhiteSpace(item.Name) || item.Name == "/")
                ? (string.IsNullOrWhiteSpace(rootFallbackName) ? "LinuxRoot" : rootFallbackName)
                : item.Name;

            string safeName = DeduplicateName(SanitizeWindowsName(rawName), rootUsedNames, item.IsDirectory);
            if (safeName.Length > maxRelativePathLength)
            {
                skipped.Add($"{item.FullPath} (path exceeds {maxRelativePathLength} characters)");
                continue;
            }

            if (item.IsDirectory)
            {
                var activeAncestors = new HashSet<uint>();
                AddDirectoryRecursive(
                    fileSystem,
                    item,
                    safeName,
                    safeName,
                    maxRelativePathLength,
                    activeAncestors,
                    entries,
                    skipped,
                    ref fileCount,
                    ref directoryCount,
                    ref totalBytes);
            }
            else
            {
                entries.Add(CreateEntry(safeName, safeName, item));
                fileCount++;
                totalBytes += item.Size;
            }
        }

        return new Ext4TransferPlan(entries, skipped, fileCount, directoryCount, totalBytes);
    }

    private static void AddDirectoryRecursive(
        Ext4FileSystem fileSystem,
        Ext4Item dirItem,
        string relativePath,
        string safeDirName,
        int maxRelativePathLength,
        HashSet<uint> activeAncestors,
        List<Ext4TransferEntry> entries,
        List<string> skipped,
        ref int fileCount,
        ref int directoryCount,
        ref ulong totalBytes)
    {
        if (!activeAncestors.Add(dirItem.InodeNumber))
        {
            skipped.Add($"{dirItem.FullPath} (directory cycle)");
            return;
        }

        try
        {
            entries.Add(CreateEntry(relativePath, safeDirName, dirItem));
            directoryCount++;

            List<Ext4Item> children;
            try
            {
                children = fileSystem.ListDirectory(dirItem.Inode, dirItem.FullPath);
            }
            catch (Exception ex)
            {
                skipped.Add($"{dirItem.FullPath} ({ex.Message})");
                return;
            }

            var usedChildNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var child in children)
            {
                if (!child.IsDirectory && !child.IsRegularFile)
                {
                    skipped.Add($"{child.FullPath} ({child.FileTypeName})");
                    continue;
                }

                string childSafeName = DeduplicateName(SanitizeWindowsName(child.Name), usedChildNames, child.IsDirectory);
                string childRelativePath = $"{relativePath}\\{childSafeName}";

                if (childRelativePath.Length > maxRelativePathLength)
                {
                    skipped.Add($"{child.FullPath} (path exceeds {maxRelativePathLength} characters)");
                    continue;
                }

                if (child.IsDirectory)
                {
                    AddDirectoryRecursive(
                        fileSystem,
                        child,
                        childRelativePath,
                        childSafeName,
                        maxRelativePathLength,
                        activeAncestors,
                        entries,
                        skipped,
                        ref fileCount,
                        ref directoryCount,
                        ref totalBytes);
                }
                else
                {
                    entries.Add(CreateEntry(childRelativePath, childSafeName, child));
                    fileCount++;
                    totalBytes += child.Size;
                }
            }
        }
        finally
        {
            activeAncestors.Remove(dirItem.InodeNumber);
        }
    }

    private static Ext4TransferEntry CreateEntry(string relativePath, string fileName, Ext4Item item)
    {
        return new Ext4TransferEntry(
            RelativePath: relativePath,
            FileName: fileName,
            SourceItem: item,
            IsDirectory: item.IsDirectory,
            Size: item.IsDirectory ? 0UL : item.Size,
            CreationTime: item.Inode.ChangeTime,
            AccessTime: item.Inode.AccessTime,
            ModificationTime: item.ModifiedTime);
    }

    private static Ext4Item? TryResolveSymlink(Ext4FileSystem fileSystem, Ext4Item symlinkItem)
    {
        const int maxHops = 16;
        var visitedInodes = new HashSet<uint> { symlinkItem.InodeNumber };

        string currentFullPath = symlinkItem.FullPath;
        Ext4Inode currentInode = symlinkItem.Inode;
        string? target = symlinkItem.SymlinkTarget;

        for (int hop = 0; hop < maxHops; hop++)
        {
            target ??= fileSystem.ReadSymlinkTarget(currentInode);
            if (string.IsNullOrWhiteSpace(target))
            {
                return null;
            }

            string resolvedPath = NormalizePosixTarget(currentFullPath, target);
            Ext4Inode? nextInode = fileSystem.ResolvePath(resolvedPath);
            if (nextInode == null)
            {
                return null;
            }

            if (!nextInode.IsSymlink)
            {
                return new Ext4Item
                {
                    Name = symlinkItem.Name,
                    FullPath = resolvedPath,
                    InodeNumber = nextInode.InodeNumber,
                    Inode = nextInode
                };
            }

            if (!visitedInodes.Add(nextInode.InodeNumber))
            {
                return null;
            }

            currentFullPath = resolvedPath;
            currentInode = nextInode;
            target = null;
        }

        return null;
    }

    private static string NormalizePosixTarget(string linkFullPath, string target)
    {
        var stack = new List<string>();

        if (!target.StartsWith('/'))
        {
            int lastSlash = linkFullPath.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? linkFullPath[..lastSlash] : "/";
            foreach (string seg in parentDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                stack.Add(seg);
            }
        }

        foreach (string seg in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }
            if (seg == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                continue;
            }
            stack.Add(seg);
        }

        return "/" + string.Join('/', stack);
    }

    public static string SanitizeWindowsName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "_";
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalidChars.Contains(c) ? '_' : c);
        }

        string sanitized = sb.ToString().TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(sanitized))
        {
            sanitized = "_";
        }

        int dotIndex = sanitized.IndexOf('.');
        string stem = dotIndex >= 0 ? sanitized[..dotIndex] : sanitized;
        if (ReservedDeviceNames.Contains(stem))
        {
            sanitized = "_" + sanitized;
        }

        return sanitized;
    }

    public static string DeduplicateName(string candidate, HashSet<string> usedNames, bool isDirectory)
    {
        if (usedNames.Add(candidate))
        {
            return candidate;
        }

        string stem;
        string ext;
        if (isDirectory)
        {
            stem = candidate;
            ext = string.Empty;
        }
        else
        {
            int lastDot = candidate.LastIndexOf('.');
            if (lastDot > 0)
            {
                stem = candidate[..lastDot];
                ext = candidate[lastDot..];
            }
            else
            {
                stem = candidate;
                ext = string.Empty;
            }
        }

        int counter = 2;
        while (true)
        {
            string next = $"{stem} ({counter}){ext}";
            if (usedNames.Add(next))
            {
                return next;
            }
            counter++;
        }
    }
}
