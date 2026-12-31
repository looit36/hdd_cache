using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using Microsoft.Win32.SafeHandles;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace TurboCache.Core;

public sealed class CachedFileSystem : FileSystemBase
{
    private const int AllocationUnit = 4096;

    // Win32 constants
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_ARCHIVE = 0x00000020;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    private const uint FILE_READ_ATTRIBUTES = 0x0080;
    private const uint FILE_WRITE_ATTRIBUTES = 0x0100;
    private const uint FILE_SHARE_ALL = 0x00000001 | 0x00000002 | 0x00000004; // READ | WRITE | DELETE

    private const uint CREATE_NEW = 1;
    private const uint OPEN_EXISTING = 3;

    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_RANDOM_ACCESS = 0x10000000;

    private const uint MOVEFILE_REPLACE_EXISTING = 0x00000001;

    private const uint OWNER_SECURITY_INFORMATION = 0x00000001;
    private const uint GROUP_SECURITY_INFORMATION = 0x00000002;
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint SACL_SECURITY_INFORMATION = 0x00000008;
    private const uint DEFAULT_SECURITY_INFO =
        OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;

    private readonly string _rootPath;
    private readonly string _volumeLabel;
    private readonly ChunkCacheEngine _engine;

    private static readonly DirectoryEntryComparer DirEntryComparer = new();

    public CachedFileSystem(string rootPath, string volumeLabel, ChunkCacheEngine engine)
    {
        _rootPath = Path.GetFullPath(rootPath).TrimEnd('\\');
        _volumeLabel = string.IsNullOrWhiteSpace(volumeLabel) ? "TurboCache" : volumeLabel;
        _engine = engine;
    }

    private string ConcatPath(string fileName) => _rootPath + fileName;

    private static int StatusFromLastWin32Error()
    {
        int err = Marshal.GetLastWin32Error();
        return err == 0 ? STATUS_UNEXPECTED_IO_ERROR : NtStatusFromWin32((uint)err);
    }

    public override int ExceptionHandler(Exception ex)
    {
        int hr = ex.HResult;
        if (0x80070000 == (unchecked((uint)hr) & 0xFFFF0000))
            return NtStatusFromWin32((uint)hr & 0xFFFF);
        return STATUS_UNEXPECTED_IO_ERROR;
    }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = AllocationUnit;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.VolumeInfoTimeout = 1000;
        host.DirInfoTimeout = 1000;
        host.SecurityTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        host.PostCleanupWhenModifiedOnly = true;
        host.PassQueryDirectoryPattern = true;
        host.FlushAndPurgeOnCleanup = true;
        host.FileSystemName = "NTFS";

        try
        {
            host.VolumeCreationTime = (ulong)Directory.GetCreationTimeUtc(_rootPath + "\\").ToFileTimeUtc();
        }
        catch
        {
            host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        }

        // Deterministic volume serial derived from source path
        host.VolumeSerialNumber = (uint)(_rootPath.ToUpperInvariant().GetHashCode() ^ 0x54555242);
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        if (GetDiskFreeSpaceExW(_rootPath + "\\", out _, out ulong totalBytes, out ulong totalFreeBytes))
        {
            volumeInfo.TotalSize = totalBytes;
            volumeInfo.FreeSize = totalFreeBytes;
        }
        volumeInfo.SetVolumeLabel(_volumeLabel);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(
        string fileName,
        out uint fileAttributes,
        ref byte[]? securityDescriptor)
    {
        string fullPath = ConcatPath(fileName);
        uint attrs = GetFileAttributesW(fullPath);
        if (attrs == INVALID_FILE_ATTRIBUTES)
        {
            fileAttributes = 0;
            return StatusFromLastWin32Error();
        }

        fileAttributes = attrs;
        if (securityDescriptor != null)
        {
            if (TryGetFileSecurity(fullPath, DEFAULT_SECURITY_INFO, out byte[]? sd))
                securityDescriptor = sd;
            else
                securityDescriptor = null;
        }

        return STATUS_SUCCESS;
    }

