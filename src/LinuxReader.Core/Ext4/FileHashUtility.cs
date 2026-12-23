using System.Security.Cryptography;

namespace LinuxReader.Core.Ext4;

/// <summary>
/// Holds cryptographic checksums computed in a single streaming pass over a file.
/// </summary>
public sealed record FileHashResult(string Sha256, string Md5, ulong BytesProcessed);

/// <summary>
/// Computes SHA-256 and MD5 checksums for read-only streams and Ext4 files without buffering whole files in memory.
/// </summary>
public static class FileHashUtility
{
    private const int BufferSize = 128 * 1024;

    /// <summary>
    /// Reads <paramref name="stream"/> sequentially and computes both SHA-256 and MD5 hex digests.
    /// </summary>
    public static FileHashResult ComputeHashes(
        Stream stream,
        IProgress<ulong>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        byte[] buffer = new byte[BufferSize];
        ulong totalBytes = 0;

        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sha256.AppendData(buffer, 0, bytesRead);
            md5.AppendData(buffer, 0, bytesRead);
            totalBytes += (ulong)bytesRead;
            progress?.Report(totalBytes);
        }

        string shaHex = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
        string md5Hex = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        return new FileHashResult(shaHex, md5Hex, totalBytes);
    }

    /// <summary>
    /// Computes SHA-256 and MD5 digests for a single file inside an <see cref="Ext4FileSystem"/>.
    /// </summary>
    public static FileHashResult ComputeHashes(
        Ext4FileSystem fileSystem,
        Ext4Item item,
        IProgress<ulong>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(item);

        if (item.IsDirectory)
            throw new InvalidOperationException($"Cannot compute file hash for directory '{item.FullPath}'.");

        using var stream = fileSystem.OpenFile(item.Inode);
        return ComputeHashes(stream, progress, cancellationToken);
    }
}
