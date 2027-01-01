using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MultiTerminal.Conversation
{
    internal static class ProjectShellSnapshot
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint BackupSemantics = 0x02000000;
        private const string ExtendedPathPrefix = @"\\?\";

        // The runner owns the fresh profile and discards it if staging throws. It launches only after Create returns.
        internal static void Create(string source, string destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string sourceRoot = LocalDrivePath(source);
            string destinationRoot = LocalDrivePath(destination);
            if (AntigravityFilePermissions.IsPrivate(sourceRoot)
                || AntigravityFilePermissions.Contains(sourceRoot, destinationRoot)
                || AntigravityFilePermissions.Contains(destinationRoot, sourceRoot))
                throw new ArgumentException("The command snapshot needs separate project and private workspace directories.");

            var ancestors = new Stack<SafeFileHandle>();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                PinDirectoryPath(sourceRoot, ancestors);
                PinDirectoryPath(destinationRoot, ancestors);
                using (var entries = Directory.EnumerateFileSystemEntries(destinationRoot).GetEnumerator())
                {
                    if (entries.MoveNext()) throw new IOException("The command workspace is not empty.");
                }

                CopyDirectory(sourceRoot, destinationRoot, buffer, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                while (ancestors.TryPop(out var ancestor)) ancestor.Dispose();
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private static string LocalDrivePath(string path)
        {
            string full = AntigravityFilePermissions.DrivePath(path);
            if (full == null || new DriveInfo(full[..3]).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
                throw new ArgumentException("The command snapshot needs absolute local drive paths.");
            return full;
        }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "Create owns the entire handle stack and disposes it even if staging fails.")]
        private static void PinDirectoryPath(string path, Stack<SafeFileHandle> handles)
        {
            // Open the drive root first, then pin each ancestor before the next Windows path lookup.
            string current = path[..3];
            handles.Push(OpenDirectory(current));
            RequireCanonicalDirectory(handles.Peek(), current);
            if (path.Length == current.Length) return;
            foreach (string segment in path[3..].Split('\\'))
            {
                current = Path.Combine(current, segment);
                handles.Push(OpenDirectory(current));
            }
            RequireCanonicalDirectory(handles.Peek(), current);
        }

        private static void RequireCanonicalDirectory(SafeFileHandle handle, string path)
        {
            // Reject substituted drives and short-name aliases before treating their spelling as a permission boundary.
            string expected = ExtendedPathPrefix + path;
            var canonical = new StringBuilder(expected.Length + 1);
            uint length = GetFinalPathNameByHandle(handle, canonical, (uint)canonical.Capacity, 0);
            if (length == 0 || length >= canonical.Capacity
                || !string.Equals(canonical.ToString(), expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The command snapshot needs canonical local directory paths.");
        }

        private static SafeFileHandle OpenDirectory(string path)
        {
            SafeFileHandle handle = Open(path, GenericRead, FileShare.Read, FileMode.Open);
            try
            {
                const FileAttributes checkedAttributes = FileAttributes.Directory | FileAttributes.ReparsePoint;
                if ((Information(handle).Attributes & checkedAttributes) != FileAttributes.Directory)
                    throw new IOException("The command snapshot requires an ordinary directory at every path component.");
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "Each entry handle has a using declaration inside the loop, including skipped links.")]
        private static void CopyDirectory(string source, string destination, byte[] buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = entry.Name;
                if (AntigravityFilePermissions.IsPrivateSegment(name) || name.EndsWith('.') || name.EndsWith(' ')
                    || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                // For ordinary entries the handle check also covers a reparse point introduced after enumeration.
                using SafeFileHandle input = Open(entry.FullName, GenericRead, FileShare.Read, FileMode.Open);
                FileInformation information = Information(input);
                if ((information.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                string target = Path.Combine(destination, name);
                if ((information.Attributes & FileAttributes.Directory) != 0)
                {
                    if (!CreateDirectory(ExtendedPathPrefix + target, IntPtr.Zero)) ThrowLastFileError();
                    using SafeFileHandle targetDirectory = OpenDirectory(target);
                    CopyDirectory(entry.FullName, target, buffer, cancellationToken);
                }
                else if (information.LinkCount == 1)
                {
                    using var output = Open(target, GenericWrite, FileShare.None, FileMode.CreateNew);
                    CopyFile(input, output, buffer, cancellationToken);
                }
            }
        }

        private static void CopyFile(SafeFileHandle source, SafeFileHandle destination, byte[] buffer, CancellationToken cancellationToken)
        {
            long offset = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = RandomAccess.Read(source, buffer, offset);
                if (read == 0) return;
                RandomAccess.Write(destination, buffer.AsSpan(0, read), offset);
                offset += read;
            }
        }

        // OPEN_REPARSE_POINT protects the final component. Denying shared writes and deletion pins each open directory.
        private static SafeFileHandle Open(string path, uint access, FileShare sharing, FileMode disposition)
        {
            SafeFileHandle handle = CreateFile(ExtendedPathPrefix + path, access, sharing, IntPtr.Zero, disposition,
                OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException("Windows could not open a command snapshot path.", new Win32Exception(error));
            }
            return handle;
        }

        private static FileInformation Information(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandle(handle, out var information)) ThrowLastFileError();
            return information;
        }

        private static void ThrowLastFileError() =>
            throw new IOException("Windows could not stage the command snapshot.", new Win32Exception(Marshal.GetLastWin32Error()));

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public FileAttributes Attributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint LinkCount;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr securityAttributes,
            FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    }
}
