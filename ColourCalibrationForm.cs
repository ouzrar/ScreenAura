using System;
using System.Drawing;
using System.Windows.Forms;

namespace ScreenAura
{
    // Calibrate colours: the manual colour calibration. Pick one of the seven basic colours: the
    // captured screen is filled with it, and the whole strip is sent the values on the three
    // sliders. Move them until the strip's light looks like the screen. Save keeps the seven results
    // (Config.ColourCal, applied by ColourMap); closing the window any other way drops them.
    internal sealed class ColourCalibrationForm : Form
    {
        private const int TextWidth = 500;

        private readonly TrayApp _app;
        private readonly Config _cfg;
        private readonly int[] _map;          // working copy: R,G,B for each of the seven colours
        private int _at;                      // the colour being set
        private bool _sync;                   // the controls are being set to match _map, not moved by the user
        private readonly RadioButton[] _pick = new RadioButton[ColourMap.Count];
        private readonly TrackBar[] _bar = new TrackBar[3];
        private readonly NumericUpDown[] _num = new NumericUpDown[3];
        private readonly Label _patch, _sent, _state;
        private readonly CheckBox _fill;
        private readonly Timer _tick = new Timer { Interval = 500 };
        private Backdrop _backdrop;

        public ColourCalibrationForm(TrayApp app, Config cfg, Icon icon)
        {
            _app = app;
            _cfg = cfg;
            _map = (int[])cfg.ColourCal.Clone();
            Text = AppInfo.Name + " - calibrate colours";
            Icon = icon;
            Font = SystemFonts.MessageBoxFont;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;   // stays above the screen fill, and above the main window
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10) };
            root.Controls.Add(Note("Pick a colour. The screen shows it, and the whole strip is sent the values on the sliders. " +
                                   "Move the sliders until the light of the strip looks like the screen, then go on to the next colour. " +
                                   "Start with White: if it looks blue, lower Blue. A star marks a colour you have changed.", SystemColors.ControlText));

