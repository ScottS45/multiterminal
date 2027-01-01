using MultiTerminal.FilePreviewPanel;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Forms;

namespace MultiTerminal.Tests;

public sealed class ArtifactPathTests
{
    [Theory]
    [InlineData("pcmtec-v9")]
    [InlineData("pcmtec-v10")]
    [InlineData("summary%20notes")]
    public void HtmlSectionLinksResolveTheFileAndRetainTheBrowserFragment(string fragment)
    {
        string root = Directory.CreateTempSubdirectory("mt-html-section-").FullName;
        string path = Path.Combine(root, "tune change log.HTML");
        try
        {
            File.WriteAllText(path, "<h2>Fixture</h2>");
            foreach (string file in new[] { path.Replace('\\', '/'), new Uri(path).AbsoluteUri })
            {
                var (reference, section) = ArtifactPath.SplitHtmlSection(file + "#" + fragment);
                Assert.Equal(path, ArtifactPath.ResolveLocalLinkCandidate(root, reference).Path);
                Assert.Equal(new Uri(path).AbsoluteUri + "#" + fragment, ArtifactPath.BuildHtmlSectionUri(path, section));
            }
            Assert.Equal(("readme.md#notes", null), ArtifactPath.SplitHtmlSection("readme.md#notes"));
            Assert.Equal(("report%23old.html", null), ArtifactPath.SplitHtmlSection("report%23old.html"));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(root);
        }
    }

