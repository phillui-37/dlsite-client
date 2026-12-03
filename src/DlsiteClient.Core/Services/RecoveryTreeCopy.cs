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
        using var root = Open(source, source, directory: true);
        CopyDirectory(root, source, destination, beforeOpen, new byte[81920], ct);
    }

    private static void CopyDirectory(SafeFileHandle handle, string source, string destination,
        Action<string>? beforeOpen, byte[] buffer, CancellationToken ct)
    {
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
                using var input = new FileStream(child, FileAccess.Read);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                }
                output.Flush();
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode(child));
                File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc(child));
            }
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

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseLinux(int fd);
}
