using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using LinuxReader.Core.Ext4;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace LinuxReader.Gui.DragDrop;

internal sealed record DragDropOutcome(
    int HResult,
    int FinalEffect,
    bool StartedAsync,
    bool WasQueriedByTarget,
    int PerformedEffect);

/// <summary>
/// Implements COM <see cref="ComTypes.IDataObject"/> and <see cref="IDataObjectAsyncCapability"/>
/// for virtual file and directory drag-and-drop into Windows Explorer / Desktop.
/// Files are streamed lazily and strictly read-only directly from <see cref="Ext4FileSystem"/>
/// without creating temporary files on disk.
/// </summary>
internal sealed class VirtualFileDataObject : ComTypes.IDataObject, IDataObjectAsyncCapability
{
    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int DATA_S_SAMEFORMATETC = 0x00040130;
    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040101;
    private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;

    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
    private const int STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);
    private const int STG_E_ACCESSDENIED = unchecked((int)0x80030005);
    private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int DV_E_LINDEX = unchecked((int)0x80040068);
    private const int DV_E_TYMED = unchecked((int)0x80040069);
    private const int DV_E_DVASPECT = unchecked((int)0x8004006B);

    private const int DROPEFFECT_NONE = 0;
    private const int DROPEFFECT_COPY = 1;

    private const uint GHND = 0x0042; // GMEM_MOVEABLE | GMEM_ZEROINIT
    private const long MaxHGlobalFileBytes = 128L * 1024 * 1024;

    private const uint FD_ATTRIBUTES = 0x00000004;
    private const uint FD_ACCESSTIME = 0x00000010;
    private const uint FD_WRITESTIME = 0x00000020;
    private const uint FD_FILESIZE = 0x00000040;
    private const uint FD_PROGRESSUI = 0x00004000;
    private const uint FD_UNICODE = 0x80000000;

    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_ARCHIVE = 0x00000020;

    private static readonly short CfFileDescriptorW = unchecked((short)RegisterClipboardFormat("FileGroupDescriptorW"));
    private static readonly short CfFileContents = unchecked((short)RegisterClipboardFormat("FileContents"));
    private static readonly short CfPreferredDropEffect = unchecked((short)RegisterClipboardFormat("Preferred DropEffect"));
    private static readonly short CfPerformedDropEffect = unchecked((short)RegisterClipboardFormat("Performed DropEffect"));
    private static readonly short CfLogicalPerformedDropEffect = unchecked((short)RegisterClipboardFormat("Logical Performed DropEffect"));

    private static readonly object ActiveOpsLock = new();
    private static readonly HashSet<VirtualFileDataObject> ActiveAsyncOperations = new();

    private readonly PartitionSession _session;
    private readonly IReadOnlyList<Ext4TransferEntry> _entries;
    private readonly Dictionary<(short Format, int Lindex, ComTypes.DVASPECT Aspect), (ComTypes.TYMED Tymed, byte[] Bytes)> _storedData = new();

    private bool _asyncModeEnabled = true;
    private bool _isInAsyncOperation;
    private IDisposable? _asyncLease;

    public bool WasQueriedByTarget { get; private set; }
    public int PerformedEffect { get; private set; }
    public bool IsInAsyncOperation => _isInAsyncOperation;

    public event Action? AsyncStarted;
    public event Action<int, uint>? AsyncCompleted;

    public VirtualFileDataObject(PartitionSession session, IReadOnlyList<Ext4TransferEntry> entries)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _entries = entries ?? throw new ArgumentNullException(nameof(entries));
    }

    public static DragDropOutcome RunDragDrop(
        PartitionSession session,
        IReadOnlyList<Ext4TransferEntry> entries,
        Action? onAsyncStarted = null,
        Action<int, uint>? onAsyncCompleted = null)
    {
        var dataObject = new VirtualFileDataObject(session, entries);
        if (onAsyncStarted != null) dataObject.AsyncStarted += onAsyncStarted;
        if (onAsyncCompleted != null) dataObject.AsyncCompleted += onAsyncCompleted;

        dataObject.SetAsyncMode(1);

        using var syncLease = session.AcquireLease();
        var dropSource = new OleDropSource();

        int hr = DoDragDrop(dataObject, dropSource, DROPEFFECT_COPY, out int finalEffect);

        return new DragDropOutcome(
            HResult: hr,
            FinalEffect: finalEffect,
            StartedAsync: dataObject.IsInAsyncOperation,
            WasQueriedByTarget: dataObject.WasQueriedByTarget,
            PerformedEffect: dataObject.PerformedEffect);
    }

    public void GetData(ref ComTypes.FORMATETC format, out ComTypes.STGMEDIUM medium)
    {
        medium = default;

        if (format.dwAspect != ComTypes.DVASPECT.DVASPECT_CONTENT)
        {
            throw new COMException("Unsupported aspect.", DV_E_DVASPECT);
        }

        if (format.cfFormat == CfFileDescriptorW)
        {
            WasQueriedByTarget = true;
            if ((format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) == 0)
            {
                throw new COMException("Unsupported medium for FileGroupDescriptorW.", DV_E_TYMED);
            }

            IntPtr hGlobal = BuildFileGroupDescriptorHGlobal(_entries);
            medium = new ComTypes.STGMEDIUM
            {
                tymed = ComTypes.TYMED.TYMED_HGLOBAL,
                unionmember = hGlobal,
                pUnkForRelease = null
            };
            return;
        }

        if (format.cfFormat == CfFileContents)
        {
            WasQueriedByTarget = true;
            int index = ResolveEntryIndex(format.lindex);
            var entry = _entries[index];

            if (entry.IsDirectory)
            {
                throw new COMException("Directories do not have file contents.", DV_E_FORMATETC);
            }

            if ((format.tymed & ComTypes.TYMED.TYMED_ISTREAM) != 0)
            {
                var stream = new VirtualFileIStream(_session, entry);
                IntPtr pStream = Marshal.GetComInterfaceForObject(stream, typeof(ComTypes.IStream));
                medium = new ComTypes.STGMEDIUM
                {
                    tymed = ComTypes.TYMED.TYMED_ISTREAM,
                    unionmember = pStream,
                    pUnkForRelease = null
                };
                return;
            }

            if ((format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) != 0)
            {
                if (entry.Size > (ulong)MaxHGlobalFileBytes)
                {
                    throw new COMException("File too large for HGLOBAL transfer.", E_OUTOFMEMORY);
                }

                byte[] buffer = new byte[(int)entry.Size];
                using (var fs = _session.FileSystem.OpenFile(entry.SourceItem.Inode))
                {
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = fs.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) break;
                        offset += read;
                    }
                }

                IntPtr hGlobal = AllocHGlobalBytes(buffer);
                medium = new ComTypes.STGMEDIUM
                {
                    tymed = ComTypes.TYMED.TYMED_HGLOBAL,
                    unionmember = hGlobal,
                    pUnkForRelease = null
                };
                return;
            }

            throw new COMException("Unsupported medium for FileContents.", DV_E_TYMED);
        }

        if (format.cfFormat == CfPreferredDropEffect)
        {
            if ((format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) == 0)
            {
                throw new COMException("Unsupported medium for Preferred DropEffect.", DV_E_TYMED);
            }

            IntPtr hGlobal = AllocHGlobalBytes(BitConverter.GetBytes(DROPEFFECT_COPY));
            medium = new ComTypes.STGMEDIUM
            {
                tymed = ComTypes.TYMED.TYMED_HGLOBAL,
                unionmember = hGlobal,
                pUnkForRelease = null
            };
            return;
        }

        if (TryGetStoredData(format.cfFormat, format.lindex, format.dwAspect, out var stored))
        {
            if ((format.tymed & stored.Tymed) == 0)
            {
                throw new COMException("Unsupported medium for stored format.", DV_E_TYMED);
            }

            IntPtr hGlobal = AllocHGlobalBytes(stored.Bytes);
            medium = new ComTypes.STGMEDIUM
            {
                tymed = ComTypes.TYMED.TYMED_HGLOBAL,
                unionmember = hGlobal,
                pUnkForRelease = null
            };
            return;
        }

        throw new COMException("Requested format is not available.", DV_E_FORMATETC);
    }

    public void GetDataHere(ref ComTypes.FORMATETC format, ref ComTypes.STGMEDIUM medium)
    {
        if (format.dwAspect != ComTypes.DVASPECT.DVASPECT_CONTENT)
        {
            throw new COMException("Unsupported aspect.", DV_E_DVASPECT);
        }

        if (format.cfFormat == CfFileContents &&
            medium.tymed == ComTypes.TYMED.TYMED_ISTREAM &&
            medium.unionmember != IntPtr.Zero)
        {
            WasQueriedByTarget = true;
            int index = ResolveEntryIndex(format.lindex);
            var entry = _entries[index];

            if (entry.IsDirectory)
            {
                throw new COMException("Directories do not have file contents.", DV_E_FORMATETC);
            }

            object targetObj = Marshal.GetObjectForIUnknown(medium.unionmember);
            try
            {
                var targetStream = (ComTypes.IStream)targetObj;
                using var sourceStream = _session.FileSystem.OpenFile(entry.SourceItem.Inode);
                byte[] buffer = new byte[64 * 1024];
                int read;
                while ((read = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    targetStream.Write(buffer, read, IntPtr.Zero);
                }
            }
            finally
            {
                if (Marshal.IsComObject(targetObj))
                {
                    Marshal.ReleaseComObject(targetObj);
                }
            }
            return;
        }

        throw new COMException("GetDataHere not supported for requested format/medium.", DV_E_FORMATETC);
    }

    public int QueryGetData(ref ComTypes.FORMATETC format)
    {
        if (format.dwAspect != ComTypes.DVASPECT.DVASPECT_CONTENT)
        {
            return DV_E_DVASPECT;
        }

        if (format.cfFormat == CfFileDescriptorW)
        {
            WasQueriedByTarget = true;
            return (format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) != 0 ? S_OK : DV_E_TYMED;
        }

        if (format.cfFormat == CfFileContents)
        {
            WasQueriedByTarget = true;
            if (format.lindex != -1 && (format.lindex < 0 || format.lindex >= _entries.Count))
            {
                return DV_E_LINDEX;
            }
            if (format.lindex >= 0 && _entries[format.lindex].IsDirectory)
            {
                return DV_E_FORMATETC;
            }
            return (format.tymed & (ComTypes.TYMED.TYMED_ISTREAM | ComTypes.TYMED.TYMED_HGLOBAL)) != 0
                ? S_OK
                : DV_E_TYMED;
        }

        if (format.cfFormat == CfPreferredDropEffect)
        {
            return (format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) != 0 ? S_OK : DV_E_TYMED;
        }

        if (TryGetStoredData(format.cfFormat, format.lindex, format.dwAspect, out var stored))
        {
            return (format.tymed & stored.Tymed) != 0 ? S_OK : DV_E_TYMED;
        }

        return DV_E_FORMATETC;
    }

    public int GetCanonicalFormatEtc(ref ComTypes.FORMATETC formatIn, out ComTypes.FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = IntPtr.Zero;
        return DATA_S_SAMEFORMATETC;
    }

    public void SetData(ref ComTypes.FORMATETC formatIn, ref ComTypes.STGMEDIUM medium, bool release)
    {
        try
        {
            if (formatIn.tymed == ComTypes.TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
            {
                byte[]? bytes = ReadHGlobalBytes(medium.unionmember);
                if (bytes != null)
                {
                    _storedData[(formatIn.cfFormat, formatIn.lindex, formatIn.dwAspect)] = (ComTypes.TYMED.TYMED_HGLOBAL, bytes);

                    if ((formatIn.cfFormat == CfPerformedDropEffect || formatIn.cfFormat == CfLogicalPerformedDropEffect) &&
                        bytes.Length >= sizeof(int))
                    {
                        PerformedEffect = BitConverter.ToInt32(bytes, 0);
                    }
                }
            }
        }
        finally
        {
            if (release)
            {
                ReleaseStgMedium(ref medium);
            }
        }
    }

    public ComTypes.IEnumFORMATETC EnumFormatEtc(ComTypes.DATADIR direction)
    {
        if (direction != ComTypes.DATADIR.DATADIR_GET)
        {
            throw new NotImplementedException();
        }

        var formats = new List<ComTypes.FORMATETC>
        {
            new()
            {
                cfFormat = CfFileDescriptorW,
                ptd = IntPtr.Zero,
                dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = ComTypes.TYMED.TYMED_HGLOBAL
            },
            new()
            {
                cfFormat = CfFileContents,
                ptd = IntPtr.Zero,
                dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = ComTypes.TYMED.TYMED_ISTREAM | ComTypes.TYMED.TYMED_HGLOBAL
            },
            new()
            {
                cfFormat = CfPreferredDropEffect,
                ptd = IntPtr.Zero,
                dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = ComTypes.TYMED.TYMED_HGLOBAL
            }
        };

        foreach (var kvp in _storedData)
        {
            if (kvp.Key.Format == CfFileDescriptorW ||
                kvp.Key.Format == CfFileContents ||
                kvp.Key.Format == CfPreferredDropEffect)
            {
                continue;
            }

            formats.Add(new ComTypes.FORMATETC
            {
                cfFormat = kvp.Key.Format,
                ptd = IntPtr.Zero,
                dwAspect = kvp.Key.Aspect,
                lindex = kvp.Key.Lindex,
                tymed = kvp.Value.Tymed
            });
        }

        return new StandardEnumFormatEtc(formats);
    }

    public int DAdvise(ref ComTypes.FORMATETC pFormatetc, ComTypes.ADVF advf, ComTypes.IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return OLE_E_ADVISENOTSUPPORTED;
    }

    public void DUnadvise(int connection)
    {
        throw new COMException("Advising is not supported.", OLE_E_ADVISENOTSUPPORTED);
    }

    public int EnumDAdvise(out ComTypes.IEnumSTATDATA enumAdvise)
    {
        enumAdvise = null!;
        return OLE_E_ADVISENOTSUPPORTED;
    }

    // --- IDataObjectAsyncCapability (IAsyncOperation) ---

    public void SetAsyncMode(int fDoOpAsync)
    {
        _asyncModeEnabled = fDoOpAsync != 0;
    }

    public void GetAsyncMode(out int pfIsOpAsync)
    {
        pfIsOpAsync = _asyncModeEnabled ? -1 : 0;
    }

    public void StartOperation(ComTypes.IBindCtx? pbcReserved)
    {
        if (_isInAsyncOperation) return;

        _isInAsyncOperation = true;
        _asyncLease ??= _session.AcquireLease();

        lock (ActiveOpsLock)
        {
            ActiveAsyncOperations.Add(this);
        }

        AsyncStarted?.Invoke();
    }

    public void InOperation(out int pfInAsyncOp)
    {
        pfInAsyncOp = _isInAsyncOperation ? -1 : 0;
    }

    public void EndOperation(int hResult, ComTypes.IBindCtx? pbcReserved, uint dwEffects)
    {
        _isInAsyncOperation = false;

        var lease = Interlocked.Exchange(ref _asyncLease, null);
        lease?.Dispose();

        lock (ActiveOpsLock)
        {
            ActiveAsyncOperations.Remove(this);
        }

        AsyncCompleted?.Invoke(hResult, dwEffects);
    }

    private int ResolveEntryIndex(int lindex)
    {
        int index = (lindex == -1 && _entries.Count == 1) ? 0 : lindex;
        if (index < 0 || index >= _entries.Count)
        {
            throw new COMException("Invalid file descriptor index.", DV_E_LINDEX);
        }
        return index;
    }

    private bool TryGetStoredData(short format, int lindex, ComTypes.DVASPECT aspect, out (ComTypes.TYMED Tymed, byte[] Bytes) data)
    {
        if (_storedData.TryGetValue((format, lindex, aspect), out data))
        {
            return true;
        }
        if (lindex != -1 && _storedData.TryGetValue((format, -1, aspect), out data))
        {
            return true;
        }
        data = default;
        return false;
    }

    private static IntPtr BuildFileGroupDescriptorHGlobal(IReadOnlyList<Ext4TransferEntry> entries)
    {
        int descSize = Marshal.SizeOf<FILEDESCRIPTORW>();
        int totalSize = sizeof(uint) + entries.Count * descSize;

        IntPtr hGlobal = GlobalAlloc(GHND, (UIntPtr)totalSize);
        if (hGlobal == IntPtr.Zero)
        {
            throw new OutOfMemoryException("GlobalAlloc failed for FileGroupDescriptorW.");
        }

        try
        {
            IntPtr basePtr = GlobalLock(hGlobal);
            if (basePtr == IntPtr.Zero)
            {
                throw new OutOfMemoryException("GlobalLock failed for FileGroupDescriptorW.");
            }

            try
            {
                Marshal.WriteInt32(basePtr, entries.Count);
                IntPtr current = IntPtr.Add(basePtr, sizeof(uint));

                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    var descriptor = new FILEDESCRIPTORW
                    {
                        dwFlags = FD_UNICODE | FD_ATTRIBUTES | FD_WRITESTIME | FD_PROGRESSUI |
                                  (entry.IsDirectory ? 0u : FD_FILESIZE | FD_ACCESSTIME),
                        dwFileAttributes = entry.IsDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_ARCHIVE,
                        ftCreationTime = ToFileTime(entry.CreationTime),
                        ftLastAccessTime = ToFileTime(entry.AccessTime),
                        ftLastWriteTime = ToFileTime(entry.ModificationTime),
                        nFileSizeHigh = entry.IsDirectory ? 0u : (uint)(entry.Size >> 32),
                        nFileSizeLow = entry.IsDirectory ? 0u : (uint)(entry.Size & 0xFFFFFFFF),
                        cFileName = entry.RelativePath.Length > Ext4TransferPlan.ShellMaxRelativePathLength
                            ? entry.RelativePath[..Ext4TransferPlan.ShellMaxRelativePathLength]
                            : entry.RelativePath
                    };

                    Marshal.StructureToPtr(descriptor, current, fDeleteOld: false);
                    current = IntPtr.Add(current, descSize);
                }
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            return hGlobal;
        }
        catch
        {
            GlobalFree(hGlobal);
            throw;
        }
    }

    private static ComTypes.FILETIME ToFileTime(DateTimeOffset dto)
    {
        DateTime utc = dto.UtcDateTime;
        if (utc.Year < 1601)
        {
            return default;
        }

        long ft = utc.ToFileTimeUtc();
        return new ComTypes.FILETIME
        {
            dwLowDateTime = unchecked((int)(ft & 0xFFFFFFFF)),
            dwHighDateTime = unchecked((int)((ft >> 32) & 0xFFFFFFFF))
        };
    }

    private static IntPtr AllocHGlobalBytes(byte[] bytes)
    {
        int allocSize = Math.Max(bytes.Length, 1);
        IntPtr hGlobal = GlobalAlloc(GHND, (UIntPtr)allocSize);
        if (hGlobal == IntPtr.Zero)
        {
            throw new OutOfMemoryException("GlobalAlloc failed.");
        }

        try
        {
            if (bytes.Length > 0)
            {
                IntPtr ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    throw new OutOfMemoryException("GlobalLock failed.");
                }

                try
                {
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }
            }

            return hGlobal;
        }
        catch
        {
            GlobalFree(hGlobal);
            throw;
        }
    }

    private static byte[]? ReadHGlobalBytes(IntPtr hGlobal)
    {
        UIntPtr sizePtr = GlobalSize(hGlobal);
        ulong size = sizePtr.ToUInt64();
        if (size == 0 || size > int.MaxValue)
        {
            return size == 0 ? Array.Empty<byte>() : null;
        }

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            byte[] bytes = new byte[(int)size];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FILEDESCRIPTORW
    {
        public uint dwFlags;
        public Guid clsid;
        public int sizelCx;
        public int sizelCy;
        public int pointlX;
        public int pointlY;
        public uint dwFileAttributes;
        public ComTypes.FILETIME ftCreationTime;
        public ComTypes.FILETIME ftLastAccessTime;
        public ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
    }

    private sealed class VirtualFileIStream : ComTypes.IStream, IDisposable
    {
        private readonly PartitionSession _session;
        private readonly Ext4TransferEntry _entry;
        private readonly object _streamLock = new();
        private IDisposable? _lease;
        private Stream? _stream;
        private int _disposed;

        public VirtualFileIStream(PartitionSession session, Ext4TransferEntry entry)
        {
            _session = session;
            _entry = entry;
            _lease = session.AcquireLease();
        }

        ~VirtualFileIStream()
        {
            Dispose(disposing: false);
        }

        private Stream EnsureStream()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return _stream ??= _session.FileSystem.OpenFile(_entry.SourceItem.Inode);
        }

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            if (cb <= 0 || pv == null || pv.Length == 0)
            {
                if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, 0);
                return;
            }

            int requested = Math.Min(cb, pv.Length);
            int totalRead = 0;

            lock (_streamLock)
            {
                var stream = EnsureStream();
                while (totalRead < requested)
                {
                    int read = stream.Read(pv, totalRead, requested - totalRead);
                    if (read <= 0) break;
                    totalRead += read;
                }
            }

            if (pcbRead != IntPtr.Zero)
            {
                Marshal.WriteInt32(pcbRead, totalRead);
            }
        }

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            SeekOrigin origin = dwOrigin switch
            {
                0 => SeekOrigin.Begin,
                1 => SeekOrigin.Current,
                2 => SeekOrigin.End,
                _ => throw new COMException("Invalid seek origin.", STG_E_INVALIDFUNCTION)
            };

            long newPosition;
            lock (_streamLock)
            {
                if (_stream == null && origin == SeekOrigin.Begin && dlibMove == 0)
                {
                    newPosition = 0;
                }
                else
                {
                    var stream = EnsureStream();
                    newPosition = stream.Seek(dlibMove, origin);
                }
            }

            if (plibNewPosition != IntPtr.Zero)
            {
                Marshal.WriteInt64(plibNewPosition, newPosition);
            }
        }

        public void Stat(out ComTypes.STATSTG pstatstg, int grfStatFlag)
        {
            pstatstg = new ComTypes.STATSTG
            {
                type = 2, // STGTY_STREAM
                cbSize = unchecked((long)_entry.Size),
                grfMode = 0, // STGM_READ
                ctime = ToFileTime(_entry.CreationTime),
                atime = ToFileTime(_entry.AccessTime),
                mtime = ToFileTime(_entry.ModificationTime),
                pwcsName = (grfStatFlag & 1) == 0 ? _entry.FileName : null!
            };
        }

        public void CopyTo(ComTypes.IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
        {
            if (pstm == null || cb <= 0)
            {
                if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, 0);
                if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, 0);
                return;
            }

            byte[] buffer = new byte[64 * 1024];
            long totalRead = 0;
            long totalWritten = 0;

            lock (_streamLock)
            {
                var stream = EnsureStream();
                while (totalRead < cb)
                {
                    int toRead = (int)Math.Min(buffer.Length, cb - totalRead);
                    int read = stream.Read(buffer, 0, toRead);
                    if (read <= 0) break;

                    pstm.Write(buffer, read, IntPtr.Zero);
                    totalRead += read;
                    totalWritten += read;
                }
            }

            if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, totalRead);
            if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, totalWritten);
        }

        public void Clone(out ComTypes.IStream ppstm)
        {
            var clone = new VirtualFileIStream(_session, _entry);
            lock (_streamLock)
            {
                if (_stream != null && _stream.Position != 0)
                {
                    clone.Seek(_stream.Position, 0, IntPtr.Zero);
                }
            }
            ppstm = clone;
        }

        public void Commit(int grfCommitFlags) { }
        public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new COMException("Read-only stream.", STG_E_ACCESSDENIED);
        public void SetSize(long libNewSize) => throw new COMException("Read-only stream.", STG_E_ACCESSDENIED);
        public void Revert() => throw new COMException("Read-only stream.", STG_E_INVALIDFUNCTION);
        public void LockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("Locking not supported.", STG_E_INVALIDFUNCTION);
        public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("Unlocking not supported.", STG_E_INVALIDFUNCTION);

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (disposing)
            {
                _stream?.Dispose();
                _stream = null;
            }

            var lease = Interlocked.Exchange(ref _lease, null);
            lease?.Dispose();
        }
    }

    private sealed class StandardEnumFormatEtc : ComTypes.IEnumFORMATETC
    {
        private readonly ComTypes.FORMATETC[] _formats;
        private int _index;

        public StandardEnumFormatEtc(IReadOnlyList<ComTypes.FORMATETC> formats, int startIndex = 0)
        {
            _formats = formats.ToArray();
            _index = startIndex;
        }

        public int Next(int celt, ComTypes.FORMATETC[] rgelt, int[] pceltFetched)
        {
            if (celt <= 0)
            {
                if (pceltFetched != null && pceltFetched.Length > 0) pceltFetched[0] = 0;
                return S_OK;
            }

            if (rgelt == null)
            {
                return unchecked((int)0x80070057); // E_INVALIDARG
            }

            int fetched = 0;
            while (_index < _formats.Length && fetched < celt && fetched < rgelt.Length)
            {
                rgelt[fetched++] = _formats[_index++];
            }

            if (pceltFetched != null && pceltFetched.Length > 0)
            {
                pceltFetched[0] = fetched;
            }

            return fetched == celt ? S_OK : S_FALSE;
        }

        public int Skip(int celt)
        {
            if (celt < 0) return S_FALSE;
            int remaining = _formats.Length - _index;
            if (celt > remaining)
            {
                _index = _formats.Length;
                return S_FALSE;
            }
            _index += celt;
            return S_OK;
        }

        public int Reset()
        {
            _index = 0;
            return S_OK;
        }

        public void Clone(out ComTypes.IEnumFORMATETC newEnum)
        {
            newEnum = new StandardEnumFormatEtc(_formats, _index);
        }
    }

    private sealed class OleDropSource : IDropSource
    {
        private const int MK_LBUTTON = 0x0001;

        public int QueryContinueDrag(bool fEscapePressed, int grfKeyState)
        {
            if (fEscapePressed)
            {
                return DRAGDROP_S_CANCEL;
            }

            if ((grfKeyState & MK_LBUTTON) == 0)
            {
                return DRAGDROP_S_DROP;
            }

            return S_OK;
        }

        public int GiveFeedback(int dwEffect)
        {
            return DRAGDROP_S_USEDEFAULTCURSORS;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(
        ComTypes.IDataObject pDataObj,
        IDropSource pDropSource,
        int dwOKEffects,
        out int pdwEffect);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref ComTypes.STGMEDIUM pmedium);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}

[ComImport]
[Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectAsyncCapability
{
    void SetAsyncMode(int fDoOpAsync);
    void GetAsyncMode(out int pfIsOpAsync);
    void StartOperation([In] ComTypes.IBindCtx? pbcReserved);
    void InOperation(out int pfInAsyncOp);
    void EndOperation(int hResult, [In] ComTypes.IBindCtx? pbcReserved, uint dwEffects);
}

[ComImport]
[Guid("00000121-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDropSource
{
    [PreserveSig]
    int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, int grfKeyState);

    [PreserveSig]
    int GiveFeedback(int dwEffect);
}
