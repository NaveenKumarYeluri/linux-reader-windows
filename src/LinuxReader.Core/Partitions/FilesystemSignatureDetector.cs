using System.Buffers.Binary;
using System.Text;

namespace LinuxReader.Core.Partitions;

/// <summary>
/// Read-only magic-byte detector for common Linux, encrypted, and Windows filesystems.
/// </summary>
public static class FilesystemSignatureDetector
{
    private static readonly byte[] LuksMagic = [0x4C, 0x55, 0x4B, 0x53, 0xBA, 0xBE]; // "LUKS\xba\xbe"
    private static readonly byte[] XfsMagic = "XFSB"u8.ToArray();
    private static readonly byte[] BtrfsMagic = "_BHRfS_M"u8.ToArray();
    private static readonly byte[] NtfsMagic = "NTFS    "u8.ToArray();
    private static readonly byte[] ExFatMagic = "EXFAT   "u8.ToArray();
    private static readonly byte[] Fat32Magic = "FAT32   "u8.ToArray();
    private static readonly byte[] Fat16Magic = "FAT16   "u8.ToArray();
    private static readonly byte[] Fat12Magic = "FAT12   "u8.ToArray();

    /// <summary>
    /// Probes well-known header offsets relative to <paramref name="partitionStartOffset"/> and returns
    /// a descriptive filesystem name (or <see langword="null"/> if unrecognized).
    /// </summary>
    public static string? Detect(Stream stream, long partitionStartOffset)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> buf = stackalloc byte[8];

        if (TryReadAt(stream, partitionStartOffset, buf[..8]))
        {
            if (buf[..6].SequenceEqual(LuksMagic))
            {
                ushort version = BinaryPrimitives.ReadUInt16BigEndian(buf[6..8]);
                return version is 1 or 2 ? $"LUKS v{version} (Encrypted)" : "LUKS (Encrypted)";
            }

            if (buf[..4].SequenceEqual(XfsMagic))
                return "XFS";
        }

        if (TryReadAt(stream, partitionStartOffset + 3, buf[..8]))
        {
            if (buf.SequenceEqual(NtfsMagic))
                return "NTFS";
            if (buf.SequenceEqual(ExFatMagic))
                return "exFAT";
        }

        if (TryReadAt(stream, partitionStartOffset + 0x52, buf[..8]) && buf.SequenceEqual(Fat32Magic))
            return "FAT32";

        if (TryReadAt(stream, partitionStartOffset + 0x36, buf[..8]))
        {
            if (buf.SequenceEqual(Fat16Magic))
                return "FAT16";
            if (buf.SequenceEqual(Fat12Magic))
                return "FAT12";
        }

        if (TryReadAt(stream, partitionStartOffset + 0x10040, buf[..8]) && buf.SequenceEqual(BtrfsMagic))
            return "Btrfs";

        return null;
    }

    private static bool TryReadAt(Stream stream, long offset, Span<byte> destination)
    {
        if (offset < 0 || offset + destination.Length > stream.Length)
            return false;

        stream.Seek(offset, SeekOrigin.Begin);
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read <= 0)
                return false;
            totalRead += read;
        }
        return true;
    }
}
