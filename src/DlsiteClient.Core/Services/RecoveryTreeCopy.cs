using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DlsiteClient.Core.Services;

internal static class RecoveryTreeCopy
{
    internal static void Copy(string source, string destination, Action<string>? beforeOpen, CancellationToken ct)
    {
        source = RecoveryPaths.Normalize(source);
        RecoveryPaths.RejectLinks(source);
        if (OperatingSystem.IsMacOS())
        {
            var (macRoot, resolvedRoot) = OpenMacOsRoot(source);
            using (macRoot)
                CopyMacOsDirectory(macRoot, resolvedRoot, destination, beforeOpen, new byte[81920], ct);
            return;
        }
        using var root = Open(source, source, directory: true);
        CopyDirectory(root, source, destination, beforeOpen, new byte[81920], ct);
    }

    private static void CopyDirectory(SafeFileHandle handle, string source, string destination,
        Action<string>? beforeOpen, byte[] buffer, CancellationToken ct)
    {
        if (OperatingSystem.IsMacOS())
        {
            CopyMacOsDirectory(handle, source, destination, beforeOpen, buffer, ct);
            return;
        }
        var directory = OperatingSystem.IsLinux() ? DescriptorPath(handle) : source;
        var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos();
        if (OperatingSystem.IsWindows())
        {
            // Keep the directory pinned while enumerating its names. Each child is
            // then opened and verified independently before it is read.
            entries = entries.ToArray();
            handle.Dispose();
        }
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var expected = Path.Combine(source, entry.Name);
            var target = Path.Combine(destination, entry.Name);
            beforeOpen?.Invoke(expected);
            var isDirectory = entry is DirectoryInfo;
            using var child = Open(entry.FullName, expected, isDirectory);
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                CopyDirectory(child, expected, target, beforeOpen, buffer, ct);
            }
            else
            {
                CopyRegularFile(child, target, buffer, ct);
            }
        }
    }

    private static void CopyRegularFile(SafeFileHandle child, string target, byte[] buffer, CancellationToken ct)
    {
        using var input = new FileStream(child, FileAccess.Read);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(buffer, 0, count);
        }
        output.Flush();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode(child));
        File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc(child));
    }

    private static void CopyMacOsDirectory(SafeFileHandle handle, string source, string destination,
        Action<string>? beforeOpen, byte[] buffer, CancellationToken ct)
    {
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var dirFd = checked((int)handle.DangerousGetHandle().ToInt64());
            var names = ReadMacOsDirectoryNames(dirFd, source, ct);
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                var expected = Path.Combine(source, name);
                var target = Path.Combine(destination, name);
                beforeOpen?.Invoke(expected);
                var (child, isDirectory) = OpenMacOsAt(dirFd, name, expected);
                using (child)
                {
                    if (isDirectory)
                    {
                        Directory.CreateDirectory(target);
                        CopyMacOsDirectory(child, expected, target, beforeOpen, buffer, ct);
                    }
                    else
                    {
                        CopyRegularFile(child, target, buffer, ct);
                    }
                }
            }
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    private static SafeFileHandle Open(string path, string expected, bool directory)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
            var handle = CreateFileW(path, 0x80000000, 1, IntPtr.Zero, 3,
                openReparsePoint | backupSemantics, IntPtr.Zero);
            try
            {
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == 32) throw new IOException(expected, new Win32Exception(error));
                    throw new BackupOperationException("backup.unsafePath");
                }
                if (!GetFileInformationByHandleEx(handle, 9, out var tag, 8)
                    || RecoveryPaths.IsLink(tag.Attributes)
                    || directory != tag.Attributes.HasFlag(FileAttributes.Directory))
                    throw new BackupOperationException("backup.unsafePath");

                var finalPath = new StringBuilder(512);
                var length = GetFinalPathNameByHandleW(handle, finalPath, (uint)finalPath.Capacity, 0);
                if (length >= finalPath.Capacity && length <= 32768)
                {
                    finalPath.EnsureCapacity((int)length);
                    length = GetFinalPathNameByHandleW(handle, finalPath, (uint)finalPath.Capacity, 0);
                }
                if (length == 0 || length >= finalPath.Capacity)
                    throw new BackupOperationException("backup.unsafePath");
                var resolved = finalPath.ToString();
                if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    resolved = @"\\" + resolved[8..];
                else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
                VerifyPath(resolved, expected);
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        if (OperatingSystem.IsMacOS())
            return OpenMacOs(path, expected, directory);

        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var noFollow = LinuxNoFollowFlag(RuntimeInformation.ProcessArchitecture);
        const int closeOnExec = 0x80000, nonBlock = 0x800;
        var fd = OpenLinux(path, noFollow | closeOnExec | nonBlock);
        if (fd < 0) throw new BackupOperationException("backup.unsafePath");
        // SafeFileHandle reserves zero. Duplicate it if stdin was closed.
        if (fd == 0)
        {
            fd = DuplicateLinux(fd, 1030, 1); // F_DUPFD_CLOEXEC
            CloseLinux(0);
            if (fd < 0) throw new BackupOperationException("backup.unsafePath");
        }
        var linuxHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        try
        {
            const int emptyPath = 0x1000, statxType = 1, typeMask = 0xf000;
            if (StatLinux(fd, "", emptyPath, statxType, out var stat) != 0
                || (stat.Mask & statxType) == 0 || (stat.Mode & typeMask) != (directory ? 0x4000 : 0x8000))
                throw new BackupOperationException("backup.unsafePath");
            var resolved = new FileInfo(DescriptorPath(linuxHandle)).ResolveLinkTarget(false)?.FullName;
            VerifyPath(resolved, expected);
            return linuxHandle;
        }
        catch
        {
            linuxHandle.Dispose();
            throw;
        }
    }

    private const int MacNonBlock = 0x4;
    private const int MacNoFollow = 0x100;
    private const int MacDirectoryFlag = 0x100000;
    private const int MacCloseOnExec = 0x1000000;
    private const int MacDupFdCloExec = 67;
    private const int MacGetPath = 50;
    private const int MacPcCaseSensitive = 11;
    private const int MacEnoent = 2;
    private const int MacMaxPathLen = 1024;
    private const ushort MacTypeMask = 0xf000;
    private const ushort MacDirType = 0x4000;
    private const ushort MacRegType = 0x8000;

    internal static string ResolveMacOsLeasePath(string normalizedPath, bool uppercaseWhenCaseInsensitive = true)
    {
        if (!OperatingSystem.IsMacOS()) return normalizedPath;
        var trailing = new Stack<string>();
        for (string? current = normalizedPath; !string.IsNullOrEmpty(current);)
        {
            var fd = OpenMac(current, MacCloseOnExec | MacNonBlock);
            if (fd < 0)
            {
                if (Marshal.GetLastPInvokeError() != MacEnoent)
                    throw new BackupOperationException("backup.unsafePath");
            }
            else
            {
                try
                {
                    var caseSensitive = FpathconfMac(fd, MacPcCaseSensitive);
                    if (caseSensitive < 0)
                        throw new BackupOperationException("backup.unsafePath");
                    var buf = new byte[MacMaxPathLen];
                    if (FcntlMacPath(fd, MacGetPath, buf) != 0)
                        throw new BackupOperationException("backup.unsafePath");
                    var nul = Array.IndexOf(buf, (byte)0);
                    if (nul <= 0)
                        throw new BackupOperationException("backup.unsafePath");
                    var resolved = Encoding.UTF8.GetString(buf, 0, nul);
                    while (trailing.Count > 0)
                        resolved = Path.Combine(resolved, trailing.Pop());
                    resolved = Path.TrimEndingDirectorySeparator(resolved).Normalize(NormalizationForm.FormD);
                    return uppercaseWhenCaseInsensitive && caseSensitive == 0 ? resolved.ToUpperInvariant() : resolved;
                }
                finally { CloseMac(fd); }
            }
            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current) break;
            trailing.Push(Path.GetFileName(current));
            current = parent;
        }
        throw new BackupOperationException("backup.unsafePath");
    }

    private static (SafeFileHandle Handle, string ResolvedPath) OpenMacOsRoot(string expected)
    {
        var flags = MacNoFollow | MacCloseOnExec | MacNonBlock | MacDirectoryFlag;
        var fd = OpenMac(expected, flags);
        var (handle, isDir, resolved) = WrapAndVerifyMacOsFd(fd, expected, expectedDirectory: true, allowCaseInsensitiveMatch: true);
        if (!isDir)
        {
            handle.Dispose();
            throw new BackupOperationException("backup.unsafePath");
        }
        return (handle, resolved);
    }

    private static SafeFileHandle OpenMacOs(string path, string expected, bool directory)
    {
        var flags = MacNoFollow | MacCloseOnExec | MacNonBlock | (directory ? MacDirectoryFlag : 0);
        var fd = OpenMac(path, flags);
        var (handle, isDir, _) = WrapAndVerifyMacOsFd(fd, expected, expectedDirectory: directory, allowCaseInsensitiveMatch: false);
        if (isDir != directory)
        {
            handle.Dispose();
            throw new BackupOperationException("backup.unsafePath");
        }
        return handle;
    }

    private static (SafeFileHandle Handle, bool IsDirectory) OpenMacOsAt(int dirFd, string name, string expected)
    {
        var fd = OpenAtMac(dirFd, name, MacNoFollow | MacCloseOnExec | MacNonBlock);
        var (handle, isDir, _) = WrapAndVerifyMacOsFd(fd, expected, expectedDirectory: null, allowCaseInsensitiveMatch: false);
        return (handle, isDir);
    }

    private static (SafeFileHandle Handle, bool IsDirectory, string ResolvedPath) WrapAndVerifyMacOsFd(
        int fd, string expected, bool? expectedDirectory, bool allowCaseInsensitiveMatch)
    {
        if (fd < 0) throw new BackupOperationException("backup.unsafePath");
        if (fd == 0)
        {
            fd = FcntlMacLong(fd, MacDupFdCloExec, 1);
            CloseMac(0);
            if (fd < 0) throw new BackupOperationException("backup.unsafePath");
        }
        var macHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        try
        {
            var statRc = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => FstatMacArm64(fd, out var sArm) == 0 ? sArm.Mode : -1,
                Architecture.X64 => FstatMacX64(fd, out var sX64) == 0 ? sX64.Mode : -1,
                _ => throw new PlatformNotSupportedException(
                    $"Unsupported macOS architecture for fstat: {RuntimeInformation.ProcessArchitecture}"),
            };
            if (statRc < 0) throw new BackupOperationException("backup.unsafePath");
            var fileType = (ushort)statRc & MacTypeMask;
            bool isDirectory;
            if (fileType == MacDirType) isDirectory = true;
            else if (fileType == MacRegType) isDirectory = false;
            else throw new BackupOperationException("backup.unsafePath");
            if (expectedDirectory is { } wantDir && wantDir != isDirectory)
                throw new BackupOperationException("backup.unsafePath");

            var buf = new byte[MacMaxPathLen];
            if (FcntlMacPath(fd, MacGetPath, buf) != 0)
                throw new BackupOperationException("backup.unsafePath");
            var nul = Array.IndexOf(buf, (byte)0);
            if (nul <= 0) throw new BackupOperationException("backup.unsafePath");
            var resolved = Encoding.UTF8.GetString(buf, 0, nul);
            var canonicalExpected = RecoveryPaths.CanonicalizeMacOsSystemPrefix(expected);
            if (allowCaseInsensitiveMatch)
            {
                var comparer = FpathconfMac(fd, MacPcCaseSensitive) == 0
                    ? StringComparer.OrdinalIgnoreCase
                    : RecoveryPaths.Comparer;
                if (!comparer.Equals(resolved.Normalize(NormalizationForm.FormD),
                        canonicalExpected.Normalize(NormalizationForm.FormD)))
                    throw new BackupOperationException("backup.unsafePath");
            }
            else if (!RecoveryPaths.Comparer.Equals(resolved, canonicalExpected))
            {
                throw new BackupOperationException("backup.unsafePath");
            }
            return (macHandle, isDirectory, resolved);
        }
        catch
        {
            macHandle.Dispose();
            throw;
        }
    }

    private static List<string> ReadMacOsDirectoryNames(int dirFd, string source, CancellationToken ct)
    {
        var dupFd = FcntlMacLong(dirFd, MacDupFdCloExec, 1);
        if (dupFd < 0) throw new BackupOperationException("backup.unsafePath");
        var dirPtr = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => FdOpenDirMacArm64(dupFd),
            Architecture.X64 => FdOpenDirMacX64(dupFd),
            _ => throw new PlatformNotSupportedException(
                $"Unsupported macOS architecture for fdopendir: {RuntimeInformation.ProcessArchitecture}"),
        };
        if (dirPtr == IntPtr.Zero)
        {
            CloseMac(dupFd);
            throw new BackupOperationException("backup.unsafePath");
        }
        var names = new List<string>();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Marshal.SetLastPInvokeError(0);
                var entryPtr = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? ReadDirMacArm64(dirPtr)
                    : ReadDirMacX64(dirPtr);
                if (entryPtr == IntPtr.Zero)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err != 0) throw new IOException(source, new Win32Exception(err));
                    break;
                }
                var namlen = (ushort)Marshal.ReadInt16(entryPtr, 18);
                if (namlen == 0 || namlen > MacMaxPathLen)
                    throw new BackupOperationException("backup.unsafePath");
                var raw = new byte[namlen];
                Marshal.Copy(IntPtr.Add(entryPtr, 21), raw, 0, namlen);
                var name = Encoding.UTF8.GetString(raw);
                if (name is "." or "..") continue;
                if (name.Contains('/') || name.Contains('\0'))
                    throw new BackupOperationException("backup.unsafePath");
                names.Add(name);
            }
        }
        finally
        {
            _ = CloseDirMac(dirPtr);
        }
        return names;
    }

    internal static int LinuxNoFollowFlag(Architecture architecture) => architecture switch
    {
        Architecture.X64 or Architecture.X86 => 0x20000,
        Architecture.Arm64 or Architecture.Arm => 0x8000,
        _ => throw new PlatformNotSupportedException($"Unsupported Linux architecture for O_NOFOLLOW: {architecture}"),
    };

    private static void VerifyPath(string? resolved, string expected)
    {
        // Exact equality also rejects redirection to a different entry within the backup.
        if (!RecoveryPaths.Comparer.Equals(resolved, expected))
            throw new BackupOperationException("backup.unsafePath");
    }

    private static string DescriptorPath(SafeFileHandle handle) =>
        "/proc/self/fd/" + handle.DangerousGetHandle().ToInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind,
        out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int StatLinux(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx stat);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int DuplicateLinux(int fd, int command, int minimum);

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct StatMac
    {
        [FieldOffset(4)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseLinux(int fd);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "openat")]
    private static extern int OpenAtMac(int dirFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fdopendir")]
    private static extern IntPtr FdOpenDirMacArm64(int fd);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fdopendir$INODE64")]
    private static extern IntPtr FdOpenDirMacX64(int fd);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "readdir", SetLastError = true)]
    private static extern IntPtr ReadDirMacArm64(IntPtr dir);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "readdir$INODE64", SetLastError = true)]
    private static extern IntPtr ReadDirMacX64(IntPtr dir);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "closedir")]
    private static extern int CloseDirMac(IntPtr dir);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat")]
    private static extern int FstatMacArm64(int fd, out StatMac stat);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat$INODE64")]
    private static extern int FstatMacX64(int fd, out StatMac stat);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "__fcntl")]
    private static extern int FcntlMacLong(int fd, int command, nint arg);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "__fcntl")]
    private static extern int FcntlMacPath(int fd, int command, byte[] buffer);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fpathconf")]
    private static extern nint FpathconfMac(int fd, int name);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "close")]
    private static extern int CloseMac(int fd);
}
