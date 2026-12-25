using System.Text;
using LinuxReader.Core.Ext4;
using LinuxReader.Core.IO;
using LinuxReader.Core.Partitions;

namespace LinuxReader.Tests;

public class SecurityTests
{
    [Fact]
    public void GptReader_RejectsOversizedEntrySize_AndNegativeOrHugeOffsets()
    {
        byte[] disk = new byte[512 * 40];
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(disk, 512);
        BitConverter.GetBytes(2UL).CopyTo(disk, 512 + 72);          // table LBA = 2
        BitConverter.GetBytes(128U).CopyTo(disk, 512 + 80);        // 128 entries
        BitConverter.GetBytes(int.MaxValue).CopyTo(disk, 512 + 84); // 2 GB entry size!

        using var ms = new MemoryStream(disk);
        Assert.False(GptReader.TryReadPartitions(ms, 512, out _));

        // Huge table LBA overflowing signed multiplication
        BitConverter.GetBytes(ulong.MaxValue).CopyTo(disk, 512 + 72);
        BitConverter.GetBytes(128U).CopyTo(disk, 512 + 84);
        Assert.False(GptReader.TryReadPartitions(ms, 512, out _));

        // Invalid sector size
        Assert.False(GptReader.TryReadPartitions(ms, 0, out _));
        Assert.False(MbrReader.TryReadPartitions(ms, 0, out _));
    }

    [Fact]
    public void Ext4Superblock_RejectsCraftedBlockSize_ZeroDivisors_AndNegativeOffset()
    {
        byte[] raw = new byte[4096];
        // Magic at superblock offset 1024 + 56
        BitConverter.GetBytes(Ext4Superblock.EXT4_MAGIC).CopyTo(raw, 1024 + 56);
        BitConverter.GetBytes(100U).CopyTo(raw, 1024 + 4);    // blocks count
        BitConverter.GetBytes(100U).CopyTo(raw, 1024 + 32);   // blocks per group
        BitConverter.GetBytes(100U).CopyTo(raw, 1024 + 40);   // inodes per group
        BitConverter.GetBytes((ushort)256).CopyTo(raw, 1024 + 88); // inode size

        // Malicious logBlockSize = 31 (would shift to 2 GB via C# & 31 masking)
        BitConverter.GetBytes(31U).CopyTo(raw, 1024 + 24);
        Assert.False(Ext4Superblock.TryRead(new MemoryStream(raw), 0, out _));

        // Zero blocksPerGroup (divide-by-zero protection)
        BitConverter.GetBytes(0U).CopyTo(raw, 1024 + 24);
        BitConverter.GetBytes(0U).CopyTo(raw, 1024 + 32);
        Assert.False(Ext4Superblock.TryRead(new MemoryStream(raw), 0, out _));

        // Zero inodesPerGroup
        BitConverter.GetBytes(100U).CopyTo(raw, 1024 + 32);
        BitConverter.GetBytes(0U).CopyTo(raw, 1024 + 40);
        Assert.False(Ext4Superblock.TryRead(new MemoryStream(raw), 0, out _));

        // Negative partition offset
        BitConverter.GetBytes(100U).CopyTo(raw, 1024 + 40);
        Assert.False(Ext4Superblock.TryRead(new MemoryStream(raw), -1, out _));
        Assert.False(Ext4Superblock.TryRead(new MemoryStream(raw), long.MaxValue, out _));
    }

    [Fact]
    public void SubStream_RejectsOutOfBoundsWindow_AndOverflowRead()
    {
        using var baseStream = new MemoryStream(new byte[64]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubStream(baseStream, 32, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubStream(baseStream, 100, 1));

        using var sub = new SubStream(baseStream, 0, 64);
        byte[] buf = new byte[16];
        Assert.Throws<ArgumentOutOfRangeException>(() => sub.Read(buf, int.MaxValue, 10));
    }

    [Fact]
    public void Ext4BlockReader_StopsOnCyclicIndirectBlock_AndOutOfBoundsBlock()
    {
        const int blockSize = 1024;
        byte[] disk = new byte[blockSize * 4];

        // Block 1 points back to itself across all entries
        for (int i = 0; i < blockSize / 4; i++)
        {
            BitConverter.GetBytes(1U).CopyTo(disk, blockSize + i * 4);
        }

        byte[] blockData = new byte[60];
        BitConverter.GetBytes(1U).CopyTo(blockData, 12 * 4); // single indirect -> block 1
        BitConverter.GetBytes(1U).CopyTo(blockData, 13 * 4); // double indirect -> block 1 (cycle!)

        var inode = new Ext4Inode
        {
            InodeNumber = 12,
            Size = blockSize * 500UL,
            BlockData = blockData
        };

        using var ms = new MemoryStream(disk);
        var reader = new Ext4BlockReader(ms, blockSize);
        var extents = reader.GetExtents(inode);

        Assert.NotNull(extents);
        // Out-of-bounds block read returns zeroed buffer cleanly
        byte[] oob = reader.ReadBlock(ulong.MaxValue);
        Assert.Equal(blockSize, oob.Length);
        Assert.All(oob, b => Assert.Equal(0, b));
    }
}