            var picks = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 4, 0, 4) };
            for (int i = 0; i < ColourMap.Count; i++)
            {
                int index = i;
                Color c = ColourMap.Screen(i);
                var b = new RadioButton
                {
                    Font = Font, Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter,
                    Size = new Size(68, 44), Margin = new Padding(2), BackColor = c, ForeColor = Ink(c), Text = ColourMap.Names[i],
                };
                b.FlatAppearance.CheckedBackColor = b.FlatAppearance.MouseOverBackColor = b.FlatAppearance.MouseDownBackColor = c;
                b.FlatAppearance.BorderColor = Color.Gray;
                b.CheckedChanged += (s, e) =>
                {
                    b.FlatAppearance.BorderSize = b.Checked ? 3 : 1;
                    b.FlatAppearance.BorderColor = b.Checked ? Color.Black : Color.Gray;
                    if (b.Checked) Choose(index);
                };
                _pick[i] = b;
                picks.Controls.Add(b);
            }
            root.Controls.Add(picks);

            _patch = new Label { Font = Font, AutoSize = false, Height = 56, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(2, 2, 2, 6) };
            root.Controls.Add(_patch);

            _sent = new Label { Font = Font, AutoSize = true, Margin = new Padding(3, 4, 3, 2) };
            root.Controls.Add(_sent);
            var sliders = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
            string[] channels = { "Red", "Green", "Blue" };
            for (int ch = 0; ch < 3; ch++)
            {
                int channel = ch;
                var bar = new TrackBar { Font = Font, Minimum = 0, Maximum = 255, TickStyle = TickStyle.None, AutoSize = false, Height = 26, Width = 370, SmallChange = 1, LargeChange = 16, Anchor = AnchorStyles.Left };
                var num = new NumericUpDown { Font = Font, Minimum = 0, Maximum = 255, Width = 60, Anchor = AnchorStyles.Left };
                bar.ValueChanged += (s, e) => Set(channel, bar.Value);
                num.ValueChanged += (s, e) => Set(channel, (int)num.Value);
                _bar[ch] = bar;
                _num[ch] = num;
                sliders.Controls.Add(new Label { Font = Font, Text = channels[ch], AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 0, 8, 0) }, 0, ch);
                sliders.Controls.Add(bar, 1, ch);
                sliders.Controls.Add(num, 2, ch);
            }
            root.Controls.Add(sliders);

            var screens = Screen.AllScreens;
            _fill = new CheckBox { Font = Font, AutoSize = true, Checked = true, Margin = new Padding(3, 8, 3, 4),
                                   Text = "Fill the screen with the colour" + (screens.Length > 1 ? " (display " + Math.Min(_cfg.MonitorIndex, screens.Length - 1) + ")" : "") };
            _fill.CheckedChanged += (s, e) => Fill();
            root.Controls.Add(_fill);

            if (_cfg.GainR != 1 || _cfg.GainG != 1 || _cfg.GainB != 1)
                root.Controls.Add(Note("The red, green and blue gains of the main window apply on top of these values.", SystemColors.GrayText));
            if (!_cfg.CcmIsIdentity)
                root.Controls.Add(Note("Save also clears the phone-camera calibration: it was measured on the strip's colours as they were.", SystemColors.GrayText));
            _state = Note("Not streaming: the strip does not show the colour. Press Start in the main window.", Color.Firebrick);
            _state.Visible = false;
            root.Controls.Add(_state);

            var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 6, 0, 0) };
            buttons.Controls.Add(Push("Reset this colour", () => Reset(_at, _at + 1)));
            buttons.Controls.Add(Push("Reset all", () => Reset(0, ColourMap.Count)));
            var save = Push("Save", () => { _app.SaveColourCalibration(_map); Close(); });
            save.Margin = new Padding(40, 3, 3, 3);
            buttons.Controls.Add(save);
            var cancel = Push("Cancel", Close);
            buttons.Controls.Add(cancel);
            root.Controls.Add(buttons);
            CancelButton = cancel;

            Controls.Add(root);
            _pick[0].Checked = true;   // White first: Choose(0)
            _tick.Tick += (s, e) => _state.Visible = !_app.Running;
            _tick.Start();
        }

        // The values a colour would have with no calibration differ from what the window holds.
        private bool Changed(int colour)
        {
            Color pure = ColourMap.Screen(colour);
            return _map[3 * colour] != pure.R || _map[3 * colour + 1] != pure.G || _map[3 * colour + 2] != pure.B;
        }

        private void Choose(int colour)
        {
            _at = colour;
            _sync = true;
            for (int ch = 0; ch < 3; ch++)
            {
                _bar[ch].Value = _map[3 * colour + ch];
                _num[ch].Value = _map[3 * colour + ch];
            }
            _sync = false;
            Color c = ColourMap.Screen(colour);
            _patch.BackColor = c;
            _patch.ForeColor = Ink(c);
            _patch.Text = ColourMap.Names[colour] + " on the screen";
            _sent.Text = "Sent to the strip for " + ColourMap.Names[colour].ToLowerInvariant() + ":";
            if (_backdrop != null) _backdrop.BackColor = c;
            Send();
        }

        // A slider or a number box moved.
        private void Set(int channel, int value)
        {
            if (_sync) return;
            _map[3 * _at + channel] = value;
            _sync = true;
            _bar[channel].Value = value;
            _num[channel].Value = value;
            _sync = false;
            Send();
        }

        private void Reset(int from, int to)
        {
            var pure = ColourMap.Identity();
            Array.Copy(pure, 3 * from, _map, 3 * from, 3 * (to - from));
            Choose(_at);
        }

        // Shows the colour being set on the strip, and marks the changed colours.
        private void Send()
        {
            _app.ShowCalibrationColour(_map[3 * _at], _map[3 * _at + 1], _map[3 * _at + 2]);
            for (int i = 0; i < ColourMap.Count; i++)
            {
                string text = ColourMap.Names[i] + (Changed(i) ? " *" : "");
                if (_pick[i].Text != text) _pick[i].Text = text;
            }
        }

        // The screen fill: on the display the strip follows.
        private void Fill()
        {
            if (!_fill.Checked || !Visible)
            {
                _backdrop?.Dispose();
                _backdrop = null;
                return;
            }
            if (_backdrop == null) _backdrop = new Backdrop();
            var screens = Screen.AllScreens;
            _backdrop.ShowOn(screens[_cfg.MonitorIndex < screens.Length ? _cfg.MonitorIndex : 0].Bounds, ColourMap.Screen(_at));
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Fill();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tick.Dispose();
                _backdrop?.Dispose();
                _backdrop = null;
            }
            base.Dispose(disposing);
        }

        // Black or white, whichever reads on the colour.
        private static Color Ink(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 140 ? Color.Black : Color.White;

        private Label Note(string text, Color colour) =>
            new Label { Font = Font, Text = text, AutoSize = true, MaximumSize = new Size(TextWidth, 0), ForeColor = colour, Margin = new Padding(3, 3, 3, 3) };

        private Button Push(string text, Action click)
        {
            var b = new Button { Font = Font, Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(80, 0), Padding = new Padding(6, 1, 6, 1) };
            b.Click += (s, e) => click();
            return b;
        }

        // The captured screen filled with the colour: the reference for the eye. It never takes the
        // focus, and stays under the calibration window, which is topmost.
        private sealed class Backdrop : Form
        {
            public Backdrop()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                ShowInTaskbar = false;
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= 0x08000000 | 0x00000080;   // NOACTIVATE | TOOLWINDOW
                    return cp;
                }
            }

            public void ShowOn(Rectangle bounds, Color colour)
            {
                BackColor = colour;
                Bounds = bounds;
                if (!Visible) Show();
                Bounds = bounds;   // Show() can rescale a window that lands on a monitor with another DPI
            }
        }
    }
}
