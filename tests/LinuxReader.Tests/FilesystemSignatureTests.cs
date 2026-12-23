using System.Text;
using LinuxReader.Core.Partitions;

namespace LinuxReader.Tests;

public class FilesystemSignatureTests
{
    [Fact]
    public void Detect_IdentifiesLuksXfsBtrfsNtfsExFatAndFat32()
    {
        // LUKS v2
        byte[] luks = new byte[512];
        new byte[] { 0x4C, 0x55, 0x4B, 0x53, 0xBA, 0xBE, 0x00, 0x02 }.CopyTo(luks, 0);
        Assert.Equal("LUKS v2 (Encrypted)", FilesystemSignatureDetector.Detect(new MemoryStream(luks), 0));

        // XFS
        byte[] xfs = new byte[512];
        Encoding.ASCII.GetBytes("XFSB").CopyTo(xfs, 0);
        Assert.Equal("XFS", FilesystemSignatureDetector.Detect(new MemoryStream(xfs), 0));

        // Btrfs at 0x10040
        byte[] btrfs = new byte[0x10050];
        Encoding.ASCII.GetBytes("_BHRfS_M").CopyTo(btrfs, 0x10040);
        Assert.Equal("Btrfs", FilesystemSignatureDetector.Detect(new MemoryStream(btrfs), 0));

        // NTFS at offset 3
        byte[] ntfs = new byte[512];
        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(ntfs, 3);
        Assert.Equal("NTFS", FilesystemSignatureDetector.Detect(new MemoryStream(ntfs), 0));

        // exFAT at offset 3
        byte[] exfat = new byte[512];
        Encoding.ASCII.GetBytes("EXFAT   ").CopyTo(exfat, 3);
        Assert.Equal("exFAT", FilesystemSignatureDetector.Detect(new MemoryStream(exfat), 0));

        // FAT32 at offset 0x52
        byte[] fat32 = new byte[512];
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(fat32, 0x52);
        Assert.Equal("FAT32", FilesystemSignatureDetector.Detect(new MemoryStream(fat32), 0));

        // Empty/unknown
        Assert.Null(FilesystemSignatureDetector.Detect(new MemoryStream(new byte[512]), 0));
    }
}
