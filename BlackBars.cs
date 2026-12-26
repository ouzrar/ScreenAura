using System;

namespace ScreenAura
{
    // Finds letterbox (top/bottom) and pillarbox (left/right) black bars in the capture grid, so
    // the edge zones sample the real picture instead of the bars.
    //
    // A bar and a dark scene look the same in one frame, so the rules lean towards doing nothing:
    //   - Bars are symmetric: the bar size is the smaller of the two opposite sides. A scene that
    //     is dark only at the top cannot pass for a letterbox.
    //   - A bar has a hard edge: the same size on both sides, with picture right next to it. Dark
    //     edges that fade into the picture, or differ in size, are a dark scene.
    //   - A new or larger bar must hold for GrowMs before it counts.
    //   - A bar is given up within ReleaseMs once real picture fills it. A little content in it
    //     (subtitles, a channel logo) does not free it.
    //   - A frame that is black beyond MaxBar on an axis says nothing about that axis: keep the bars.
    internal sealed class BlackBars
    {
        private const int GrowMs = 1500;
        private const int ReleaseMs = 150;
        private const double MaxBarV = 0.25;        // top/bottom bar limit, share of the height (32:9 on a 16:9 screen)
        private const double MaxBarH = 0.35;        // left/right bar limit, share of the width (vertical video)
        private const double LineBlack = 0.98;      // share of black cells that makes a row or column part of a bar
        private const double ContentShare = 0.35;   // lit share of the bar area that means picture, not subtitles
        private const double EdgeShare = 0.30;      // lit share of the line next to a bar that makes its edge a hard one

        private struct Axis
        {
            public int Cur;           // bar size in cells, per side
            public int Pend;          // larger size waiting out GrowMs
            public long PendSince;
            public bool Pending;
            public long ReleaseSince;
            public bool Releasing;
        }

        private readonly int _threshold;   // a cell is black when its brightest channel is at or below this
        private int _w, _h;
        private int[] _rowBlack, _colBlack;
        private Axis _v, _hz;

        // Picture area {left, top, right, bottom}, 0..1 of the screen.
        public readonly double[] Picture = { 0, 0, 1, 1 };

        public BlackBars(int threshold) { _threshold = threshold; }

        // bits = BGRA grid, w x h. nowMs = a monotonic clock. Returns true when Picture changed.
        public bool Update(byte[] bits, int w, int h, long nowMs)
        {
            if (w != _w || h != _h)
            {
                _w = w; _h = h;
                _rowBlack = new int[h];
                _colBlack = new int[w];
                _v = new Axis();
                _hz = new Axis();
                bool had = Picture[0] != 0 || Picture[1] != 0;   // the grid changed size: start again from no bars
                Picture[0] = 0; Picture[1] = 0; Picture[2] = 1; Picture[3] = 1;
                if (had) return true;
            }
            Array.Clear(_rowBlack, 0, h);
            Array.Clear(_colBlack, 0, w);
            int thr = _threshold;
            for (int y = 0, i = 0; y < h; y++)
                for (int x = 0; x < w; x++, i += 4)
                    if (bits[i] <= thr && bits[i + 1] <= thr && bits[i + 2] <= thr)
                    {
                        _rowBlack[y]++;
                        _colBlack[x]++;
                    }

            bool changed = Step(ref _v, _rowBlack, h, w, (int)(MaxBarV * h), nowMs);
            changed |= Step(ref _hz, _colBlack, w, h, (int)(MaxBarH * w), nowMs);
            if (changed)
            {
                Picture[0] = (double)_hz.Cur / w;
                Picture[1] = (double)_v.Cur / h;
                Picture[2] = 1 - (double)_hz.Cur / w;
                Picture[3] = 1 - (double)_v.Cur / h;
            }
            return changed;
        }

        // black[i] = black cells in line i (a row or a column); each line has `across` cells.
        private static bool Step(ref Axis a, int[] black, int lines, int across, int maxBar, long now)
        {
            int need = (int)Math.Ceiling(LineBlack * across);
            int lead = 0, trail = 0;
            while (lead < lines && black[lead] >= need) lead++;
            while (trail < lines && black[lines - 1 - trail] >= need) trail++;
            int cand = Math.Min(lead, trail);

            if (cand > maxBar)   // black far past any real bar: a dark frame, not evidence either way
            {
                a.Pending = false;
                a.Releasing = false;
                return false;
            }

            if (cand > a.Cur)
            {
                a.Releasing = false;
                // Only a hard, even edge starts or grows a bar: both sides the same size (one cell of
                // jitter allowed) and the line just inside each of them well lit.
                bool hard = Math.Abs(lead - trail) <= 1 &&
                            across - black[lead] >= EdgeShare * across &&
                            across - black[lines - 1 - trail] >= EdgeShare * across;
                if (!hard) { a.Pending = false; return false; }
                if (!a.Pending || Math.Abs(cand - a.Pend) > 1)
                {
                    a.Pending = true;
                    a.Pend = cand;
                    a.PendSince = now;
                    return false;
                }
                if (cand < a.Pend) a.Pend = cand;   // one cell of jitter: take the smaller bar
                if (now - a.PendSince < GrowMs) return false;
                a.Cur = a.Pend;
                a.Pending = false;
                return true;
            }

            a.Pending = false;
            if (cand == a.Cur) { a.Releasing = false; return false; }

            // Something is lit inside the current bars. Look at the part that would be given up:
            // picture fills it on both sides, subtitles light a small share of one side.
            int lit = 0;
            for (int i = cand; i < a.Cur; i++) lit += 2 * across - black[i] - black[lines - 1 - i];
            if (lit < ContentShare * 2 * (a.Cur - cand) * across) { a.Releasing = false; return false; }

            if (!a.Releasing) { a.Releasing = true; a.ReleaseSince = now; return false; }
            if (now - a.ReleaseSince < ReleaseMs) return false;
            a.Cur = cand;
            a.Releasing = false;
            return true;
        }
    }
}