    public override int Create(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        uint fileAttributes,
        byte[]? securityDescriptor,
        ulong allocationSize,
        out object? fileNode,
        out object? fileDesc0,
        out FileInfo fileInfo,
        out string? normalizedName)
    {
        fileNode = null;
        fileDesc0 = null;
        fileInfo = default;
        normalizedName = null;

        string fullPath = ConcatPath(fileName);
        bool isDir = (createOptions & FILE_DIRECTORY_FILE) != 0;

        GCHandle sdPin = default;
        IntPtr secAttrPtr = IntPtr.Zero;
        SECURITY_ATTRIBUTES secAttr = default;

        try
        {
            if (securityDescriptor != null && securityDescriptor.Length > 0)
            {
                sdPin = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
                secAttr = new SECURITY_ATTRIBUTES
                {
                    nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    lpSecurityDescriptor = sdPin.AddrOfPinnedObject(),
                    bInheritHandle = false
                };
                secAttrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_ATTRIBUTES>());
                Marshal.StructureToPtr(secAttr, secAttrPtr, false);
            }

            if (isDir)
            {
                if (!CreateDirectoryW(fullPath, secAttrPtr))
                    return StatusFromLastWin32Error();

                if (fileAttributes != 0)
                    SetFileAttributesW(fullPath, fileAttributes);

                SafeFileHandle dirHandle = OpenWin32Handle(fullPath, grantedAccess | FILE_READ_ATTRIBUTES, true);
                if (dirHandle.IsInvalid)
                    return StatusFromLastWin32Error();

                var desc = new FileDesc(dirHandle, fullPath, fileName, isDirectory: true, fileMeta: null);
                int st = desc.FillFileInfo(out fileInfo);
                if (st < 0)
                {
                    desc.Dispose();
                    return st;
                }

                fileDesc0 = desc;
                return STATUS_SUCCESS;
            }
            else
            {
                uint attrs = (fileAttributes == 0 ? FILE_ATTRIBUTE_NORMAL : fileAttributes) | FILE_ATTRIBUTE_ARCHIVE;
                SafeFileHandle handle = CreateFileW(
                    fullPath,
                    grantedAccess | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
                    FILE_SHARE_ALL,
                    secAttrPtr,
                    CREATE_NEW,
                    attrs | FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_RANDOM_ACCESS,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                    return StatusFromLastWin32Error();

                _engine.InvalidateFile(fileName);
                var desc = new FileDesc(handle, fullPath, fileName, isDirectory: false, fileMeta: null);
                int st = desc.FillFileInfo(out fileInfo);
                if (st < 0)
                {
                    desc.Dispose();
                    return st;
                }

                desc.FileMeta = _engine.RegisterOrValidateFile(
                    fileName,
                    (long)fileInfo.FileSize,
                    (long)fileInfo.LastWriteTime);

                fileDesc0 = desc;
                return STATUS_SUCCESS;
            }
        }
        finally
        {
            if (secAttrPtr != IntPtr.Zero) Marshal.FreeHGlobal(secAttrPtr);
            if (sdPin.IsAllocated) sdPin.Free();
        }
    }

