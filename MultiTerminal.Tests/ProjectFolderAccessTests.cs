using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.Dialogs;
using MultiTerminal.Models;
using MultiTerminal.Services;
using MultiTerminal.Terminal;

namespace MultiTerminal.Tests;

public sealed class ProjectFolderAccessTests
{
    [Fact]
    public async Task EditProjectSavesAndReloadsFolderAccessWithoutChangingProductionFolders()
    {
        string fixture = Directory.CreateTempSubdirectory("mt-folder-access-").FullName;
        string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", Path.Combine(fixture, "test.db"));
                using var database = new ProjectDatabase();
                var project = Project.Create("Fixture", fixture);
                var other = Project.Create("Other", Path.Combine(fixture, "other"));
                database.SaveRichProject(project);
                database.SaveRichProject(other);
                string originals = Path.Combine(fixture, "Originals");
                string work = Path.Combine(fixture, "Work");
                string production = Path.Combine(fixture, "Production");
                database.SaveProductionFolders(project.Id, [production]);
                Assert.Empty(database.GetFolderAccess(project.Id));
                database.SaveFolderAccess(project.Id, [new(originals, false, "Keep originals intact"), new(work, false, "")]);

                using (var dialog = new EditProjectDialog(project.Id, database, TerminalTheme.Dark))
                {
                    var tabs = Assert.Single(dialog.Controls.OfType<TabControl>());
                    Assert.DoesNotContain(tabs.TabPages.OfType<TabPage>(), page => page.Text == "Folder Access");
                    var tab = Assert.Single(tabs.TabPages.OfType<TabPage>(), page => page.Text == "Paths & Commands");
                    _ = tabs.Handle;
                    tabs.SelectedTab = tab;
                    var grid = Assert.Single(tab.Controls.OfType<DataGridView>());
                    Assert.Equal("Write on request", grid.Rows[0].Cells[1].Value);
                    Assert.Equal("Read-only", grid.Rows[1].Cells[1].Value);
                    grid.Rows[0].Cells[2].Value = "Publish only when requested";
                    grid.Rows[2].Cells[1].Value = "Read/write";
                    grid.Rows[2].Cells[2].Value = "Save generated reports here";
                    typeof(EditProjectDialog).GetMethod("SaveButton_Click", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(dialog, [null, EventArgs.Empty]);
                    Assert.Equal(DialogResult.OK, dialog.DialogResult);
                }

                using var reopened = new ProjectDatabase();
                Assert.Equal(new ProjectFolderAccess[]
                {
                    new(originals, false, "Keep originals intact"),
                    new(work, true, "Save generated reports here")
                }, reopened.GetFolderAccess(project.Id));
                Assert.Empty(reopened.GetFolderAccess(other.Id));
                Assert.Equal(production, Assert.Single(reopened.GetProductionFolders(project.Id)));
                Assert.Equal("Publish only when requested", reopened.GetProductionFolderRules(project.Id)[production]);
                Assert.Contains("Publish only when requested", ConversationDocument.ProductionFolderInstructions(reopened, project.Id));
                Assert.Throws<ArgumentException>(() => reopened.SaveFolderAccess(project.Id, [new(work, true, ""), new(work + @"\", false, "")]));
                Assert.Equal(2, reopened.GetFolderAccess(project.Id).Count);
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
            finally { Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", previous); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        ui.Join();
    }

    [Fact]
    public void CodexProfileUsesAbsoluteRulesWithReadOnlyDefault()
    {
        const string work = @"C:\My Project";
        const string originals = work + @"\Originals";
        ProjectFolderAccess[] folders = [new(work, true, ""), new(originals, false, "Use page citations")];
        var profile = JsonSerializer.SerializeToElement(ProjectFolderAccess.CodexPermissions(folders))
            .GetProperty(ProjectFolderAccess.CodexProfile);
        var filesystem = profile.GetProperty("filesystem");
        Assert.Equal("read", filesystem.GetProperty(":root").GetString());
        Assert.Equal("write", filesystem.GetProperty(work).GetString());
        Assert.Equal("read", filesystem.GetProperty(originals).GetString());
        Assert.False(profile.GetProperty("network").GetProperty("enabled").GetBoolean());
        Assert.Contains("Use page citations", ProjectFolderAccess.Instructions(folders));
        Assert.Throws<ArgumentException>(() => ProjectFolderAccess.Normalize([new(@"C:\Project\*", true, "")]));
    }

    [Theory]
    [InlineData("unelevated", true)]
    [InlineData("elevated", true)]
    [InlineData(null, false)]
    public void FolderPermissionsRequireAnEnabledWindowsCommandSandbox(string sandbox, bool enabled)
    {
        var effective = JsonSerializer.SerializeToElement(new { config = new { windows = new { sandbox } } });
        Assert.Equal(enabled, CodexConversationClient.HasWindowsCommandSandbox(effective));
    }
}
