using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MultiTerminal.Conversation
{
    internal static class ProjectShellDotnetSdk
    {
        private const string LauncherName = "dotnet.exe";
        private const string ExtendedPathPrefix = @"\\?\";
        private const uint GenericRead = 0x80000000;
        private const uint OpenReparsePoint = 0x00200000;
        private static readonly string[] RuntimeDirectories = [Path.Combine("host", "fxr"), "shared", "sdk", "packs"];

        // Stage the machine SDK in the fresh profile before an SDK command can run. The runner owns profile cleanup.
        internal static string Stage(string privateRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (string.IsNullOrEmpty(programFiles)) throw LayoutUnavailable();

            string source = Path.Combine(programFiles, "dotnet");
            string root = AntigravityFilePermissions.DrivePath(privateRoot)
                ?? throw new ArgumentException("The SDK needs an absolute private profile path.", nameof(privateRoot));
            string destination = Path.Combine(root, "DotnetRuntime");
            if (!Directory.Exists(root) || Directory.Exists(destination) || File.Exists(destination))
                throw new IOException("The SDK needs a fresh runtime directory in the command profile.");
            if (RuntimeDirectories.Any(relative => !Directory.Exists(Path.Combine(source, relative))))
                throw LayoutUnavailable();

            string installedExecutable = Path.Combine(source, LauncherName);
            using var launcher = CreateFile(ExtendedPathPrefix + installedExecutable, GenericRead,
                FileShare.Read, IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
            CheckLauncher(launcher, installedExecutable);

            foreach (string relative in RuntimeDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = Directory.CreateDirectory(Path.Combine(destination, relative)).FullName;
                ProjectShellSnapshot.Create(Path.Combine(source, relative), target, cancellationToken);
            }

            // A directory alone cannot supply a usable SDK when its files were missing or excluded by staging.
            if (!HasVersionedFile(Path.Combine(destination, "host", "fxr"), "hostfxr.dll")
                || !HasVersionedFile(Path.Combine(destination, "shared", "Microsoft.NETCore.App"), "coreclr.dll")
                || !HasVersionedFile(Path.Combine(destination, "sdk"), "dotnet.dll")
                || !HasVersionedFile(Path.Combine(destination, "packs", "Microsoft.NETCore.App.Ref"),
                    Path.Combine("data", "FrameworkList.xml")))
                throw LayoutUnavailable();

            string executable = Path.Combine(destination, LauncherName);
            using var output = File.OpenHandle(executable, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] buffer = new byte[128 * 1024];
            long offset = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = RandomAccess.Read(launcher, buffer, offset);
                if (read == 0) return executable;
                RandomAccess.Write(output, buffer.AsSpan(0, read), offset);
                offset += read;
            }
        }

        private static bool HasVersionedFile(string directory, string relativePath) => Directory.Exists(directory)
            && Directory.EnumerateDirectories(directory).Any(version => File.Exists(Path.Combine(version, relativePath)));

        private static void CheckLauncher(SafeFileHandle launcher, string path)
        {
            if (launcher.IsInvalid || !GetFileInformationByHandle(launcher, out var information))
                throw LayoutUnavailable(new Win32Exception(Marshal.GetLastWin32Error()));
            if ((information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || information.LinkCount != 1)
                throw LayoutUnavailable();

            string expected = ExtendedPathPrefix + path;
            var canonical = new StringBuilder(expected.Length + 1);
            uint length = GetFinalPathNameByHandle(launcher, canonical, (uint)canonical.Capacity, 0);
            if (length == 0 || length >= canonical.Capacity
                || !string.Equals(canonical.ToString(), expected, StringComparison.OrdinalIgnoreCase))
                throw LayoutUnavailable();
        }

        private static IOException LayoutUnavailable(Exception error = null) => new(
            "The standard Program Files .NET SDK installation is unavailable or incomplete.", error);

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
            FileMode creationDisposition, uint flags, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    }
}