    public override int Open(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        out object? fileNode,
        out object? fileDesc0,
        out FileInfo fileInfo,
        out string? normalizedName)
    {
        fileNode = null;
        fileDesc0 = null;
        fileInfo = default;
        normalizedName = null;

        string fullPath = ConcatPath(fileName);
        uint attrs = GetFileAttributesW(fullPath);
        if (attrs == INVALID_FILE_ATTRIBUTES)
            return StatusFromLastWin32Error();

        bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
        if (isDir && (createOptions & FILE_NON_DIRECTORY_FILE) != 0)
            return STATUS_FILE_IS_A_DIRECTORY;
        if (!isDir && (createOptions & FILE_DIRECTORY_FILE) != 0)
            return STATUS_NOT_A_DIRECTORY;

        SafeFileHandle handle = OpenWin32Handle(fullPath, grantedAccess, isDir);
        if (handle.IsInvalid)
            return StatusFromLastWin32Error();

        var desc = new FileDesc(handle, fullPath, fileName, isDir, fileMeta: null);
        int st = desc.FillFileInfo(out fileInfo);
        if (st < 0)
        {
            desc.Dispose();
            return st;
        }

        if (!isDir)
        {
            desc.FileMeta = _engine.RegisterOrValidateFile(
                fileName,
                (long)fileInfo.FileSize,
                (long)fileInfo.LastWriteTime);
        }

        fileDesc0 = desc;
        return STATUS_SUCCESS;
    }

    private static SafeFileHandle OpenWin32Handle(string fullPath, uint grantedAccess, bool isDir)
    {
        uint flags = FILE_FLAG_BACKUP_SEMANTICS;
        if (!isDir) flags |= FILE_FLAG_RANDOM_ACCESS;

        uint desired = grantedAccess | FILE_READ_ATTRIBUTES;
        SafeFileHandle handle = CreateFileW(
            fullPath,
            desired,
            FILE_SHARE_ALL,
            IntPtr.Zero,
            OPEN_EXISTING,
            flags,
            IntPtr.Zero);

        if (!handle.IsInvalid)
            return handle;

        // Fallback with exact GrantedAccess if adding FILE_READ_ATTRIBUTES was denied
        int err = Marshal.GetLastWin32Error();
        if (err == 5 /* ERROR_ACCESS_DENIED */ && desired != grantedAccess)
        {
            handle.Dispose();
            return CreateFileW(
                fullPath,
                grantedAccess,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                flags,
                IntPtr.Zero);
        }

        return handle;
    }

    public override int Overwrite(
        object? fileNode,
        object fileDesc0,
        uint fileAttributes,
        bool replaceFileAttributes,
        ulong allocationSize,
        out FileInfo fileInfo)
    {
        var desc = (FileDesc)fileDesc0;
        fileInfo = default;

        if (replaceFileAttributes)
        {
            int stAttr = desc.SetBasicInfo(fileAttributes | FILE_ATTRIBUTE_ARCHIVE, 0, 0, 0);
            if (stAttr < 0) return stAttr;
        }
        else if (fileAttributes != 0)
        {
            if (desc.FillFileInfo(out var cur) == STATUS_SUCCESS)
            {
                int stAttr = desc.SetBasicInfo(cur.FileAttributes | fileAttributes | FILE_ATTRIBUTE_ARCHIVE, 0, 0, 0);
                if (stAttr < 0) return stAttr;
            }
        }

        if (!desc.SetLength(0))
            return StatusFromLastWin32Error();

        _engine.InvalidateFile(desc.RelativePath);
        int st = desc.FillFileInfo(out fileInfo);
        if (st == STATUS_SUCCESS && !desc.IsDirectory)
        {
            desc.FileMeta = _engine.RegisterOrValidateFile(
                desc.RelativePath,
                (long)fileInfo.FileSize,
                (long)fileInfo.LastWriteTime);
        }
        return st;
    }

    public override void Cleanup(object? fileNode, object fileDesc0, string? fileName, uint flags)
    {
        var desc = (FileDesc)fileDesc0;
        if ((flags & CleanupDelete) != 0)
        {
            desc.SetDeleteDisposition();
            _engine.InvalidateFile(desc.RelativePath);
            desc.Dispose();
        }
    }

    public override void Close(object? fileNode, object fileDesc0)
    {
        var desc = (FileDesc)fileDesc0;
        desc.Dispose();
    }

