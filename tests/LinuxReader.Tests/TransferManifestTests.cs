using System.Text;
using LinuxReader.Core;
using LinuxReader.Core.Ext4;
using LinuxReader.Core.IO;
using LinuxReader.Core.Partitions;
using Xunit;

namespace LinuxReader.Tests;

public class TransferManifestTests
{
    [Theory]
    [InlineData("normal.txt", "normal.txt")]
    [InlineData(".bashrc", ".bashrc")]
    [InlineData("a:b*c?d\"e<f>g|h", "a_b_c_d_e_f_g_h")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("lpt9.log", "_lpt9.log")]
    [InlineData("trailing. ", "trailing")]
    [InlineData("...", "_")]
    [InlineData("   ", "_")]
    public void SanitizeWindowsName_HandlesInvalidCharsReservedNamesAndDots(string input, string expected)
    {
        Assert.Equal(expected, Ext4TransferPlan.SanitizeWindowsName(input));
    }

    [Fact]
    public void DeduplicateName_ResolvesCaseInsensitiveCollisions_ForFilesDotfilesAndFolders()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Equal("readme.txt", Ext4TransferPlan.DeduplicateName("readme.txt", used, isDirectory: false));
        Assert.Equal("Readme (2).txt", Ext4TransferPlan.DeduplicateName("Readme.txt", used, isDirectory: false));
        Assert.Equal("README (3).TXT", Ext4TransferPlan.DeduplicateName("README.TXT", used, isDirectory: false));

        Assert.Equal(".bashrc", Ext4TransferPlan.DeduplicateName(".bashrc", used, isDirectory: false));
        Assert.Equal(".bashrc (2)", Ext4TransferPlan.DeduplicateName(".bashrc", used, isDirectory: false));