    [Fact]
    public void ClickingConversationLinksOffersActionsForTheirTarget()
    {
        ExceptionDispatchInfo failure = null;
        var ui = new Thread(() =>
        {
            string fixture = Directory.CreateTempSubdirectory("mt-direct-file-link-").FullName;
            string workspace = Path.Combine(fixture, "workspace");
            string outside = Path.Combine(fixture, "local evidence");
            string state = Path.Combine(fixture, "state");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outside);
            string originalState = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
            string originalDb = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
            Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", Path.Combine(fixture, "tasks.db"));
            try
            {
                string first = Path.Combine(outside, "first.png");
                string second = Path.Combine(outside, "second.png");
                File.WriteAllBytes(first, [1, 2, 3]);
                File.WriteAllBytes(second, [1, 2, 3]);
                string firstLink = new Uri(first).AbsoluteUri;
                string secondLink = new Uri(second).AbsoluteUri;
                var links = JsonSerializer.SerializeToElement(new[] { firstLink, secondLink });
                Assert.Null(ArtifactPath.ResolveConversationReference(workspace, null, firstLink).Path);

                using var broker = new MessageBroker();
                using var view = new ConversationDocument(broker,
                    new Project { Id = "fixture", Name = "Fixture", Path = workspace }, TerminalKind.Codex);
                var previews = new List<(string Path, string Root, string[] Gallery)>();
                string folder = null;
                view.ArtifactRequested += (path, root, images) =>
                    previews.Add((path, root, images?.Select(image => image.Path).ToArray() ?? []));
                view.ArtifactFolderRequested += path => folder = path;

                Exception actionError = null;
                string copied = null;
                void Copy(string text) => copied = text;
                void CheckCopy(ContextMenuStrip menu, string expected)
                {
                    menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "Copy link").PerformClick();
                    Assert.Equal(expected, copied);
                }
                using var imageMenu = view.CreateArtifactLinkMenu(firstLink, links, error => actionError = error, Copy);
                Assert.Equal(new[] { "Preview in MultiTerminal", "Open in default app", "Show in File Explorer", "Copy file path", "Copy link" },
                    imageMenu.Items.Cast<ToolStripItem>().Select(item => item.Text));
                CheckCopy(imageMenu, firstLink);
                Assert.Empty(previews);
                imageMenu.Items[0].PerformClick();
                using var nextMenu = view.CreateArtifactLinkMenu(secondLink, links, error => actionError = error, Copy);
                nextMenu.Items[0].PerformClick();

                using var folderMenu = view.CreateArtifactLinkMenu(outside, default, error => actionError = error, Copy);
                Assert.Equal("Open in File Explorer", folderMenu.Items[0].Text);
                folderMenu.Items[0].PerformClick();
                CheckCopy(folderMenu, outside);

                string dictionary = Path.Combine(outside, "Great Buns.dctx");
                File.WriteAllText(dictionary, "fixture");
                string dictionaryLink = dictionary.Replace('\\', '/').Replace(" ", "%20") + ":12784";
                Assert.Equal(dictionary, ArtifactPath.ResolveExplorerFile(workspace, dictionaryLink, requireContainment: false));
                using var dictionaryMenu = view.CreateArtifactLinkMenu(dictionaryLink, default, error => actionError = error, Copy);
                Assert.Equal(new[] { "Show in File Explorer", "Copy file path", "Copy link" },
                    dictionaryMenu.Items.Cast<ToolStripItem>().Select(item => item.Text));

                CheckCopy(dictionaryMenu, dictionaryLink);

                string source = Path.Combine(workspace, "Data.clw");
                File.WriteAllText(source, "fixture");
                using var sourceMenu = view.CreateArtifactLinkMenu(source.Replace('\\', '/') + ":1643:2", default, error => actionError = error, Copy);
                Assert.Equal("Preview in MultiTerminal", sourceMenu.Items[0].Text);

                using var webMenu = view.CreateArtifactLinkMenu("https://example.com", default, error => actionError = error, Copy);
                Assert.Equal("Open in browser", webMenu.Items[0].Text);
                CheckCopy(webMenu, "https://example.com");
                string changeLog = Path.Combine(outside, "f150 tune change log.html");
                File.WriteAllText(changeLog, "<h2 id='pcmtec-v9'>V9</h2><h2 id='pcmtec-v10'>V10</h2>");
                foreach (string section in new[] { "pcmtec-v9", "pcmtec-v10" })
                {
                    using var sectionMenu = view.CreateArtifactLinkMenu(
                        changeLog.Replace('\\', '/') + "#" + section, default, error => actionError = error, Copy);
                    Assert.Equal(new[] { "Open linked section in browser", "Preview whole file in MultiTerminal",
                            "Show in File Explorer", "Copy file path", "Copy link" },
                        sectionMenu.Items.Cast<ToolStripItem>().Select(item => item.Text));
                    Assert.All(sectionMenu.Items.Cast<ToolStripItem>(), item => Assert.True(item.Enabled));
                    CheckCopy(sectionMenu, changeLog.Replace('\\', '/') + "#" + section);
                    sectionMenu.Items[1].PerformClick();
                }
                using var missingMenu = view.CreateArtifactLinkMenu("missing.txt", default, error => actionError = error, Copy);
                Assert.False(missingMenu.Items[0].Enabled);
                Assert.Equal("Copy link", missingMenu.Items[1].Text);
                CheckCopy(missingMenu, "missing.txt");
                Assert.Null(actionError);

                Assert.Equal(first, previews[0].Path);
                Assert.Equal(outside, previews[0].Root);
                Assert.Equal(new[] { first }, previews[0].Gallery);
                Assert.Equal(second, previews[1].Path);
                Assert.Equal(new[] { first, second }, previews[1].Gallery);
                Assert.Equal(changeLog, previews[2].Path);
                Assert.Equal(changeLog, previews[3].Path);
                Assert.Equal(outside, folder);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", originalState);
                Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", originalDb);
            }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(10)), "The local link did not reach its open action.");
        failure?.Throw();
    }

    [Fact]
    public void LocalLinkCandidatesWorkAcrossFoldersWithoutChangingThePreviewBoundary()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "mt-local-link-" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(fixture, "workspace");
        string outside = Path.Combine(fixture, "design files");
        string image = Path.Combine(outside, "preview.png");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllBytes(image, [1, 2, 3]);
            string executable = Path.Combine(outside, "app.exe");
            File.WriteAllText(executable, "fixture");
            Assert.Equal((image, false), ArtifactPath.ResolveLocalLinkCandidate(workspace, new Uri(image).AbsoluteUri));
            Assert.Equal((image, false), ArtifactPath.ResolveLocalLinkCandidate(workspace, "../design%20files/preview.png"));
            Assert.Equal((outside, true), ArtifactPath.ResolveLocalLinkCandidate(workspace, "../design files/"));
            Assert.Null(ArtifactPath.ResolveConversationReference(workspace, null, image).Path);
            Assert.Throws<IOException>(() => ArtifactPath.OpenRead(workspace, image));
            Assert.Null(ArtifactPath.ResolveLocalLinkCandidate(workspace, executable).Path);
            Assert.Null(ArtifactPath.ResolveLocalLinkCandidate(workspace, "../design files/missing.png").Path);
            Assert.Null(ArtifactPath.ResolveLocalLinkCandidate(workspace, @"\\server\share\preview.png").Path);
        }
        finally
        {
            Directory.Delete(fixture, recursive: true);
        }
    }

    [Fact]
    public void ExplorerCanSelectAnUnsupportedFileWithoutMakingItPreviewable()
    {
        string fixture = Directory.CreateTempSubdirectory("mt-explorer-fallback-").FullName;
        string workspace = Path.Combine(fixture, "workspace");
        Directory.CreateDirectory(workspace);
        string archive = Path.Combine(workspace, "release archive.zip");
        string escapedName = Path.Combine(workspace, "release%20archive.zip");
        string extensionless = Path.Combine(workspace, "README");
        string outside = Path.Combine(fixture, "external.exe");
        try
        {
            foreach (string path in new[] { archive, escapedName, extensionless, outside }) File.WriteAllText(path, "fixture");
            Assert.Equal(archive, ArtifactPath.ResolveExplorerFile(workspace, "release%20archive.zip"));
            Assert.Equal(extensionless, ArtifactPath.ResolveExplorerFile(workspace, "README"));
            Assert.Equal(archive, ArtifactPath.ResolveExplorerFile(workspace, new Uri(archive).AbsoluteUri));
            Assert.Equal(escapedName, ArtifactPath.ResolveExplorerFile(workspace, new Uri(escapedName).AbsoluteUri));
            Assert.Null(ArtifactPath.Resolve(workspace, archive));
            Assert.Null(ArtifactPath.ResolveLocalLinkCandidate(workspace, archive).Path);
            Assert.False(ArtifactPath.CanRenderPreview(archive));
            Assert.False(ArtifactPath.CanRenderPreview("manual.pdf"));
            Assert.True(ArtifactPath.CanRenderPreview("notes.txt"));
            Assert.Null(ArtifactPath.ResolveExplorerFile(workspace, outside));
            Assert.Equal(outside, ArtifactPath.ResolveExplorerFile(workspace, outside, requireContainment: false));
            Assert.Null(ArtifactPath.ResolveExplorerFile(workspace, @"\\server\share\file.zip", requireContainment: false));
            Assert.Null(ArtifactPath.ResolveExplorerFile(workspace, "missing.zip"));
        }
        finally
        {
            Directory.Delete(fixture, recursive: true);
        }
    }

    [Fact]
    public void FolderLinksStayWithinTheWorkspaceOrAnExactProjectGrant()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "mt-folder-" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(fixture, "workspace");
        string projectFolder = Path.Combine(workspace, "evidence");
        string archive = Path.Combine(fixture, "archive backup");
        string unapproved = Path.Combine(archive, "child");
        string configuration = Path.Combine(fixture, "artifact-folders.json");
        Directory.CreateDirectory(projectFolder);
        Directory.CreateDirectory(unapproved);
        try
        {
            File.WriteAllText(configuration, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string[]>
            {
                ["owner"] = [archive + Path.DirectorySeparatorChar]
            }));
            string target = "/" + archive.Replace('\\', '/').Replace(" ", "%20");
            Assert.Equal(projectFolder, ArtifactPath.ResolveConversationFolder(workspace, configuration, "owner", "evidence/"));
            Assert.Equal(archive, ArtifactPath.ResolveConversationFolder(workspace, configuration, "owner", target));
            Assert.Null(ArtifactPath.ResolveConversationFolder(workspace, configuration, "other", target));
            Assert.Null(ArtifactPath.ResolveConversationFolder(workspace, configuration, "owner", unapproved));
            Assert.Null(ArtifactPath.ResolveConversationFolder(workspace, configuration, "owner", "../archive backup"));
            Assert.Null(ArtifactPath.ResolveConversationFolder(workspace, configuration, "owner", configuration));
            Assert.Null(ArtifactPath.Resolve(workspace, target));
            Assert.Null(ArtifactPath.Resolve(workspace, @"\\server\share\archive", directory: true));
        }
        finally
        {
            Directory.Delete(fixture, recursive: true);
        }
    }

    [Fact]
    public void SharedSourceLinksRequireTheProjectsExactApprovedFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "mt-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string approved = Path.Combine(root, "shared composer.clw");
            string sibling = Path.Combine(root, "unapproved.inc");
            string html = Path.Combine(root, "unapproved.html");
            string manifest = Path.Combine(root, "artifact-source-files.json");
            foreach (string path in new[] { approved, sibling, html }) File.WriteAllText(path, "fixture");
            File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string[]>
            {
                ["owner"] = [approved, html],
            }));
            var files = ArtifactPath.ReadProjectSourceFiles(manifest, "owner");
            Assert.Equal(approved, Assert.Single(files));
            string target = "/" + approved.Replace('\\', '/').Replace(" ", "%20") + ":158";
            Assert.Equal((approved, root), ArtifactPath.ResolveApprovedSourceReference(files, target));
            Assert.Null(ArtifactPath.ResolveApprovedSourceReference(files, sibling).Path);
            Assert.Null(ArtifactPath.ResolveApprovedSourceReference(files, Path.GetFileName(approved)).Path);
            Assert.Null(ArtifactPath.ResolveApprovedSourceReference(ArtifactPath.ReadProjectSourceFiles(manifest, "other"), target).Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConversationUsesConfiguredImageFolderOnlyForOwningProjectsAbsoluteImageLinks()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "mt-artifact-" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(fixture, "workspace");
        string images = Path.Combine(fixture, "project images");
        string unrelated = Path.Combine(fixture, "other.png");
        string screenshot = Path.Combine(images, "email compose.png");
        string config = Path.Combine(fixture, "artifact-image-roots.json");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(images);
        try
        {
            File.WriteAllBytes(screenshot, [1, 2, 3]);
            File.WriteAllBytes(unrelated, [4]);
            string html = Path.Combine(images, "preview.html");
            string svg = Path.Combine(images, "preview.svg");
            File.WriteAllText(html, "<h1>Fixture</h1>");
            File.WriteAllText(svg, "<svg></svg>");
            File.WriteAllText(config, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["owner"] = images,
                ["bad"] = Path.GetPathRoot(images)
            }));
            string root = ArtifactPath.ReadProjectImageRoot(config, "owner");
            Assert.Equal(images, root);
            Assert.Null(ArtifactPath.ReadProjectImageRoot(config, "other"));
            Assert.Null(ArtifactPath.ReadProjectImageRoot(config, "bad"));
            string target = "/" + screenshot.Replace('\\', '/').Replace(" ", "%20");
            Assert.Equal((screenshot, root), ArtifactPath.ResolveConversationReference(workspace, root, target));
            Assert.Equal((screenshot, root), ArtifactPath.ResolveConversationReference(workspace, root, new Uri(screenshot).AbsoluteUri));
            Assert.Null(ArtifactPath.ResolveConversationReference(workspace, null, target).Path);
            Assert.Null(ArtifactPath.ResolveConversationReference(workspace, root, "email compose.png").Path);
            Assert.Null(ArtifactPath.ResolveConversationReference(workspace, root, unrelated).Path);
            Assert.Null(ArtifactPath.ResolveConversationReference(workspace, root, html).Path);
            Assert.Null(ArtifactPath.ResolveConversationReference(workspace, root, svg).Path);
            using var image = ArtifactPath.OpenRead(root, screenshot);
            Assert.Equal(3L, image.Length);
        }
        finally
        {
            Directory.Delete(fixture, recursive: true);
        }
    }

    [Fact]
    public void ReadsOnlySupportedFilesInTheAuthorizedProject()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "mt-artifact-" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(fixture, "workspace");
        Directory.CreateDirectory(workspace);
        string proposal = Path.Combine(workspace, "preview proposal.html");
        string outside = Path.Combine(fixture, "other.html");
        File.WriteAllText(proposal, "<h1>Fixture</h1>");
        File.WriteAllText(outside, "Outside");
        File.WriteAllText(Path.Combine(workspace, "app.exe"), "Unsupported");
        try
        {
            Assert.Equal(proposal, ArtifactPath.Resolve(workspace, "preview%20proposal.html:8"));
            Assert.Equal(proposal, ArtifactPath.Resolve(workspace, new Uri(proposal).AbsoluteUri));
            Assert.Null(ArtifactPath.Resolve(workspace, @"..\other.html"));
            Assert.Null(ArtifactPath.Resolve(workspace, "app.exe"));
            Assert.Null(ArtifactPath.Resolve(workspace, @"\\server\share\proposal.html"));
            Assert.Null(ArtifactPath.Resolve(workspace, "preview proposal.html:other"));
            using var reader = new StreamReader(ArtifactPath.OpenRead(workspace, proposal));
            Assert.Equal("<h1>Fixture</h1>", reader.ReadToEnd());
        }
        finally
        {
            File.Delete(proposal);
            File.Delete(outside);
            File.Delete(Path.Combine(workspace, "app.exe"));
            Directory.Delete(workspace);
            Directory.Delete(fixture);
        }
    }
}

