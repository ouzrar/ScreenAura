using System;

namespace ScreenAura
{
    // The light modes that do not read the screen: music (PC sound or microphone), one colour, and
    // a rainbow. Each frame it fills one colour per segment; the values go to the strip as they are
    // (only the per-channel gains and the strip's own brightness apply after it).
    internal sealed class LightShow : IDisposable
    {
        private const int Fft = 2048;          // samples per analysis, about 43 ms at 48 kHz
        private const int Bands = 10;          // frequency bands, 40 Hz to 10 kHz, evenly spaced by pitch

        private readonly Config _cfg;
        private readonly string _mode;
        private readonly Action<string> _log;
        private readonly int _n;
        // Level below which sound counts as silence (1 = full scale). PC sound is digitally silent
        // when nothing plays and gets quieter with the Windows volume, so its floor is very low
        // (-84 dB); a microphone always hears some room noise (-50 dB).
        private readonly double _floor;
        private readonly double[] _up;         // per segment: 0 at the bottom centre of the screen, 1 at the top centre
        private readonly double[] _around;     // per segment: 0..1 clockwise around the screen from the top-left corner
        private double _time;

        // sound
        private AudioCapture _audio;
        private double _retryAt, _noSound;
        private bool _saidFailure;
        private readonly float[] _ring = new float[8192];
        private int _head;
        private readonly double[] _re = new double[Fft], _im = new double[Fft], _window = new double[Fft];
        private readonly double[] _band = new double[Bands], _peak = new double[Bands], _level = new double[Bands];
        private double _bassPeak, _bassAverage, _sinceBeat = 1, _hue, _pulse;
        private readonly double[] _pastPulse = new double[64], _pastHue = new double[64];
        private int _pastAt;

