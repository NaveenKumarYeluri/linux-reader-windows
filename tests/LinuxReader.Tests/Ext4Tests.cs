using System.Text;
using LinuxReader.Core.Ext4;
using Xunit;

namespace LinuxReader.Tests;

public class Ext4Tests
{
    [Fact]
    public void Superblock_ValidatesMagicAndParsesFields()
    {
        byte[] disk = new byte[4096];
        int sbOffset = 1024;

        // Magic 0xEF53 at offset 56
        BitConverter.GetBytes(Ext4Superblock.EXT4_MAGIC).CopyTo(disk, sbOffset + 56);
        // Inodes count: 1000 at offset 0
        BitConverter.GetBytes(1000u).CopyTo(disk, sbOffset + 0);
        // Blocks count lo: 8000 at offset 4
        BitConverter.GetBytes(8000u).CopyTo(disk, sbOffset + 4);
        // Log block size: 2 (1024 << 2 = 4096) at offset 24
        BitConverter.GetBytes(2u).CopyTo(disk, sbOffset + 24);
        // Blocks per group: 32768 at offset 32
        BitConverter.GetBytes(32768u).CopyTo(disk, sbOffset + 32);
        // Inodes per group: 8192 at offset 40
        BitConverter.GetBytes(8192u).CopyTo(disk, sbOffset + 40);
        // Inode size: 256 at offset 88
        BitConverter.GetBytes((ushort)256).CopyTo(disk, sbOffset + 88);
        // Volume name at offset 120
        Encoding.ASCII.GetBytes("UbuntuRoot").CopyTo(disk, sbOffset + 120);

        using var stream = new MemoryStream(disk);
        bool success = Ext4Superblock.TryRead(stream, 0, out var sb);

        Assert.True(success);
        Assert.True(sb.IsValid);
        Assert.Equal(4096u, sb.BlockSize);
        Assert.Equal(1000u, sb.InodesCount);
        Assert.Equal(8000ul, sb.BlocksCount);
        Assert.Equal(256, sb.InodeSize);
        Assert.Equal("UbuntuRoot", sb.VolumeName);
    }

    [Fact]
    public void Inode_ParsesPermissionsAndTypes()
    {
        byte[] inodeData = new byte[128];
        // Directory 0x4000 | 0755 (rwxr-xr-x)
        ushort dirMode = 0x4000 | 0x01ED;
        BitConverter.GetBytes(dirMode).CopyTo(inodeData, 0);
        BitConverter.GetBytes(4096u).CopyTo(inodeData, 4); // Size = 4096

        var inode = Ext4Inode.Parse(inodeData, 0, 128, 2);

        Assert.True(inode.IsDirectory);
        Assert.False(inode.IsRegularFile);
        Assert.Equal(4096ul, inode.Size);
        Assert.Equal("drwxr-xr-x", inode.PermissionsString);

        // Regular file 0x8000 | 0644 (rw-r--r--)
        ushort fileMode = 0x8000 | 0x01A4;
        BitConverter.GetBytes(fileMode).CopyTo(inodeData, 0);
        BitConverter.GetBytes(12345u).CopyTo(inodeData, 4);

        var fileInode = Ext4Inode.Parse(inodeData, 0, 128, 12);

        Assert.False(fileInode.IsDirectory);
        Assert.True(fileInode.IsRegularFile);
        Assert.Equal(12345ul, fileInode.Size);
        Assert.Equal("-rw-r--r--", fileInode.PermissionsString);
    }

