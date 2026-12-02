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

            internal void Attach()
            {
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
                if (ShowTabColorMenu(ref message)) return;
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
                        if (!fill.HasValue && !completed) continue;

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

            private bool ShowTabColorMenu(ref Message message)
            {
                const int rightUp = 0x0205;
                if (message.Msg != rightUp) return false;
                long position = message.LParam.ToInt64();
                var point = new Point(unchecked((short)position), unchecked((short)(position >> 16)));
                int index = TabAt(point);
                if (index < 0 || pane.DisplayingContents[index] is not Conversation.ConversationDocument tab) return false;
                tab.ShowTabColorMenu(strip, point);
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
                graphics.FillRectangle(background, bounds);

                var foreground = TabForeground(fill);
                bool selected = ReferenceEquals(pane.ActiveContent, content);
                bool document = pane.Appearance == DockPane.AppearanceStyle.Document;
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
                    text.Width -= size;
                    if (size >= 8 && (selected || ReferenceEquals(pane.MouseOverTab, content)))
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
                if (text.Width > 0)
                    TextRenderer.DrawText(graphics, content.TabText, Skin.DockPaneStripSkin.TextFont, text, foreground, flags);

                if (selected)
                {
                    using var outline = new Pen(Color.FromArgb(150, foreground));
                    graphics.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
                }
            }
            finally { graphics.Restore(restore); }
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
            int radius = Math.Max(3, bounds.Height / 4);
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

