using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenAura
{
    // Fix colours on a scene. The window shows the captured screen with the strip's segments around
    // it, each in the colour the picture has there. Hold the picture on a scene where the lights
    // look wrong, click the segment that is wrong, then click in the picture the colour that part
    // of the strip should have: that is one fix, "this picture colour -> that colour". Only the
    // colour is taken from the click; how bright the strip is stays with the picture. The strip
    // follows at once, and so does every other segment whose colour is like it (ColourFix does the
    // learning). Save keeps the fixes (Config.ColourFixes); closing the window any other way drops
    // the new ones.
    internal sealed class ColourFixForm : Form
    {
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

        private const string Start = "Click a segment around the picture, then click in the picture the colour that part of the strip should have.";

        private readonly TrayApp _app;
        private readonly Config _cfg;
        private int[] _fixes;                 // working copy of the fixes, six numbers each
        private byte[] _held;                 // per segment: the picture colours of the held frame; null = live
        private LiveFrame _frame;             // the stream's latest frame
        private int _shownId = -1;            // LiveFrame.GridId of the picture on the stage
        private int _at = -1;                 // the segment being fixed; -1 = none
        private bool _can;                    // that segment can take a fix
        private readonly Stage _stage;
        private readonly ComboBox _screen;
        private readonly Button _hold, _undo, _other;
        private readonly Label _state, _segment, _count, _from, _to;
        private readonly Timer _tick = new Timer { Interval = 100 };

        public ColourFixForm(TrayApp app, Config cfg, Icon icon)
        {
            _app = app;
            _cfg = cfg;
            _fixes = (int[])cfg.ColourFixes.Clone();
            Text = AppInfo.Name + " - fix colours on a scene";
            Icon = icon;
            Font = SystemFonts.MessageBoxFont;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.Sizable;   // larger window, larger picture
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;   // stays above a film playing full screen
            ClientSize = new Size(1120, 860);
            MinimumSize = new Size(700, 540);

            var root = new TableLayoutPanel { ColumnCount = 1, RowCount = 6, Dock = DockStyle.Fill, Padding = new Padding(10) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < 6; row++) root.RowStyles.Add(row == 2 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

            root.Controls.Add(Note("Play a scene where the lights look wrong and press Hold the picture. Click the segment that is wrong, " +
                                   "then click in the picture the colour it should have. Only the colour is taken: the brightness always follows the picture. " +
                                   "The app learns from every fix: colours like it follow, on every segment and in every scene. A dot marks the fixed segments."), 0, 0);

            var top = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 4, 0, 2) };
            top.Controls.Add(new Label { Font = Font, Text = "Screen", AutoSize = true, Margin = new Padding(3, 7, 6, 0) });
            _screen = new ComboBox { Font = Font, DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
            var screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
                _screen.Items.Add(i + ": " + screens[i].Bounds.Width + "x" + screens[i].Bounds.Height + (screens[i].Primary ? " (primary)" : ""));
            _screen.SelectedIndex = Math.Min(_cfg.MonitorIndex, screens.Length - 1);
            _screen.SelectedIndexChanged += (s, e) =>
            {
                Release();   // the held picture is of the other screen
                _cfg.MonitorIndex = _screen.SelectedIndex;
                _app.ApplyCapture();
            };
            top.Controls.Add(_screen);
            _hold = Push("Hold the picture", () => { if (_held == null) Hold(); else Release(); });
            _hold.MinimumSize = new Size(130, 0);
            _hold.Margin = new Padding(10, 1, 6, 1);
            top.Controls.Add(_hold);
            _state = new Label { Font = Font, AutoSize = true, Margin = new Padding(3, 7, 3, 0), ForeColor = SystemColors.GrayText };
            top.Controls.Add(_state);
            root.Controls.Add(top, 0, 1);

            _stage = new Stage(_cfg) { Dock = DockStyle.Fill, Margin = new Padding(3) };
            _stage.HasFix = k => _stage.Zones != null && 3 * k + 2 < _stage.Zones.Length &&
                                 ColourFix.Find(_fixes, _stage.Zones[3 * k], _stage.Zones[3 * k + 1], _stage.Zones[3 * k + 2]) >= 0;
            _stage.Picked += Pick;
            _stage.Pointed += PointAt;
            root.Controls.Add(_stage, 0, 2);

            _segment = Note(Start);
            _segment.Margin = new Padding(3, 6, 3, 2);
            root.Controls.Add(_segment, 0, 3);

            var edit = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            _from = Swatch("Picture");
            edit.Controls.Add(_from);
            edit.Controls.Add(new Label { Font = Font, Text = "shows as", AutoSize = true, Margin = new Padding(3, 12, 3, 0) });
            _to = Swatch("");
            edit.Controls.Add(_to);
            _other = Push("Other colour...", ChooseOther);
            _other.Margin = new Padding(12, 5, 3, 3);
            edit.Controls.Add(_other);
            _undo = Push("Undo this fix", () =>
            {
                if (!Colour(_at, out int r, out int g, out int b)) return;
                Try(ColourFix.Remove(_fixes, r, g, b));
            });
            _undo.Margin = new Padding(3, 5, 3, 3);
            edit.Controls.Add(_undo);
            root.Controls.Add(edit, 0, 4);

            var bottom = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var left = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            left.Controls.Add(Push("Forget all fixes", () => Try(new int[0])));
            _count = new Label { Font = Font, AutoSize = true, Margin = new Padding(8, 8, 3, 0), ForeColor = SystemColors.GrayText };
            left.Controls.Add(_count);
            bottom.Controls.Add(left, 0, 0);
            var right = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            right.Controls.Add(Push("Save", () => { _app.SaveColourFixes(_fixes); Close(); }));
            var cancel = Push("Cancel", Close);
            right.Controls.Add(cancel);
            bottom.Controls.Add(right, 1, 0);
            root.Controls.Add(bottom, 0, 5);
            CancelButton = cancel;

            Controls.Add(root);
            Choose(-1);
            _tick.Tick += (s, e) => Tick();
            Tick();
            _tick.Start();
        }

        // Keeps this window out of what the capture sees, so it can sit on the film without changing
        // the colours along the screen's edge. Windows 10 2004 and later; before that it has no effect.
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { SetWindowDisplayAffinity(Handle, 0x11); }   // WDA_EXCLUDEFROMCAPTURE
            catch { }
        }

        // Never larger than the screen it opens on.
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var area = Screen.FromControl(this).WorkingArea;
            if (Width > area.Width || Height > area.Height)
            {
                Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
                Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
            }
        }

        // Ten times a second: the stream's latest frame.
        private void Tick()
        {
            _frame = _app.Live;
            if (_held == null)
            {
                if (_frame != null) ShowPicture(_frame);
                _stage.Zones = _frame?.Picture;
                _stage.Area = _frame?.Area;
            }
            if (_at >= 0 && Fixable(_at) != _can) Choose(_at);   // the strip has taken the held picture: now it is known what it gets
            _state.Text = _frame == null ? "No picture: the lights are not following the screen."
                        : _held != null ? "Picture held: the strip stays on this frame."
                        : "Live";
            int n = ColourFix.Count(_fixes);
            _count.Text = n == 0 ? "No fixes yet" : n == 1 ? "1 fix learned" : n + " fixes learned" + (n >= ColourFix.Max ? " (the oldest go)" : "");
            _stage.Selected = _at;
            _stage.Invalidate();
        }

        // The stage's picture: the screen, read sharp enough to pick colours from.
        private void ShowPicture(LiveFrame f)
        {
            if (f.Grid == null || f.GridId == _shownId || f.Grid.Length != f.GridWidth * f.GridHeight * 4) return;
            _shownId = f.GridId;
            var bmp = _stage.Picture;
            if (bmp == null || bmp.Width != f.GridWidth || bmp.Height != f.GridHeight)
            {
                bmp?.Dispose();
                bmp = new Bitmap(f.GridWidth, f.GridHeight, PixelFormat.Format32bppRgb);
                _stage.Picture = bmp;
            }
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try { Marshal.Copy(f.Grid, 0, data.Scan0, f.Grid.Length); }   // 32-bit rows have no padding
            finally { bmp.UnlockBits(data); }
            _stage.PictureId++;
        }

        // Holds the stream on its latest picture. False when there is none.
        private bool Hold()
        {
            var f = _app.Live;
            if (f == null || f.Picture == null) return false;
            _frame = f;
            ShowPicture(f);
            // The segment colours of the very picture shown, where the stream gave them.
            var zones = f.GridPicture != null && f.GridPicture.Length == f.Picture.Length && f.GridId == _shownId ? f.GridPicture : f.Picture;
            _held = (byte[])zones.Clone();
            _stage.Zones = _held;
            _stage.Area = f.Area;
            _stage.Still = true;
            _app.HoldPicture(_held);
            _hold.Text = "Back to live";
            return true;
        }

        private void Release()
        {
            _held = null;
            _stage.Still = false;
            _app.HoldPicture(null);
            _hold.Text = "Hold the picture";
            Choose(-1);
        }

        // A segment was clicked.
        private void Pick(int segment)
        {
            if (_held == null && !Hold()) return;
            Choose(segment);
        }

        // The picture colour of a segment of the held frame.
        private bool Colour(int segment, out int r, out int g, out int b)
        {
            r = g = b = 0;
            if (_held == null || segment < 0 || 3 * segment + 2 >= _held.Length) return false;
            r = _held[3 * segment]; g = _held[3 * segment + 1]; b = _held[3 * segment + 2];
            return true;
        }

        // True when a fix can be made for this segment: the picture is bright enough there to have a
        // colour, and the strip is sent something for it (the dark cut-off may turn it off).
        private bool Fixable(int segment)
        {
            if (!Colour(segment, out int r, out int g, out int b)) return false;
            if (Math.Max(r, Math.Max(g, b)) < ColourFix.MinPicture) return false;
            if (ColourFix.Find(_fixes, r, g, b) >= 0) return true;
            var f = _frame;
            int o = 3 * segment;
            if (f == null || f.Sent == null || o + 2 >= f.Sent.Length || o + 2 >= f.Picture.Length) return true;
            if (f.Picture[o] != r || f.Picture[o + 1] != g || f.Picture[o + 2] != b) return true;   // the strip is not on the held picture yet
            return Math.Max(f.Sent[o], Math.Max(f.Sent[o + 1], f.Sent[o + 2])) >= 2;
        }

        // Makes `segment` the one being fixed (-1: none) and says where things stand.
        private void Choose(int segment)
        {
            _at = segment;
            _can = false;
            int fix = -1;
            if (!Colour(segment, out int r, out int g, out int b))
            {
                _at = -1;
                _segment.Text = Start;
                Tint(_from, "Picture", null);
            }
            else
            {
                _can = Fixable(segment);
                fix = ColourFix.Find(_fixes, r, g, b);
                Color? shown = fix >= 0 ? ShownAs(fix, r, g, b) : null;
                string where = "Segment " + (segment + 1) + " (" + new Layout(_cfg, null).Describe(segment) + ")";
                _segment.Text = !_can ? where + ": the picture is too dark there to judge a colour. Pick a brighter segment."
                              : shown == null ? where + " reads " + r + ", " + g + ", " + b + " from the picture. Click in the picture the colour this part of the strip should have."
                              : where + " reads " + r + ", " + g + ", " + b + " from the picture and shows it in the picked colour, as bright as before: " +
                                shown.Value.R + ", " + shown.Value.G + ", " + shown.Value.B + ". Click in the picture to pick another colour.";
                Tint(_from, "Picture", Color.FromArgb(r, g, b));
                if (shown != null) Tint(_to, "Picked", shown);
                else Tint(_to, _can ? "No fix yet" : "", null);
            }
            if (_at < 0) Tint(_to, "", null);
            _other.Enabled = _can;
            _undo.Enabled = fix >= 0;
            _stage.Selected = _at;
            _stage.CanPick = _can;
            _stage.Invalidate();
        }

        // The picture was clicked, or dragged over: x, y as shares of its width and height.
        private void PointAt(double x, double y)
        {
            if (_at < 0)
            {
                _segment.Text = "First click the segment that looks wrong, in the ring around the picture. Then click the colour it should have here.";
                return;
            }
            if (_can && _stage.Sample(x, y, out int r, out int g, out int b)) Want(r, g, b);
        }

        // The colour wanted for the picked segment's picture colour: that is a fix. Only the kind of
        // colour is kept, at full brightness: the strip's brightness stays the picture's.
        private void Want(int r, int g, int b)
        {
            if (!_can || !Colour(_at, out int pr, out int pg, out int pb)) return;
            if (!ColourFix.Kind(r, g, b, out int kr, out int kg, out int kb))
            {
                _segment.Text = "That spot is too dark to give a colour (" + r + ", " + g + ", " + b + "). Click a brighter one: only its colour is taken, not its brightness.";
                return;
            }
            Try(ColourFix.Add(_fixes, pr, pg, pb, kr, kg, kb));
        }

        // A fix's wanted colour, as bright as the picture colour r, g, b it was made for; null when
        // it is too dark to be a colour.
        private Color? ShownAs(int fix, int r, int g, int b)
        {
            if (!ColourFix.Kind(_fixes[6 * fix + 3], _fixes[6 * fix + 4], _fixes[6 * fix + 5], out int kr, out int kg, out int kb)) return null;
            int top = Math.Max(r, Math.Max(g, b));
            return Color.FromArgb((kr * top + 127) / 255, (kg * top + 127) / 255, (kb * top + 127) / 255);
        }

        // For a colour that is nowhere in the picture.
        private void ChooseOther()
        {
            if (!_can || !Colour(_at, out int r, out int g, out int b)) return;
            int fix = ColourFix.Find(_fixes, r, g, b);
            using (var dialog = new ColorDialog { FullOpen = true, AnyColor = true })
            {
                dialog.Color = (fix >= 0 ? ShownAs(fix, r, g, b) : null) ?? Color.FromArgb(r, g, b);
                if (dialog.ShowDialog(this) == DialogResult.OK) Want(dialog.Color.R, dialog.Color.G, dialog.Color.B);
            }
        }

        // The fixes changed: the strip tries them at once.
        private void Try(int[] fixes)
        {
            _fixes = fixes;
            _app.TryColourFixes(_fixes);
            Choose(_at);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tick.Dispose();
                _stage.Picture?.Dispose();
                _stage.Picture = null;
            }
            base.Dispose(disposing);
        }

        // Text that wraps at the window's width.
        private Label Note(string text) =>
            new Label { Font = Font, Text = text, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 3, 3, 3) };

        private Label Swatch(string text) =>
            new Label { Font = Font, Text = text, AutoSize = false, Size = new Size(120, 36), TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(3, 3, 3, 3) };

        private static void Tint(Label swatch, string text, Color? colour)
        {
            swatch.Text = text;
            swatch.BackColor = colour ?? SystemColors.Control;
            swatch.ForeColor = colour == null ? SystemColors.GrayText
                             : 0.299 * colour.Value.R + 0.587 * colour.Value.G + 0.114 * colour.Value.B > 140 ? Color.Black : Color.White;
        }

        private Button Push(string text, Action click)
        {
            var b = new Button { Font = Font, Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(80, 0), Padding = new Padding(6, 1, 6, 1) };
            b.Click += (s, e) => click();
            return b;
        }

        // The captured screen with the segments around it, each in the colour the picture has there.
        // A click on a segment picks it; with a segment picked, the picture is where its colour is
        // picked from, and a magnifier follows the pointer.
        private sealed class Stage : Control
        {
            public Bitmap Picture;            // the screen; null = none yet
            public int PictureId;             // goes up when Picture's contents change
            public bool Still;                // the picture is held: worth scaling it with care
            public byte[] Zones;              // per segment: the picture's colour; null = none
            public double[] Area;             // the part of the screen the segments read (inside black bars); null = all of it
            public int Selected = -1;
            public bool CanPick;              // a click in the picture picks a colour
            public Func<int, bool> HasFix;
            public event Action<int> Picked;               // a segment was clicked
            public event Action<double, double> Pointed;   // the picture was clicked or dragged over

            private const int Around = 4, Zoom = 10;   // the magnifier shows 9 x 9 picture dots, ten times enlarged
            private readonly Config _cfg;
            private RectangleF[] _boxes = new RectangleF[0];   // where each segment was drawn
            private Rectangle _screen;                          // where the picture was drawn
            private Bitmap _fit;                                // Picture at the size it is drawn, so pointer moves repaint fast
            private int _fitId = -1;
            private bool _fitStill;
            private Point _mouse = new Point(-1, -1);
            private bool _drag;
            private static readonly double[] Whole = { 0.0, 0.0, 1.0, 1.0 };

            public Stage(Config cfg)
            {
                _cfg = cfg;
                SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            }

            private double Aspect()
            {
                var screens = Screen.AllScreens;
                var b = screens[_cfg.MonitorIndex < screens.Length ? _cfg.MonitorIndex : 0].Bounds;
                return (double)b.Width / b.Height;
            }

            // The colour at a point of the picture (x, y: shares of its width and height): the mean
            // of the 3 x 3 dots there, so film grain does not decide it.
            public bool Sample(double x, double y, out int r, out int g, out int b)
            {
                r = g = b = 0;
                var p = Picture;
                if (p == null) return false;
                int px = Math.Max(0, Math.Min(p.Width - 1, (int)(x * p.Width)));
                int py = Math.Max(0, Math.Min(p.Height - 1, (int)(y * p.Height)));
                int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int sx = px + dx, sy = py + dy;
                        if (sx < 0 || sy < 0 || sx >= p.Width || sy >= p.Height) continue;
                        var c = p.GetPixel(sx, sy);
                        r += c.R; g += c.G; b += c.B;
                        n++;
                    }
                r = (r + n / 2) / n; g = (g + n / 2) / n; b = (b + n / 2) / n;
                return true;
            }

            // Picture scaled to the size it is drawn at. Kept, so only a new picture or a new size costs.
            private void Fit(int w, int h)
            {
                if (_fit == null || _fit.Width != w || _fit.Height != h)
                {
                    _fit?.Dispose();
                    _fit = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    _fitId = -1;
                }
                if (_fitId == PictureId && _fitStill == Still) return;
                _fitId = PictureId;
                _fitStill = Still;
                using (var g = Graphics.FromImage(_fit))
                using (var edge = new ImageAttributes())
                {
                    edge.SetWrapMode(WrapMode.TileFlipXY);   // no dark rim from scaling against nothing
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = Still ? InterpolationMode.HighQualityBilinear : InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(Picture, new Rectangle(0, 0, w, h), 0, 0, Picture.Width, Picture.Height, GraphicsUnit.Pixel, edge);
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(Color.FromArgb(20, 20, 24));
                var layout = new Layout(_cfg, null);
                double aspect = Aspect();

                // The picture, as large as fits inside the ring of segments.
                float band = Math.Min(60f, Math.Max(18f, Height * 0.085f)), gap = 4f;
                float fw = Width - 2 * (band + gap) - 8, fh = Height - 2 * (band + gap) - 8;
                if (fw / fh > aspect) fw = (float)(fh * aspect); else fh = (float)(fw / aspect);
                int w = Math.Max(1, (int)fw), h = Math.Max(1, (int)fh);
                int x0 = (Width - w) / 2, y0 = (Height - h) / 2;
                _screen = new Rectangle(x0, y0, w, h);
                if (Picture != null)
                {
                    Fit(w, h);
                    g.DrawImageUnscaled(_fit, x0, y0);
                }
                else
                    using (var none = new SolidBrush(Color.FromArgb(44, 44, 52))) g.FillRectangle(none, _screen);

                bool live = Zones != null && Zones.Length == layout.Count * 3;
                if (_boxes.Length != layout.Count) _boxes = new RectangleF[layout.Count];
                var r = new double[4];
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var edge = new Pen(Color.FromArgb(20, 20, 24)))
                    for (int k = 0; k < layout.Count; k++)
                    {
                        layout.Rect(k, Whole, 0.1, aspect, r);
                        RectangleF box;
                        switch (layout.Side(k))
                        {
                            case ScreenAura.Layout.Top: box = RectangleF.FromLTRB(x0 + (float)r[0] * w, y0 - gap - band, x0 + (float)r[2] * w, y0 - gap); break;
                            case ScreenAura.Layout.Bottom: box = RectangleF.FromLTRB(x0 + (float)r[0] * w, y0 + h + gap, x0 + (float)r[2] * w, y0 + h + gap + band); break;
                            case ScreenAura.Layout.Left: box = RectangleF.FromLTRB(x0 - gap - band, y0 + (float)r[1] * h, x0 - gap, y0 + (float)r[3] * h); break;
                            default: box = RectangleF.FromLTRB(x0 + w + gap, y0 + (float)r[1] * h, x0 + w + gap + band, y0 + (float)r[3] * h); break;
                        }
                        _boxes[k] = box;
                        Color c = live ? Color.FromArgb(Zones[k * 3], Zones[k * 3 + 1], Zones[k * 3 + 2]) : Color.FromArgb(84, 84, 94);
                        bool dark = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B <= 140;
                        using (var fill = new SolidBrush(c)) g.FillRectangle(fill, box);
                        g.DrawRectangle(edge, box.X, box.Y, box.Width, box.Height);
                        float size = Math.Max(8f, Math.Min(13f, Math.Min(box.Width, box.Height) * 0.6f));
                        using (var font = new Font(FontFamily.GenericSansSerif, size, FontStyle.Bold, GraphicsUnit.Pixel))
                            g.DrawString((k + 1).ToString(), font, dark ? Brushes.White : Brushes.Black, box, format);
                        if (live && HasFix != null && HasFix(k))
                        {
                            float d = Math.Max(5f, band * 0.22f);
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.FillEllipse(dark ? Brushes.White : Brushes.Black, box.Right - d - 3, box.Y + 3, d, d);
                            g.SmoothingMode = SmoothingMode.Default;
                        }
                    }

                if (Selected >= 0 && Selected < layout.Count)
                {
                    // The picked segment, and the part of the picture it reads.
                    var box = _boxes[Selected];
                    using (var white = new Pen(Color.White, 3f))
                    using (var black = new Pen(Color.Black, 1f))
                    {
                        g.DrawRectangle(white, box.X + 1, box.Y + 1, box.Width - 2, box.Height - 2);
                        g.DrawRectangle(black, box.X - 1, box.Y - 1, box.Width + 2, box.Height + 2);
                        layout.Rect(Selected, Area != null && Area.Length == 4 ? Area : Whole, _cfg.EdgeDepth, aspect, r);
                        var part = RectangleF.FromLTRB(x0 + (float)r[0] * w, y0 + (float)r[1] * h, x0 + (float)r[2] * w, y0 + (float)r[3] * h);
                        g.DrawRectangle(black, part.X - 1, part.Y - 1, part.Width + 2, part.Height + 2);
                        using (var thin = new Pen(Color.White, 1f)) g.DrawRectangle(thin, part.X, part.Y, part.Width, part.Height);
                    }
                }

                if (CanPick && Picture != null && _screen.Contains(_mouse)) Magnifier(g);
            }

            // Beside the pointer: the picture around it enlarged, the 3 x 3 dots a click takes framed,
            // and under it the colour they give.
            private void Magnifier(Graphics g)
            {
                int dots = 2 * Around + 1, side = dots * Zoom, strip = 24;
                if (Picture.Width < dots || Picture.Height < dots) return;
                double x = (_mouse.X - _screen.X + 0.5) / _screen.Width, y = (_mouse.Y - _screen.Y + 0.5) / _screen.Height;
                if (!Sample(x, y, out int r, out int gr, out int b)) return;
                int px = Math.Max(0, Math.Min(Picture.Width - 1, (int)(x * Picture.Width)));
                int py = Math.Max(0, Math.Min(Picture.Height - 1, (int)(y * Picture.Height)));
                int sx = Math.Max(0, Math.Min(Picture.Width - dots, px - Around)), sy = Math.Max(0, Math.Min(Picture.Height - dots, py - Around));

                int left = _mouse.X + 20, top = _mouse.Y + 20;
                if (left + side + 2 > Width) left = _mouse.X - 20 - side;
                if (top + side + strip + 2 > Height) top = _mouse.Y - 20 - side - strip;
                var glass = new Rectangle(left, top, side, side);
                var old = g.Save();
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(Picture, glass, sx, sy, dots, dots, GraphicsUnit.Pixel);
                g.Restore(old);
                var taken = Rectangle.Intersect(glass, new Rectangle(left + (px - 1 - sx) * Zoom, top + (py - 1 - sy) * Zoom, 3 * Zoom, 3 * Zoom));
                g.DrawRectangle(Pens.Black, taken.X - 1, taken.Y - 1, taken.Width + 1, taken.Height + 1);
                g.DrawRectangle(Pens.White, taken.X, taken.Y, taken.Width - 1, taken.Height - 1);

                var colour = Color.FromArgb(r, gr, b);
                var label = new Rectangle(left, top + side, side, strip);
                using (var fill = new SolidBrush(colour)) g.FillRectangle(fill, label);
                using (var font = new Font(FontFamily.GenericSansSerif, 12f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(r + ", " + gr + ", " + b, font, 0.299 * r + 0.587 * gr + 0.114 * b > 140 ? Brushes.Black : Brushes.White, label, format);
                g.DrawRectangle(Pens.Black, left - 2, top - 2, side + 3, side + strip + 3);
                g.DrawRectangle(Pens.White, left - 1, top - 1, side + 1, side + strip + 1);
            }

            private int SegmentAt(Point p)
            {
                for (int k = 0; k < _boxes.Length; k++)
                    if (_boxes[k].Contains(p)) return k;
                return -1;
            }

            private void Aim(Point p)
            {
                if (Pointed == null || _screen.Width <= 0 || _screen.Height <= 0) return;
                double x = (p.X - _screen.X + 0.5) / _screen.Width, y = (p.Y - _screen.Y + 0.5) / _screen.Height;
                Pointed(Math.Max(0, Math.Min(1, x)), Math.Max(0, Math.Min(1, y)));
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                int k = SegmentAt(e.Location);
                if (k >= 0) { Picked?.Invoke(k); return; }
                if (!_screen.Contains(e.Location)) return;
                _drag = true;
                Aim(e.Location);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                _mouse = e.Location;
                bool inside = _screen.Contains(e.Location);
                Cursor = SegmentAt(e.Location) >= 0 ? Cursors.Hand : inside && CanPick ? Cursors.Cross : Cursors.Default;
                if (_drag && (e.Button & MouseButtons.Left) != 0 && CanPick) Aim(e.Location);   // dragging: the strip follows the pointer
                if (CanPick) Invalidate();
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                _drag = false;
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _mouse = new Point(-1, -1);
                Invalidate();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { _fit?.Dispose(); _fit = null; }
                base.Dispose(disposing);
            }
        }
    }
}