    [Fact]
    public void EndToEnd_SyntheticExt4Filesystem_MountsAndExtractsFile()
    {
        uint blockSize = 1024;
        uint totalBlocks = 64;
        byte[] fsBytes = new byte[totalBlocks * blockSize];

        // 1. Superblock at block 1 (byte 1024)
        int sbOffset = (int)blockSize;
        BitConverter.GetBytes(Ext4Superblock.EXT4_MAGIC).CopyTo(fsBytes, sbOffset + 56);
        BitConverter.GetBytes(32u).CopyTo(fsBytes, sbOffset + 0);  // inodes count
        BitConverter.GetBytes(totalBlocks).CopyTo(fsBytes, sbOffset + 4); // blocks count
        BitConverter.GetBytes(1u).CopyTo(fsBytes, sbOffset + 20); // first data block = 1
        BitConverter.GetBytes(0u).CopyTo(fsBytes, sbOffset + 24); // log block size = 0 (1024 B)
        BitConverter.GetBytes(totalBlocks).CopyTo(fsBytes, sbOffset + 32); // blocks per group
        BitConverter.GetBytes(32u).CopyTo(fsBytes, sbOffset + 40); // inodes per group
        BitConverter.GetBytes((ushort)128).CopyTo(fsBytes, sbOffset + 88); // inode size
        BitConverter.GetBytes(Ext4Superblock.INCOMPAT_EXTENTS | Ext4Superblock.INCOMPAT_FILETYPE).CopyTo(fsBytes, sbOffset + 96);
        Encoding.ASCII.GetBytes("TestExt4").CopyTo(fsBytes, sbOffset + 120);

        // 2. Block Group Descriptor at block 2 (byte 2048)
        int bgOffset = 2 * (int)blockSize;
        BitConverter.GetBytes(5u).CopyTo(fsBytes, bgOffset + 8); // bg_inode_table_lo = block 5

        // Inode Table is at block 5 (byte 5120)
        int inodeTableOffset = 5 * (int)blockSize;

        // 3. Root Inode (Inode #2) is at index 1: offset = 5120 + 1 * 128 = 5248
        int rootInodeOffset = inodeTableOffset + 1 * 128;
        BitConverter.GetBytes((ushort)(0x4000 | 0x01ED)).CopyTo(fsBytes, rootInodeOffset + 0); // Directory
        BitConverter.GetBytes(blockSize).CopyTo(fsBytes, rootInodeOffset + 4); // Size = 1024
        BitConverter.GetBytes(Ext4Inode.EXT4_EXTENTS_FL).CopyTo(fsBytes, rootInodeOffset + 32); // Use extents

        // Root Inode Extents: block 10 holds directory entries
        int rootExtentOffset = rootInodeOffset + 40;
        BitConverter.GetBytes((ushort)0xF30A).CopyTo(fsBytes, rootExtentOffset + 0); // magic
        BitConverter.GetBytes((ushort)1).CopyTo(fsBytes, rootExtentOffset + 2);      // 1 entry
        BitConverter.GetBytes((ushort)4).CopyTo(fsBytes, rootExtentOffset + 4);      // max 4
        BitConverter.GetBytes((ushort)0).CopyTo(fsBytes, rootExtentOffset + 6);      // depth 0
        // Leaf extent: logical 0, len 1, physical block 10
        BitConverter.GetBytes(0u).CopyTo(fsBytes, rootExtentOffset + 12);
        BitConverter.GetBytes((ushort)1).CopyTo(fsBytes, rootExtentOffset + 16);
        BitConverter.GetBytes(10u).CopyTo(fsBytes, rootExtentOffset + 20);

        // 4. File Inode (Inode #12) is at index 11: offset = 5120 + 11 * 128 = 6528
        string testContent = "Hello Linux from Windows!";
        byte[] contentBytes = Encoding.UTF8.GetBytes(testContent);

        int fileInodeOffset = inodeTableOffset + 11 * 128;
        BitConverter.GetBytes((ushort)(0x8000 | 0x01A4)).CopyTo(fsBytes, fileInodeOffset + 0); // Regular file
        BitConverter.GetBytes((uint)contentBytes.Length).CopyTo(fsBytes, fileInodeOffset + 4); // File size
        BitConverter.GetBytes(Ext4Inode.EXT4_EXTENTS_FL).CopyTo(fsBytes, fileInodeOffset + 32);

        // File Inode Extents: block 11 holds file content
        int fileExtentOffset = fileInodeOffset + 40;
        BitConverter.GetBytes((ushort)0xF30A).CopyTo(fsBytes, fileExtentOffset + 0);
        BitConverter.GetBytes((ushort)1).CopyTo(fsBytes, fileExtentOffset + 2);
        BitConverter.GetBytes((ushort)4).CopyTo(fsBytes, fileExtentOffset + 4);
        BitConverter.GetBytes((ushort)0).CopyTo(fsBytes, fileExtentOffset + 6);
        // Leaf extent: logical 0, len 1, physical block 11
        BitConverter.GetBytes(0u).CopyTo(fsBytes, fileExtentOffset + 12);
        BitConverter.GetBytes((ushort)1).CopyTo(fsBytes, fileExtentOffset + 16);
        BitConverter.GetBytes(11u).CopyTo(fsBytes, fileExtentOffset + 20);

        // 5. Root Directory Data at block 10 (byte 10240)
        int dirDataOffset = 10 * (int)blockSize;
        // Entry 1: "." (inode 2, rec_len 12, name_len 1, type 2)
        BitConverter.GetBytes(2u).CopyTo(fsBytes, dirDataOffset + 0);
        BitConverter.GetBytes((ushort)12).CopyTo(fsBytes, dirDataOffset + 4);
        fsBytes[dirDataOffset + 6] = 1;
        fsBytes[dirDataOffset + 7] = 2;
        fsBytes[dirDataOffset + 8] = (byte)'.';

        // Entry 2: ".." (inode 2, rec_len 12, name_len 2, type 2)
        int e2 = dirDataOffset + 12;
        BitConverter.GetBytes(2u).CopyTo(fsBytes, e2 + 0);
        BitConverter.GetBytes((ushort)12).CopyTo(fsBytes, e2 + 4);
        fsBytes[e2 + 6] = 2;
        fsBytes[e2 + 7] = 2;
        fsBytes[e2 + 8] = (byte)'.';
        fsBytes[e2 + 9] = (byte)'.';

        // Entry 3: "hello.txt" (inode 12, rec_len = 1024 - 24 = 1000, name_len 9, type 1)
        int e3 = dirDataOffset + 24;
        BitConverter.GetBytes(12u).CopyTo(fsBytes, e3 + 0);
        BitConverter.GetBytes((ushort)1000).CopyTo(fsBytes, e3 + 4);
        fsBytes[e3 + 6] = 9;
        fsBytes[e3 + 7] = 1; // regular file
        Encoding.UTF8.GetBytes("hello.txt").CopyTo(fsBytes, e3 + 8);

        // 6. File Content Data at block 11 (byte 11264)
        int fileDataOffset = 11 * (int)blockSize;
        contentBytes.CopyTo(fsBytes, fileDataOffset);

        // --- Now run tests on this synthetic disk stream ---
        using var stream = new MemoryStream(fsBytes);
        using var fs = Ext4FileSystem.Open(stream);

        Assert.Equal("TestExt4", fs.Superblock.VolumeName);
        Assert.Equal(1024u, fs.BlockSize);

        // Test directory listing
        var items = fs.ListDirectory("/");
        Assert.Single(items);
        Assert.Equal("hello.txt", items[0].Name);
        Assert.True(items[0].IsRegularFile);
        Assert.Equal((ulong)contentBytes.Length, items[0].Size);

        // Test reading file content
        using (var fileStream = fs.OpenFile(items[0].Inode))
        using (var reader = new StreamReader(fileStream, Encoding.UTF8))
        {
            string readText = reader.ReadToEnd();
            Assert.Equal(testContent, readText);
        }

        // Test extracting file to Windows temp folder
        string tempExtractedFile = Path.Combine(Path.GetTempPath(), $"linux_test_{Guid.NewGuid():N}.txt");
        try
        {
            fs.ExtractFile(items[0].Inode, tempExtractedFile);
            Assert.True(File.Exists(tempExtractedFile));
            string extractedText = File.ReadAllText(tempExtractedFile);
            Assert.Equal(testContent, extractedText);
        }
        finally
        {
            if (File.Exists(tempExtractedFile))
            {
                File.Delete(tempExtractedFile);
            }
        }
    }

