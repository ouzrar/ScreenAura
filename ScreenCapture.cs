using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenAura
{
    // One monitor scaled down to a small grid of sRGB cells, plus averaging over normalised
    // rectangles of that grid so callers can sample any screen region (the edge zones).
    // The grid is about 128 cells wide: enough for 20+ zones a few cells deep each, and one cell
    // is under 1.5% of the screen, which is the step black-bar detection works in.
    internal abstract class ScreenCapture : IDisposable
    {
        protected int _w;
        protected int _h;
        protected byte[] _bits;     // BGRA, _w * _h * 4, top row first

        public int GridWidth => _w;
        public int GridHeight => _h;
        public byte[] Bits => _bits;

        // Width / height of the captured monitor in pixels.
        public double Aspect { get; protected set; } = 16.0 / 9;

        // One line for the log: what is capturing, at what size.
        public string Description { get; protected set; } = "";

        // Grabs the current monitor contents into the grid buffer.
        public abstract void Capture();

        // The grid is far too coarse to look at. Detail() gives the same monitor as a picture sharp
        // enough to recognise a scene and to pick colours from (the Fix colours window): at least
        // DetailWidth x DetailHeight where the monitor has that many pixels. It fills `bits` (BGRA,
        // top row first; made anew when its size does not fit) and returns true, or returns false
        // when there is no picture to give right now. Same thread as Capture().
        public const int DetailWidth = 1280, DetailHeight = 720;
        public abstract bool Detail(ref byte[] bits, out int width, out int height);

        // Frees what Detail() set up, once nobody looks at the picture any more.
        public abstract void DropDetail();

        public abstract void Dispose();

        // CaptureMode=dxgi gets Desktop Duplication; if that cannot start (old Windows, remote
        // session, rotated display) the stream still runs, on GDI.
        public static ScreenCapture Create(Config cfg)
        {
            string mode = (cfg.CaptureMode ?? "").Trim();
            if (mode.Equals("dxgi", StringComparison.OrdinalIgnoreCase))
            {
                try { return new DxgiCapture(cfg.MonitorIndex, cfg.HdrPaperWhiteNits); }
                catch (Exception ex) { Log.Write("DXGI capture could not start (" + ex.Message + ") -> using GDI capture"); }
            }
            else if (!mode.Equals("gdi", StringComparison.OrdinalIgnoreCase))
                Log.Write("CaptureMode '" + cfg.CaptureMode + "' is not gdi or dxgi -> using GDI capture");
            return new GdiCapture(cfg.MonitorIndex);
        }

        // Averages the grid cells inside the normalised rectangle [x0,y0)-(x1,y1) (0..1)
        // and writes R,G,B into rgb[off..off+2].
        public void AverageRegion(double x0, double y0, double x1, double y1, byte[] rgb, int off)
        {
            int gx0 = Clamp((int)(x0 * _w), 0, _w - 1);
            int gy0 = Clamp((int)(y0 * _h), 0, _h - 1);
            int gx1 = Clamp((int)Math.Ceiling(x1 * _w), gx0 + 1, _w);
            int gy1 = Clamp((int)Math.Ceiling(y1 * _h), gy0 + 1, _h);

            long r = 0, g = 0, b = 0;
            int count = 0;
            for (int gy = gy0; gy < gy1; gy++)
            {
                for (int gx = gx0; gx < gx1; gx++)
                {
                    int i = (gy * _w + gx) * 4;
                    b += _bits[i];
                    g += _bits[i + 1];
                    r += _bits[i + 2];
                    count++;
                }
            }
            rgb[off] = (byte)(r / count);
            rgb[off + 1] = (byte)(g / count);
            rgb[off + 2] = (byte)(b / count);
        }

        protected static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        protected static Screen MonitorAt(int index)
        {
            var screens = Screen.AllScreens;
            if (index < 0 || index >= screens.Length) index = 0;
            return screens[index];
        }
    }

    // GDI capture: StretchBlt reads the framebuffer once and box-averages it on the way down.
    // Works everywhere, but misses exclusive-fullscreen games and clips HDR output.
    internal sealed class GdiCapture : ScreenCapture
    {
        private const int SRCCOPY = 0x00CC0020;
        private const int HALFTONE = 4;
        private const int LongSide = 128;   // grid cells along the monitor's longer side

        private readonly IntPtr _memDc;
        private readonly IntPtr _bmp;
        private readonly IntPtr _oldBmp;
        private Rectangle _bounds;
        private IntPtr _detailDc, _detailBmp, _detailOld;   // the sharp picture; made when first asked for
        private int _detailW, _detailH;

        public GdiCapture(int monitorIndex)
        {
            _bounds = MonitorAt(monitorIndex).Bounds;
            double scale = (double)LongSide / Math.Max(_bounds.Width, _bounds.Height);
            _w = Clamp((int)Math.Round(_bounds.Width * scale), 16, LongSide);
            _h = Clamp((int)Math.Round(_bounds.Height * scale), 16, LongSide);
            _bits = new byte[_w * _h * 4];
            Aspect = (double)_bounds.Width / _bounds.Height;
            Description = "GDI " + _bounds.Width + "x" + _bounds.Height + ", grid " + _w + "x" + _h;

            IntPtr screen = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(screen);
            _bmp = CreateCompatibleBitmap(screen, _w, _h); // colour-compatible with the screen, not the memDC
            _oldBmp = SelectObject(_memDc, _bmp);
            SetStretchBltMode(_memDc, HALFTONE);
            SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
            ReleaseDC(IntPtr.Zero, screen);
        }

        public override void Capture()
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            StretchBlt(_memDc, 0, 0, _w, _h,
                       screen, _bounds.X, _bounds.Y, _bounds.Width, _bounds.Height,
                       SRCCOPY);
            ReleaseDC(IntPtr.Zero, screen);

            var bmi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = _w,
                biHeight = -_h,   // negative => top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            GetDIBits(_memDc, _bmp, 0, (uint)_h, _bits, ref bmi, 0);
        }

        // A second, larger read of the screen: the smallest size that is at least DetailWidth x
        // DetailHeight, or the monitor's own size when it is smaller than that.
        public override bool Detail(ref byte[] bits, out int width, out int height)
        {
            if (_detailDc == IntPtr.Zero)
            {
                double scale = Math.Min(1.0, Math.Max((double)DetailWidth / _bounds.Width, (double)DetailHeight / _bounds.Height));
                _detailW = Math.Max(1, (int)Math.Round(_bounds.Width * scale));
                _detailH = Math.Max(1, (int)Math.Round(_bounds.Height * scale));
                IntPtr dc = GetDC(IntPtr.Zero);
                _detailDc = CreateCompatibleDC(dc);
                _detailBmp = CreateCompatibleBitmap(dc, _detailW, _detailH);
                _detailOld = SelectObject(_detailDc, _detailBmp);
                SetStretchBltMode(_detailDc, HALFTONE);
                SetBrushOrgEx(_detailDc, 0, 0, IntPtr.Zero);
                ReleaseDC(IntPtr.Zero, dc);
            }
            width = _detailW;
            height = _detailH;
            if (bits == null || bits.Length != width * height * 4) bits = new byte[width * height * 4];

            IntPtr screen = GetDC(IntPtr.Zero);
            StretchBlt(_detailDc, 0, 0, width, height,
                       screen, _bounds.X, _bounds.Y, _bounds.Width, _bounds.Height,
                       SRCCOPY);
            ReleaseDC(IntPtr.Zero, screen);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = width,
                biHeight = -height,   // negative => top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            return GetDIBits(_detailDc, _detailBmp, 0, (uint)height, bits, ref bmi, 0) != 0;
        }

        public override void DropDetail()
        {
            if (_detailDc == IntPtr.Zero) return;
            SelectObject(_detailDc, _detailOld);
            DeleteObject(_detailBmp);
            DeleteDC(_detailDc);
            _detailDc = _detailBmp = _detailOld = IntPtr.Zero;
        }

        public override void Dispose()
        {
            DropDetail();
            SelectObject(_memDc, _oldBmp);
            DeleteObject(_bmp);
            DeleteDC(_memDc);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hDc, int w, int h);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDc, IntPtr h);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDc);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hDc, int mode);
        [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hDc, int x, int y, IntPtr prev);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int xd, int yd, int wd, int hd,
            IntPtr src, int xs, int ys, int ws, int hs, int rop);
        [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hDc, IntPtr hbm, uint start, uint lines,
            byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
    }
}
