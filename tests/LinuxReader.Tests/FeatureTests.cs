using System.Text;
using LinuxReader.Core.Ext4;
using LinuxReader.Core;
using LinuxReader.Core.IO;
using LinuxReader.Core.Partitions;

namespace LinuxReader.Tests;

public class FeatureTests
{
    [Fact]
    public void FileHashUtility_ComputesExpectedSha256AndMd5_ForStreamAndExt4File()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello");
        using var ms = new MemoryStream(payload);

        var streamHash = FileHashUtility.ComputeHashes(ms);
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", streamHash.Sha256);
        Assert.Equal("5d41402abc4b2a76b9719d911017c592", streamHash.Md5);
        Assert.Equal((ulong)payload.Length, streamHash.BytesProcessed);

        string tempPath = Path.Combine(Path.GetTempPath(), $"lr-hash-{Guid.NewGuid():N}.img");
        try
        {
            SampleImageGenerator.GenerateSampleDiskImage(tempPath);
            using var disk = SafeDiskStream.OpenFileImage(tempPath);
            var parts = PartitionScanner.Scan(disk);
            var linuxPart = parts.First(p => p.IsLinux);
            using var sub = new SubStream(disk, linuxPart.StartOffset, linuxPart.Length, leaveOpen: true);
            using var fs = Ext4FileSystem.Open(sub);

            var rootItems = fs.ListDirectory("/");
            var welcome = rootItems.First(i => i.Name == "welcome.txt");
            var ext4Hash = FileHashUtility.ComputeHashes(fs, welcome);

            Assert.Equal(64, ext4Hash.Sha256.Length);
            Assert.Equal(32, ext4Hash.Md5.Length);
            Assert.Equal(welcome.Size, ext4Hash.BytesProcessed);

            var etcDir = rootItems.First(i => i.IsDirectory);
            Assert.Throws<InvalidOperationException>(() => FileHashUtility.ComputeHashes(fs, etcDir));

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            ms.Position = 0;
            Assert.Throws<OperationCanceledException>(() => FileHashUtility.ComputeHashes(ms, cancellationToken: cts.Token));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ExtractTransferPlanToZip_CreatesValidArchive_AndCleansUpOnCancel()
    {
        string tempImg = Path.Combine(Path.GetTempPath(), $"lr-zip-src-{Guid.NewGuid():N}.img");
        string tempZip = Path.Combine(Path.GetTempPath(), $"lr-zip-out-{Guid.NewGuid():N}.zip");
        string cancelZip = Path.Combine(Path.GetTempPath(), $"lr-zip-cancel-{Guid.NewGuid():N}.zip");
        try
        {
            SampleImageGenerator.GenerateSampleDiskImage(tempImg);
            using var disk = SafeDiskStream.OpenFileImage(tempImg);
            var linuxPart = PartitionScanner.Scan(disk).First(p => p.IsLinux);
            using var sub = new SubStream(disk, linuxPart.StartOffset, linuxPart.Length, leaveOpen: true);
            using var fs = Ext4FileSystem.Open(sub);

            var plan = Ext4TransferPlan.Build(fs, fs.ListDirectory("/"));
            fs.ExtractTransferPlanToZip(plan, tempZip);

            Assert.True(File.Exists(tempZip));
            using (var archive = System.IO.Compression.ZipFile.OpenRead(tempZip))
            {
                Assert.Contains(archive.Entries, e => e.FullName == "welcome.txt");
                Assert.Contains(archive.Entries, e => e.FullName == "etc/config.json");
            }

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() => fs.ExtractTransferPlanToZip(plan, cancelZip, cancellationToken: cts.Token));
            Assert.False(File.Exists(cancelZip));
        }
        finally
        {
            if (File.Exists(tempImg)) File.Delete(tempImg);
            if (File.Exists(tempZip)) File.Delete(tempZip);
            if (File.Exists(cancelZip)) File.Delete(cancelZip);
        }
    }
}