    [Fact]
    public void LegacyIndirectBlocks_ParsesDirectSingleDoubleAndTripleIndirect()
    {
        const uint blockSize = 1024;
        byte[] disk = new byte[64 * blockSize];

        // Logical blocks mapped across all 4 legacy indirection levels (pointersPerBlock = 256):
        // - Direct [0] -> physical block 10
        // - Single indirect i_block[12] = block 20; entry [3] (logical 12 + 3 = 15) -> physical block 11
        // - Double indirect i_block[13] = block 21; entry [1] -> block 22; entry [2] (logical 268 + 256 + 2 = 526) -> physical block 12
        // - Triple indirect i_block[14] = block 23; entry [0] -> block 24; entry [1] -> block 25; entry [3] (logical 65804 + 256 + 3 = 66063) -> physical block 13

        byte[] blockData = new byte[60];
        BitConverter.GetBytes(10u).CopyTo(blockData, 0);   // Direct 0
        BitConverter.GetBytes(20u).CopyTo(blockData, 48);  // Single indirect
        BitConverter.GetBytes(21u).CopyTo(blockData, 52);  // Double indirect
        BitConverter.GetBytes(23u).CopyTo(blockData, 56);  // Triple indirect

        BitConverter.GetBytes(11u).CopyTo(disk, 20 * (int)blockSize + 3 * 4);
        BitConverter.GetBytes(22u).CopyTo(disk, 21 * (int)blockSize + 1 * 4);
        BitConverter.GetBytes(12u).CopyTo(disk, 22 * (int)blockSize + 2 * 4);
        BitConverter.GetBytes(24u).CopyTo(disk, 23 * (int)blockSize + 0 * 4);
        BitConverter.GetBytes(25u).CopyTo(disk, 24 * (int)blockSize + 1 * 4);
        BitConverter.GetBytes(13u).CopyTo(disk, 25 * (int)blockSize + 3 * 4);

        Encoding.ASCII.GetBytes("DIRECT").CopyTo(disk, 10 * (int)blockSize);
        Encoding.ASCII.GetBytes("SINGLE").CopyTo(disk, 11 * (int)blockSize);
        Encoding.ASCII.GetBytes("DOUBLE").CopyTo(disk, 12 * (int)blockSize);
        Encoding.ASCII.GetBytes("TRIPLE").CopyTo(disk, 13 * (int)blockSize);

        ulong fileSize = 66064UL * blockSize;
        var inode = new Ext4Inode
        {
            InodeNumber = 42,
            Mode = (ushort)(Ext4Inode.S_IFREG | 0x01A4),
            Size = fileSize,
            Flags = 0, // Legacy direct/indirect block pointers
            BlockData = blockData
        };

        using var diskStream = new MemoryStream(disk);
        var reader = new Ext4BlockReader(diskStream, blockSize);
        var extents = reader.GetExtents(inode);

        Assert.Equal(4, extents.Count);
        Assert.Equal(new Ext4ExtentRange(0, 10, 1), extents[0]);
        Assert.Equal(new Ext4ExtentRange(15, 11, 1), extents[1]);
        Assert.Equal(new Ext4ExtentRange(526, 12, 1), extents[2]);
        Assert.Equal(new Ext4ExtentRange(66063, 13, 1), extents[3]);

        using var fileStream = new Ext4FileStream(diskStream, blockSize, inode, extents);
        byte[] buf = new byte[6];

        fileStream.Seek(0, SeekOrigin.Begin);
        Assert.Equal(6, fileStream.Read(buf, 0, 6));
        Assert.Equal("DIRECT", Encoding.ASCII.GetString(buf));

        // Sparse hole at logical block 5
        fileStream.Seek(5L * blockSize, SeekOrigin.Begin);
        Assert.Equal(6, fileStream.Read(buf, 0, 6));
        Assert.All(buf, b => Assert.Equal(0, b));

        fileStream.Seek(15L * blockSize, SeekOrigin.Begin);
        Assert.Equal(6, fileStream.Read(buf, 0, 6));
        Assert.Equal("SINGLE", Encoding.ASCII.GetString(buf));

        fileStream.Seek(526L * blockSize, SeekOrigin.Begin);
        Assert.Equal(6, fileStream.Read(buf, 0, 6));
        Assert.Equal("DOUBLE", Encoding.ASCII.GetString(buf));

        fileStream.Seek(66063L * blockSize, SeekOrigin.Begin);
        Assert.Equal(6, fileStream.Read(buf, 0, 6));
        Assert.Equal("TRIPLE", Encoding.ASCII.GetString(buf));
    }

