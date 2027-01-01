using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using MultiTerminal.Dialogs;
using MultiTerminal.Models;
using MultiTerminal.Services;
using MultiTerminal.Terminal;
using Xunit;

namespace MultiTerminal.Tests
{
    public sealed class ProjectHelperLimitTests
    {
        [Fact]
        public void AgentsTabSavesOnlyTheSelectedProjectAndPreservesItsLimitOnLegacyResave()
        {
            string path = Path.Combine(Path.GetTempPath(), $"multiterminal_helper_limit_{Guid.NewGuid():N}.db");
            string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", path);
            Exception error = null;
            try
            {
                var ui = new Thread(() =>
                {
                    try
                    {
                        using var database = new ProjectDatabase();
                        var project = Project.Create("Configurable", Path.GetTempPath());
                        var other = Project.Create("Default", Path.GetTempPath());
                        database.SaveRichProject(project);
                        database.SaveRichProject(other);

                        using (var dialog = new EditProjectDialog(project.Id, database, TerminalTheme.Dark))
                        {
                            var tabs = Assert.Single(dialog.Controls.OfType<TabControl>());
                            var agents = Assert.Single(tabs.TabPages.OfType<TabPage>(), tab => tab.Text == "Agents");
                            _ = tabs.Handle;
                            tabs.SelectedTab = agents;
                            var limit = Assert.Single(agents.Controls.OfType<NumericUpDown>());
                            Assert.Equal((decimal)Project.DefaultCodexHelperLimit, limit.Value);
                            limit.Value = 5;
                            // Invoke the same save handler without entering a modal message loop.
                            typeof(EditProjectDialog).GetMethod("SaveButton_Click", BindingFlags.NonPublic | BindingFlags.Instance)
                                .Invoke(dialog, new object[] { null, EventArgs.Empty });
                            Assert.Equal(DialogResult.OK, dialog.DialogResult);
                        }

                        Assert.Equal(5, database.GetRichProject(project.Id).EffectiveCodexHelperLimit);
                        Assert.Equal(Project.DefaultCodexHelperLimit, database.GetRichProject(other.Id).EffectiveCodexHelperLimit);
                        database.SaveRichProject(project);
                        var saved = Assert.Single(database.GetAllRichProjects(), item => item.Id == project.Id);
                        Assert.Equal(5, saved.EffectiveCodexHelperLimit);
                    }
                    catch (Exception exception) { error = exception; }
                });
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                Assert.True(ui.Join(TimeSpan.FromSeconds(20)));
                Assert.Null(error);
            }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", previous);
                SQLiteConnection.ClearAllPools();
                foreach (string file in new[] { path, path + "-wal", path + "-shm" })
                    if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
