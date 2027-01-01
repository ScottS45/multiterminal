using System.Diagnostics;
using System.Runtime.InteropServices;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public sealed class ProjectShellSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "multiterminal-snapshot-" + Guid.NewGuid().ToString("N"));
    private readonly string _source;
    private readonly string _destination;
    private readonly List<string> _junctions = [];

    public ProjectShellSnapshotTests()
    {
        _source = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        _destination = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
    }

    [Fact]
    public void CopiesOrdinaryFilesWithoutCarryingSourceAttributesOrChangingOriginals()
    {
        string nested = Directory.CreateDirectory(Path.Combine(_source, "assets")).FullName;
        Directory.CreateDirectory(Path.Combine(nested, "empty"));
        string original = Path.Combine(nested, "image.bin");
        byte[] contents = new byte[300_000];
        for (int i = 0; i < contents.Length; i++) contents[i] = (byte)(i % 251);
        File.WriteAllBytes(original, contents);
        File.SetAttributes(original, FileAttributes.ReadOnly);
        DateTime originalWrite = File.GetLastWriteTimeUtc(original);
        try
        {
            ProjectShellSnapshot.Create(_source, _destination, CancellationToken.None);

            string copy = Path.Combine(_destination, "assets", "image.bin");
            Assert.Equal(contents, File.ReadAllBytes(copy));
            Assert.True(Directory.Exists(Path.Combine(_destination, "assets", "empty")));
            Assert.False(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
            File.WriteAllText(copy, "changed in the private workspace");
            Assert.Equal(contents, File.ReadAllBytes(original));
            Assert.True(File.GetAttributes(original).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(originalWrite, File.GetLastWriteTimeUtc(original));
        }
        finally { File.SetAttributes(original, FileAttributes.Normal); }
    }

    [Fact]
    public void SkipsPrivateNamesHardLinksAndDirectoryJunctions()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        string externalFile = Path.Combine(outside, "original.txt");
        File.WriteAllText(externalFile, "outside");
        string ordinary = Path.Combine(_source, "readme.txt");
        File.WriteAllText(ordinary, "inside");
        foreach (string name in new[] { ".git", ".agents", ".CODEX", ".aws", ".ssh" })
        {
            string hidden = Directory.CreateDirectory(Path.Combine(_source, name)).FullName;
            File.WriteAllText(Path.Combine(hidden, "private.txt"), "private");
        }
        foreach (string name in new[] { ".eNv.local", ".npmrc", "id_ed25519.pub", "certificate.PFX" })
            File.WriteAllText(Path.Combine(_source, name), "private");

        Assert.True(CreateHardLink(Path.Combine(_source, "ordinary-name.txt"), externalFile, IntPtr.Zero),
            $"Failed to create hard-link test fixture ({Marshal.GetLastWin32Error()}).");
        CreateJunction(Path.Combine(_source, "linked-directory"), outside);

        ProjectShellSnapshot.Create(_source, _destination, CancellationToken.None);

        Assert.Equal("readme.txt", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(_destination))));
        Assert.Equal("outside", File.ReadAllText(externalFile));
    }

    [Fact]
    public void RejectsAReparseAncestorOfEitherRoot()
    {
        string redirected = Directory.CreateDirectory(Path.Combine(_root, "redirected", "child")).FullName;
        string junction = Path.Combine(_root, "junction");
        CreateJunction(junction, Path.GetDirectoryName(redirected));
        string linkedChild = Path.Combine(junction, "child");
        File.WriteAllText(Path.Combine(_source, "readme.txt"), "inside");

        Assert.Throws<IOException>(() => ProjectShellSnapshot.Create(linkedChild, _destination, CancellationToken.None));
        Assert.Throws<IOException>(() => ProjectShellSnapshot.Create(_source, linkedChild, CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(redirected));
        Assert.Empty(Directory.GetFileSystemEntries(_destination));
    }

    [Fact]
    public void RequiresAnEmptyDisjointAndLocalWorkspace()
    {
        string child = Directory.CreateDirectory(Path.Combine(_source, "child")).FullName;
        Assert.Throws<ArgumentException>(() => ProjectShellSnapshot.Create(_source, child, CancellationToken.None));
        Assert.Throws<ArgumentException>(() => ProjectShellSnapshot.Create(child, _source, CancellationToken.None));
        Assert.Throws<ArgumentException>(() => ProjectShellSnapshot.Create("relative", _destination, CancellationToken.None));
        Assert.Throws<ArgumentException>(() => ProjectShellSnapshot.Create(@"\\server\project", _destination, CancellationToken.None));
        Assert.Throws<ArgumentException>(() => ProjectShellSnapshot.Create(_source + ":stream", _destination, CancellationToken.None));
        string existing = Path.Combine(_destination, "existing.txt");
        File.WriteAllText(existing, "original workspace content");

        Assert.Throws<IOException>(() => ProjectShellSnapshot.Create(_source, _destination, CancellationToken.None));
        Assert.Equal("original workspace content", File.ReadAllText(existing));
    }

    [Fact]
    public void CanceledCopyLeavesFreshWorkspaceEmpty()
    {
        File.WriteAllText(Path.Combine(_source, "readme.txt"), "inside");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => ProjectShellSnapshot.Create(_source, _destination, cancellation.Token));
        Assert.Empty(Directory.GetFileSystemEntries(_destination));
    }

    private void CreateJunction(string path, string target)
    {
        // Junctions exercise traversal without requiring Developer Mode or the symbolic-link privilege.
        using var command = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c mklink /J \"{path}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        command.WaitForExit();
        Assert.True(command.ExitCode == 0, command.StandardError.ReadToEnd());
        _junctions.Add(path);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    public void Dispose()
    {
        foreach (string junction in _junctions) Directory.Delete(junction);
        Directory.Delete(_root, recursive: true);
    }
}