        public LightShow(Config cfg, Layout layout, string mode, Action<string> log)
        {
            _cfg = cfg;
            _mode = mode;
            _log = log;
            _n = layout.Count;
            _floor = mode == "mic" ? 0.003 : 0.00006;
            _up = new double[_n];
            _around = new double[_n];
            const double W = 16, H = 9;
            var whole = new[] { 0.0, 0.0, 1.0, 1.0 };
            var r = new double[4];
            for (int k = 0; k < _n; k++)
            {
                layout.Rect(k, whole, 0.1, W / H, r);
                double x = (r[0] + r[2]) / 2, y = (r[1] + r[3]) / 2, off = Math.Abs(x - 0.5);
                switch (layout.Side(k))
                {
                    case Layout.Top: _up[k] = (W / 2 + H + (0.5 - off) * W) / (W + H); _around[k] = x * W; break;
                    case Layout.Right: _up[k] = (W / 2 + (1 - y) * H) / (W + H); _around[k] = W + y * H; break;
                    case Layout.Bottom: _up[k] = off * W / (W + H); _around[k] = W + H + (1 - x) * W; break;
                    default: _up[k] = (W / 2 + (1 - y) * H) / (W + H); _around[k] = 2 * W + H + (1 - y) * H; break;
                }
                _around[k] /= 2 * (W + H);
            }
            // Stretch "up" so the lowest segments sit exactly at 0 and the highest at 1: the first and
            // last frequency bands then reach a segment at full strength.
            double low = 1, high = 0;
            for (int k = 0; k < _n; k++) { low = Math.Min(low, _up[k]); high = Math.Max(high, _up[k]); }
            for (int k = 0; k < _n; k++) _up[k] = high > low ? (_up[k] - low) / (high - low) : 0;
            for (int i = 0; i < Fft; i++) _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Fft - 1));   // Hann
        }

        // Fills rgb (3 bytes per segment) with this frame's colours. seconds = time since the last frame.
        public void Frame(byte[] rgb, double seconds)
        {
            if (seconds < 0) seconds = 0;
            if (seconds > 0.25) seconds = 0.25;
            _time += seconds;
            switch (_mode)
            {
                case "colour":
                    for (int k = 0; k < _n; k++) { rgb[3 * k] = (byte)_cfg.ColourR; rgb[3 * k + 1] = (byte)_cfg.ColourG; rgb[3 * k + 2] = (byte)_cfg.ColourB; }
                    break;
                case "rainbow":
                    for (int k = 0; k < _n; k++) Hsv(_around[k] * 360 + _time * 40 * _cfg.EffectSpeed, 1, rgb, 3 * k);
                    break;
                default:
                    Music(rgb, seconds);
                    break;
            }
        }

        private void Music(byte[] rgb, double seconds)
        {
            Listen(seconds);
            Analyse(_audio != null ? _audio.SampleRate : 48000);
            Follow(seconds);
            Render(rgb, seconds);
        }

        private void Render(byte[] rgb, double seconds)
        {
            string style = (_cfg.MusicStyle ?? "").Trim().ToLowerInvariant();
            double frames = seconds > 0.001 ? 1 / seconds : 30;
            for (int k = 0; k < _n; k++)
            {
                if (style == "pulse") Hsv(_hue, _pulse, rgb, 3 * k);
                else if (style == "ripple")
                {
                    // Each beat starts at the bottom centre and travels up both sides to the top in 0.6 s.
                    int back = Math.Min(63, (int)(_up[k] * 0.6 * frames));
                    int at = (_pastAt - 1 - back) & 63;
                    Hsv(_pastHue[at], _pastPulse[at] * (1 - 0.25 * _up[k]), rgb, 3 * k);
                }
                else
                {
                    // Spectrum: bass at the bottom centre, treble at the top centre, mirrored left and right.
                    double p = _up[k] * (Bands - 1);
                    int i = Math.Min(Bands - 2, (int)p);
                    double v = _level[i] + (_level[i + 1] - _level[i]) * (p - i);
                    Hsv(_up[k] * 280, v, rgb, 3 * k);
                }
            }
        }

        // Pulls in the sound that arrived since the last frame. Opens the device on first use and
        // again after a failure, a lost device, or a long silence (the default device may have changed).
        private void Listen(double seconds)
        {
            if (_audio == null && _time >= _retryAt)
            {
                try
                {
                    _audio = new AudioCapture(_mode == "mic");
                    if (!_saidFailure) _log("Sound: " + _audio.Description);
                    _saidFailure = false;
                    _noSound = 0;
                }
                catch (Exception ex)
                {
                    if (!_saidFailure) _log("Sound: " + ex.Message + " - trying again every few seconds");
                    _saidFailure = true;
                    _retryAt = _time + 3;
                }
            }
            int got = _audio == null ? 0 : _audio.Read(_ring, ref _head);
            if (got > 0) { _noSound = 0; return; }

            // Nothing arrived (nothing is playing, or no device): the time passes as silence.
            int rate = _audio != null ? _audio.SampleRate : 48000;
            int gap = Math.Min(_ring.Length, (int)(seconds * rate));
            for (int i = 0; i < gap; i++) { _ring[_head] = 0; if (++_head == _ring.Length) _head = 0; }
            _noSound += seconds;
            if (_audio != null && (got < 0 || _noSound > 10))
            {
                _audio.Dispose();
                _audio = null;
                _noSound = 0;
                _retryAt = _time + (got < 0 ? 1 : 0);
                _saidFailure = true;   // a quiet reopen: do not log it each time
            }
        }

        // The newest Fft samples -> the level of each frequency band (1 = a full-scale tone).
        private void Analyse(int rate)
        {
            int start = _head - Fft;
            if (start < 0) start += _ring.Length;
            for (int i = 0; i < Fft; i++)
            {
                _re[i] = _ring[(start + i) % _ring.Length] * _window[i];
                _im[i] = 0;
            }
            Transform(_re, _im);
            double edge = 40;
            double step = Math.Pow(10000.0 / 40, 1.0 / Bands);
            for (int b = 0; b < Bands; b++)
            {
                int lo = (int)Math.Round(edge * Fft / rate);
                edge *= step;
                int hi = (int)Math.Round(edge * Fft / rate);
                if (lo < 1) lo = 1;
                if (hi <= lo) hi = lo + 1;
                if (hi > Fft / 2) hi = Fft / 2;
                double power = 0;
                for (int i = lo; i < hi; i++) power += _re[i] * _re[i] + _im[i] * _im[i];
                _band[b] = hi > lo ? Math.Sqrt(power / (hi - lo)) * 4 / Fft : 0;   // 4/N: undoes the window and the transform's scale
            }
        }

        // Band levels -> what the lights follow: each band against its own recent peak, a bass
        // pulse, and a hue that turns slowly and jumps on every beat.
        private void Follow(double seconds)
        {
            double sens = _cfg.MusicSensitivity;
            double fall = Math.Pow(0.80, seconds * 30);       // lights fall back this fast after a peak
            double forget = Math.Pow(0.9985, seconds * 30);   // the remembered peak fades over about 20 s
            double loudest = 0;
            for (int b = 0; b < Bands; b++)
            {
                _peak[b] = Math.Max(_band[b], _peak[b] * forget);
                if (_peak[b] > loudest) loudest = _peak[b];
            }
            for (int b = 0; b < Bands; b++)
            {
                double against = Math.Max(Math.Max(_peak[b], 0.25 * loudest), _floor);
                double v = Math.Min(1, _band[b] / against * sens);
                v = Math.Pow(Math.Max(0, (v - 0.05) / 0.95), 1.8);   // the bottom 5% is spill from neighbouring bands: keep it dark
                _level[b] = Math.Max(v, _level[b] * fall);
            }

            double bass = (_band[0] + _band[1] + _band[2]) / 3;
            _bassPeak = Math.Max(bass, _bassPeak * forget);
            double hit = Math.Pow(Math.Min(1, bass / Math.Max(_bassPeak, _floor) * sens), 1.5);
            _pulse = Math.Max(hit, _pulse * fall);

            _sinceBeat += seconds;
            if (bass > 1.35 * _bassAverage && bass > 2 * _floor && _sinceBeat > 0.18)
            {
                _hue += 47;
                _sinceBeat = 0;
            }
            _bassAverage += (bass - _bassAverage) * Math.Min(1, seconds * 2);
            _hue = (_hue + 12 * seconds) % 360;

            _pastPulse[_pastAt] = _pulse;
            _pastHue[_pastAt] = _hue;
            _pastAt = (_pastAt + 1) & 63;
        }

        // In-place radix-2 FFT.
        internal static void Transform(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double angle = -2 * Math.PI / len, wr = Math.Cos(angle), wi = Math.Sin(angle);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        double next = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = next;
                    }
                }
            }
        }

        // A full-saturation colour: hue in degrees, value 0-1, written as R, G, B at rgb[at].
        internal static void Hsv(double hue, double value, byte[] rgb, int at)
        {
            hue %= 360;
            if (hue < 0) hue += 360;
            if (value < 0) value = 0;
            if (value > 1) value = 1;
            double h = hue / 60, x = 1 - Math.Abs(h % 2 - 1), r = 0, g = 0, b = 0;
            if (h < 1) { r = 1; g = x; }
            else if (h < 2) { r = x; g = 1; }
            else if (h < 3) { g = 1; b = x; }
            else if (h < 4) { g = x; b = 1; }
            else if (h < 5) { r = x; b = 1; }
            else { r = 1; b = x; }
            rgb[at] = (byte)(r * value * 255 + 0.5);
            rgb[at + 1] = (byte)(g * value * 255 + 0.5);
            rgb[at + 2] = (byte)(b * value * 255 + 0.5);
        }

        // For tests: the band levels of the last frame, and feeding sound without a device.
        internal double[] Levels => _level;
        internal double Pulse => _pulse;
        internal void Feed(float[] samples)
        {
            foreach (var s in samples) { _ring[_head] = s; if (++_head == _ring.Length) _head = 0; }
        }
        internal void Step(byte[] rgb, double seconds, int rate)
        {
            _time += seconds;
            Analyse(rate);
            Follow(seconds);
            Render(rgb, seconds);
        }

        public void Dispose()
        {
            _audio?.Dispose();
            _audio = null;
        }
    }
}
