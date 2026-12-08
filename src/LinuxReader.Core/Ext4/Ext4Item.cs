using LinuxReader.Core.IO;

namespace LinuxReader.Core.Ext4;

public sealed class Ext4Item
{
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public uint InodeNumber { get; init; }
    public Ext4Inode Inode { get; init; } = null!;
    public bool IsDirectory => Inode.IsDirectory;
    public bool IsRegularFile => Inode.IsRegularFile;
    public bool IsSymlink => Inode.IsSymlink;
    public ulong Size => Inode.Size;
    public string FormattedSize => IsDirectory ? string.Empty : DeviceManager.FormatBytes((long)Size);
    public DateTimeOffset ModifiedTime => Inode.ModificationTime;
    public string Permissions => Inode.PermissionsString;
    public string FileTypeName => Inode.FileTypeName;
    public string? SymlinkTarget { get; set; }

    public override string ToString() => $"{FullPath} ({FileTypeName}, {FormattedSize})";
}

public enum Ext4SortColumn
{
    Name,
    Size,
    Permissions,
    Modified,
    Type
}

public static class Ext4ItemSorter
{
    public static List<Ext4Item> Sort(IEnumerable<Ext4Item> items, Ext4SortColumn column, bool ascending)
    {
        var list = items.ToList();
        list.Sort((a, b) =>
        {
            // Keep directories grouped before files for predictable browsing
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }

            int cmp = column switch
            {
                Ext4SortColumn.Size => a.Size.CompareTo(b.Size),
                Ext4SortColumn.Permissions => string.Compare(a.Permissions, b.Permissions, StringComparison.OrdinalIgnoreCase),
                Ext4SortColumn.Modified => a.ModifiedTime.CompareTo(b.ModifiedTime),
                Ext4SortColumn.Type => string.Compare(a.FileTypeName, b.FileTypeName, StringComparison.OrdinalIgnoreCase),
                _ => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
            };

            if (cmp == 0)
            {
                cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }

            return ascending ? cmp : -cmp;
        });

        return list;
    }

    public static string NormalizeLinuxPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return "/";
        }

        string replaced = rawPath.Trim().Replace('\\', '/');
        string[] segments = replaced.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(seg);
        }

        return stack.Count == 0 ? "/" : "/" + string.Join('/', stack);
    }
}
