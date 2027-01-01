using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class ChatGptProjectFilesTests
{
    [Fact]
    public async Task EnforcesExplicitGrantsAndRetainsOriginal()
    {
        string root = Path.Combine(Path.GetTempPath(), "chatgpt-files-" + Guid.NewGuid().ToString("N"));
        string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        string project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(workspace, "evidence")).FullName;
        string file = Path.Combine(workspace, "page.txt");
        string protectedFile = Path.Combine(nested, "evidence.txt");
        File.WriteAllText(file, "before text");
        File.WriteAllText(protectedFile, "before text");
        var folders = new[] { new ProjectFolderAccess(workspace, true, ""), new ProjectFolderAccess(nested, false, "") };
        async Task<string> Call(string name, object args, IReadOnlyList<ProjectFolderAccess> grants = null) =>
            await ChatGptProjectFiles.ExecuteAsync(name, JsonSerializer.SerializeToElement(args), project, workspace, grants ?? folders, CancellationToken.None);
        try
        {
            Assert.Contains("before text", await Call("read_project_file", new { path = file }));
            Assert.Contains("page.txt", await Call("search_project_files", new { path = workspace, query = "before" }));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call("edit_project_file", new { path = protectedFile, old_text = "before", new_text = "after" }));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call("edit_project_file", new { path = file, old_text = "before", new_text = "after" }, Array.Empty<ProjectFolderAccess>()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Call("edit_project_file", new { path = file, old_text = "missing", new_text = "after" }));
            string result = await Call("edit_project_file", new { path = file, old_text = "before", new_text = "after" });
            string backup = JsonDocument.Parse(result).RootElement.GetProperty("backup").GetString();
            Assert.Equal("before text", File.ReadAllText(backup));
            Assert.Equal("after text", File.ReadAllText(file));
            string legacy = Path.Combine(workspace, "legacy.clw");
            File.WriteAllBytes(legacy, new byte[] { 0x63, 0x61, 0x66, 0xe9, 0x0d, 0x0a });
            await Call("edit_project_file", new { path = legacy, old_text = "café", new_text = "olé" });
            Assert.Equal(new byte[] { 0x6f, 0x6c, 0xe9, 0x0d, 0x0a }, File.ReadAllBytes(legacy));
            string unicode = Path.Combine(workspace, "unicode.txt");
            File.WriteAllBytes(unicode, new byte[] { 0xff, 0xfe, 0x61, 0, 0x0d, 0, 0x0a, 0 });
            await Call("edit_project_file", new { path = unicode, old_text = "a", new_text = "b" });
            Assert.Equal(new byte[] { 0xff, 0xfe, 0x62, 0, 0x0d, 0, 0x0a, 0 }, File.ReadAllBytes(unicode));
            string created = Path.Combine(workspace, "new.txt");
            await Call("create_project_file", new { path = created, content = "new" });
            await Assert.ThrowsAsync<IOException>(() => Call("create_project_file", new { path = created, content = "overwrite" }));
            Assert.Equal("new", File.ReadAllText(created));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call("read_project_file", new { path = Path.Combine(root, "outside.txt") }));
        }
        finally { Directory.Delete(root, true); }
    }
}