    public override unsafe int Read(
        object? fileNode,
        object fileDesc0,
        IntPtr buffer,
        ulong offset,
        uint length,
        out uint bytesTransferred)
    {
        var desc = (FileDesc)fileDesc0;
        bytesTransferred = 0;

        if (desc.Handle.IsInvalid || desc.Handle.IsClosed)
            return STATUS_INVALID_HANDLE;

        if (!GetFileSizeEx(desc.Handle, out long fileSize))
            return StatusFromLastWin32Error();

        if ((long)offset >= fileSize)
            return STATUS_END_OF_FILE;

        if (length == 0)
            return STATUS_SUCCESS;

        var span = new Span<byte>((void*)buffer, (int)length);
        int read = _engine.ReadCached(desc.FileMeta, desc.Handle, fileSize, (long)offset, span);
        if (read == 0 && (long)offset >= fileSize)
            return STATUS_END_OF_FILE;

        bytesTransferred = (uint)read;
        return STATUS_SUCCESS;
    }

    public override unsafe int Write(
        object? fileNode,
        object fileDesc0,
        IntPtr buffer,
        ulong offset,
        uint length,
        bool writeToEndOfFile,
        bool constrainedIo,
        out uint bytesTransferred,
        out FileInfo fileInfo)
    {
        var desc = (FileDesc)fileDesc0;
        bytesTransferred = 0;
        fileInfo = default;

        if (desc.Handle.IsInvalid || desc.Handle.IsClosed)
            return STATUS_INVALID_HANDLE;

        if (!GetFileSizeEx(desc.Handle, out long fileSize))
            return StatusFromLastWin32Error();

        long writeOffset = writeToEndOfFile ? fileSize : (long)offset;

        if (constrainedIo)
        {
            if (writeOffset >= fileSize)
            {
                return desc.FillFileInfo(out fileInfo);
            }
            if (writeOffset + length > fileSize)
                length = (uint)(fileSize - writeOffset);
        }

        if (length > 0)
        {
            var src = new ReadOnlySpan<byte>((void*)buffer, (int)length);
            RandomAccess.Write(desc.Handle, src, writeOffset);
            bytesTransferred = length;
            _engine.Stats.RecordWrite(length);
        }

        int st = desc.FillFileInfo(out fileInfo);
        if (st == STATUS_SUCCESS)
        {
            _engine.InvalidateRange(
                desc.FileMeta,
                writeOffset,
                (int)bytesTransferred,
                (long)fileInfo.FileSize,
                (long)fileInfo.LastWriteTime);
        }
        return st;
    }

    public override int Flush(object? fileNode, object? fileDesc0, out FileInfo fileInfo)
    {
        fileInfo = default;
        if (fileDesc0 == null)
            return STATUS_SUCCESS;

        var desc = (FileDesc)fileDesc0;
        if (!desc.IsDirectory && !desc.Handle.IsInvalid && !desc.Handle.IsClosed)
        {
            FlushFileBuffers(desc.Handle);
        }
        return desc.FillFileInfo(out fileInfo);
    }

    public override int GetFileInfo(object? fileNode, object fileDesc0, out FileInfo fileInfo)
    {
        var desc = (FileDesc)fileDesc0;
        return desc.FillFileInfo(out fileInfo);
    }

    public override int SetBasicInfo(
        object? fileNode,
        object fileDesc0,
        uint fileAttributes,
        ulong creationTime,
        ulong lastAccessTime,
        ulong lastWriteTime,
        ulong changeTime,
        out FileInfo fileInfo)
    {
        var desc = (FileDesc)fileDesc0;
        int st = desc.SetBasicInfo(fileAttributes, creationTime, lastAccessTime, lastWriteTime);
        if (st < 0)
        {
            fileInfo = default;
            return st;
        }
        st = desc.FillFileInfo(out fileInfo);
        if (st == STATUS_SUCCESS && lastWriteTime != 0 && !desc.IsDirectory)
        {
            desc.FileMeta?.UpdateMetadata((long)fileInfo.FileSize, (long)fileInfo.LastWriteTime);
        }
        return st;
    }