    [Fact]
    public void Search_FindsMatchesRecursively_WithMaxResultsAndCancellation()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"linux-search-test-{Guid.NewGuid():N}.img");
        try
        {
            LinuxReader.Core.SampleImageGenerator.GenerateSampleDiskImage(tempPath);
            using var diskStream = LinuxReader.Core.IO.SafeDiskStream.OpenFileImage(tempPath);
            var linuxPart = LinuxReader.Core.Partitions.PartitionScanner.Scan(diskStream).First(p => p.IsLinux);
            using var partStream = new LinuxReader.Core.IO.SubStream(diskStream, linuxPart.StartOffset, linuxPart.Length, leaveOpen: true);
            using var fs = Ext4FileSystem.Open(partStream);

            // Non-recursive search at "/" should not find /etc/config.json
            var flat = fs.Search("/", "config", recursive: false);
            Assert.Empty(flat);

            // Recursive search at "/" finds /etc/config.json
            var deep = fs.Search("/", "CONFIG", recursive: true);
            Assert.Single(deep);
            Assert.Equal("/etc/config.json", deep[0].FullPath);

            // MaxResults cap works
            var capped = fs.Search("/", "", recursive: true, maxResults: 2);
            Assert.Equal(2, capped.Count);

            // Cancellation throws OperationCanceledException
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() => fs.Search("/", "config", recursive: true, cancellationToken: cts.Token));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void Ext4ItemSorter_SortsColumnsCorrectly_AndNormalizesPaths()
    {
        var dirItem = new Ext4Item
        {
            Name = "zebra_dir",
            FullPath = "/zebra_dir",
            InodeNumber = 10,
            Inode = new Ext4Inode
            {
                InodeNumber = 10,
                Mode = (ushort)(Ext4Inode.S_IFDIR | 0x01ED),
                Size = 4096,
                ModificationTime = DateTimeOffset.FromUnixTimeSeconds(1000)
            }
        };

        var smallOld = new Ext4Item
        {
            Name = "b.txt",
            FullPath = "/b.txt",
            InodeNumber = 11,
            Inode = new Ext4Inode
            {
                InodeNumber = 11,
                Mode = (ushort)(Ext4Inode.S_IFREG | 0x01A4),
                Size = 50,
                ModificationTime = DateTimeOffset.FromUnixTimeSeconds(2000)
            }
        };

        var largeNew = new Ext4Item
        {
            Name = "a.bin",
            FullPath = "/a.bin",
            InodeNumber = 12,
            Inode = new Ext4Inode
            {
                InodeNumber = 12,
                Mode = (ushort)(Ext4Inode.S_IFREG | 0x01FF),
                Size = 5000,
                ModificationTime = DateTimeOffset.FromUnixTimeSeconds(3000)
            }
        };

        var items = new[] { smallOld, largeNew, dirItem };

        // Directories always stay first regardless of sort direction
        var bySizeDesc = Ext4ItemSorter.Sort(items, Ext4SortColumn.Size, ascending: false);
        Assert.Equal(new[] { "zebra_dir", "a.bin", "b.txt" }, bySizeDesc.Select(i => i.Name));

        var bySizeAsc = Ext4ItemSorter.Sort(items, Ext4SortColumn.Size, ascending: true);
        Assert.Equal(new[] { "zebra_dir", "b.txt", "a.bin" }, bySizeAsc.Select(i => i.Name));

        var byNameAsc = Ext4ItemSorter.Sort(items, Ext4SortColumn.Name, ascending: true);
        Assert.Equal(new[] { "zebra_dir", "a.bin", "b.txt" }, byNameAsc.Select(i => i.Name));

        var byModifiedDesc = Ext4ItemSorter.Sort(items, Ext4SortColumn.Modified, ascending: false);
        Assert.Equal(new[] { "zebra_dir", "a.bin", "b.txt" }, byModifiedDesc.Select(i => i.Name));

        Assert.Equal("/", Ext4ItemSorter.NormalizeLinuxPath(""));
        Assert.Equal("/", Ext4ItemSorter.NormalizeLinuxPath("///"));
        Assert.Equal("/etc/nginx", Ext4ItemSorter.NormalizeLinuxPath(@" \etc\./nginx\sub\..\ "));
        Assert.Equal("/var/log", Ext4ItemSorter.NormalizeLinuxPath("var/log/"));
    }

    [Fact]
    public void ExtractTransferPlan_ExtractsFilesAndCleansPartialFileOnCancel()
    {
        string tempImg = Path.Combine(Path.GetTempPath(), $"linux-extract-plan-{Guid.NewGuid():N}.img");
        string tempOutDir = Path.Combine(Path.GetTempPath(), $"linux-extract-out-{Guid.NewGuid():N}");
        try
        {
            LinuxReader.Core.SampleImageGenerator.GenerateSampleDiskImage(tempImg);
            using var diskStream = LinuxReader.Core.IO.SafeDiskStream.OpenFileImage(tempImg);
            var linuxPart = LinuxReader.Core.Partitions.PartitionScanner.Scan(diskStream).First(p => p.IsLinux);
            using var partStream = new LinuxReader.Core.IO.SubStream(diskStream, linuxPart.StartOffset, linuxPart.Length, leaveOpen: true);
            using var fs = Ext4FileSystem.Open(partStream);

            var rootItems = fs.ListDirectory("/");
            var plan = Ext4TransferPlan.Build(fs, rootItems);

            var reported = new List<Ext4TransferProgress>();
            var directProgress = new InlineProgress<Ext4TransferProgress>(p => reported.Add(p));

            fs.ExtractTransferPlan(plan, tempOutDir, directProgress);

            Assert.True(File.Exists(Path.Combine(tempOutDir, "welcome.txt")));
            Assert.True(File.Exists(Path.Combine(tempOutDir, "etc", "config.json")));
            Assert.NotEmpty(reported);
            Assert.Equal(plan.TotalBytes, reported[^1].CopiedBytes);

            // Verify cancellation throws and cleans up partial target file
            string cancelledTarget = Path.Combine(tempOutDir, "cancelled.txt");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var welcome = rootItems.Single(i => i.Name == "welcome.txt");
            Assert.Throws<OperationCanceledException>(() => fs.ExtractFile(welcome.Inode, cancelledTarget, cancellationToken: cts.Token));
            Assert.False(File.Exists(cancelledTarget));
        }
        finally
        {
            if (File.Exists(tempImg)) File.Delete(tempImg);
            if (Directory.Exists(tempOutDir)) Directory.Delete(tempOutDir, recursive: true);
        }
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