        Assert.Equal("docs", Ext4TransferPlan.DeduplicateName("docs", used, isDirectory: true));
        Assert.Equal("Docs (2)", Ext4TransferPlan.DeduplicateName("Docs", used, isDirectory: true));
    }

    [Fact]
    public void Build_FromSampleDiskImage_BuildsMultiSelectionAndRootTree()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"linux-transfer-test-{Guid.NewGuid():N}.img");
        try
        {
            SampleImageGenerator.GenerateSampleDiskImage(tempPath);
            using var diskStream = SafeDiskStream.OpenFileImage(tempPath);
            var partitions = PartitionScanner.Scan(diskStream);
            var linuxPart = partitions.First(p => p.IsLinux);
            using var partStream = new SubStream(diskStream, linuxPart.StartOffset, linuxPart.Length, leaveOpen: true);
            using var fs = Ext4FileSystem.Open(partStream);

            var rootItems = fs.ListDirectory("/");
            var plan = Ext4TransferPlan.Build(fs, rootItems, fs.Superblock.VolumeName);

            Assert.Equal(2, plan.FileCount);
            Assert.Equal(1, plan.DirectoryCount);
            Assert.Empty(plan.SkippedItems);
            Assert.Contains(plan.Entries, e => !e.IsDirectory && e.RelativePath == "welcome.txt");
            Assert.Contains(plan.Entries, e => e.IsDirectory && e.RelativePath == "etc");
            Assert.Contains(plan.Entries, e => !e.IsDirectory && e.RelativePath == @"etc\config.json");

            var topLevel = plan.GetTopLevelRelativePaths();
            Assert.Equal(2, topLevel.Count);
            Assert.Contains("welcome.txt", topLevel);
            Assert.Contains("etc", topLevel);

            // Verify root node drag uses volume name fallback
            var rootInode = fs.GetRootInode();
            var rootNodeItem = new Ext4Item
            {
                Name = "/",
                FullPath = "/",
                InodeNumber = rootInode.InodeNumber,
                Inode = rootInode
            };

            var rootPlan = Ext4TransferPlan.Build(fs, new[] { rootNodeItem }, fs.Superblock.VolumeName);
            Assert.Contains(rootPlan.Entries, e => e.IsDirectory && e.RelativePath == "LinuxDemoDisk");
            Assert.Contains(rootPlan.Entries, e => !e.IsDirectory && e.RelativePath == @"LinuxDemoDisk\welcome.txt");
            Assert.Contains(rootPlan.Entries, e => !e.IsDirectory && e.RelativePath == @"LinuxDemoDisk\etc\config.json");
            Assert.Equal(new[] { "LinuxDemoDisk" }, rootPlan.GetTopLevelRelativePaths());
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void Build_HandlesCaseCollisionsInvalidCharsEmptyDirsAndSymlinks()
    {
        byte[] fsBytes = BuildRichSyntheticExt4Image();
        using var stream = new MemoryStream(fsBytes);
        using var fs = Ext4FileSystem.Open(stream);

        var rootItems = fs.ListDirectory("/");

        // 1. Dragging root items resolves valid top-level symlinks, skips broken ones,
        //    skips nested symlinks inside subdirectories, and preserves empty directories & collisions
        var plan = Ext4TransferPlan.Build(fs, rootItems);

        Assert.Contains(plan.Entries, e => e.IsDirectory && e.RelativePath == "empty_dir");
        Assert.Contains(plan.Entries, e => e.IsDirectory && e.RelativePath == "sub");
        Assert.Contains(plan.Entries, e => !e.IsDirectory && e.RelativePath == "Report.txt");
        Assert.Contains(plan.Entries, e => !e.IsDirectory && e.RelativePath == "report (2).txt");
        Assert.Contains(plan.Entries, e => !e.IsDirectory && e.RelativePath == "a_b.txt");
        Assert.Contains(plan.Entries, e => !e.IsDirectory && e.RelativePath == "good_link");
        Assert.Contains(plan.SkippedItems, s => s.Contains("bad_link"));
        Assert.Contains(plan.SkippedItems, s => s.Contains("nested_link"));

        // 2. Directly dragging a valid symlink resolves to target file using symlink's name
        var goodLink = rootItems.Single(i => i.Name == "good_link");
        var goodLinkPlan = Ext4TransferPlan.Build(fs, new[] { goodLink });
        Assert.Single(goodLinkPlan.Entries);
        Assert.Equal("good_link", goodLinkPlan.Entries[0].RelativePath);
        Assert.False(goodLinkPlan.Entries[0].IsDirectory);

        using (var reader = new StreamReader(fs.OpenFile(goodLinkPlan.Entries[0].SourceItem.Inode), Encoding.UTF8))
        {
            Assert.Equal("UPPER_CONTENT", reader.ReadToEnd());
        }

        // 3. Directly dragging a broken symlink skips safely without throwing
        var badLink = rootItems.Single(i => i.Name == "bad_link");
        var badLinkPlan = Ext4TransferPlan.Build(fs, new[] { badLink });
        Assert.Empty(badLinkPlan.Entries);
        Assert.Single(badLinkPlan.SkippedItems);
    }

    [Fact]
    public void Build_ProtectsAgainstDirectoryCyclesAndExcessivePathLength()
    {
        byte[] fsBytes = BuildCyclicSyntheticExt4Image();
        using var stream = new MemoryStream(fsBytes);
        using var fs = Ext4FileSystem.Open(stream);

        var rootItems = fs.ListDirectory("/");
        var loopDir = rootItems.Single(i => i.Name == "loop_dir");

        // Must terminate safely even though loop_dir contains an entry pointing back to loop_dir's inode
        var cyclePlan = Ext4TransferPlan.Build(fs, new[] { loopDir });
        Assert.Single(cyclePlan.Entries);
        Assert.Contains(cyclePlan.SkippedItems, s => s.Contains("directory cycle"));

        // Path length limit check
        var longPlan = Ext4TransferPlan.Build(fs, new[] { loopDir }, maxRelativePathLength: 5);
        Assert.Empty(longPlan.Entries);
        Assert.Contains(longPlan.SkippedItems, s => s.Contains("exceeds 5 characters"));
    }

    private static byte[] BuildRichSyntheticExt4Image()
    {
        const uint blockSize = 1024;
        const uint totalBlocks = 64;
        byte[] fsBytes = new byte[totalBlocks * blockSize];

        WriteSuperblockAndBgdt(fsBytes, blockSize, totalBlocks);

        // Inodes:
        // #2 = / (data block 10)
        // #12 = /Report.txt (data block 11)
        // #13 = /report.txt (data block 12)
        // #14 = /a:b.txt (data block 13)
        // #15 = /empty_dir (data block 14)
        // #16 = /good_link -> /Report.txt (fast symlink)
        // #17 = /bad_link -> /does_not_exist (fast symlink)
        // #18 = /sub (data block 15)
        // #19 = /sub/nested_link -> /Report.txt (fast symlink)

        WriteExtentInode(fsBytes, blockSize, 2, (ushort)(Ext4Inode.S_IFDIR | 0x01ED), blockSize, 10);

        byte[] upperBytes = Encoding.UTF8.GetBytes("UPPER_CONTENT");
        WriteExtentInode(fsBytes, blockSize, 12, (ushort)(Ext4Inode.S_IFREG | 0x01A4), (uint)upperBytes.Length, 11);
        upperBytes.CopyTo(fsBytes, 11 * (int)blockSize);

        byte[] lowerBytes = Encoding.UTF8.GetBytes("lower_content");
        WriteExtentInode(fsBytes, blockSize, 13, (ushort)(Ext4Inode.S_IFREG | 0x01A4), (uint)lowerBytes.Length, 12);
        lowerBytes.CopyTo(fsBytes, 12 * (int)blockSize);

        byte[] colonBytes = Encoding.UTF8.GetBytes("colon");
        WriteExtentInode(fsBytes, blockSize, 14, (ushort)(Ext4Inode.S_IFREG | 0x01A4), (uint)colonBytes.Length, 13);
        colonBytes.CopyTo(fsBytes, 13 * (int)blockSize);

        WriteExtentInode(fsBytes, blockSize, 15, (ushort)(Ext4Inode.S_IFDIR | 0x01ED), blockSize, 14);
        WriteFastSymlinkInode(fsBytes, blockSize, 16, "/Report.txt");
        WriteFastSymlinkInode(fsBytes, blockSize, 17, "/does_not_exist");
        WriteExtentInode(fsBytes, blockSize, 18, (ushort)(Ext4Inode.S_IFDIR | 0x01ED), blockSize, 15);
        WriteFastSymlinkInode(fsBytes, blockSize, 19, "/Report.txt");

        // Block 10: root directory entries
        WriteDirEntries(fsBytes, 10 * (int)blockSize, (int)blockSize, new (uint Inode, byte Type, string Name)[]
        {
            (2, 2, "."),
            (2, 2, ".."),
            (12, 1, "Report.txt"),
            (13, 1, "report.txt"),
            (14, 1, "a:b.txt"),
            (15, 2, "empty_dir"),
            (16, 7, "good_link"),
            (17, 7, "bad_link"),
            (18, 2, "sub")
        });

        // Block 14: empty_dir entries (only . and ..)
        WriteDirEntries(fsBytes, 14 * (int)blockSize, (int)blockSize, new (uint Inode, byte Type, string Name)[]
        {
            (15, 2, "."),
            (2, 2, "..")
        });

        // Block 15: sub directory entries (contains nested symlink)
        WriteDirEntries(fsBytes, 15 * (int)blockSize, (int)blockSize, new (uint Inode, byte Type, string Name)[]
        {
            (18, 2, "."),
            (2, 2, ".."),
            (19, 7, "nested_link")
        });

        return fsBytes;
    }

    private static byte[] BuildCyclicSyntheticExt4Image()
    {
        const uint blockSize = 1024;
        const uint totalBlocks = 64;
        byte[] fsBytes = new byte[totalBlocks * blockSize];

        WriteSuperblockAndBgdt(fsBytes, blockSize, totalBlocks);

        // #2 = / (block 10), #12 = /loop_dir (block 11)
        WriteExtentInode(fsBytes, blockSize, 2, (ushort)(Ext4Inode.S_IFDIR | 0x01ED), blockSize, 10);
        WriteExtentInode(fsBytes, blockSize, 12, (ushort)(Ext4Inode.S_IFDIR | 0x01ED), blockSize, 11);

        WriteDirEntries(fsBytes, 10 * (int)blockSize, (int)blockSize, new (uint Inode, byte Type, string Name)[]
        {
            (2, 2, "."),
            (2, 2, ".."),
            (12, 2, "loop_dir")
        });

        // loop_dir has a child entry named "self_cycle" pointing back to inode #12
        WriteDirEntries(fsBytes, 11 * (int)blockSize, (int)blockSize, new (uint Inode, byte Type, string Name)[]
        {
            (12, 2, "."),
            (2, 2, ".."),
            (12, 2, "self_cycle")
        });

        return fsBytes;
    }

    private static void WriteSuperblockAndBgdt(byte[] fsBytes, uint blockSize, uint totalBlocks)
    {
        int sbOffset = (int)blockSize;
        BitConverter.GetBytes(Ext4Superblock.EXT4_MAGIC).CopyTo(fsBytes, sbOffset + 56);
        BitConverter.GetBytes(32u).CopyTo(fsBytes, sbOffset + 0);
        BitConverter.GetBytes(totalBlocks).CopyTo(fsBytes, sbOffset + 4);
        BitConverter.GetBytes(1u).CopyTo(fsBytes, sbOffset + 20);
        BitConverter.GetBytes(0u).CopyTo(fsBytes, sbOffset + 24);
        BitConverter.GetBytes(totalBlocks).CopyTo(fsBytes, sbOffset + 32);
        BitConverter.GetBytes(32u).CopyTo(fsBytes, sbOffset + 40);
        BitConverter.GetBytes((ushort)128).CopyTo(fsBytes, sbOffset + 88);
        BitConverter.GetBytes(Ext4Superblock.INCOMPAT_EXTENTS | Ext4Superblock.INCOMPAT_FILETYPE).CopyTo(fsBytes, sbOffset + 96);

        int bgOffset = 2 * (int)blockSize;
        BitConverter.GetBytes(5u).CopyTo(fsBytes, bgOffset + 8); // inode table at block 5
    }

    private static void WriteExtentInode(byte[] fsBytes, uint blockSize, uint inodeNumber, ushort mode, uint size, uint dataBlock)
    {
        int inodeOffset = 5 * (int)blockSize + (int)(inodeNumber - 1) * 128;
        BitConverter.GetBytes(mode).CopyTo(fsBytes, inodeOffset + 0);
        BitConverter.GetBytes(size).CopyTo(fsBytes, inodeOffset + 4);
        BitConverter.GetBytes(Ext4Inode.EXT4_EXTENTS_FL).CopyTo(fsBytes, inodeOffset + 32);

        int extOffset = inodeOffset + 40;
        BitConverter.GetBytes((ushort)0xF30A).CopyTo(fsBytes, extOffset + 0);
        BitConverter.GetBytes((ushort)1).CopyTo(fsBytes, extOffset + 2);
        BitConverter.GetBytes((ushort)4).CopyTo(fsBytes, extOffset + 4);
        BitConverter.GetBytes(0u).CopyTo(fsBytes, extOffset + 12);
        BitConverter.GetBytes((ushort)1).CopyTo(fsBytes, extOffset + 16);
        BitConverter.GetBytes(dataBlock).CopyTo(fsBytes, extOffset + 20);
    }

    private static void WriteFastSymlinkInode(byte[] fsBytes, uint blockSize, uint inodeNumber, string target)
    {
        byte[] targetBytes = Encoding.UTF8.GetBytes(target);
        int inodeOffset = 5 * (int)blockSize + (int)(inodeNumber - 1) * 128;
        BitConverter.GetBytes((ushort)(Ext4Inode.S_IFLNK | 0x01FF)).CopyTo(fsBytes, inodeOffset + 0);
        BitConverter.GetBytes((uint)targetBytes.Length).CopyTo(fsBytes, inodeOffset + 4);
        targetBytes.CopyTo(fsBytes, inodeOffset + 40);
    }

    private static void WriteDirEntries(byte[] fsBytes, int blockOffset, int blockSize, (uint Inode, byte Type, string Name)[] entries)
    {
        int cursor = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            byte[] nameBytes = Encoding.UTF8.GetBytes(entry.Name);
            int minLen = ((8 + nameBytes.Length + 3) / 4) * 4;
            ushort recLen = (i == entries.Length - 1) ? (ushort)(blockSize - cursor) : (ushort)minLen;

            int entryOffset = blockOffset + cursor;
            BitConverter.GetBytes(entry.Inode).CopyTo(fsBytes, entryOffset + 0);
            BitConverter.GetBytes(recLen).CopyTo(fsBytes, entryOffset + 4);
            fsBytes[entryOffset + 6] = (byte)nameBytes.Length;
            fsBytes[entryOffset + 7] = entry.Type;
            nameBytes.CopyTo(fsBytes, entryOffset + 8);

            cursor += recLen;
        }
    }
}