    public override int SetFileSize(
        object? fileNode,
        object fileDesc0,
        ulong newSize,
        bool setAllocationSize,
        out FileInfo fileInfo)
    {
        var desc = (FileDesc)fileDesc0;
        fileInfo = default;

        if (!GetFileSizeEx(desc.Handle, out long curSize))
            return StatusFromLastWin32Error();

        if (!setAllocationSize || (ulong)curSize > newSize)
        {
            if (!desc.SetLength((long)newSize))
                return StatusFromLastWin32Error();

            _engine.InvalidateFile(desc.RelativePath);
        }

        int st = desc.FillFileInfo(out fileInfo);
        if (st == STATUS_SUCCESS && !desc.IsDirectory)
        {
            desc.FileMeta = _engine.RegisterOrValidateFile(
                desc.RelativePath,
                (long)fileInfo.FileSize,
                (long)fileInfo.LastWriteTime);
        }
        return st;
    }

    public override int CanDelete(object? fileNode, object fileDesc0, string fileName)
    {
        var desc = (FileDesc)fileDesc0;
        if (!desc.CanDeleteCheck())
            return StatusFromLastWin32Error();
        return STATUS_SUCCESS;
    }

    public override int Rename(
        object? fileNode,
        object fileDesc0,
        string fileName,
        string newFileName,
        bool replaceIfExists)
    {
        string fullOld = ConcatPath(fileName);
        string fullNew = ConcatPath(newFileName);

        if (!MoveFileExW(fullOld, fullNew, replaceIfExists ? MOVEFILE_REPLACE_EXISTING : 0))
            return StatusFromLastWin32Error();

        _engine.RenameFile(fileName, newFileName);
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object? fileNode, object fileDesc0, ref byte[]? securityDescriptor)
    {
        var desc = (FileDesc)fileDesc0;
        if (TryGetKernelObjectSecurity(desc.Handle, DEFAULT_SECURITY_INFO, out byte[]? sd))
        {
            securityDescriptor = sd;
            return STATUS_SUCCESS;
        }
        if (TryGetFileSecurity(desc.FullPath, DEFAULT_SECURITY_INFO, out sd))
        {
            securityDescriptor = sd;
            return STATUS_SUCCESS;
        }
        return StatusFromLastWin32Error();
    }

