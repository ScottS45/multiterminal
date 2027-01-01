using System.Runtime.ExceptionServices;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.Docking;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.TasksPanel;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.Tests;

public sealed class LiveDockThemeTests
{
    [Fact]
    public void TasksCollapseToAnEdgeTabWithoutHidingTheOtherDockedTab()
    {
        ExceptionDispatchInfo failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                using var owner = new Form { Size = new Size(600, 350), Opacity = 0, ShowInTaskbar = false };
                using var theme = new LiveDockTheme();
                using var dock = new DockPanel { Dock = DockStyle.Fill, Theme = theme };
                using var other = new DockContent { Text = "Other panel" };
                using var tasks = new TasksPanelDocument();
                owner.Controls.Add(dock);
                owner.Show();
                other.Show(dock, DockState.DockRight);
                tasks.Show(other.Pane, null);

                Assert.True(tasks.SetCollapsed(true));
                Assert.Equal(DockState.DockRightAutoHide, tasks.DockState);
                Assert.False(tasks.IsHidden);
                Assert.Null(dock.ActiveAutoHideContent);
                Assert.Equal(DockState.DockRight, other.DockState);
                Assert.False(tasks.SetCollapsed(true));

                Assert.True(tasks.SetCollapsed(false));
                Assert.Equal(DockState.DockRight, tasks.DockState);
                Assert.Equal(DockState.DockRight, other.DockState);
                Assert.Same(other.Pane, tasks.Pane);
                Assert.False(tasks.SetCollapsed(false));
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(10)), "Tasks collapse fixture did not finish.");
        failure?.Throw();
    }

    [Fact]
    public void ViewerReopensInItsFloatingWindowAndRestoresSavedBounds()
    {
        ExceptionDispatchInfo failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                using var owner = new Form { Size = new Size(600, 350), Opacity = 0, ShowInTaskbar = false };
                using var theme = new LiveDockTheme();
                using var dock = new DockPanel { Dock = DockStyle.Fill, Theme = theme };
                using var viewer = new DockContent { Text = "Viewer", HideOnClose = true };
                owner.Controls.Add(dock);
                owner.Show();
                viewer.Show(dock, DockState.DockBottom);
                viewer.DockState = DockState.Float;
                var floating = viewer.Pane.FloatWindow;
                var bounds = new Rectangle(160, 170, 520, 360);
                floating.Bounds = bounds;
                floating.Close();
                Assert.True(viewer.IsHidden);

                MainForm.ShowPreviewPanelAtPlacement(viewer, dock, DockState.DockBottom, null);
                Assert.Equal(DockState.Float, viewer.DockState);
                Assert.Same(floating, viewer.Pane.FloatWindow);
                Assert.Equal(bounds, floating.Bounds);

                using var reopened = new DockContent { Text = "Restored viewer", HideOnClose = true };
                MainForm.ShowPreviewPanelAtPlacement(reopened, dock, DockState.Float, bounds);
                Assert.Equal(DockState.Float, reopened.DockState);
                Assert.Equal(bounds, reopened.Pane.FloatWindow.Bounds);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(10)), "Viewer placement fixture did not finish.");
        failure?.Throw();
    }

    [Fact]
    public void ConversationTabColorCanBeSavedRestoredAndCleared()
    {
        ExceptionDispatchInfo failure = null;
        var ui = new Thread(() =>
        {
            string state = Directory.CreateTempSubdirectory("mt-tab-color-").FullName;
            string previousState = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
            string previousDb = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
            Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", Path.Combine(state, "tasks.db"));
            try
            {
                using var broker = new MessageBroker();
                var project = new Project { Id = "fixture", Name = "Fixture", Path = state };
                var session = new ConversationSession { ProjectId = project.Id, Title = "Paused", WorkingDirectory = state };
                var expected = Color.FromArgb(220, 120, 30);
                using (var view = new ConversationDocument(broker, project, TerminalKind.Codex, saved: session))
                {
                    Assert.Null(view.TabColor);
                    view.SetTabColor(expected);
                    Assert.Equal(expected.ToArgb(), view.TabColor?.ToArgb());
                }

                var store = new ConversationStore();
                var saved = store.Load(session.Id, project.Id);
                Assert.Equal("Paused", saved.Title);
                Assert.Equal(expected.ToArgb(), saved.TabColorArgb);
                using var reopened = new ConversationDocument(broker, project, TerminalKind.Codex, saved: saved);
                Assert.Equal(expected.ToArgb(), reopened.TabColor?.ToArgb());
                reopened.SetTabColor(null);
                Assert.Null(store.Load(session.Id, project.Id).TabColorArgb);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", previousState);
                Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", previousDb);
            }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(10)), "Conversation color fixture did not finish.");
        failure?.Throw();
    }

    [Fact]
    public void CompletionAccentAppearsOnlyOnTheMarkedBackgroundTab()
    {
        ExceptionDispatchInfo failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                using var owner = new Form { Size = new Size(600, 350), Opacity = 0, ShowInTaskbar = false };
                using var theme = new LiveDockTheme();
                using var dock = new DockPanel { Dock = DockStyle.Fill, Theme = theme };
                using var background = new DockContent { Text = "Finished project" };
                using var current = new DockContent { Text = "Current project" };
                owner.Controls.Add(dock);
                owner.Show();
                background.Show(dock, DockState.Document);
                current.Show(background.Pane, null);
                current.Activate();
                var strip = current.Pane.TabStripControl;
                Assert.Same(current, dock.ActiveDocument);
                Conversation.ConversationDocument.MoveConversationTabTo(background, current);
                Assert.Same(current, current.Pane.DisplayingContents[0]);
                Assert.Same(background, current.Pane.DisplayingContents[1]);
                Assert.Same(current, dock.ActiveDocument);
                Conversation.ConversationDocument.MoveConversationTabTo(background, current);
                Assert.Same(background, current.Pane.DisplayingContents[0]);
                Assert.Same(current, current.Pane.DisplayingContents[1]);

                bool AccentIsVisible()
                {
                    using var frame = new Bitmap(strip.Width, strip.Height);
                    strip.DrawToBitmap(frame, new Rectangle(Point.Empty, frame.Size));
                    for (int x = 0; x < frame.Width; x++)
                        for (int y = 0; y < frame.Height; y++)
                            if (frame.GetPixel(x, y).ToArgb() == theme.CompletionAccent.ToArgb()) return true;
                    return false;
                }

                theme.SetCompletion(background, true);
                Assert.True(AccentIsVisible());
                background.Activate();
                Assert.False(AccentIsVisible());
                theme.SetCompletion(background, false);
                current.Activate();
                Assert.False(AccentIsVisible());

                var fill = Color.FromArgb(220, 120, 30);
                var tab = strip.RectangleToClient(strip.AccessibilityObject.GetChild(0).Bounds);
                var neighbor = strip.RectangleToClient(strip.AccessibilityObject.GetChild(1).Bounds);
                void CheckSelection(Rectangle active, Rectangle inactive)
                {
                    using var frame = new Bitmap(strip.Width, strip.Height);
                    strip.DrawToBitmap(frame, new Rectangle(Point.Empty, frame.Size));
                    int marker = Color.FromArgb(112, 217, 255).ToArgb();
                    Assert.Equal(marker, frame.GetPixel(active.Left + active.Width / 2, active.Top + 1).ToArgb());
                    Assert.NotEqual(marker, frame.GetPixel(inactive.Left + inactive.Width / 2, inactive.Top + 1).ToArgb());
                }
                CheckSelection(neighbor, tab);
                void CheckFullHeader(bool checkClose)
                {
                    using var frame = new Bitmap(strip.Width, strip.Height);
                    strip.DrawToBitmap(frame, new Rectangle(Point.Empty, frame.Size));
                    using (var graphics = Graphics.FromImage(frame))
                        theme.PaintColoredTab(graphics, current.Pane, strip, background, tab, fill);
                    int argb = fill.ToArgb();
                    if (checkClose)
                    {
                        Assert.NotEqual(argb, frame.GetPixel(tab.Left, tab.Top).ToArgb());
                        Assert.Equal(Color.Black.ToArgb(), frame.GetPixel(tab.Left + tab.Width / 2, tab.Top + 1).ToArgb());
                    }
                    else Assert.Equal(argb, frame.GetPixel(tab.Left + 4, tab.Top + 3).ToArgb());
                    Assert.Equal(argb, frame.GetPixel(tab.Left + 10, tab.Bottom - 2).ToArgb());
                    Assert.NotEqual(argb, frame.GetPixel(neighbor.Left + 4, neighbor.Top + neighbor.Height / 2).ToArgb());
                    if (checkClose)
                    {
                        int mid = tab.Top + tab.Height / 2;
                        Assert.Contains(Enumerable.Range(tab.Right - 17, 12),
                            x => frame.GetPixel(x, mid).ToArgb() == Color.Black.ToArgb());
                    }
                }

                CheckFullHeader(checkClose: false);
                background.Activate();
                CheckSelection(tab, neighbor);
                CheckFullHeader(checkClose: true);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(10)), "WinForms fixture did not finish.");
        failure?.Throw();
    }

    [Fact]
    public void PaletteChangesWithOpenPaneAndPreservesTheContent()
    {
        ExceptionDispatchInfo failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                using var owner = new Form();
                using var theme = new LiveDockTheme();
                using var dock = new DockPanel { Dock = DockStyle.Fill, Theme = theme };
                using var content = new DockContent { Text = "Theme fixture" };
                owner.Controls.Add(dock);
                content.Show(dock, DockState.Document);
                var pane = content.Pane;
                var dark = dock.DockBackColor;

                theme.ApplyPalette(dock, dark: false);
                Assert.NotEqual(dark, dock.DockBackColor);
                Assert.Same(pane, content.Pane);
                Assert.Same(dock, content.DockPanel);
                theme.ApplyPalette(dock, dark: true);
                Assert.Equal(dark, dock.DockBackColor);
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(10)), "WinForms fixture did not finish.");
        failure?.Throw();
    }
}

