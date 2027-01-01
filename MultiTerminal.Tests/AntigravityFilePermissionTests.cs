using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class AntigravityFilePermissionTests
{
    [Fact]
    public void RegularAndDelegatedSessionsShareScopedFileAuthority()
    {
        string root = Path.Combine(Path.GetTempPath(), "multiterminal-file-policy-" + Guid.NewGuid().ToString("N"));
        string project = Directory.CreateDirectory(Path.Combine(root, "website")).FullName;
        string staging = Directory.CreateDirectory(Path.Combine(project, "staging")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(staging, "evidence")).FullName;
        string sibling = Directory.CreateDirectory(Path.Combine(root, "website-other")).FullName;
        string profile = Directory.CreateDirectory(Path.Combine(root, "operator")).FullName;
        string settings = Directory.CreateDirectory(Path.Combine(profile, ".codex")).FullName;
        string global = Path.Combine(settings, "AGENTS.md");
        string privateSettings = Path.Combine(settings, "config.toml");
        string ancestor = Path.Combine(root, "AGENTS.md");
        string page = Path.Combine(staging, "page.html");
        string evidence = Path.Combine(nested, "page.html");
        string outside = Path.Combine(sibling, "page.html");
        string outsideSecret = Path.Combine(sibling, ".env");
        string policyDirectory = Directory.CreateDirectory(Path.Combine(root, "AI Tools", "policies")).FullName;
        string policy = Path.Combine(policyDirectory, "SOURCE-COMMENTS.md");
        string junction = Path.Combine(project, "linked-outside");
        string writeJunction = Path.Combine(staging, "linked-outside");
        string shared = Directory.CreateDirectory(Path.Combine(root, "shared-tools")).FullName;
        string[] skillRoots =
        {
            Path.Combine(profile, ".codex", "skills"), Path.Combine(profile, ".agents", "skills"),
            Path.Combine(project, ".agents", "skills"), Path.Combine(shared, ".agents", "skills")
        };
        string[] skillFiles = skillRoots.Select(skillRoot => Path.Combine(
            Directory.CreateDirectory(Path.Combine(skillRoot, "example", "references")).FullName, "guide.md")).ToArray();
        string[] skillInstructions = skillRoots.Select(skillRoot => Path.Combine(skillRoot, "example", "SKILL.md")).ToArray();
        string skillSecret = Path.Combine(skillRoots[0], "example", ".env");
        string skillPrivate = Path.Combine(Directory.CreateDirectory(Path.Combine(skillRoots[1], "example", ".ssh")).FullName, "notes.md");
        string skillJunction = Path.Combine(skillRoots[2], "example", "linked-outside");
        string secret = Path.Combine(staging, ".env");
        string noWriteGrant = Path.Combine(project, "readonly.html");
        var folders = new[] { new ProjectFolderAccess(staging, true, ""), new ProjectFolderAccess(nested, false, "") };
        try
        {
            foreach (string file in new[] { ancestor, page, evidence, outside, outsideSecret, policy, secret, noWriteGrant, global, privateSettings })
                File.WriteAllText(file, "fixture");
            foreach (string file in skillFiles.Concat(skillInstructions).Append(skillSecret).Append(skillPrivate)) File.WriteAllText(file, "fixture");

            void CreateJunction(string link)
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe", UseShellExecute = false, CreateNoWindow = true,
                    ArgumentList = { "/c", "mklink", "/J", link, sibling }
                });
                process.WaitForExit();
                Assert.Equal(0, process.ExitCode);
            }
            CreateJunction(junction);
            CreateJunction(skillJunction);
            CreateJunction(writeJunction);

            string Decide(string name, string kind, object raw) => AntigravityFilePermissions.ApprovalOption(
                JsonSerializer.SerializeToElement(new
                {
                    toolCall = new { name, kind, rawInput = raw },
                    options = new[] { new { kind = "allow_once", optionId = "one" } }
                }), project, project, folders, out _, userProfile: profile, sharedToolsRoot: shared);
            string DecideWithoutFolders(string name, object raw) => AntigravityFilePermissions.ApprovalOption(
                JsonSerializer.SerializeToElement(new
                {
                    toolCall = new { name, kind = "edit", rawInput = raw },
                    options = new[] { new { kind = "allow_once", optionId = "one" } }
                }), project, project, Array.Empty<ProjectFolderAccess>(), out _, userProfile: profile, sharedToolsRoot: shared);

            Assert.Equal("one", Decide("read_file", "read", new { Path = "../AGENTS.md" }));
            Assert.Equal("one", Decide("read_file", "read", new { Path = Path.GetRelativePath(project, global) }));
            Assert.Equal("one", Decide("read_file", "read", new { Path = "/" + global.Replace('\\', '/') }));
            Assert.Null(Decide("read_file", "read", new { Path = privateSettings }));
            foreach (string skillFile in skillFiles.Concat(skillInstructions))
            {
                Assert.Equal("one", Decide("read_file", "read", new { Path = skillFile }));
                Assert.Null(Decide("edit_file", "edit", new { Path = skillFile, Target = "fixture", Replacement = "updated" }));
            }
            Assert.Null(Decide("read_file", "read", new { Path = skillSecret }));
            Assert.Null(Decide("read_file", "read", new { Path = skillPrivate }));
            Assert.Null(Decide("read_file", "read", new { Path = Path.Combine(skillJunction, "page.html") }));
            Assert.Null(Decide("read_file", "read", new { Path = Path.Combine(skillRoots[0], "..", "config.toml") }));
            Assert.Null(Decide("edit_file", "edit", new { Path = global, Target = "fixture", Replacement = "updated" }));
            Assert.Equal("one", Decide("read_file", "read", new { Path = "/" + page.Replace('\\', '/') }));
            Assert.Equal("one", Decide("read_file", "read", new { Path = evidence }));
            Assert.Equal("one", Decide("read_file", "read", new { Path = outside }));
            Assert.Equal("one", Decide("read_file", "read", new { Path = policy }));
            string actualPolicy = @"C:\Sample\AI Tools\policies\SOURCE-COMMENTS.md";
            if (File.Exists(actualPolicy))
                Assert.Equal("one", Decide("read_file", "read", new { Path = actualPolicy }));
            Assert.Null(Decide("read_file", "read", new { Path = outsideSecret }));
            Assert.Null(Decide("read_file", "read", new { Path = Path.Combine(project, "..", "website-other", ".env") }));
            Assert.Null(Decide("read_file", "read", new { Path = Path.Combine(junction, "page.html") }));
            Assert.Null(Decide("edit_file", "edit", new { Path = outside, Target = "fixture", Replacement = "updated" }));
            Assert.Null(Decide("edit_file", "edit", new { Path = policy, Target = "fixture", Replacement = "updated" }));
            Assert.Null(Decide("read_file", "read", new { Path = secret }));
            Assert.Null(Decide("read_file", "read", new { Path = page + ":data" }));
            Assert.Null(Decide("read_file", "read", new { Path = @"\\server\share\file" }));
            Assert.Null(Decide("run_command", "read", new { Path = page }));
            Assert.Equal("one", Decide("edit_file", "edit", new { Path = page, Target = "fixture", Replacement = "updated" }));
            Assert.Null(Decide("edit_file", "edit", new { Path = evidence, Target = "fixture", Replacement = "updated" }));
            Assert.Null(Decide("edit_file", "edit", new { Path = ancestor, Target = "fixture", Replacement = "updated" }));
            Assert.Equal("one", Decide("edit_file", "edit", new { Path = noWriteGrant, Target = "fixture", Replacement = "updated" }));
            Assert.Equal("one", Decide("write_file", "edit", new { Path = Path.Combine(project, "knowledge", "checkpoints", "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Equal("one", DecideWithoutFolders("edit_file", new { Path = noWriteGrant, Target = "fixture", Replacement = "updated" }));
            Assert.Equal("one", DecideWithoutFolders("write_file", new { Path = Path.Combine(project, "knowledge", "checkpoints", "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(DecideWithoutFolders("write_file", new { Path = Path.Combine(sibling, "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Equal("one", Decide("write_file", "edit", new { Path = page, Content = "updated", Overwrite = true }));
            Assert.Equal("one", Decide("write_file", "edit", new { Path = Path.Combine(staging, "checkpoints", "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(Decide("write_file", "edit", new { Path = Path.Combine(nested, "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(Decide("write_file", "edit", new { Path = Path.Combine(sibling, "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(Decide("write_file", "edit", new { Path = Path.Combine(staging, "..", "staging", "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(Decide("write_file", "edit", new { Path = Path.Combine(writeJunction, "session.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(Decide("write_file", "edit", new { Path = Path.Combine(staging, ".env"), Content = "secret", Overwrite = true }));
            Assert.Null(Decide("write_file", "edit", new { Path = Path.Combine(page, "child.md"), Content = "checkpoint", Overwrite = false }));
            Assert.Null(Decide("write_file", "edit", new { Path = staging, Content = "checkpoint", Overwrite = true }));
            Assert.Null(Decide("write_file", "edit", new { Path = page, Content = "updated", Overwrite = true, Extra = "unexpected" }));
            Assert.Null(Decide("write_file", "edit", new { Path = page, Content = "updated", Overwrite = "true" }));

            Assert.Equal("one", Decide("mcp_multiterminal_search_files", "other", new { path = staging, glob = "*.html" }));
            Assert.Equal("one", Decide("mcp_multiterminal_search_code", "other", new { path = staging, glob = "*.html", pattern = "Clarion" }));
            Assert.Null(Decide("mcp_multiterminal_search_files", "other", new { path = sibling }));
            Assert.Null(Decide("mcp_multiterminal_search_files", "other", new { path = "staging" }));
            Assert.Null(Decide("mcp_multiterminal_search_files", "other", new { path = staging, fileType = "html --follow" }));
            Assert.Null(Decide("mcp_multiterminal_search_code", "other", new { path = staging, glob = ".env", pattern = "anything" }));
        }
        finally
        {
            if (Directory.Exists(writeJunction)) Directory.Delete(writeJunction);
            if (Directory.Exists(skillJunction)) Directory.Delete(skillJunction);
            if (Directory.Exists(junction)) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }
    }
}
