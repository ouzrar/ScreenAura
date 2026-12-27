using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScreenAura
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length > 0 && args[0] == "--calibrate") { CliCalibrate(); return; }

            // --tray: started by Windows at sign-in. Stay in the tray, no window.
            bool background = Array.IndexOf(args, "--tray") >= 0;

            // Single instance. A second launch (taskbar pin, Start menu, the exe itself) asks the
            // running copy to show its window, then leaves.
            using var mutex = new System.Threading.Mutex(true, "ScreenAura_SingleInstance", out bool created);
            if (!created)
            {
                if (!background) TrayApp.AskRunningCopyToShow();
                return;
            }

            var app = new TrayApp();
            if (!background) app.ShowSettings();
            Application.Run(app);
        }

        // Headless calibration (run with the tray instance stopped). Saves the CCM and exits.
        private static void CliCalibrate()
        {
            var cfg = Config.Load();
            if (string.IsNullOrWhiteSpace(cfg.DeviceIp)) { Log.Write("CliCalibrate: set DeviceIp in config.ini"); return; }
            try
            {
                cfg.Ccm = RunWebCalibration(cfg, new Layout(cfg, Log.Write).PacketCount, Log.Write);
                cfg.Save();
                Log.Write("CliCalibrate done: Ccm=" + string.Join(",", Array.ConvertAll(cfg.Ccm, x => x.ToString("0.###"))));
            }
            catch (Exception ex) { Log.Write("CliCalibrate failed: " + ex); }
        }

        // Hosts the phone-camera page, waits for the phone, runs the sweep, returns the CCM.
        internal static double[] RunWebCalibration(Config cfg, int segments, Action<string> say)
        {
            using (var server = new CameraServer())
            {
                int port = server.Start(cfg.CalibPort);
                string url = "https://" + CameraServer.LocalIp() + ":" + port + "/";
                using (var status = new CalibStatusForm(url))
                {
                    status.Show();
                    Application.DoEvents();
                    say("Open on your phone: " + url);
                    server.SetStatus("Waiting for phone... open " + url);
                    if (!server.WaitForPhone(300000, Application.DoEvents))
                        throw new Exception("no phone connected (open " + url + " on your phone)");
                    say("Phone connected - starting colour sweep");

                    CalibResult res;
                    using (var client = new GoveeClient(cfg.DeviceIp, cfg.StretchToFit))
                    {
                        client.SetTrim(cfg);   // the matrix is fitted on top of the manual calibration and the channel gains
                        client.Activate(cfg.Brightness);
                        try
                        {
                            var cal = new Calibrator(client,
                                m => { say(m); server.SetStatus(m); status.SetStatus(m); Application.DoEvents(); },
                                () => server.LatestFrame(),
                                () => server.Lock(),
                                png => server.SetMask(png));
                            res = cal.Run(cfg.MonitorIndex, segments);
                        }
                        finally { try { client.Deactivate(); } catch (Exception ex) { Log.Write("calib deactivate: " + ex.Message); } }
                    }

                    // Surface the report: phone page, PC status window, and a file next to the exe.
                    say(res.Report);
                    server.SetStatus(res.Report);
                    status.SetStatus(res.Report);
                    try { File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "calibration-report.txt"), res.Report); }
                    catch (Exception ex) { Log.Write("report write: " + ex.Message); }

                    // Hold the page open ~60s so the result stays readable on the phone before we exit/restart.
                    int hold = Environment.TickCount + 60000;
                    while (Environment.TickCount < hold && !status.IsDisposed) { Application.DoEvents(); Thread.Sleep(50); }
                    return res.Ccm;
                }
            }
        }
    }

    internal static class Log
    {
        internal static readonly string FilePath = System.IO.Path.Combine(AppContext.BaseDirectory, "govee.log");
        private static readonly string Path = FilePath;
        private static readonly object Gate = new object();

        public static void Write(string msg)
        {
            try
            {
                lock (Gate)
                    File.AppendAllText(Path, DateTime.Now.ToString("HH:mm:ss") + "  " + msg + Environment.NewLine);
            }
            catch { /* logging must never take the app down */ }
        }
    }

    // What the stream did with its last frame in Screen mode, for the Fix colours window.
    internal sealed class LiveFrame
    {
        public byte[] Picture;   // per segment: the picture's colour there (R,G,B)
        public byte[] Sent;      // per segment: what the strip was sent for it, before the gains
        // The screen as a picture to look at and pick colours from (ScreenCapture.Detail): BGRA,
        // GridWidth x GridHeight, top row first; null = none yet. The stream fills two buffers in
        // turn, so copy it on taking it; GridId changes with every new picture.
        public byte[] Grid;
        public int GridWidth, GridHeight, GridId;
        public byte[] GridPicture;   // per segment: the picture's colour in Grid itself (Picture is smoothed over time, and newer)
        public double[] Area;        // the part of the screen the segments read, inside any black bars: left, top, right, bottom as shares
    }

    internal sealed class TrayApp : ApplicationContext
    {
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

        // A second launch sets this named event; the running copy answers by showing its window.
        private const string ShowEventName = "ScreenAura_ShowSettings";
        private readonly EventWaitHandle _showEvent;
        private readonly RegisteredWaitHandle _showWait;

        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _toggleItem;
        private readonly ToolStripMenuItem _powerItem;    // Turn lights off / on
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _testItem;
        private readonly Icon _iconOff;   // muted grey: stopped
        private readonly Icon _iconApp;   // full colour: the settings window
        private readonly System.Windows.Forms.Timer _animTimer;
        private Icon _animIcon;           // current live-colour frame while streaming
        private volatile int _liveRgb;    // latest dominant streamed colour, packed 0xRRGGBB

        private Config _cfg;
        private GoveeClient _client;
        private ScreenCapture _capture;
        private Thread _worker;
        private volatile bool _running;
        private volatile int _run;     // counts stream starts: a worker left over from an earlier start sees it is no longer the current one
        private bool _pausedByLock;    // true when a session lock stopped streaming, so unlock can resume
        private bool _pausedBySleep;   // true when sleep stopped streaming, so wake can resume
        private bool _pausedByDisplay; // true when display-off stopped streaming, so display-on can resume
        private bool _locked;          // session is locked: display-on must not resume onto the lock screen
        private DisplayState _display;
        private System.Windows.Forms.Timer _retryTimer;   // StartWithRetry() attempts after wake/unlock
        private string _lastIp;        // last resolved device IP, so we can power it off after Stop() disposes the client
        private volatile bool _tuningDirty;   // set by the Settings menu so the loop rebuilds gamma/saturation live
        private volatile bool _layoutDirty;   // set by the settings window: the loop rebuilds the segment layout
        private volatile bool _captureDirty;  // set by the settings window: the loop reopens the screen capture
        private volatile Layout _layout;      // segment -> screen zone map of the running stream
        private volatile byte[] _liveZones;   // last colours sent, one triple per segment, for the settings preview
        private volatile bool _previewWanted; // the settings window is open
        private SettingsForm _settings;
        // Colour calibration window. While it is open the stream sends this colour (0xRRGGBB) to every
        // segment, uncorrected; -1 = closed.
        private volatile int _calibRgb = -1;
        private ColourCalibrationForm _calibForm;
        private bool _toolStop, _toolPowerOff, _toolLightsOff;   // what to put back when a calibration window closes
        // Fix colours window. While it is open the stream hands it every frame, can hold the picture
        // still, and uses the fixes being tried in place of the saved ones.
        private ColourFixForm _fixForm;
        private volatile bool _fixWanted;
        private volatile byte[] _fixHeld;      // per segment: the picture colours to hold; null = live
        private volatile int[] _fixTrial;      // the window's fixes, not saved yet; null = the config's
        private volatile LiveFrame _liveFrame;
        private string _fixMode;               // the mode to go back to when it closes
        private bool _exiting;
        private readonly System.Windows.Forms.Timer _saveTimer;   // writes config.ini a moment after the last change
        private int _iconFails;        // tray icon frames skipped because GDI+ could not build them

        // Segment test state (tray -> Test segments). All of it lives on the UI thread.
        private System.Windows.Forms.Timer _testTimer;
        private GoveeClient _testClient;
        private Layout _testLayout;
        private SegmentMarker _testMarker;
        private int _testTick;         // 100 ms ticks since the test started
        private int _testWarm;         // ticks to wait before the first segment
        private bool _testResume;      // streaming was on before the test: start it again after
        private bool _testPowerOff;    // the strip was off before the test: power it off again after

        public TrayApp()
        {
            _cfg = Config.Load();

            _statusItem = new ToolStripMenuItem("Stopped") { Enabled = false };
            _toggleItem = new ToolStripMenuItem("Start", null, (s, e) => Toggle());
            var menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            var open = new ToolStripMenuItem("Open settings...", null, (s, e) => ShowSettings());
            open.Font = new Font(open.Font, FontStyle.Bold);   // the double-click action
            menu.Items.Add(open);
            menu.Items.Add(_toggleItem);
            _powerItem = new ToolStripMenuItem("Turn lights off", null, (s, e) => TogglePower());
            menu.Items.Add(_powerItem);
            var modeMenu = new ToolStripMenuItem("Mode");
            for (int i = 0; i < Config.Modes.Length; i++)
            {
                string key = Config.Modes[i];
                modeMenu.DropDownItems.Add(new ToolStripMenuItem(Config.ModeNames[i], null, (s, e) => SetMode(key)) { Tag = key });
            }
            menu.Opening += (s, e) => { foreach (ToolStripMenuItem item in modeMenu.DropDownItems) item.Checked = (string)item.Tag == _cfg.ModeKey; };
            menu.Items.Add(modeMenu);
            menu.Items.Add(BuildSettingsMenu());
            int settingsAt = menu.Items.Count - 1;
            // The window can change what the quick presets show: rebuild them each time the menu opens.
            menu.Opening += (s, e) => { menu.Items.RemoveAt(settingsAt); menu.Items.Insert(settingsAt, BuildSettingsMenu()); };
            menu.Items.Add("Reload config", null, (s, e) => ReloadConfig());
            menu.Items.Add("Edit config", null, (s, e) => OpenConfig());
            menu.Items.Add("Rediscover device", null, (s, e) => Rediscover());
            menu.Items.Add("Kill Govee Desktop", null, (s, e) => KillGoveeDesktopNow());
            _testItem = new ToolStripMenuItem("Test segments", null, (s, e) => ToggleSegmentTest());
            menu.Items.Add(_testItem);
            menu.Items.Add("Calibrate colours", null, (s, e) => ShowColourCalibration());
            menu.Items.Add("Fix colours on a scene", null, (s, e) => ShowColourFix());
            menu.Items.Add("Calibrate with phone camera", null, (s, e) => Calibrate());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitApp());

            try { _iconOff = BuildTrayIcon(false, null); }
            catch (Exception ex) { Log.Write("Tray icon: " + ex.Message); _iconOff = SystemIcons.Application; }
            _iconApp = LoadAppIcon() ?? _iconOff;

            _tray = new NotifyIcon
            {
                Icon = _iconOff,   // while streaming, _animTimer swaps in live-colour frames
                Text = AppInfo.Name,
                Visible = true,
                ContextMenuStrip = menu,
            };
            _tray.DoubleClick += (s, e) => ShowSettings();

            _saveTimer = new System.Windows.Forms.Timer { Interval = 500 };
            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); SaveCfg(); };

            _animTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _animTimer.Tick += (s, e) => AnimTick();

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _display = new DisplayState();
            _display.Changed += OnDisplayChanged;

            Log.Write(AppInfo.Name + " " + AppInfo.Version);
            KeepAutoStartQuiet();

            var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
                (state, timedOut) => ui?.Post(_ => ShowSettings(), null), null, -1, false);

            Start(auto: true); // auto-start on launch (skipped if Govee Desktop is running)
        }

        internal void Toggle()
        {
            CancelRetry();
            if (_running) Stop();
            else Start();
        }

        // ---- lights on / off ----

        internal bool LightsOff => _cfg.LightsOff;
        private string IdleStatus => _cfg.LightsOff ? "Lights off" : "Stopped";

        internal void TogglePower()
        {
            if (!_cfg.LightsOff) { TurnLightsOff(); return; }
            CancelRetry();
            Start();   // a start by hand turns the lights on
        }

        // Turn lights off: stop streaming and power the strip down. Stop only hands the strip back to
        // its own last light; this leaves it dark, and it stays dark across lock, sleep and a restart
        // of the app, until Turn lights on or Start.
        internal void TurnLightsOff()
        {
            CancelRetry();
            CloseColourTools();
            _pausedByLock = _pausedBySleep = _pausedByDisplay = false;
            Stop();
            _cfg.LightsOff = true;
            SaveCfg();
            try
            {
                if (string.IsNullOrEmpty(_lastIp)) _lastIp = ResolveDeviceIp();   // not streamed since the app started
            }
            catch (Exception ex) { Log.Write("Lights off: " + ex.Message); }
            if (string.IsNullOrEmpty(_lastIp)) Notify("Lights off: no Govee device found, so the strip was not switched off.", ToolTipIcon.Warning);
            else
            {
                PowerOff();
                Log.Write("Lights off");
            }
            SetStatus(IdleStatus);
        }

        // ---- manual colour calibration (ColourCalibrationForm) ----

        // Opens the calibration window. While it is open the stream keeps running, but every segment
        // is sent the colour being set, as it is. A strip that was not streaming is started for it,
        // and put back as it was when the window closes.
        internal void ShowColourCalibration()
        {
            if (_exiting) return;
            if (_calibForm != null) { _calibForm.Activate(); return; }
            CloseColourTools();
            if (!StartForTool()) return;
            _calibForm = new ColourCalibrationForm(this, _cfg, _iconApp);
            _calibForm.FormClosed += (s, e) =>
            {
                _calibForm = null;
                _calibRgb = -1;
                EndTool();
            };
            _calibForm.Show();
        }

        // A calibration window needs the strip streaming. Starts it when it is not, and notes what
        // EndTool() has to put back. False when the strip could not be started (Start() said why).
        private bool StartForTool()
        {
            if (_testTimer != null) EndSegmentTest(false);
            CancelRetry();
            _toolStop = !_running;
            _toolLightsOff = _cfg.LightsOff;
            _toolPowerOff = false;
            if (_running) return true;
            string ip = !string.IsNullOrEmpty(_lastIp) ? _lastIp : (_cfg.DeviceIp ?? "").Trim();
            _toolPowerOff = _toolLightsOff || (ip.Length > 0 && StripIsOff(ip));
            Start();
            if (_running) return true;
            if (_toolLightsOff) { _cfg.LightsOff = true; SaveCfg(); SetStatus(IdleStatus); }
            return false;
        }

        private void EndTool()
        {
            if (_exiting) return;
            if (_toolStop && _running)
            {
                Stop();
                if (_toolPowerOff) PowerOff();
            }
            if (_toolLightsOff && !_running) { _cfg.LightsOff = true; SaveCfg(); SetStatus(IdleStatus); }
        }

        private void CloseColourTools()
        {
            _calibForm?.Close();
            _fixForm?.Close();
        }

        // ---- colour fixes learned on a scene (ColourFixForm, ColourFix) ----

        // Opens the Fix colours window. It works on the screen's picture, so the lights follow the
        // screen while it is open, whatever the mode was.
        internal void ShowColourFix()
        {
            if (_exiting) return;
            if (_fixForm != null) { _fixForm.Activate(); return; }
            CloseColourTools();
            if (!StartForTool()) return;
            _fixMode = _cfg.ModeKey;
            if (_fixMode != "screen") SetMode("screen");
            _fixWanted = true;
            _fixForm = new ColourFixForm(this, _cfg, _iconApp);
            _fixForm.FormClosed += (s, e) =>
            {
                _fixForm = null;
                _fixWanted = false;
                _fixHeld = null;
                _fixTrial = null;
                _liveFrame = null;
                _tuningDirty = true;   // back to the saved fixes
                if (_fixMode != "screen" && !_exiting) SetMode(_fixMode);
                EndTool();
            };
            _fixForm.Show();
        }

        internal LiveFrame Live => _running ? _liveFrame : null;

        // Holds the picture still at these colours (one R,G,B per segment); null = follow the screen again.
        internal void HoldPicture(byte[] picture) => _fixHeld = picture;

        // The window's fixes, tried on the strip before they are saved.
        internal void TryColourFixes(int[] fixes) { _fixTrial = fixes; _tuningDirty = true; }

        internal void SaveColourFixes(int[] fixes)
        {
            _cfg.ColourFixes = (int[])fixes.Clone();
            _fixTrial = null;
            Log.Write("Colour fixes saved: " + ColourFix.Count(fixes));
            ApplyTuning();
        }

        // The colour the calibration window is setting: the stream sends it to every segment.
        internal void ShowCalibrationColour(int r, int g, int b) => _calibRgb = (r << 16) | (g << 8) | b;

        // The calibration window's Save: the seven colours, R,G,B each (see ColourMap).
        internal void SaveColourCalibration(int[] map)
        {
            _cfg.ColourCal = (int[])map.Clone();
            if (_cfg.CcmIsIdentity) Log.Write("Manual colour calibration saved");
            else
            {
                // The matrix was fitted on the strip's colours as they were: on top of the new ones it is wrong.
                Log.Write("Manual colour calibration saved; phone-camera matrix cleared, it was Ccm=" +
                          string.Join(",", Array.ConvertAll(_cfg.Ccm, x => x.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture))));
                _cfg.Ccm = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            }
            ApplyTuning();
        }

        // True when the strip answers that it is powered off. No answer counts as on.
        private bool StripIsOff(string ip)
        {
            try
            {
                using (var c = new GoveeClient(ip, _cfg.StretchToFit)) return c.IsOn(500) == false;
            }
            catch { return false; }
        }

        // ---- settings window ----

        internal Config Cfg => _cfg;
        internal bool Running => _running;
        internal bool Testing => _testTimer != null;
        internal string StatusText => _statusItem.Text;
        internal byte[] LiveZones => _running ? _liveZones : null;

        // Called in a second copy of the app: hands the foreground to the running copy and asks it
        // to show its window.
        internal static void AskRunningCopyToShow()
        {
            try
            {
                AllowSetForegroundWindow(-1);   // ASFW_ANY: we were started by a click, so we may pass that on
                using (var e = EventWaitHandle.OpenExisting(ShowEventName)) e.Set();
            }
            catch (Exception ex) { Log.Write("Could not reach the running copy: " + ex.Message); }
        }

        internal void ShowSettings()
        {
            if (_exiting) return;
            if (_settings == null || _settings.IsDisposed)
            {
                _settings = new SettingsForm(this, _cfg, _iconApp);
                _settings.FormClosed += (s, e) => _previewWanted = false;
            }
            _previewWanted = true;
            _settings.Show();
            if (_settings.WindowState == FormWindowState.Minimized) _settings.WindowState = FormWindowState.Normal;
            _settings.Activate();
        }

        // The window changed a value. Each kind tells the stream loop how much to redo; all of them
        // are picked up on the next frame, with the strip staying lit.
        internal void QueueSave() { _saveTimer.Stop(); _saveTimer.Start(); }
        internal void ApplyTuning() { _tuningDirty = true; QueueSave(); }       // colour, smoothing, edge depth, bars, gains, fps
        internal void ApplyLayout() { _layoutDirty = true; QueueSave(); }       // segment counts, start corner, direction, order
        internal void ApplyCapture() { _captureDirty = true; QueueSave(); }     // screen, capture method, HDR white
        internal void SetMode(string mode)                                      // screen, music, mic, colour, rainbow
        {
            _cfg.Mode = mode;
            _captureDirty = true;   // the screen is only read in screen mode
            _layoutDirty = true;
            QueueSave();
        }
        internal void ApplyBrightness()
        {
            try { _client?.SetBrightness(_cfg.Brightness); } catch (Exception ex) { Log.Write("SetBrightness: " + ex.Message); }
            QueueSave();
        }

        // Lock -> always stop capturing and power the strip off. Streaming while locked is pointless
        // (the secure desktop can't be captured) and continuously reading the display DC keeps the
        // monitor from ever sleeping. Unlock -> power on + resume, if the lock is what stopped us.
        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _locked = true;
                Log.Write("SessionLock" + (_running ? " -> stop + power off" : " (not running)"));
                CancelRetry();
                if (_running)
                {
                    _pausedByLock = true;
                    Stop();        // halts the worker first, so no colour frame re-lights the strip after power-off
                    PowerOff();
                }
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                _locked = false;
                Log.Write("SessionUnlock" + (_pausedByLock ? " -> power on + resume" : " (nothing to resume)"));
                if (_pausedByLock)
                {
                    _pausedByLock = false;
                    Start(auto: true, quiet: true);   // Activate() powers the device back on
                    if (!_running) StartWithRetry();
                }
            }
        }

        // Sleep -> stop + power the strip off. Wake -> rediscover + restart, like the tray item. After
        // wake the strip can sit on its own scene and ignore our frames until re-armed. Retries wait
        // for Wi-Fi to reconnect. A PC usually locks before it sleeps: then the lock stopped us, and
        // unlock re-locates the strip.
        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                Log.Write("Suspend" + (_running ? " -> stop + power off" : " (not running)"));
                CancelRetry();
                if (!_running) return;
                _pausedBySleep = true;
                Stop();
                PowerOff();
                return;
            }
            if (e.Mode != PowerModes.Resume) return;
            if (!_running && (_pausedByLock || _pausedByDisplay))
            {
                Log.Write("Resume while paused -> rediscover on unlock/display-on");
                _cfg.DeviceIp = "";
                _cfg.Save();
                return;
            }
            bool resume = _running || _pausedBySleep;
            _pausedBySleep = false;
            Log.Write("Resume" + (resume ? " -> rediscover, retry every 5 s" : " (not running)"));
            if (!resume) return;
            Stop();
            _cfg.DeviceIp = "";
            _cfg.Save();
            StartWithRetry();
        }

        // Display off (idle timeout) -> stop + power off, like lock. Display on -> resume, unless the
        // session is locked: then the pause passes to the lock, and unlock resumes.
        private void OnDisplayChanged(bool on)
        {
            if (!on)
            {
                if (!_running || !_cfg.PauseOnDisplayOff) return;
                Log.Write("Display off -> stop + power off");
                CancelRetry();
                _pausedByDisplay = true;
                Stop();
                PowerOff();
                return;
            }
            if (!_pausedByDisplay) return;
            _pausedByDisplay = false;
            if (_locked) { _pausedByLock = true; Log.Write("Display on while locked -> resume on unlock"); return; }
            Log.Write("Display on -> resume");
            Start(auto: true, quiet: true);
            if (!_running) StartWithRetry();
        }

        // After wake, Wi-Fi can take a while: the LAN scan then fails with "host unreachable".
        // Retry quietly every 5 s for up to 2 min. Only the last failure shows a balloon.
        private void StartWithRetry()
        {
            CancelRetry();
            int attempt = 0;
            var timer = new System.Windows.Forms.Timer { Interval = 5000 };
            timer.Tick += (s, a) =>
            {
                bool last = ++attempt == 24;
                Start(auto: true, quiet: !last);
                if (_running || last) CancelRetry();
            };
            _retryTimer = timer;
            timer.Start();
        }

        private void CancelRetry()
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
        }

        // Powers the strip off via a one-off client (Stop() has already disposed the streaming client).
        // Power-off has no ack, so ask the strip and send again while it still reports on (about 3 s
        // at most). A strip whose answers do not arrive (firewall) gets the one command.
        private void PowerOff()
        {
            if (string.IsNullOrEmpty(_lastIp)) return;
            try
            {
                using (var c = new GoveeClient(_lastIp, _cfg.StretchToFit))
                    for (int i = 0; i < 6; i++)
                    {
                        c.Power(false);
                        Thread.Sleep(200);   // the strip reports the new state a moment after the command
                        if (c.IsOn(300) != true) break;
                        Log.Write("Strip still on -> power off again");
                    }
            }
            catch (Exception ex) { Log.Write("PowerOff: " + ex.Message); }
        }

        // Live colour tuning. Brightness re-sends to the device; gamma/saturation flag the loop to
        // rebuild its LUT (no device round-trip, so no flicker). All three persist to config.ini.
        private ToolStripMenuItem BuildSettingsMenu()
        {
            var settings = new ToolStripMenuItem("Settings");
            settings.DropDownItems.Add(PresetMenu("Brightness",
                new[] { 25.0, 50, 75, 100 }, v => v + "%", _cfg.Brightness,
                v => { _cfg.Brightness = (int)v; SaveCfg(); try { _client?.SetBrightness(_cfg.Brightness); } catch (Exception ex) { Log.Write("SetBrightness: " + ex.Message); } }));
            settings.DropDownItems.Add(PresetMenu("Gamma",
                new[] { 1.4, 1.8, 2.2, 2.6, 3.2 }, v => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), _cfg.Gamma,
                v => { _cfg.Gamma = v; SaveCfg(); _tuningDirty = true; }));
            settings.DropDownItems.Add(PresetMenu("Saturation",
                new[] { 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0 }, v => v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), _cfg.Saturation,
                v => { _cfg.Saturation = v; SaveCfg(); _tuningDirty = true; }));

            settings.DropDownItems.Add(Tickbox("Stream even if Govee Desktop runs", _cfg.StreamEvenIfGoveeDesktop, on =>
            {
                _cfg.StreamEvenIfGoveeDesktop = on;
                SaveCfg();
                if (on && !_running) Start(auto: true); // opted in -> start now (not when the lights were turned off)
            }));
            settings.DropDownItems.Add(Tickbox("Kill Govee Desktop on start", _cfg.KillGoveeDesktop,
                on => { _cfg.KillGoveeDesktop = on; SaveCfg(); }));
            settings.DropDownItems.Add(Tickbox("Turn off with display", _cfg.PauseOnDisplayOff,
                on => { _cfg.PauseOnDisplayOff = on; SaveCfg(); }));
            settings.DropDownItems.Add(Tickbox("Start with Windows", AutoStartEnabled(), SetAutoStart));
            settings.DropDownItems.Add("Allow in Windows Firewall", null, (s, e) => AllowFirewall());
            return settings;
        }

        private static ToolStripMenuItem Tickbox(string text, bool value, Action<bool> set)
        {
            var item = new ToolStripMenuItem(text) { Checked = value, CheckOnClick = true };
            item.CheckedChanged += (s, e) => set(item.Checked);
            return item;
        }

        // Radio-style preset list: the value matching current is ticked; picking one unticks the siblings.
        private static ToolStripMenuItem PresetMenu(string title, double[] values, Func<double, string> label, double current, Action<double> apply)
        {
            var parent = new ToolStripMenuItem(title);
            foreach (var value in values)
            {
                double v = value;
                var item = new ToolStripMenuItem(label(v)) { Checked = Math.Abs(v - current) < 1e-6 };
                item.Click += (s, e) =>
                {
                    foreach (ToolStripMenuItem sib in parent.DropDownItems) sib.Checked = false;
                    item.Checked = true;
                    apply(v);
                };
                parent.DropDownItems.Add(item);
            }
            return parent;
        }

        private void SaveCfg()
        {
            try { _cfg.Save(); } catch (Exception ex) { Log.Write("SaveCfg: " + ex.Message); }
        }

        // ~4 Hz: paint the icon's screen with the current dominant streamed colour, so the tray shows live.
        private void AnimTick()
        {
            if (!_running) return;
            int rgb = _liveRgb;
            var live = Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            Icon frame;
            // Bitmap.GetHicon throws "A generic error occurred in GDI+" when Windows is low on memory
            // or GDI handles. Keep the previous icon and skip this frame; the next tick tries again.
            try { frame = BuildTrayIcon(true, live); }
            catch (Exception ex)
            {
                if (++_iconFails == 1 || _iconFails % 240 == 0)   // first failure, then about once a minute
                    Log.Write("Tray icon frame skipped (" + _iconFails + "): " + ex.Message);
                return;
            }
            _iconFails = 0;
            _tray.Icon = frame;
            _animIcon?.Dispose();   // free the previous frame; the tray already holds the new one
            _animIcon = frame;
        }

        // Draws the icon: a screen inside a frame of light (the aura). Lit = streaming, grey = stopped.
        // The tray frames are drawn at runtime because the screen takes the live colour; app.ico (the
        // exe and taskbar icon) is this drawing saved to a file.
        private static Icon BuildTrayIcon(bool active, Color? screenColor)
        {
            using (var bmp = DrawIcon(64, active, screenColor))
            {
                IntPtr h = bmp.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(h))
                        return (Icon)tmp.Clone();   // clone owns its own managed data
                }
                finally { DestroyIcon(h); }         // FromHandle doesn't own h, so free it ourselves
            }
        }

        // The exe's own icon (app.ico, every size from 16 to 256 px) for the window and its taskbar
        // button. Null when it cannot be read.
        private static Icon LoadAppIcon()
        {
            try
            {
                using (var s = typeof(TrayApp).Assembly.GetManifestResourceStream("app.ico"))
                    return s == null ? null : new Icon(s);
            }
            catch (Exception ex) { Log.Write("Window icon: " + ex.Message); return null; }
        }

        internal static Bitmap DrawIcon(int S, bool active, Color? screenColor)
        {
            var bmp = new Bitmap(S, S);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                // The aura: a wide rounded frame, cyan through violet and pink to amber.
                var aura = new RectangleF(S * 0.03f, S * 0.13f, S * 0.94f, S * 0.74f);
                using (var path = RoundedRect(aura, S * 0.20f))
                {
                    if (active)
                    {
                        var span = RectangleF.Inflate(aura, 1, 1);   // a little larger than the shape, so the gradient does not wrap at its edge
                        using (var light = new LinearGradientBrush(span, Color.Black, Color.Black, 25f))
                        {
                            light.InterpolationColors = new ColorBlend
                            {
                                Colors = new[] { Color.FromArgb(0, 200, 255), Color.FromArgb(124, 77, 255), Color.FromArgb(255, 61, 129), Color.FromArgb(255, 179, 0) },
                                Positions = new[] { 0f, 0.36f, 0.68f, 1f },
                            };
                            g.FillPath(light, path);
                        }
                    }
                    else
                        using (var grey = new SolidBrush(Color.FromArgb(170, 104, 104, 112)))
                            g.FillPath(grey, path);
                }

                // The screen inside it; while streaming it takes the picture's colour.
                var screen = new RectangleF(S * 0.16f, S * 0.27f, S * 0.68f, S * 0.46f);
                using (var path = RoundedRect(screen, S * 0.08f))
                using (var fill = new SolidBrush(screenColor ?? Color.FromArgb(22, 22, 30)))
                    g.FillPath(fill, path);
            }
            return bmp;
        }

        private static GraphicsPath RoundedRect(RectangleF r, float rad)
        {
            float d = rad * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // True while Govee's own desktop app is running. Both stream to the strip over the same LAN
        // protocol, so running together makes it blink; we skip auto-start unless the user opts in.
        // "Start with Windows" = a value under HKCU Run pointing at this exe. Per-user, no admin needed.
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "ScreenAura";

        private static string ExePath() =>
            System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;

        // The exe the "start with Windows" entry runs, or null when there is no entry.
        private static string AutoStartTarget(out bool quiet)
        {
            quiet = false;
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, false))
            {
                string v = k?.GetValue(RunValue) as string;
                if (string.IsNullOrWhiteSpace(v)) return null;
                v = v.Trim();
                string path = v, rest = "";
                if (v[0] == '"')
                {
                    int end = v.IndexOf('"', 1);
                    if (end > 0) { path = v.Substring(1, end - 1); rest = v.Substring(end + 1); }
                }
                quiet = rest.IndexOf("--tray", StringComparison.OrdinalIgnoreCase) >= 0;
                return path;
            }
        }

        // True when Windows starts this copy of the app at sign-in. An entry that points at another
        // copy (an older download, say) counts as off: ticking the box makes it point here.
        internal static bool AutoStartEnabled()
        {
            try
            {
                string target = AutoStartTarget(out _);
                return target != null && string.Equals(target, ExePath(), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) { Log.Write("AutoStart read: " + ex.Message); return false; }
        }

        // An entry written before --tray existed would open the window at every sign-in: add the switch.
        // Says so in the log when the entry starts a different copy of the app.
        private static void KeepAutoStartQuiet()
        {
            try
            {
                string target = AutoStartTarget(out bool quiet);
                if (target == null) return;
                if (!string.Equals(target, ExePath(), StringComparison.OrdinalIgnoreCase))
                    Log.Write("Start with Windows runs another copy: " + target + " (tick \"Start with Windows\" here to use this one)");
                else if (!quiet)
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                        k.SetValue(RunValue, "\"" + ExePath() + "\" --tray");
            }
            catch (Exception ex) { Log.Write("AutoStart check: " + ex.Message); }
        }

        internal static void SetAutoStart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (on) k.SetValue(RunValue, "\"" + ExePath() + "\" --tray");   // --tray: no window at sign-in
                    else k.DeleteValue(RunValue, false);
                }
                Log.Write("Start with Windows -> " + (on ? "on" : "off"));
            }
            catch (Exception ex) { Log.Write("AutoStart write: " + ex.Message); }
        }

        private static bool GoveeDesktopRunning() =>
            System.Diagnostics.Process.GetProcessesByName("GoveeDesktop").Length > 0;

        private static void KillGoveeDesktop()
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("GoveeDesktop"))
            {
                try { p.Kill(); Log.Write("Killed GoveeDesktop pid " + p.Id); }
                catch (Exception ex) { Log.Write("Kill GoveeDesktop: " + ex.Message); }
                finally { p.Dispose(); }
            }
        }

        // auto = launched/resumed automatically. Manual start (tray toggle) passes false and always runs.
        // quiet = log failures only, no balloon (a retry follows).
        private void Start(bool auto = false, bool quiet = false)
        {
            if (_running) return;
            if (_cfg.LightsOff)
            {
                // Turned off in the app: only a start by hand turns the lights on again.
                if (auto) { SetStatus(IdleStatus); return; }
                _cfg.LightsOff = false;
                SaveCfg();
                Log.Write("Lights on");
            }
            if (_testTimer != null) EndSegmentTest(false, restore: false);

            if (_cfg.KillGoveeDesktop) KillGoveeDesktop();

            if (auto && !_cfg.StreamEvenIfGoveeDesktop && GoveeDesktopRunning())
            {
                Log.Write("GoveeDesktop is running -> not auto-streaming (tray Settings -> 'Stream anyway', or start manually)");
                SetStatus("Idle - Govee Desktop running");
                return;
            }

            try
            {
                string ip = ResolveDeviceIp();
                if (string.IsNullOrWhiteSpace(ip))
                {
                    Notify("No Govee device found. Set DeviceIp/DeviceMac in config.ini and check LAN Control is on.", quiet ? ToolTipIcon.Info : ToolTipIcon.Error);
                    return;
                }

                _lastIp = ip;
                _layout = new Layout(_cfg, Log.Write);
                Log.Write("Layout: " + _layout.Summary);
                _client = new GoveeClient(ip, _cfg.StretchToFit);
                _client.SetTrim(_cfg);
                if (_cfg.ModeKey == "screen")
                {
                    _capture = ScreenCapture.Create(_cfg);
                    Log.Write("Capture: " + _capture.Description);
                }
                _client.Activate(_cfg.Brightness);

                _running = true;
                int run = ++_run;
                _worker = new Thread(() => Loop(run)) { IsBackground = true, Name = "govee-stream" };
                _worker.Start();
                _animTimer.Start();

                SetStatus("Streaming -> " + ip);
            }
            catch (Exception ex)
            {
                if (!quiet) Log.Write("Start failed: " + ex);   // quiet: Notify below logs the message, no stack trace per retry
                Notify("Start failed: " + ex.Message, quiet ? ToolTipIcon.Info : ToolTipIcon.Error);
                Stop();
            }
        }

        // Resolves the strip's current IP. Priority: fixed MAC (DHCP-proof) -> last-known IP -> LAN scan.
        // Whatever works is remembered (IP always; MAC learned once) so later starts survive DHCP changes.
        private string ResolveDeviceIp()
        {
            var mac = DeviceLocator.ParseMac(_cfg.DeviceMac);
            string ip = null;

            if (mac != null)
            {
                Notify("Locating Govee by MAC...", ToolTipIcon.Info);
                ip = DeviceLocator.FindByMac(mac);
                Log.Write(ip != null ? "Located " + _cfg.DeviceMac + " at " + ip
                                     : "MAC " + _cfg.DeviceMac + " not on LAN yet");
            }

            if (ip == null && !string.IsNullOrWhiteSpace(_cfg.DeviceIp))
                ip = _cfg.DeviceIp.Trim();

            if (ip == null)
            {
                Notify("Discovering Govee device...", ToolTipIcon.Info);
                var found = GoveeClient.Discover();
                if (found != null)
                {
                    ip = found.Value.ip;
                    Log.Write("Discovered " + ip + " sku=" + found.Value.sku + (AppInfo.Find(found.Value.sku)?.Tested == true
                        ? " (supported model)"
                        : " (untested model: set the strip layout, then run Test segments)"));
                }
            }

            if (ip == null) return null;

            // Remember what worked: keep the IP fresh, and learn the MAC once so future starts find it by MAC.
            bool dirty = false;
            if (_cfg.DeviceIp != ip) { _cfg.DeviceIp = ip; dirty = true; }
            if (mac == null)
            {
                var learned = DeviceLocator.MacOf(ip);
                if (learned != null) { _cfg.DeviceMac = DeviceLocator.FormatMac(learned); dirty = true; Log.Write("Learned MAC " + _cfg.DeviceMac); }
            }
            if (dirty) { try { _cfg.Save(); } catch { } }
            return ip;
        }

        private void Stop()
        {
            if (_testTimer != null) EndSegmentTest(false, restore: false);
            _running = false;
            _animTimer.Stop();
            if (_worker != null && _worker.IsAlive) _worker.Join(500);
            _worker = null;

            try { _client?.Deactivate(); } catch (Exception ex) { Log.Write("Deactivate: " + ex.Message); }
            _client?.Dispose();
            _capture?.Dispose();
            _client = null;
            _capture = null;
            _liveZones = null;
            _liveFrame = null;

            SetStatus(IdleStatus);   // resets _tray.Icon to _iconOff, so the anim frame is safe to free
            _animIcon?.Dispose();
            _animIcon = null;
        }

        // Temporal smoothing of the zone colours. keep = Smoothing (weight of the old value). With
        // adaptive on, a zone whose new colour differs by `cut` or more on any channel takes it at
        // once, a difference under cut/4 gets the full smoothing, and in between it blends.
        internal static void Smooth(double[] ema, byte[] cur, double keep, bool adaptive, double cut)
        {
            double lo = cut / 4, span = cut - lo;
            for (int o = 0; o < cur.Length; o += 3)
            {
                double k = keep;
                if (adaptive)
                {
                    double d = Math.Max(Math.Abs(cur[o] - ema[o]),
                               Math.Max(Math.Abs(cur[o + 1] - ema[o + 1]), Math.Abs(cur[o + 2] - ema[o + 2])));
                    double t = d <= lo ? 0 : (d >= cut ? 1 : (d - lo) / span);
                    k = keep * (1 - t * t * (3 - 2 * t));
                }
                ema[o] = ema[o] * k + cur[o] * (1 - k);
                ema[o + 1] = ema[o + 1] * k + cur[o + 1] * (1 - k);
                ema[o + 2] = ema[o + 2] * k + cur[o + 2] * (1 - k);
            }
        }

        private void Loop(int run)
        {
            // Stop() waits half a second for this thread. When it is still in a longer wait, a new start
            // may already be running by the time it wakes: then it must end, not stream alongside.
            bool Live() => _running && _run == run;

            // Everything here follows the config and is redone live when the settings window changes
            // it: Retune() for the cheap values, Rebuild() for the segment layout and the capture.
            Layout layout = null;
            int n = 0, pn = 0;
            byte[] cur = null, outRgb = null, packet = null;
            double[] ema = null;
            bool primed = false;
            double[][] rects = null;

            // Zone rectangles follow the picture area: the whole screen, or what is inside the black bars.
            BlackBars bars = null;
            int barsThreshold = -1;
            var wholeScreen = new[] { 0.0, 0.0, 1.0, 1.0 };
            double[] pic = wholeScreen;
            string mode = "screen";   // what drives the lights; anything but "screen" comes from `show`
            LightShow show = null;
            double lastFrameAt = 0;
            void PlaceZones()
            {
                if (_capture == null) return;   // not in screen mode
                for (int z = 0; z < n; z++)
                    layout.Rect(z, pic, _cfg.EdgeDepth, _capture.Aspect, rects[z] ?? (rects[z] = new double[4]));
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long barLogAt = -30000;
            bool barLogDue = false;

            double s = 0, cut = 0, glow = 0, sat = 1, dark = 0;
            bool adaptive = false;
            double[] m = null;   // 3x3 colour correction, applied after gamma
            int[] map = null;    // manual colour calibration (ColourMap); null = none
            ColourFix fix = null;   // fixes learned on scenes; null = none
            byte[] sent = null;  // screen mode: what goes to the strip, one triple per segment (outRgb through fix and map)
            byte[] grid = null;  // the screen as last read for the Fix colours window (ScreenCapture.Detail)
            var grids = new byte[2][];   // filled in turn: the window may still be copying the one before
            int gridW = 0, gridH = 0, gridId = 0;
            long gridDue = 0;
            byte[] gridPicture = null;
            double[] gridArea = null;
            int frameMs = 33;
            var lut = new double[257];   // saturation + perceptual gamma LUT (0-255 -> gamma-corrected), read with interpolation: dark fades do not step
            int timed = 0;        // frames timed so far, to report a capture too slow for Fps
            double workMs = 0;

            void Retune()
            {
                sat = _cfg.Saturation;
                double g = _cfg.Gamma;
                for (int i = 0; i < 256; i++)
                    lut[i] = 255.0 * Math.Pow(i / 255.0, g);
                lut[256] = lut[255];
                s = _cfg.Smoothing;
                adaptive = _cfg.AdaptiveSmoothing;
                cut = _cfg.SceneCutDelta;
                glow = _cfg.MinGlow;
                dark = _cfg.DarkCutoff;
                m = _cfg.Ccm;
                map = ColourMap.IsIdentity(_cfg.ColourCal) ? null : _cfg.ColourCal;
                fix = ColourFix.Build(_fixTrial ?? _cfg.ColourFixes, Plain, Wanted);   // after everything they use
                frameMs = Math.Max(1, 1000 / _cfg.Fps);
                if (!_cfg.BlackBars) { bars = null; pic = wholeScreen; }
                else if (bars == null || barsThreshold != _cfg.BlackBarThreshold)
                {
                    barsThreshold = _cfg.BlackBarThreshold;
                    bars = new BlackBars(barsThreshold);
                    pic = bars.Picture;
                }
                _client?.SetTrim(_cfg);
                PlaceZones();
            }
            void Rebuild(bool first)
            {
                mode = _cfg.ModeKey;
                if (_captureDirty)
                {
                    _captureDirty = false;
                    var old = _capture;
                    var fresh = mode == "screen" ? ScreenCapture.Create(_cfg) : null;   // the other modes do not read the screen
                    _capture = fresh;
                    old?.Dispose();
                    if (!_running) { _capture = null; fresh?.Dispose(); return; }   // Stop() ran meanwhile
                    if (fresh != null) Log.Write("Capture: " + fresh.Description);
                    bars = null;   // new grid: detect the bars afresh
                    grid = grids[0] = grids[1] = null;
                    gridDue = 0;
                    timed = 0;
                    workMs = 0;
                }
                if (first) layout = _layout;
                else
                {
                    layout = new Layout(_cfg, Log.Write);
                    _layout = layout;
                    Log.Write("Layout: " + layout.Summary);
                }
                n = layout.Count;
                pn = layout.PacketCount;
                cur = new byte[n * 3];
                outRgb = new byte[n * 3];
                sent = new byte[n * 3];
                packet = new byte[pn * 3];   // fewer colours than zones: neighbours are merged
                ema = new double[n * 3];
                primed = false;
                rects = new double[n][];
                show?.Dispose();
                show = mode == "screen" ? null : new LightShow(_cfg, layout, mode, Log.Write);
                if (!first || show != null) Log.Write("Mode: " + mode);
                Retune();
            }
            double Tone(double v)
            {
                if (v <= 0) return 0;
                if (v >= 255) return lut[255];
                int i = (int)v;
                return lut[i] + (lut[i + 1] - lut[i]) * (v - i);
            }
            // Screen mode's colour steps: a segment's picture colour (0-255) -> the colour for the
            // strip before the calibration (0-255).
            void Tuned(double r, double g, double b, out double x, out double y, out double z)
            {
                if (dark > 0) DarkCut(ref r, ref g, ref b, dark);   // on the picture's own brightness, before any boost
                if (sat != 1.0)
                {
                    double gray = 0.299 * r + 0.587 * g + 0.114 * b;
                    r = gray + (r - gray) * sat;
                    g = gray + (g - gray) * sat;
                    b = gray + (b - gray) * sat;
                }
                double pr = Tone(r), pg = Tone(g), pb = Tone(b);
                if (glow > 0) Glow(ref pr, ref pg, ref pb, glow);   // before the colour matrix, so the lift comes out as corrected white
                x = Limit(m[0] * pr + m[1] * pg + m[2] * pb);
                y = Limit(m[3] * pr + m[4] * pg + m[5] * pb);
                z = Limit(m[6] * pr + m[7] * pg + m[8] * pb);
            }
            // The same with its level: what the fixes start from.
            void Plain(double r, double g, double b, out double x, out double y, out double z, out double level)
            {
                Tuned(r, g, b, out x, out y, out z);
                level = Math.Max(x, Math.Max(y, z));
            }
            // The colour, before the calibration, that shows a colour a fix asks for, r, g, b as the
            // screen shows it: the gamma and the colour matrix, but no saturation boost, dark cut-off
            // or glow. Those shape the picture's colours; this one was picked as it is to look.
            void Wanted(double r, double g, double b, out double x, out double y, out double z, out double level)
            {
                double pr = Tone(r), pg = Tone(g), pb = Tone(b);
                x = Limit(m[0] * pr + m[1] * pg + m[2] * pb);
                y = Limit(m[3] * pr + m[4] * pg + m[5] * pb);
                z = Limit(m[6] * pr + m[7] * pg + m[8] * pb);
                level = Math.Max(x, Math.Max(y, z));
            }
            _layoutDirty = _captureDirty = _tuningDirty = false;
            Rebuild(true);

            timeBeginPeriod(1); // sharpen Thread.Sleep so frame pacing holds
            var sw = new System.Diagnostics.Stopwatch();
            int fails = 0;
            try
            {
                // Power-on is UDP with no ack. After unlock it can get lost for good, and the strip
                // then stays dark while frames stream into it. Ask the strip and re-send until it is on.
                try
                {
                    for (int i = 0; i < 20 && Live(); i++)
                    {
                        Thread.Sleep(1500);   // the strip reports "on" a moment after turn:1
                        if (!Live()) break;   // Stop() during the wait: no client, strip must stay off
                        var on = _client.IsOn();
                        if (on == true) break;
                        if (on == null)
                        {
                            Notify("Strip answers are blocked. Tray -> Settings -> Allow in Windows Firewall.", ToolTipIcon.Warning);
                            break;
                        }
                        Log.Write("Strip not on -> power on again");
                        _client.Activate(_cfg.Brightness);
                    }
                    // A stream-on sent while the strip still boots is dropped: the strip reports
                    // onOff:1 but stays dark. Arm stream mode again, now that the strip is up.
                    if (Live()) _client.Activate(_cfg.Brightness);
                }
                catch (Exception ex) { Log.Write("Power check: " + ex.Message); }
                while (Live())
                {
                    sw.Restart();
                    try
                    {
                        // Flags are cleared before the work, so a change made meanwhile is not lost.
                        if (_layoutDirty || _captureDirty) { _layoutDirty = false; _tuningDirty = false; Rebuild(false); }
                        else if (_tuningDirty) { _tuningDirty = false; Retune(); }

                        double frameAt = clock.Elapsed.TotalSeconds;
                        byte[] send = outRgb;   // what goes out: screen mode sends `sent`, already calibrated
                        int calib = _calibRgb;
                        bool raw = calib >= 0;
                        if (calib >= 0)
                        {
                            // Colour calibration window: every segment shows the colour being set, as it is.
                            for (int o = 0; o < outRgb.Length; o += 3)
                            {
                                outRgb[o] = (byte)(calib >> 16);
                                outRgb[o + 1] = (byte)(calib >> 8);
                                outRgb[o + 2] = (byte)calib;
                            }
                            primed = false;   // back in screen mode, start from the picture, not from before
                        }
                        else if (show != null)
                        {
                            show.Frame(outRgb, frameAt - lastFrameAt);   // music, colour, rainbow
                            if (_fixWanted) _liveFrame = null;
                        }
                        else
                        {
                            byte[] held = _fixHeld;
                            if (held != null && held.Length == ema.Length)
                            {
                                // Fix colours window: the picture is held still.
                                for (int i = 0; i < held.Length; i++) ema[i] = held[i];
                                primed = true;
                            }
                            else
                            {
                                held = null;
                                _capture.Capture();
                                if (bars != null && bars.Update(_capture.Bits, _capture.GridWidth, _capture.GridHeight, clock.ElapsedMilliseconds))
                                {
                                    PlaceZones();
                                    barLogDue = true;
                                }
                                if (barLogDue && clock.ElapsedMilliseconds - barLogAt >= 30000)   // at most two lines a minute
                                {
                                    barLogDue = false;
                                    barLogAt = clock.ElapsedMilliseconds;
                                    Log.Write("Black bars: top/bottom " + Math.Round(pic[1] * 100) + "%, left/right " + Math.Round(pic[0] * 100) + "% of the screen");
                                }
                                for (int z = 0; z < n; z++)
                                {
                                    var q = rects[z];
                                    _capture.AverageRegion(q[0], q[1], q[2], q[3], cur, z * 3);
                                }

                                if (primed) Smooth(ema, cur, s, adaptive, cut);
                                else for (int i = 0; i < cur.Length; i++) ema[i] = cur[i];
                                primed = true;
                            }

                            for (int z = 0; z < n; z++)
                            {
                                int o = z * 3;
                                Tuned(ema[o], ema[o + 1], ema[o + 2], out double tr, out double tg, out double tb);
                                outRgb[o] = Clamp(tr);
                                outRgb[o + 1] = Clamp(tg);
                                outRgb[o + 2] = Clamp(tb);
                                // Fixes change the colour, the calibration then turns it into what the strip needs.
                                if (fix != null) fix.Apply(ema[o], ema[o + 1], ema[o + 2], Math.Max(tr, Math.Max(tg, tb)), ref tr, ref tg, ref tb);
                                if (map != null) ColourMap.Apply(map, tr, tg, tb, out tr, out tg, out tb);
                                sent[o] = Clamp(tr);
                                sent[o + 1] = Clamp(tg);
                                sent[o + 2] = Clamp(tb);
                            }
                            send = sent;
                            raw = true;   // calibrated here, on the unrounded colour: the client adds the gains only

                            if (_fixWanted)
                            {
                                long now = clock.ElapsedMilliseconds;
                                if (held == null && now >= gridDue)
                                {
                                    // The picture for the window: up to ten times a second, less often
                                    // when reading it is slow, so the strip keeps its frame rate.
                                    double before = clock.Elapsed.TotalMilliseconds;
                                    int slot = gridId & 1;
                                    if (_capture.Detail(ref grids[slot], out int dw, out int dh))
                                    {
                                        grid = grids[slot];
                                        gridW = dw;
                                        gridH = dh;
                                        gridId++;
                                        gridPicture = (byte[])cur.Clone();
                                        gridArea = (double[])pic.Clone();
                                    }
                                    gridDue = now + Math.Max(100, (long)(4 * (clock.Elapsed.TotalMilliseconds - before)));
                                }
                                var picture = new byte[ema.Length];
                                for (int i = 0; i < picture.Length; i++) picture[i] = Clamp(ema[i]);
                                _liveFrame = new LiveFrame
                                {
                                    Picture = picture, Sent = (byte[])sent.Clone(),
                                    Grid = grid, GridWidth = gridW, GridHeight = gridH, GridId = gridId, GridPicture = gridPicture, Area = gridArea,
                                };
                            }
                            else if (grid != null)
                            {
                                // The window closed: its picture, 8 MB a buffer at 1920x1080, is not kept.
                                grid = grids[0] = grids[1] = null;
                                gridPicture = null;
                                gridDue = 0;
                                _capture.DropDetail();
                            }
                        }
                        lastFrameAt = frameAt;

                        long ar = 0, ag = 0, ab = 0;
                        for (int z = 0; z < n; z++) { ar += outRgb[z * 3]; ag += outRgb[z * 3 + 1]; ab += outRgb[z * 3 + 2]; }
                        _liveRgb = (int)((ar / n) << 16 | (ag / n) << 8 | (ab / n));   // for the tray anim
                        if (_previewWanted) _liveZones = (byte[])outRgb.Clone();

                        layout.ToPacket(send, packet);
                        _client.SendColors(packet, pn, raw);
                        fails = 0;
                    }
                    catch (Exception ex)
                    {
                        if (++fails == 1 || fails % 200 == 0) Log.Write("Frame error: " + ex.Message);
                    }

                    // Frames 31-150: how long does one frame take? Said once, with the way out.
                    if (timed <= 150 && ++timed > 30)
                    {
                        workMs += sw.Elapsed.TotalMilliseconds;
                        if (timed == 150 && workMs / 120 > frameMs)
                            Log.Write("A frame takes " + Math.Round(workMs / 120) + " ms: Fps=" + _cfg.Fps + " is out of reach, the strip gets about " +
                                      Math.Round(1000 / (workMs / 120)) + " fps." +
                                      (_capture is GdiCapture ? " GDI capture is slow at this resolution: set CaptureMode=dxgi." : ""));
                    }

                    int wait = frameMs - (int)sw.ElapsedMilliseconds;
                    if (wait > 0) Thread.Sleep(wait);
                }
            }
            finally
            {
                timeEndPeriod(1);
                show?.Dispose();
            }
        }

        // Dark cut-off: a zone whose brightest channel is below `cut` (a share of full) goes to black;
        // above it the brightness is stretched so that full stays full. The colour keeps its hue.
        internal static void DarkCut(ref double r, ref double g, ref double b, double cut)
        {
            double top = Math.Max(r, Math.Max(g, b)) / 255.0;
            if (top <= 0) return;
            double k = top <= cut ? 0 : (top - cut) / (1 - cut) / top;
            r *= k; g *= k; b *= k;
        }

        // Minimum glow: a zone whose brightest channel is below the floor gets white added until it
        // reaches the floor. A zone at or above the floor is left alone, so bright colours stay pure.
        internal static void Glow(ref double r, ref double g, ref double b, double floor)
        {
            double lift = floor - Math.Max(r, Math.Max(g, b));
            if (lift <= 0) return;
            r += lift; g += lift; b += lift;
        }

        private static byte Clamp(double v) => v <= 0 ? (byte)0 : (v >= 254.5 ? (byte)255 : (byte)(v + 0.5));
        private static double Limit(double v) => v <= 0 ? 0 : (v >= 255 ? 255 : v);

        // Tray -> Test segments: lights one segment at a time in white, 1 second each, in strip order.
        // The tray tooltip names the segment and where the layout puts it; a white marker on the
        // captured screen shows the same spot. Click the item again to stop.
        internal void ToggleSegmentTest()
        {
            if (_testTimer != null) { EndSegmentTest(false); return; }
            CloseColourTools();
            CancelRetry();
            bool was = _running;
            if (was) Stop();

            string ip = null;
            bool wasOff = false;
            try
            {
                ip = was ? _lastIp : ResolveDeviceIp();
                if (string.IsNullOrWhiteSpace(ip))
                    Notify("No Govee device found. Set DeviceIp/DeviceMac in config.ini and check LAN Control is on.", ToolTipIcon.Error);
                else if (!was)
                    using (var c = new GoveeClient(ip, _cfg.StretchToFit))
                        wasOff = c.IsOn(500) == false;   // no answer counts as on: the strip then stays on after
            }
            catch (Exception ex) { Notify("Segment test failed: " + ex.Message, ToolTipIcon.Error); ip = null; }

            if (string.IsNullOrWhiteSpace(ip)) { if (was) Start(); return; }
            _lastIp = ip;
            RunSegmentTest(ip, was, wasOff);
        }

        private void RunSegmentTest(string ip, bool resume, bool powerOff)
        {
            _testResume = resume;
            _testPowerOff = powerOff;
            try
            {
                _testLayout = new Layout(_cfg, Log.Write);
                _testClient = new GoveeClient(ip, _cfg.StretchToFit);
                _testClient.SetTrim(_cfg);   // white shows with the calibration and the channel gains, so they can be judged by eye
                _testClient.Activate(_cfg.Brightness);
            }
            catch (Exception ex)
            {
                Notify("Segment test failed: " + ex.Message, ToolTipIcon.Error);
                _testClient?.Dispose();
                _testClient = null;
                if (resume) Start();
                return;
            }
            Log.Write("Segment test -> " + ip + ": " + _testLayout.Summary);
            _testWarm = resume ? 5 : 20;   // a strip that was off takes about 2 s before it shows frames
            _testTick = 0;
            _testItem.Text = "Stop segment test";
            _testTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _testTimer.Tick += (s, e) => SegmentTestTick();
            _testTimer.Start();
            SetStatus("Segment test: waking the strip");
        }

        // 10 ticks per step. The packet is re-sent every tick, like a normal stream.
        private void SegmentTestTick()
        {
            try
            {
                int t = _testTick++ - _testWarm;
                int pn = _testLayout.PacketCount;
                var rgb = new byte[pn * 3];
                if (t < 0)
                {
                    // A stream-on sent while the strip still boots is dropped: arm stream mode again.
                    if (t == -5 && _testWarm > 5) _testClient.Activate(_cfg.Brightness);
                    _testClient.SendColors(rgb, pn);
                    return;
                }
                int step = t / 10;
                if (step >= pn) { EndSegmentTest(true); return; }
                rgb[step * 3] = rgb[step * 3 + 1] = rgb[step * 3 + 2] = 255;
                _testClient.SendColors(rgb, pn);
                if (t % 10 != 0) return;

                _testLayout.PacketRange(step, out int first, out int last);
                string text = first == last
                    ? "Segment " + (step + 1) + "/" + pn + ": " + _testLayout.Describe(first)
                    : "Colour " + (step + 1) + "/" + pn + " = segments " + (first + 1) + "-" + (last + 1);
                SetStatus(text);
                Log.Write(text);
                if (_testMarker == null) _testMarker = new SegmentMarker();
                _testMarker.ShowAt(ZoneOnScreen(_testLayout, first), (step + 1).ToString());
            }
            catch (Exception ex)
            {
                Notify("Segment test failed: " + ex.Message, ToolTipIcon.Error);
                EndSegmentTest(false);
            }
        }

        // Pixel rectangle on the captured monitor that segment k samples (no black-bar correction).
        private Rectangle ZoneOnScreen(Layout layout, int k)
        {
            var screens = Screen.AllScreens;
            var b = screens[_cfg.MonitorIndex < screens.Length ? _cfg.MonitorIndex : 0].Bounds;
            var r = new double[4];
            layout.Rect(k, new[] { 0.0, 0.0, 1.0, 1.0 }, _cfg.EdgeDepth, (double)b.Width / b.Height, r);
            return Rectangle.FromLTRB(b.X + (int)(r[0] * b.Width), b.Y + (int)(r[1] * b.Height),
                                      b.X + (int)(r[2] * b.Width), b.Y + (int)(r[3] * b.Height));
        }

        // completed = the test ran through all segments (not stopped early). restore = put streaming
        // and strip power back as they were before the test.
        private void EndSegmentTest(bool completed, bool restore = true)
        {
            if (_testTimer == null) return;
            _testTimer.Dispose();
            _testTimer = null;
            _testMarker?.Dispose();
            _testMarker = null;
            int sent = _testLayout.PacketCount;
            string ip = _testClient.Ip;
            try { _testClient.Deactivate(); } catch (Exception ex) { Log.Write("Segment test deactivate: " + ex.Message); }
            _testClient.Dispose();
            _testClient = null;
            _testItem.Text = "Test segments";
            SetStatus(IdleStatus);
            Log.Write("Segment test " + (completed ? "finished" : "stopped"));

            // The stream protocol has no acknowledgement: only the person watching knows whether
            // the strip took the packets. A strip that ignores long packets gets 10 colours instead.
            if (completed && sent > 10)
            {
                DialogResult answer;
                using (var owner = new Form { TopMost = true })   // keeps the question above other windows
                    answer = MessageBox.Show(owner,
                        "Did the strip light one segment at a time, " + sent + " steps in all?\n\n" +
                        "Yes: keep " + sent + "-colour packets.\n" +
                        "No (it stayed dark, or did not step): switch to 10-colour packets and run the test again.",
                        AppInfo.Name + " - segment test", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer == DialogResult.No)
                {
                    _cfg.PacketSegments = 10;
                    SaveCfg();
                    Log.Write("Strip ignored " + sent + "-colour packets -> falling back to 10 colours (PacketSegments=10 saved)");
                    RunSegmentTest(ip, _testResume, _testPowerOff);
                    return;
                }
                Log.Write("Strip takes " + sent + "-colour packets");
            }

            if (!restore) return;
            if (_testResume) Start();
            else if (_testPowerOff) PowerOff();
        }

        internal void Calibrate()
        {
            if (string.IsNullOrWhiteSpace(_cfg.DeviceIp))
            {
                Notify("Set DeviceIp in config.ini before calibrating.", ToolTipIcon.Error);
                return;
            }
            CloseColourTools();
            bool was = _running;
            Stop();
            try
            {
                _cfg.Ccm = Program.RunWebCalibration(_cfg, new Layout(_cfg, Log.Write).PacketCount, m => { Log.Write(m); SetStatus(m); });
                _cfg.Save();
                Notify("Calibration done - colour matrix saved.", ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                Log.Write("Calibrate: " + ex);
                Notify("Calibration failed: " + ex.Message, ToolTipIcon.Error);
            }
            if (was) Start();
            else if (_cfg.LightsOff)   // the calibration lit the strip: the lights were turned off, so off again
            {
                if (string.IsNullOrEmpty(_lastIp)) _lastIp = _cfg.DeviceIp.Trim();
                PowerOff();
            }
        }

        internal void ReloadConfig()
        {
            CloseColourTools();   // it edits the config that is about to be replaced
            bool was = _running;
            if (was) Stop();
            _saveTimer.Stop();   // a pending save would write the old values over the edited file
            _cfg = Config.Load();
            if (was) Start();
            else SetStatus(IdleStatus);
            Notify("Config reloaded", ToolTipIcon.Info);
            if (_settings != null && !_settings.IsDisposed)   // the window shows the old values: reopen it
            {
                _settings.Close();
                ShowSettings();
            }
        }

        internal void OpenConfig()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Config.FilePath) { UseShellExecute = true }); }
            catch (Exception ex) { Notify("Cannot open config: " + ex.Message, ToolTipIcon.Error); }
        }

        internal void OpenLog()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); }
            catch (Exception ex) { Notify("Cannot open the log: " + ex.Message, ToolTipIcon.Error); }
        }

        // Window menu: stop Govee's own app, then take the strip.
        internal void KillGoveeDesktopNow()
        {
            KillGoveeDesktop();
            if (!_running) Start();
        }

        internal void Rediscover()
        {
            Stop();
            _cfg.DeviceIp = "";
            _cfg.Save();
            Start(auto: _cfg.LightsOff);   // lights turned off: they stay off, the strip is looked up at the next start
        }

        private void SetStatus(string text)
        {
            void Apply()
            {
                _statusItem.Text = text;
                _toggleItem.Text = _running ? "Stop" : "Start";
                _powerItem.Text = _cfg.LightsOff ? "Turn lights on" : "Turn lights off";
                if (!_running) _tray.Icon = _iconOff;   // while running, _animTimer drives the icon
                _tray.Text = (AppInfo.Name + " - " + text).Substring(0, Math.Min(63, (AppInfo.Name + " - " + text).Length));
            }
            if (_tray.ContextMenuStrip.InvokeRequired) _tray.ContextMenuStrip.BeginInvoke((Action)Apply);
            else Apply();
        }

        // The strip answers status and scan on UDP 4002 as new packets, so Windows Firewall drops
        // them unless the exe has an inbound rule. A cancelled first-run firewall prompt leaves Block
        // rules, which win over Allow, so delete every rule for this exe first. The Allow covers all
        // inbound: the phone calibration page needs its HTTPS port too. One UAC prompt.
        internal void AllowFirewall()
        {
            const string netsh = "netsh advfirewall firewall ";
            var prog = " program=\"" + Application.ExecutablePath + "\"";
            var args = "/c " + netsh + "delete rule name=all" + prog + " & " + netsh +
                "add rule name=ScreenAura dir=in action=allow profile=any" + prog;
            try
            {
                var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", args)
                    { Verb = "runas", UseShellExecute = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden });
                p.WaitForExit();
                Notify(p.ExitCode == 0 ? "Firewall rule added." : "Firewall rule failed, exit " + p.ExitCode,
                       p.ExitCode == 0 ? ToolTipIcon.Warning : ToolTipIcon.Error);
            }
            catch (System.ComponentModel.Win32Exception) { Log.Write("Firewall: admin prompt cancelled"); }
        }

        private void Notify(string msg, ToolTipIcon icon)
        {
            Log.Write(msg);
            if (icon == ToolTipIcon.Info || icon == ToolTipIcon.None) return;   // only surface warnings/errors as balloons
            _tray.BalloonTipTitle = AppInfo.Name;
            _tray.BalloonTipText = msg;
            _tray.BalloonTipIcon = icon;
            _tray.ShowBalloonTip(2500);
        }

        internal void ExitApp()
        {
            CloseColourTools();   // each puts the strip back as it was before it opened
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _display.Dispose();
            _exiting = true;
            _showWait.Unregister(null);
            _showEvent.Dispose();
            CancelRetry();
            if (_saveTimer.Enabled) { _saveTimer.Stop(); SaveCfg(); }
            _saveTimer.Dispose();
            _settings?.Dispose();
            Stop();
            _animTimer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _animIcon?.Dispose();
            _iconOff?.Dispose();
            if (!ReferenceEquals(_iconApp, _iconOff)) _iconApp?.Dispose();
            ExitThread();
        }

        // Small white block with a number, shown over the captured screen during the segment test:
        // it marks the zone the layout assigns to the segment that is lit. Never takes focus.
        private sealed class SegmentMarker : Form
        {
            private string _text = "";

            public SegmentMarker()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                ShowInTaskbar = false;
                TopMost = true;
                BackColor = Color.White;
                DoubleBuffered = true;
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008;   // NOACTIVATE | TOOLWINDOW | TOPMOST
                    return cp;
                }
            }

            public void ShowAt(Rectangle bounds, string text)
            {
                _text = text;
                Bounds = bounds;
                if (!Visible) Show();
                Bounds = bounds;   // Show() can rescale a window that lands on a monitor with another DPI
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                float size = Math.Max(12f, Math.Min(ClientSize.Width, ClientSize.Height) * 0.6f);
                using (var font = new Font(FontFamily.GenericSansSerif, size, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    e.Graphics.DrawString(_text, font, Brushes.Black, ClientRectangle, format);
            }
        }
    }
}
