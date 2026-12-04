using System.IO;
using LinuxReader.Core.Ext4;

namespace LinuxReader.Gui.DragDrop;

/// <summary>
/// Reference-counted lease over a read-only disk/image stream so multiple partitions
/// and asynchronous shell drag-and-drop transfers can share the underlying stream safely.
/// </summary>
internal sealed class DiskStreamLease
{
    private readonly object _lock = new();
    private int _refCount = 1;
    private bool _disposed;

    public string DevicePath { get; }
    public Stream Stream { get; }

    public DiskStreamLease(string devicePath, Stream stream)
    {
        DevicePath = devicePath ?? throw new ArgumentNullException(nameof(devicePath));
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public bool TryAddRef()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            _refCount++;
            return true;
        }
    }

    public void Release()
    {
        bool shouldDispose = false;
        lock (_lock)
        {
            if (_disposed) return;
            _refCount--;
            if (_refCount <= 0)
            {
                _disposed = true;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            Stream.Dispose();
        }
    }
}

/// <summary>
/// Reference-counted session binding a mounted <see cref="Ext4FileSystem"/> to its backing
/// partition stream and <see cref="DiskStreamLease"/>. Ensures in-flight async transfers
/// stay valid even if the user navigates to another partition or image.
/// </summary>
internal sealed class PartitionSession
{
    private readonly object _lock = new();
    private readonly Stream _partitionStream;
    private int _refCount = 1;
    private bool _disposed;

    public DiskStreamLease DiskLease { get; }
    public Ext4FileSystem FileSystem { get; }

    public PartitionSession(DiskStreamLease diskLease, Stream partitionStream, Ext4FileSystem fileSystem)
    {
        DiskLease = diskLease ?? throw new ArgumentNullException(nameof(diskLease));
        _partitionStream = partitionStream ?? throw new ArgumentNullException(nameof(partitionStream));
        FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));

        if (!DiskLease.TryAddRef())
        {
            throw new ObjectDisposedException(nameof(DiskStreamLease));
        }
    }

    public IDisposable AcquireLease()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(PartitionSession));
            }
            _refCount++;
        }

        return new SessionLeaseHandle(this);
    }

    public void Release()
    {
        bool shouldDispose = false;
        lock (_lock)
        {
            if (_disposed) return;
            _refCount--;
            if (_refCount <= 0)
            {
                _disposed = true;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            FileSystem.Dispose();
            _partitionStream.Dispose();
            DiskLease.Release();
        }
    }

    private sealed class SessionLeaseHandle : IDisposable
    {
        private PartitionSession? _owner;

        public SessionLeaseHandle(PartitionSession owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release();
        }
    }
}