    public override int SetSecurity(
        object? fileNode,
        object fileDesc0,
        AccessControlSections sections,
        byte[] securityDescriptor)
    {
        var desc = (FileDesc)fileDesc0;
        uint secInfo = 0;
        if ((sections & AccessControlSections.Owner) != 0) secInfo |= OWNER_SECURITY_INFORMATION;
        if ((sections & AccessControlSections.Group) != 0) secInfo |= GROUP_SECURITY_INFORMATION;
        if ((sections & AccessControlSections.Access) != 0) secInfo |= DACL_SECURITY_INFORMATION;
        if ((sections & AccessControlSections.Audit) != 0) secInfo |= SACL_SECURITY_INFORMATION;

        if (!SetKernelObjectSecurity(desc.Handle, secInfo, securityDescriptor))
        {
            if (!SetFileSecurityW(desc.FullPath, secInfo, securityDescriptor))
                return StatusFromLastWin32Error();
        }
        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(
        object? fileNode,
        object fileDesc0,
        string? pattern,
        string? marker,
        ref object? context,
        out string? fileName,
        out FileInfo fileInfo)
    {
        var desc = (FileDesc)fileDesc0;
        if (desc.DirectoryEntries == null)
        {
            string searchPattern = string.IsNullOrEmpty(pattern)
                ? "*"
                : pattern.Replace('<', '*').Replace('>', '?').Replace('"', '.');

            var list = new SortedList(StringComparer.OrdinalIgnoreCase);
            var dirInfo = new DirectoryInfo(desc.FullPath);

            // Include "." and ".." for non-root directories
            if (desc.RelativePath != "\\" && dirInfo.Parent != null)
            {
                list["."] = dirInfo;
                list[".."] = dirInfo.Parent;
            }

            try
            {
                foreach (var entry in dirInfo.EnumerateFileSystemInfos(searchPattern))
                {
                    if (!list.ContainsKey(entry.Name))
                        list[entry.Name] = entry;
                }
            }
            catch
            {
                // Gracefully skip protected system directories
            }

            desc.DirectoryEntries = new DictionaryEntry[list.Count];
            list.CopyTo(desc.DirectoryEntries, 0);
        }

        int index;
        if (context == null)
        {
            index = 0;
            if (marker != null)
            {
                index = Array.BinarySearch(
                    desc.DirectoryEntries,
                    new DictionaryEntry(marker, null),
                    DirEntryComparer);
                index = index >= 0 ? index + 1 : ~index;
            }
        }
        else
        {
            index = (int)context;
        }

        if (index < desc.DirectoryEntries.Length)
        {
            context = index + 1;
            fileName = (string)desc.DirectoryEntries[index].Key;
            FillFileInfoFromFsi((FileSystemInfo)desc.DirectoryEntries[index].Value!, out fileInfo);
            return true;
        }

        fileName = null;
        fileInfo = default;
        return false;
    }

    private static void FillFileInfoFromFsi(FileSystemInfo info, out FileInfo fi)
    {
        fi = default;
        fi.FileAttributes = (uint)info.Attributes;
        fi.ReparseTag = 0;
        fi.FileSize = info is System.IO.FileInfo f ? (ulong)f.Length : 0;
        fi.AllocationSize = (fi.FileSize + AllocationUnit - 1) / AllocationUnit * AllocationUnit;
        fi.CreationTime = (ulong)info.CreationTimeUtc.ToFileTimeUtc();
        fi.LastAccessTime = (ulong)info.LastAccessTimeUtc.ToFileTimeUtc();
        fi.LastWriteTime = (ulong)info.LastWriteTimeUtc.ToFileTimeUtc();
        fi.ChangeTime = fi.LastWriteTime;
        fi.IndexNumber = 0;
        fi.HardLinks = 0;
    }

    private static bool TryGetFileSecurity(string path, uint secInfo, out byte[]? sd)
    {
        sd = null;
        GetFileSecurityW(path, secInfo, null, 0, out uint needed);
        if (needed == 0) return false;
        byte[] buf = new byte[needed];
        if (!GetFileSecurityW(path, secInfo, buf, needed, out _))
            return false;
        sd = buf;
        return true;
    }

    private static bool TryGetKernelObjectSecurity(SafeFileHandle handle, uint secInfo, out byte[]? sd)
    {
        sd = null;
        if (handle.IsInvalid || handle.IsClosed) return false;
        GetKernelObjectSecurity(handle, secInfo, null, 0, out uint needed);
        if (needed == 0) return false;
        byte[] buf = new byte[needed];
        if (!GetKernelObjectSecurity(handle, secInfo, buf, needed, out _))
            return false;
        sd = buf;
        return true;
    }

    private sealed class DirectoryEntryComparer : IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (string)((DictionaryEntry)x!).Key;
            var b = (string)((DictionaryEntry)y!).Key;
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class FileDesc : IDisposable
    {
        public SafeFileHandle Handle { get; }
        public string FullPath { get; }
        public string RelativePath { get; }
        public bool IsDirectory { get; }
        public FileMeta? FileMeta { get; set; }
        public DictionaryEntry[]? DirectoryEntries { get; set; }

        public FileDesc(SafeFileHandle handle, string fullPath, string relativePath, bool isDirectory, FileMeta? fileMeta)
        {
            Handle = handle;
            FullPath = fullPath;
            RelativePath = relativePath;
            IsDirectory = isDirectory;
            FileMeta = fileMeta;
        }

        public int FillFileInfo(out FileInfo fi)
        {
            fi = default;
            if (!GetFileInformationByHandle(Handle, out var info))
                return StatusFromLastWin32Error();

            ulong size = IsDirectory ? 0 : (((ulong)info.nFileSizeHigh << 32) | info.nFileSizeLow);
            fi.FileAttributes = info.dwFileAttributes;
            fi.ReparseTag = 0;
            fi.FileSize = size;
            fi.AllocationSize = (size + AllocationUnit - 1) / AllocationUnit * AllocationUnit;
            fi.CreationTime = info.ftCreationTime;
            fi.LastAccessTime = info.ftLastAccessTime;
            fi.LastWriteTime = info.ftLastWriteTime;
            fi.ChangeTime = fi.LastWriteTime;
            fi.IndexNumber = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            fi.HardLinks = 0;
            return STATUS_SUCCESS;
        }

        public int SetBasicInfo(uint fileAttributes, ulong creationTime, ulong lastAccessTime, ulong lastWriteTime)
        {
            if (fileAttributes == 0)
                fileAttributes = FILE_ATTRIBUTE_NORMAL;

            var info = new FILE_BASIC_INFO();
            if (fileAttributes != unchecked((uint)-1))
                info.FileAttributes = fileAttributes;
            if (creationTime != 0)
                info.CreationTime = creationTime;
            if (lastAccessTime != 0)
                info.LastAccessTime = lastAccessTime;
            if (lastWriteTime != 0)
                info.LastWriteTime = lastWriteTime;

            if (!SetFileInformationByHandle(Handle, 0 /* FileBasicInfo */, ref info, (uint)Marshal.SizeOf<FILE_BASIC_INFO>()))
                return StatusFromLastWin32Error();

            return STATUS_SUCCESS;
        }

        public bool SetLength(long newLength)
        {
            var eof = new FILE_END_OF_FILE_INFO { EndOfFile = newLength };
            return SetFileInformationByHandle(Handle, 6 /* FileEndOfFileInfo */, ref eof, (uint)Marshal.SizeOf<FILE_END_OF_FILE_INFO>());
        }

        public bool CanDeleteCheck()
        {
            if (IsDirectory)
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(FullPath).Any())
                    {
                        SetLastError(145); // ERROR_DIR_NOT_EMPTY
                        return false;
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
            return true;
        }

        public void SetDeleteDisposition()
        {
            var disp = new FILE_DISPOSITION_INFO { DeleteFile = true };
            SetFileInformationByHandle(Handle, 4 /* FileDispositionInfo */, ref disp, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>());
        }

        public void Dispose()
        {
            if (!Handle.IsClosed)
                Handle.Dispose();
        }
    }

    // --- Win32 Interop ---

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public ulong ftCreationTime;
        public ulong ftLastAccessTime;
        public ulong ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public ulong CreationTime;
        public ulong LastAccessTime;
        public ulong LastWriteTime;
        public ulong ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_DISPOSITION_INFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_END_OF_FILE_INFO
    {
        public long EndOfFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSizeEx(SafeFileHandle hFile, out long lpFileSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        ref FILE_BASIC_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        ref FILE_DISPOSITION_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        ref FILE_END_OF_FILE_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [DllImport("kernel32.dll")]
    private static extern void SetLastError(uint dwErrCode);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSecurityW(
        string lpFileName,
        uint requestedInformation,
        byte[]? pSecurityDescriptor,
        uint nLength,
        out uint lpnLengthNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurityW(
        string lpFileName,
        uint securityInformation,
        byte[] pSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(
        SafeFileHandle handle,
        uint requestedInformation,
        byte[]? pSecurityDescriptor,
        uint nLength,
        out uint lpnLengthNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(
        SafeFileHandle handle,
        uint securityInformation,
        byte[] pSecurityDescriptor);
}
