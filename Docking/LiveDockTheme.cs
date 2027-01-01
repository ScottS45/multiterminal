using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.Docking
{
    // DockPanelSuite cannot replace a theme while panes are open. Keep the pane factories
    // installed and update the palette used when the existing controls paint.
    internal sealed class LiveDockTheme : VS2015DarkTheme
    {
        private readonly DockPanelColorPalette _darkPalette;
        private readonly IImageService _darkImages;
        private VS2015LightTheme _light;
        private readonly ConditionalWeakTable<DockContent, object> _completed = new();

        internal LiveDockTheme()
        {
            _darkPalette = ColorPalette;
            _darkImages = ImageService;
            Extender.DockPaneStripFactory = new CompletionStripFactory(this, Extender.DockPaneStripFactory);
        }

        internal Color CompletionAccent => SystemInformation.HighContrast ? SystemColors.Highlight :
            ColorPalette.MainWindowActive.Background.GetBrightness() < .5f ? Color.FromArgb(72, 198, 119) : Color.FromArgb(18, 117, 55);

        internal void SetCompletion(DockContent content, bool completed)
        {
            if (_completed.TryGetValue(content, out _) == completed) return;
            if (completed) _completed.Add(content, new object());
            else _completed.Remove(content);
            content.Pane?.TabStripControl.Invalidate();
        }

        private sealed class CompletionStripFactory(LiveDockTheme theme, DockPanelExtender.IDockPaneStripFactory factory)
            : DockPanelExtender.IDockPaneStripFactory
        {
            public DockPaneStripBase CreateDockPaneStrip(DockPane pane)
            {
                var strip = factory.CreateDockPaneStrip(pane);
                new CompletionStripWindow(theme, pane, strip).Attach();
                return strip;
            }
        }

        // DockPanelSuite retains layout and input. Repaint only marked headers using the strip's clipped tab rectangles.
        private sealed class CompletionStripWindow(LiveDockTheme theme, DockPane pane, DockPaneStripBase strip) : NativeWindow
        {
            private Conversation.ConversationDocument _draggedTab;
            private Point _dragStart;
            private Cursor _previousCursor;
            private bool _reordering;
            private Conversation.ConversationDocument _taskDropTab;

            internal void Attach()
            {
                strip.AllowDrop = true;
                strip.DragEnter += OnTaskDragOver;
                strip.DragOver += OnTaskDragOver;
                strip.DragLeave += (_, _) => HighlightTaskDropTab(null);
                strip.DragDrop += OnTaskDrop;
                strip.HandleCreated += OnHandleCreated;
                strip.HandleDestroyed += OnHandleDestroyed;
                if (strip.IsHandleCreated) AssignHandle(strip.Handle);
            }

            private void OnHandleCreated(object sender, EventArgs args) => AssignHandle(strip.Handle);
            private void OnHandleDestroyed(object sender, EventArgs args) => ReleaseHandle();

            protected override void WndProc(ref Message message)
            {
                const int paint = 0x000F;
                const int print = 0x0317;
                if (ShowConversationTabMenu(ref message)) return;
                if (ReorderInTabStrip(ref message)) return;
                base.WndProc(ref message);
                if ((message.Msg != paint && message.Msg != print) || !strip.IsHandleCreated || strip.IsDisposed) return;

                Graphics graphics = null;
                try
                {
                    for (int index = 0; index < pane.DisplayingContents.Count; index++)
                    {
                        if (pane.DisplayingContents[index] is not DockContent content) continue;
                        Color? fill = (content as Conversation.ConversationDocument)?.TabColor;
                        bool completed = !ReferenceEquals(content, pane.DockPanel.ActiveDocument) &&
                            theme._completed.TryGetValue(content, out _);
                        bool receivingTask = ReferenceEquals(content, _taskDropTab);
                        if (pane.Appearance == DockPane.AppearanceStyle.Document && ReferenceEquals(content, pane.ActiveContent))
                            fill = SystemInformation.HighContrast ? SystemColors.Highlight :
                                fill ?? (theme.ColorPalette.MainWindowActive.Background.GetBrightness() < .5f
                                    ? Color.FromArgb(25, 69, 109) : Color.FromArgb(188, 221, 255));
                        if (!fill.HasValue && !completed && !receivingTask) continue;

                        var bounds = TabBounds(index);
                        if (bounds.Width < 5 || bounds.Height < 4) continue;
                        graphics ??= message.Msg == print ? Graphics.FromHdc(message.WParam) : strip.CreateGraphics();
                        if (fill.HasValue) theme.PaintColoredTab(graphics, pane, strip, content, bounds, fill.Value);
                        if (completed)
                        {
                            int height = Math.Max(2, (int)Math.Round(3 * strip.DeviceDpi / 96.0));
                            using var brush = new SolidBrush(theme.CompletionAccent);
                            graphics.FillRectangle(brush, bounds.Left + 2, bounds.Bottom - height - 1, bounds.Width - 4, height);
                        }
                        if (receivingTask)
                        {
                            using var outline = new Pen(SystemColors.Highlight, 2);
                            graphics.DrawRectangle(outline, Rectangle.Inflate(bounds, -1, -1));
                        }
                    }
                }
                finally { graphics?.Dispose(); }
            }

            private Rectangle TabBounds(int index)
            {
                Rectangle screenBounds = strip.AccessibilityObject.GetChild(index)?.Bounds ?? Rectangle.Empty;
                return screenBounds.IsEmpty ? Rectangle.Empty :
                    Rectangle.Intersect(strip.ClientRectangle, strip.RectangleToClient(screenBounds));
            }

            private int TabAt(Point point)
            {
                for (int index = 0; index < pane.DisplayingContents.Count; index++)
                    if (TabBounds(index).Contains(point)) return index;
                return -1;
            }

            // Hit-test the tab under the pointer so a drop can target an inactive conversation.
            private Conversation.ConversationDocument TaskDropTab(DragEventArgs args)
            {
                int index = TabAt(strip.PointToClient(new Point(args.X, args.Y)));
                return index < 0 ? null : pane.DisplayingContents[index] as Conversation.ConversationDocument;
            }

            private void OnTaskDragOver(object sender, DragEventArgs args)
            {
                var tab = TaskDropTab(args);
                args.Effect = tab == null ? DragDropEffects.None : Conversation.ConversationDocument.TaskDropEffect(args);
                HighlightTaskDropTab(args.Effect == DragDropEffects.None ? null : tab);
            }

            private async void OnTaskDrop(object sender, DragEventArgs args)
            {
                HighlightTaskDropTab(null);
                var tab = TaskDropTab(args);
                if (tab != null) await tab.ReceiveTaskDropAsync(args);
                else args.Effect = DragDropEffects.None;
            }

            private void HighlightTaskDropTab(Conversation.ConversationDocument tab)
            {
                if (ReferenceEquals(_taskDropTab, tab)) return;
                _taskDropTab = tab;
                strip.Invalidate();
            }

            private bool ShowConversationTabMenu(ref Message message)
            {
                const int rightUp = 0x0205;
                if (message.Msg != rightUp) return false;
                long position = message.LParam.ToInt64();
                var point = new Point(unchecked((short)position), unchecked((short)(position >> 16)));
                int index = TabAt(point);
                if (index < 0 || pane.DisplayingContents[index] is not Conversation.ConversationDocument tab) return false;
                tab.ShowTabMenu(strip, point);
                return true;
            }

            private bool ReorderInTabStrip(ref Message message)
            {
                const int mouseMove = 0x0200, leftDown = 0x0201, leftUp = 0x0202, captureChanged = 0x0215;
                if (message.Msg == captureChanged)
                {
                    EndReorder();
                    return false;
                }
                if (message.Msg is not (mouseMove or leftDown or leftUp)) return false;
                long position = message.LParam.ToInt64();
                var point = new Point(unchecked((short)position), unchecked((short)(position >> 16)));
                if (message.Msg == leftDown)
                {
                    EndReorder();
                    int index = TabAt(point);
                    // Leave the close-button area and single-tab panes to the normal docking gestures.
                    if (pane.DisplayingContents.Count > 1 && index >= 0 &&
                        pane.DisplayingContents[index] is Conversation.ConversationDocument tab &&
                        point.X < TabBounds(index).Right - 30 * strip.DeviceDpi / 96)
                    {
                        _draggedTab = tab;
                        _dragStart = point;
                    }
                    return false;
                }
                if (_draggedTab == null) return false;

                if (message.Msg == leftUp)
                {
                    var dragged = _draggedTab;
                    int target = _reordering ? TabAt(point) : -1;
                    EndReorder();
                    if (target >= 0)
                        Conversation.ConversationDocument.MoveConversationTabTo(dragged, pane.DisplayingContents[target]);
                    return false;
                }

                if (!_reordering)
                {
                    // The first drag movement out of the tab row still uses DockPanelSuite's docking behavior.
                    if (!strip.ClientRectangle.Contains(point)) { EndReorder(); return false; }
                    if (Math.Abs(point.X - _dragStart.X) < SystemInformation.DragSize.Width / 2) return false;
                    _reordering = true;
                    _previousCursor = strip.Cursor;
                    strip.Cursor = Cursors.SizeWE;
                    strip.Capture = true;
                }
                return true;
            }

            private void EndReorder()
            {
                _draggedTab = null;
                if (!_reordering) return;
                _reordering = false;
                strip.Cursor = _previousCursor;
                _previousCursor = null;
                if (strip.Capture) strip.Capture = false;
            }
        }

        internal void PaintColoredTab(Graphics graphics, DockPane pane, DockPaneStripBase strip,
            DockContent content, Rectangle bounds, Color fill)
        {
            var restore = graphics.Save();
            try
            {
                graphics.IntersectClip(bounds);
                using var background = new SolidBrush(fill);
                bool selected = ReferenceEquals(pane.ActiveContent, content);
                bool document = pane.Appearance == DockPane.AppearanceStyle.Document;
                bool raised = selected && document && bounds.Width >= 24 && bounds.Height >= 12;
                var foreground = raised && SystemInformation.HighContrast ? SystemColors.HighlightText : TabForeground(fill);
                if (raised)
                    PaintRaisedHeader(graphics, bounds, background, foreground, strip.DeviceDpi);
                else
                    graphics.FillRectangle(background, bounds);
                bool mirrored = strip.RightToLeft == RightToLeft.Yes;
                var text = Rectangle.Inflate(bounds, -6, 0);
                var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping |
                    (document ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
                if (mirrored) flags |= TextFormatFlags.RightToLeft;

                // Match the document strip's native close target and retain the title space on hover.
                if (document && content.CloseButtonVisible)
                {
                    int size = PatchController.EnableHighDpi == true ? bounds.Height - 6 : 15;
                    var close = new Rectangle(bounds.Right - size - 3, bounds.Top + 3, size, size);
                    text.Width = Math.Max(0, close.Left - text.Left - 4);
                    if (size >= 8 && bounds.Contains(close) &&
                        (selected || ReferenceEquals(pane.MouseOverTab, content)))
                        PaintCloseGlyph(graphics, close, foreground,
                            close.Contains(strip.PointToClient(Control.MousePosition)));
                }

                if ((!document || pane.DockPanel.ShowDocumentIcon) && content.Icon != null)
                {
                    int size = Math.Min(16, bounds.Height - 4);
                    int x = mirrored ? text.Right - size : text.Left;
                    if (size > 0 && text.Width > size + 3)
                    {
                        graphics.DrawIcon(content.Icon, new Rectangle(x, bounds.Top + (bounds.Height - size) / 2, size, size));
                        if (!mirrored) text.X += size + 3;
                        text.Width -= size + 3;
                    }
                }
                var font = Skin.DockPaneStripSkin.TextFont;
                using var bold = raised ? new Font(font, font.Style | FontStyle.Bold) : null;
                if (raised) flags |= TextFormatFlags.NoPadding;
                if (text.Width > 0)
                    TextRenderer.DrawText(graphics, content.TabText, bold ?? font, text, foreground, flags);

                if (selected && !raised)
                {
                    using var outline = new Pen(Color.FromArgb(150, foreground));
                    graphics.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
                }
            }
            finally { graphics.Restore(restore); }
        }

        private void PaintRaisedHeader(Graphics graphics, Rectangle bounds, SolidBrush fill, Color foreground, int dpi)
        {
            // Stay inside the native hit rectangle and leave the bottom edge open toward the document.
            bool dark = ColorPalette.MainWindowActive.Background.GetBrightness() < .5f;
            using var gutter = new SolidBrush(ColorPalette.MainWindowActive.Background);
            graphics.FillRectangle(gutter, bounds);
            int left = bounds.Left, right = bounds.Right - 1, top = bounds.Top + 1, bottom = bounds.Bottom;
            int shoulder = Math.Min(bounds.Width / 4, Math.Min(bounds.Height / 2, 4 * dpi / 96));
            using var path = new System.Drawing.Drawing2D.GraphicsPath();
            path.AddBezier(left, bottom, left + shoulder, bottom, left, top, left + shoulder, top);
            path.AddLine(left + shoulder, top, right - shoulder, top);
            path.AddBezier(right - shoulder, top, right, top, right - shoulder, bottom, right, bottom);
            var previous = graphics.SmoothingMode;
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.FillPath(fill, path);
            using var edge = new Pen(Color.FromArgb(150, foreground), Math.Max(1f, dpi / 96f));
            graphics.DrawPath(edge, path);
            graphics.SmoothingMode = previous;
            var accent = dark ? Color.FromArgb(112, 217, 255) : Color.FromArgb(8, 98, 207);
            using var marker = new SolidBrush(SystemInformation.HighContrast || TabForeground(accent) == foreground
                ? foreground : accent);
            graphics.FillRectangle(marker, left + shoulder, bounds.Top, bounds.Width - 2 * shoulder, Math.Max(2, 3 * dpi / 96));
        }

        private static void PaintCloseGlyph(Graphics graphics, Rectangle bounds, Color foreground, bool hovered)
        {
            if (hovered)
            {
                using var highlight = new SolidBrush(Color.FromArgb(42, foreground));
                graphics.FillRectangle(highlight, bounds);
            }
            int centerX = bounds.Left + bounds.Width / 2;
            int centerY = bounds.Top + bounds.Height / 2;
            int radius = Math.Clamp(bounds.Height / 4, 3, 6);
            using var stroke = new Pen(foreground, 1.5f);
            graphics.DrawLine(stroke, centerX - radius, centerY - radius, centerX + radius, centerY + radius);
            graphics.DrawLine(stroke, centerX + radius, centerY - radius, centerX - radius, centerY + radius);
        }

        private static Color TabForeground(Color fill)
        {
            // Pick the higher-contrast text color by relative luminance rather than HSL brightness.
            static double Linear(byte component)
            {
                double srgb = component / 255.0;
                return srgb <= .04045 ? srgb / 12.92 : Math.Pow((srgb + .055) / 1.055, 2.4);
            }
            double luminance = .2126 * Linear(fill.R) + .7152 * Linear(fill.G) + .0722 * Linear(fill.B);
            return luminance >= .179 ? Color.Black : Color.White;
        }

        internal void ApplyPalette(DockPanel panel, bool dark)
        {
            if (!dark) _light ??= new VS2015LightTheme();
            ColorPalette = dark ? _darkPalette : _light.ColorPalette;
            ImageService = dark ? _darkImages : _light.ImageService;
            PaintingService.CleanUp();
            panel.DockBackColor = ColorPalette.MainWindowActive.Background;
            panel.Invalidate(true);
            foreach (FloatWindow window in panel.FloatWindows) window.Invalidate(true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _light?.Dispose();
            base.Dispose(disposing);
        }
    }
}

