using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace ScreenAura
{
    // The main window (start the app, double-click the tray icon, or tray -> Open settings): a menu
    // bar, the settings, and a live preview. Every control
    // writes straight into the live Config and tells the tray app what kind of change it was. The
    // stream picks it up on its next frame, so there is no Apply button, and the tray app saves
    // config.ini a moment after the last change.
    internal sealed class SettingsForm : Form
    {
        private readonly TrayApp _app;
        private readonly Config _cfg;
        private readonly ToolTip _tips = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400 };
        private readonly Timer _tick = new Timer { Interval = 100 };          // preview + status refresh
        private readonly Timer _orderDelay = new Timer { Interval = 600 };    // SegmentOrder: apply once typing pauses
        private readonly Label _status = new Label { AutoSize = true, Margin = new Padding(4, 9, 12, 0) };
        private readonly Label _sum = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 4) };
        private readonly Button _toggle = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(80, 0), Padding = new Padding(6, 1, 6, 1) };
        private readonly Button _power = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(110, 0), Padding = new Padding(6, 1, 6, 1) };
        private readonly Button _test = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(140, 0), Padding = new Padding(6, 1, 6, 1) };
        private readonly Preview _preview;
        private readonly ComboBox _model;   // supported strips; picking one fills in the segment counts
        private ComboBox _mode;     // what drives the lights
        private bool _modeSync;     // the mode list is being set to match the config, not picked by the user
        private ComboBox _screen;   // the display that is captured
        private bool _screenSync;   // likewise: the Fix colours window can change it too
        private bool _modelSync;   // the model list is being set to match the numbers, not picked by the user
        private readonly System.Collections.Generic.List<Action> _menuRefresh = new System.Collections.Generic.List<Action>();   // sets ticks and labels as a menu opens

        public SettingsForm(TrayApp app, Config cfg, Icon icon)
        {
            _app = app;
            _cfg = cfg;
            Text = AppInfo.Name + " " + AppInfo.Version;
            Icon = icon;
            // Not the WinForms default font: with a second display at 300% it comes back three times too large.
            Font = SystemFonts.MessageBoxFont;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            // A control measures itself with its own font the moment it is created, before it has a
            // parent to inherit from. Hand every control the window font up front (see Styled).
            foreach (Control c in new Control[] { _status, _sum, _toggle, _power, _test }) c.Font = Font;

            var root = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6) };
            var left = Column();
            var right = Column();
            root.Controls.Add(left, 0, 0);
            root.Controls.Add(right, 1, 0);

            // ---- mode ----
            var t = Group(left, "Lights");
            _mode = Choice(t, "Lights follow", Config.Modes, Config.ModeNames, () => _cfg.ModeKey, v => { if (!_modeSync) _app.SetMode(v); }, () => { },
                "Screen: the edges of the screen. Music: the sound the PC plays. Microphone: the sound in the room. One colour and Rainbow need nothing.");
            Slider(t, "Brightness", 1, 100, 1, "0", () => _cfg.Brightness, v => _cfg.Brightness = (int)v, _app.ApplyBrightness,
                "The strip's own master brightness, in every mode.");
            Choice(t, "Music style", Config.MusicStyles, new[] { "Spectrum (bass low, treble high)", "Pulse (whole strip on the beat)", "Ripple (beats run up the sides)" },
                () => _cfg.MusicStyleKey, v => _cfg.MusicStyle = v, _app.QueueSave, "How Music and Microphone modes move the lights.");
            Slider(t, "Sensitivity", 0.2, 5, 0.1, "0.0", () => _cfg.MusicSensitivity, v => _cfg.MusicSensitivity = v, _app.QueueSave,
                "Music and Microphone: how easily sound lights the strip. The app follows the volume by itself; raise this if the lights stay low.");
            var swatch = new Button { Font = Font, Text = "Choose...", Width = 110, Height = 26, FlatStyle = FlatStyle.Flat };
            Action paint = () =>
            {
                swatch.BackColor = Color.FromArgb(_cfg.ColourR, _cfg.ColourG, _cfg.ColourB);
                swatch.ForeColor = swatch.BackColor.GetBrightness() > 0.55 ? Color.Black : Color.White;
            };
            paint();
            swatch.Click += (s, e) =>
            {
                using (var pick = new ColorDialog { Color = swatch.BackColor, FullOpen = true })
                    if (pick.ShowDialog(this) == DialogResult.OK)
                    {
                        _cfg.ColourR = pick.Color.R; _cfg.ColourG = pick.Color.G; _cfg.ColourB = pick.Color.B;
                        paint();
                        _app.QueueSave();
                    }
            };
            Row(t, "Colour", swatch, null, "The colour for One colour mode.");
            Slider(t, "Rainbow speed", 0.1, 5, 0.1, "0.0", () => _cfg.EffectSpeed, v => _cfg.EffectSpeed = v, _app.QueueSave,
                "How fast the rainbow travels around the screen.");

            // ---- colour ----
            t = Group(left, "Screen colour");   // Screen mode only, except the three gains, which apply in every mode (as does Calibrate colours)
            Slider(t, "Saturation", 0, 3, 0.05, "0.00", () => _cfg.Saturation, v => _cfg.Saturation = v, _app.ApplyTuning,
                "Colour strength. 1 = as on screen, 2 = vivid, 3 = everything neon.");
            Slider(t, "Gamma", 0.6, 4, 0.05, "0.00", () => _cfg.Gamma, v => _cfg.Gamma = v, _app.ApplyTuning,
                "Contrast between dark and bright scenes. Higher = dark parts of the picture go dark, bright colours stay at full power. " +
                "Lower = dim scenes are lifted; below about 1.4 the strip hardly dims any more. 2.2 is neutral.");
            Slider(t, "Dark cut-off", 0, 0.5, 0.01, "0.00", () => _cfg.DarkCutoff, v => _cfg.DarkCutoff = v, _app.ApplyTuning,
                "Parts of the picture darker than this are sent as off; brighter parts stay as bright. " +
                "Raise it when dark parts of the screen still light the strip. 0 = off. Keep Minimum glow at 0 with it.");
            Slider(t, "Minimum glow", 0, 60, 1, "0", () => _cfg.MinGlow, v => _cfg.MinGlow = (int)v, _app.ApplyTuning,
                "Dark parts of the picture never go below this level: they glow dim white instead of going off. 0 = off (a dark screen gives a dark strip).");
            Slider(t, "Red gain", 0, 2, 0.01, "0.00", () => _cfg.GainR, v => _cfg.GainR = v, _app.ApplyTuning,
                "Multiplies the red channel of everything sent, in every mode. Lower the channel that tints your white.");
            Slider(t, "Green gain", 0, 2, 0.01, "0.00", () => _cfg.GainG, v => _cfg.GainG = v, _app.ApplyTuning, null);
            Slider(t, "Blue gain", 0, 2, 0.01, "0.00", () => _cfg.GainB, v => _cfg.GainB = v, _app.ApplyTuning, null);

            // ---- motion ----
            t = Group(left, "Motion");
            Slider(t, "Smoothing", 0, 0.95, 0.01, "0.00", () => _cfg.Smoothing, v => _cfg.Smoothing = v, _app.ApplyTuning,
                "How much small changes are damped. 0 = none, 0.75 = steady, 0.9 = very smooth.");
            Tick(t, "Let scene cuts through at once", () => _cfg.AdaptiveSmoothing, v => _cfg.AdaptiveSmoothing = v, _app.ApplyTuning,
                "On: big colour changes skip the smoothing. Off: smoothing applies to every change.");
            Slider(t, "Scene cut size", 4, 160, 1, "0", () => _cfg.SceneCutDelta, v => _cfg.SceneCutDelta = (int)v, _app.ApplyTuning,
                "How big a change counts as a cut. Lower = snappier, higher = calmer.");
            Slider(t, "Frames per second", 5, 60, 1, "0", () => _cfg.Fps, v => _cfg.Fps = (int)v, _app.ApplyTuning,
                "Colour frames sent per second.");

            // ---- picture ----
            t = Group(right, "Picture");
            Slider(t, "Edge depth", 0.02, 0.5, 0.01, "0.00", () => _cfg.EdgeDepth, v => _cfg.EdgeDepth = v, _app.ApplyTuning,
                "How deep the band along each screen edge is that feeds the strip (share of the picture height).");
            Tick(t, "Skip black bars (letterbox, pillarbox)", () => _cfg.BlackBars, v => _cfg.BlackBars = v, _app.ApplyTuning, null);
            Slider(t, "Black bar level", 0, 64, 1, "0", () => _cfg.BlackBarThreshold, v => _cfg.BlackBarThreshold = (int)v, _app.ApplyTuning,
                "Pixels at or below this level count as bar black. Raise it if bars are not found.");

            // ---- layout ----
            t = Group(right, "Strip layout");
            _model = new ComboBox { Font = Font, DropDownStyle = ComboBoxStyle.DropDownList, Width = 250 };
            foreach (var m in AppInfo.Models) _model.Items.Add(m.Label);
            _model.Items.Add(AppInfo.OtherModel);
            _model.SelectedIndex = AppInfo.IndexMatching(_cfg);
            Row(t, "Strip model", _model, null, "Fills in the segment counts of a supported strip. Other: set them yourself and check with Test segments.");
            var total = Number(t, "Segments", 1, 84, () => _cfg.Segments, v => _cfg.Segments = v, _app.ApplyLayout, "Segments on the strip.");
            var top = Number(t, "Top", 0, 84, () => _cfg.SegmentsTop, v => _cfg.SegmentsTop = v, _app.ApplyLayout, "Segments along the top edge.");
            var right_ = Number(t, "Right", 0, 84, () => _cfg.SegmentsRight, v => _cfg.SegmentsRight = v, _app.ApplyLayout, null);
            var bottom = Number(t, "Bottom", 0, 84, () => _cfg.SegmentsBottom, v => _cfg.SegmentsBottom = v, _app.ApplyLayout, null);
            var left_ = Number(t, "Left", 0, 84, () => _cfg.SegmentsLeft, v => _cfg.SegmentsLeft = v, _app.ApplyLayout, null);
            _model.SelectedIndexChanged += (s, e) =>
            {
                if (_modelSync || _model.SelectedIndex >= AppInfo.Models.Length) return;
                var m = AppInfo.Models[_model.SelectedIndex];
                total.Value = m.Segments; top.Value = m.Top; right_.Value = m.Right; bottom.Value = m.Bottom; left_.Value = m.Left;
            };
            Wide(t, _sum);
            Choice(t, "Segment 1 starts at", new[] { "TopLeft", "TopRight", "BottomRight", "BottomLeft" },
                new[] { "Top left", "Top right", "Bottom right", "Bottom left" },
                () => _cfg.StartCorner, v => _cfg.StartCorner = v, _app.ApplyLayout, "The corner where the strip begins, facing the screen.");
            Tick(t, "Runs clockwise (facing the screen)", () => _cfg.Clockwise, v => _cfg.Clockwise = v, _app.ApplyLayout, null);
            var order = Styled(new TextBox { Width = 220 });
            order.Text = _cfg.SegmentOrder;
            order.TextChanged += (s, e) => { _orderDelay.Stop(); _orderDelay.Start(); };
            _orderDelay.Tick += (s, e) => { _orderDelay.Stop(); _cfg.SegmentOrder = order.Text.Trim(); _app.ApplyLayout(); };
            Row(t, "Custom order", order, null,
                "Only for strips wired in another order. The position of each segment, e.g. 7-10,1-6,17-20,11-16. Leave blank otherwise.");

            // ---- capture ----
            t = Group(right, "Capture");
            var screens = Screen.AllScreens;
            var keys = new string[screens.Length];
            var names = new string[screens.Length];
            for (int i = 0; i < screens.Length; i++)
            {
                keys[i] = i.ToString();
                names[i] = i + ": " + screens[i].Bounds.Width + "x" + screens[i].Bounds.Height + (screens[i].Primary ? " (primary)" : "");
            }
            _screen = Choice(t, "Screen", keys, names, () => Math.Min(_cfg.MonitorIndex, screens.Length - 1).ToString(),
                v => { if (!_screenSync) _cfg.MonitorIndex = int.Parse(v); }, () => { if (!_screenSync) _app.ApplyCapture(); },
                "The display whose picture drives the strip.");
            Choice(t, "Method", new[] { "gdi", "dxgi" }, new[] { "GDI (slow at 4K)", "DXGI (fast, HDR, games)" },
                () => (_cfg.CaptureMode ?? "").Trim().ToLowerInvariant() == "dxgi" ? "dxgi" : "gdi", v => _cfg.CaptureMode = v, _app.ApplyCapture, null);
            Number(t, "HDR white (nits)", 0, 2000, () => _cfg.HdrPaperWhiteNits, v => _cfg.HdrPaperWhiteNits = v, _app.ApplyCapture,
                "DXGI on an HDR display: the brightness that counts as full white. 0 = use Windows' SDR brightness.");

            // ---- preview + buttons ----
            _preview = new Preview(_app, _cfg) { Dock = DockStyle.Fill, Height = 230, Margin = new Padding(4) };
            root.Controls.Add(_preview, 0, 1);
            root.SetColumnSpan(_preview, 2);

            var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 2, 0, 2) };
            _toggle.Click += (s, e) => _app.Toggle();
            _power.Click += (s, e) => _app.TogglePower();
            _test.Click += (s, e) => _app.ToggleSegmentTest();
            _tips.SetToolTip(_toggle, "Stop: the strip goes back to its own last light. Start: the lights follow the mode again.");
            _tips.SetToolTip(_power, "Switches the strip itself off, or on again. Off stays off, also after a restart of the app, until you turn the lights on.");
            var calibrate = Push("Calibrate colours", _app.ShowColourCalibration);
            _tips.SetToolTip(calibrate, "Set by eye what the strip is sent for white, red, green, blue, yellow, cyan and magenta, so its light matches the screen.");
            buttons.Controls.Add(_toggle);
            buttons.Controls.Add(_power);
            buttons.Controls.Add(_test);
            buttons.Controls.Add(calibrate);
            var fixScene = Push("Fix a scene", _app.ShowColourFix);
            _tips.SetToolTip(fixScene, "Hold a scene where the lights look wrong and correct the segments one by one. The app learns from each fix and applies it to colours like it.");
            buttons.Controls.Add(fixScene);
            buttons.Controls.Add(_status);
            root.Controls.Add(buttons, 0, 2);
            root.SetColumnSpan(buttons, 2);

            // The menu bar sits in the same auto-sized layout as the rest, so the window still sizes itself.
            var menu = BuildMenu();
            var shell = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0), Padding = new Padding(0) };
            menu.Dock = DockStyle.Fill;
            root.Margin = new Padding(0);
            shell.Controls.Add(menu, 0, 0);
            shell.Controls.Add(root, 0, 1);
            Controls.Add(shell);
            MainMenuStrip = menu;
            _tick.Tick += (s, e) => Refresh10Hz();
            Refresh10Hz();
            _tick.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_orderDelay.Enabled) { _orderDelay.Stop(); }
                _tick.Dispose();
                _orderDelay.Dispose();
                _tips.Dispose();
            }
            base.Dispose(disposing);
        }

        // ---- menu bar ----
        private MenuStrip BuildMenu()
        {
            var bar = new MenuStrip { Font = Font, Padding = new Padding(4, 2, 0, 2), Margin = new Padding(0) };

            var file = TopMenu(bar, "&File");
            var toggle = Item(file, "", _app.Toggle);
            _menuRefresh.Add(() => toggle.Text = _app.Running ? "&Stop streaming" : "&Start streaming");
            var power = Item(file, "", _app.TogglePower);
            _menuRefresh.Add(() => power.Text = _app.LightsOff ? "Turn lights o&n" : "Turn lights o&ff");
            file.DropDownItems.Add(new ToolStripSeparator());
            Item(file, "&Reload config.ini", () => Later(_app.ReloadConfig));   // reopens this window: let the click finish first
            Item(file, "&Open config.ini", _app.OpenConfig);
            Item(file, "Open &log", _app.OpenLog);
            file.DropDownItems.Add(new ToolStripSeparator());
            Item(file, "&Close to tray", Close);
            Item(file, "E&xit", () => Later(_app.ExitApp));

            var modes = TopMenu(bar, "&Mode");
            for (int i = 0; i < Config.Modes.Length; i++)
            {
                string key = Config.Modes[i];
                var one = Item(modes, Config.ModeNames[i], () => _app.SetMode(key));
                _menuRefresh.Add(() => one.Checked = _cfg.ModeKey == key);
            }

            var strip = TopMenu(bar, "&Strip");
            var model = Item(strip, "&Model", null);
            for (int i = 0; i <= AppInfo.Models.Length; i++)
            {
                int index = i;
                var one = Item(model, i < AppInfo.Models.Length ? AppInfo.Models[i].Label : AppInfo.OtherModel, () => _model.SelectedIndex = index);
                _menuRefresh.Add(() => one.Checked = _model.SelectedIndex == index);
            }
            strip.DropDownItems.Add(new ToolStripSeparator());
            var test = Item(strip, "", _app.ToggleSegmentTest);
            _menuRefresh.Add(() => test.Text = _app.Testing ? "Stop segment &test" : "&Test segments");
            Item(strip, "&Calibrate colours...", _app.ShowColourCalibration);
            Item(strip, "Fix colours on a &scene...", _app.ShowColourFix);
            Item(strip, "Calibrate with &phone camera...", _app.Calibrate);
            Item(strip, "&Find the strip again", _app.Rediscover);
            strip.DropDownItems.Add(new ToolStripSeparator());
            Item(strip, "&Kill Govee Desktop", _app.KillGoveeDesktopNow);

            var settings = TopMenu(bar, "S&ettings");
            TickItem(settings, "Start with &Windows", TrayApp.AutoStartEnabled, TrayApp.SetAutoStart);
            TickItem(settings, "Turn the strip off with the &display", () => _cfg.PauseOnDisplayOff, v => { _cfg.PauseOnDisplayOff = v; _app.QueueSave(); });
            TickItem(settings, "&Kill Govee Desktop on start", () => _cfg.KillGoveeDesktop, v => { _cfg.KillGoveeDesktop = v; _app.QueueSave(); });
            TickItem(settings, "&Stream even if Govee Desktop runs", () => _cfg.StreamEvenIfGoveeDesktop, v => { _cfg.StreamEvenIfGoveeDesktop = v; _app.QueueSave(); });
            settings.DropDownItems.Add(new ToolStripSeparator());
            Item(settings, "Allow in Windows &Firewall", _app.AllowFirewall);

            var help = TopMenu(bar, "&Help");
            Item(help, "&Licence", () => { using (var w = BuildLicence(Icon, Font)) w.ShowDialog(this); });
            Item(help, "&About " + AppInfo.Name, ShowAbout);
            return bar;
        }

        private ToolStripMenuItem TopMenu(MenuStrip bar, string text)
        {
            var top = new ToolStripMenuItem(text) { Font = Font };
            top.DropDownOpening += (s, e) => { foreach (var refresh in _menuRefresh) refresh(); };
            bar.Items.Add(top);
            return top;
        }

        private ToolStripMenuItem Item(ToolStripMenuItem parent, string text, Action click)
        {
            var item = new ToolStripMenuItem(text) { Font = Font };
            if (click != null) item.Click += (s, e) => click();
            parent.DropDownItems.Add(item);
            return item;
        }

        private void TickItem(ToolStripMenuItem parent, string text, Func<bool> get, Action<bool> set)
        {
            var item = Item(parent, text, () => set(!get()));
            _menuRefresh.Add(() => item.Checked = get());
        }

        // Runs after the current click has been handled, for actions that close this window.
        private void Later(Action action) => BeginInvoke(action);

        private void ShowAbout()
        {
            using (var about = BuildAbout(Icon, Font)) about.ShowDialog(this);
        }

        // The licence that travels with the exe.
        internal static Form BuildLicence(Icon icon, Font font)
        {
            var form = new Form
            {
                Text = AppInfo.Name + " licence", Icon = icon, Font = font,
                AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(560, 360),
            };
            var box = new TextBox { Font = font, Text = AppInfo.Licence, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, TabStop = false };
            form.Controls.Add(box);
            form.Shown += (s, e) => box.Select(0, 0);
            return form;
        }

        // The About window: name, version, author and supported strips.
        internal static Form BuildAbout(Icon icon, Font font)
        {
            var form = new Form
            {
                Text = "About " + AppInfo.Name, Icon = icon, Font = font,
                AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            };
            var table = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12) };
            Image picture;
            using (var big = new Icon(icon, 48, 48)) picture = big.ToBitmap();
            form.Disposed += (s, e) => picture.Dispose();
            table.Controls.Add(new PictureBox { Image = picture, Size = new Size(48, 48), SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 0, 12, 0) }, 0, 0);

            var text = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
            var title = new Font(font.FontFamily, font.SizeInPoints + 4, FontStyle.Bold);
            form.Disposed += (s, e) => title.Dispose();
            text.Controls.Add(new Label { Font = title, Text = AppInfo.Name + " " + AppInfo.Version, AutoSize = true, Margin = new Padding(0, 0, 0, 2) });
            text.Controls.Add(new Label { Font = font, Text = "by " + AppInfo.Author, AutoSize = true, Margin = new Padding(0, 0, 0, 8) });
            text.Controls.Add(new Label { Font = font, Text = AppInfo.Tagline + ", over your local network.", AutoSize = true, Margin = new Padding(0, 0, 0, 8) });
            text.Controls.Add(new Label { Font = font, Text = AppInfo.Support, AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 0, 0, 10) });
            text.Controls.Add(new Label { Font = font, Text = "MIT licence (Help > Licence).", AutoSize = true, Margin = new Padding(0, 0, 0, 10) });
            var ok = new Button { Font = font, Text = "OK", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(80, 0), Anchor = AnchorStyles.Right };
            text.Controls.Add(ok);
            table.Controls.Add(text, 1, 0);
            form.Controls.Add(table);
            form.AcceptButton = ok;
            form.CancelButton = ok;
            return form;
        }

        private void Refresh10Hz()
        {
            _toggle.Text = _app.Running ? "Stop" : "Start";
            _power.Text = _app.LightsOff ? "Turn lights on" : "Turn lights off";
            _test.Text = _app.Testing ? "Stop segment test" : "Test segments";
            _status.Text = _app.StatusText;
            int sum = _cfg.SegmentsTop + _cfg.SegmentsRight + _cfg.SegmentsBottom + _cfg.SegmentsLeft;
            _sum.Text = sum == _cfg.Segments
                ? "Top + right + bottom + left = " + sum
                : "Top + right + bottom + left = " + sum + ", not " + _cfg.Segments + ": shared out in proportion";
            _sum.ForeColor = sum == _cfg.Segments ? SystemColors.GrayText : Color.Firebrick;
            // Keep the mode list in step with the config: the tray menu can change it too.
            int modeAt = Array.IndexOf(Config.Modes, _cfg.ModeKey);
            if (!_mode.DroppedDown && _mode.SelectedIndex != modeAt)
            {
                _modeSync = true;
                _mode.SelectedIndex = modeAt;
                _modeSync = false;
            }
            int screenAt = Math.Min(_cfg.MonitorIndex, _screen.Items.Count - 1);
            if (!_screen.DroppedDown && _screen.SelectedIndex != screenAt)
            {
                _screenSync = true;
                _screen.SelectedIndex = screenAt;
                _screenSync = false;
            }
            // Keep the model list in step with the numbers, however they were changed.
            int model = AppInfo.IndexMatching(_cfg);
            if (!_model.DroppedDown && _model.SelectedIndex != model)
            {
                _modelSync = true;
                _model.SelectedIndex = model;
                _modelSync = false;
            }
            _preview.Invalidate();
        }

        // ---- building blocks ----

        private T Styled<T>(T control) where T : Control
        {
            control.Font = Font;
            return control;
        }

        private static FlowLayoutPanel Column() => new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0),
        };

        private TableLayoutPanel Group(Control parent, string title)
        {
            var box = new GroupBox { Font = Font, Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 4, 8, 6), Margin = new Padding(4), MinimumSize = new Size(390, 0) };
            var table = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
            box.Controls.Add(table);
            parent.Controls.Add(box);
            return table;
        }

        private void Row(TableLayoutPanel t, string label, Control control, Control extra, string tip)
        {
            int row = t.RowCount++;
            var l = new Label { Font = Font, Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) };
            control.Anchor = AnchorStyles.Left;
            t.Controls.Add(l, 0, row);
            t.Controls.Add(control, 1, row);
            if (extra != null) t.Controls.Add(extra, 2, row);
            if (tip != null) { _tips.SetToolTip(l, tip); _tips.SetToolTip(control, tip); }
        }

        private static void Wide(TableLayoutPanel t, Control control)
        {
            int row = t.RowCount++;
            t.Controls.Add(control, 0, row);
            t.SetColumnSpan(control, 3);
        }

        private void Slider(TableLayoutPanel t, string label, double min, double max, double step, string format,
                            Func<double> get, Action<double> set, Action changed, string tip)
        {
            int steps = (int)Math.Round((max - min) / step);
            var bar = new TrackBar
            {
                Font = Font, Minimum = 0, Maximum = steps, TickStyle = TickStyle.None, AutoSize = false, Height = 26, Width = 200,
                SmallChange = 1, LargeChange = Math.Max(1, steps / 10),
                Value = Math.Max(0, Math.Min(steps, (int)Math.Round((get() - min) / step))),
            };
            var value = new Label { Font = Font, AutoSize = true, Anchor = AnchorStyles.Left, MinimumSize = new Size(40, 0), Text = get().ToString(format, CultureInfo.InvariantCulture) };
            bar.ValueChanged += (s, e) =>
            {
                double v = Math.Round(min + bar.Value * step, 4);
                set(v);
                value.Text = v.ToString(format, CultureInfo.InvariantCulture);
                changed();
            };
            Row(t, label, bar, value, tip);
        }

        private void Tick(TableLayoutPanel t, string text, Func<bool> get, Action<bool> set, Action changed, string tip)
        {
            var box = new CheckBox { Font = Font, Text = text, AutoSize = true, Checked = get(), Margin = new Padding(0, 3, 0, 3) };
            box.CheckedChanged += (s, e) => { set(box.Checked); changed(); };
            if (tip != null) _tips.SetToolTip(box, tip);
            Wide(t, box);
        }

        private NumericUpDown Number(TableLayoutPanel t, string label, int min, int max, Func<int> get, Action<int> set, Action changed, string tip)
        {
            var box = new NumericUpDown { Font = Font, Minimum = min, Maximum = max, Width = 70, Value = Math.Max(min, Math.Min(max, get())) };
            box.ValueChanged += (s, e) => { set((int)box.Value); changed(); };
            Row(t, label, box, null, tip);
            return box;
        }

        private ComboBox Choice(TableLayoutPanel t, string label, string[] keys, string[] names, Func<string> get, Action<string> set, Action changed, string tip)
        {
            var box = new ComboBox { Font = Font, DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            box.Items.AddRange(names);
            int at = Array.FindIndex(keys, k => k.Equals(get(), StringComparison.OrdinalIgnoreCase));
            box.SelectedIndex = at < 0 ? 0 : at;
            box.SelectedIndexChanged += (s, e) => { set(keys[box.SelectedIndex]); changed(); };
            Row(t, label, box, null, tip);
            return box;
        }

        private Button Push(string text, Action click)
        {
            var b = new Button { Font = Font, Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 1, 6, 1) };
            b.Click += (s, e) => click();
            return b;
        }

        // The screen with its edge zones, each filled with the colour its segment is being sent and
        // labelled with the segment number. Grey zones = not streaming.
        private sealed class Preview : Control
        {
            private readonly TrayApp _app;
            private readonly Config _cfg;

            public Preview(TrayApp app, Config cfg)
            {
                _app = app;
                _cfg = cfg;
                SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(Color.FromArgb(20, 20, 24));
                var layout = new Layout(_cfg, null);
                var screens = Screen.AllScreens;
                var bounds = screens[_cfg.MonitorIndex < screens.Length ? _cfg.MonitorIndex : 0].Bounds;
                double aspect = (double)bounds.Width / bounds.Height;

                // The screen, as large as fits.
                float w = Width - 16, h = Height - 16;
                if (w / h > aspect) w = (float)(h * aspect); else h = (float)(w / aspect);
                float x0 = (Width - w) / 2, y0 = (Height - h) / 2;
                using (var screen = new SolidBrush(Color.FromArgb(44, 44, 52))) g.FillRectangle(screen, x0, y0, w, h);

                byte[] zones = _app.LiveZones;
                bool live = zones != null && zones.Length == layout.Count * 3;
                var r = new double[4];
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var edge = new Pen(Color.FromArgb(20, 20, 24)))
                    for (int k = 0; k < layout.Count; k++)
                    {
                        layout.Diagram(k, _cfg.EdgeDepth, aspect, r);   // the side segments fit between the top and bottom bands
                        var box = RectangleF.FromLTRB(x0 + (float)r[0] * w, y0 + (float)r[1] * h, x0 + (float)r[2] * w, y0 + (float)r[3] * h);
                        Color c = live ? Shown(zones[k * 3], zones[k * 3 + 1], zones[k * 3 + 2]) : Color.FromArgb(84, 84, 94);
                        using (var fill = new SolidBrush(c)) g.FillRectangle(fill, box);
                        g.DrawRectangle(edge, box.X, box.Y, box.Width, box.Height);
                        float size = Math.Max(7f, Math.Min(13f, Math.Min(box.Width, box.Height) * 0.75f));
                        using (var font = new Font(FontFamily.GenericSansSerif, size, FontStyle.Bold, GraphicsUnit.Pixel))
                            g.DrawString((k + 1).ToString(), font, c.GetBrightness() > 0.55f ? Brushes.Black : Brushes.White, box, format);
                    }

                using (var font = new Font(FontFamily.GenericSansSerif, 11f, GraphicsUnit.Pixel))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(live ? "Live: the colour each segment is being sent" : "Segment positions (not streaming)", font, Brushes.Gray,
                                 new RectangleF(x0, y0, w, h), format);
            }

            // Strip levels are linear light. Encode them for the monitor so the preview looks like the glow.
            private static Color Shown(byte r, byte g, byte b) =>
                Color.FromArgb(Enc(r), Enc(g), Enc(b));

            private static int Enc(byte v) => (int)(255 * Math.Pow(v / 255.0, 1 / 2.2) + 0.5);
        }
    }
}
