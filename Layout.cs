using System;
using System.Collections.Generic;

namespace ScreenAura
{
    // Maps strip segments to screen-edge zones.
    //
    // Perimeter positions run clockwise as you face the screen, starting at the top-left corner:
    // top edge left->right, right edge top->bottom, bottom edge right->left, left edge bottom->top.
    // Segment k of the strip (its place in the colour packet) sits at Position[k]. That comes from
    // StartCorner + Clockwise, or from SegmentOrder when it is set.
    internal sealed class Layout
    {
        public const int Top = 0, Right = 1, Bottom = 2, Left = 3;
        private static readonly string[] SideNames = { "top", "right", "bottom", "left" };

        public readonly int Count;         // strip segments = zones
        public readonly int PacketCount;   // colours per packet; below Count when the strip takes fewer
        public readonly int[] Position;    // per segment: 0-based perimeter position
        public readonly string Summary;    // one line for the log

        private readonly int[] _sides;     // segments per edge: top, right, bottom, left
        private readonly int[] _side;      // per segment: which edge
        private readonly int[] _index;     // per segment: place along its edge, 0 = left / top
        private readonly double[] _from;   // per segment: span along its edge, 0..1
        private readonly double[] _to;     //   (x for top and bottom, y for left and right)

        public Layout(Config c, Action<string> log)
        {
            int n = Count = c.Segments;
            _sides = FitSides(new[] { c.SegmentsTop, c.SegmentsRight, c.SegmentsBottom, c.SegmentsLeft }, n, log);

            // Walk the perimeter once: edge, place along the edge and span of every position.
            var pSide = new int[n];
            var pIndex = new int[n];
            var pFrom = new double[n];
            var pTo = new double[n];
            int p = 0;
            for (int s = 0; s < 4; s++)
                for (int i = 0; i < _sides[s]; i++, p++)
                {
                    bool reversed = s == Bottom || s == Left;   // these run right->left and bottom->top
                    int at = reversed ? _sides[s] - 1 - i : i;
                    pSide[p] = s;
                    pIndex[p] = at;
                    pFrom[p] = (double)at / _sides[s];
                    pTo[p] = (double)(at + 1) / _sides[s];
                }

            int[] order = ParseOrder(c.SegmentOrder, n, log);
            string how;
            if (order != null) how = "SegmentOrder " + c.SegmentOrder.Trim();
            else
            {
                int corner = ParseCorner(c.StartCorner, log);
                order = WalkOrder(_sides, corner, c.Clockwise, n);
                how = "start " + CornerNames[corner] + (c.Clockwise ? " clockwise" : " counter-clockwise");
            }
            Position = order;

            _side = new int[n];
            _index = new int[n];
            _from = new double[n];
            _to = new double[n];
            for (int k = 0; k < n; k++)
            {
                _side[k] = pSide[order[k]];
                _index[k] = pIndex[order[k]];
                _from[k] = pFrom[order[k]];
                _to[k] = pTo[order[k]];
            }

            PacketCount = c.PacketSegments >= 1 && c.PacketSegments < n ? c.PacketSegments : n;
            Summary = n + " segments (top " + _sides[Top] + ", right " + _sides[Right] + ", bottom " + _sides[Bottom] +
                      ", left " + _sides[Left] + "), " + how +
                      (PacketCount < n ? ", sent as " + PacketCount + " colours" : "");
        }

        // Screen rectangle {x0,y0,x1,y1} (0..1) that segment k samples: a band along its edge of the
        // picture rectangle pic {left,top,right,bottom}. The band is edgeDepth of the picture's
        // shorter side deep, the same physical depth on all four edges. aspect = screen width / height.
        public void Rect(int k, double[] pic, double edgeDepth, double aspect, double[] r)
        {
            double pw = pic[2] - pic[0], ph = pic[3] - pic[1];
            double wPx = pw * aspect, hPx = ph;                 // picture size in screen heights
            double d = edgeDepth * Math.Min(wPx, hPx);
            double dx = Math.Min(0.5, d / wPx) * pw, dy = Math.Min(0.5, d / hPx) * ph;
            double a = _from[k], b = _to[k];
            switch (_side[k])
            {
                case Top:
                    r[0] = pic[0] + a * pw; r[1] = pic[1]; r[2] = pic[0] + b * pw; r[3] = pic[1] + dy; break;
                case Bottom:
                    r[0] = pic[0] + a * pw; r[1] = pic[3] - dy; r[2] = pic[0] + b * pw; r[3] = pic[3]; break;
                case Left:
                    r[0] = pic[0]; r[1] = pic[1] + a * ph; r[2] = pic[0] + dx; r[3] = pic[1] + b * ph; break;
                default:
                    r[0] = pic[2] - dx; r[1] = pic[1] + a * ph; r[2] = pic[2]; r[3] = pic[1] + b * ph; break;
            }
        }

        // Where segment k is drawn in a diagram of the whole screen, {x0,y0,x1,y1} (0..1). The zones
        // of Rect overlap in the corners: the end segments of the left and right edges read the
        // corner too, under the top and bottom bands. Drawn like that their numbers would hide under
        // the bands, and from a depth of 1 / (segments on that edge) they would be covered whole. So
        // here the left and right segments share the height between the two bands evenly, and the
        // bands are drawn no deeper than DiagramDepth, which leaves every segment a place at any depth.
        public const double DiagramDepth = 0.35;
        public void Diagram(int k, double edgeDepth, double aspect, double[] r)
        {
            Rect(k, Whole, edgeDepth, aspect, r);
            double band = Math.Min(DiagramDepth, Math.Min(0.5, edgeDepth * Math.Min(aspect, 1.0)));   // Rect's dy on the whole screen
            switch (_side[k])
            {
                case Top: r[3] = band; break;
                case Bottom: r[1] = 1 - band; break;
                default:
                    r[1] = band + _from[k] * (1 - 2 * band);
                    r[3] = band + _to[k] * (1 - 2 * band);
                    break;
            }
        }
        private static readonly double[] Whole = { 0.0, 0.0, 1.0, 1.0 };

        // The edge segment k sits on: Top, Right, Bottom or Left.
        public int Side(int k) => _side[k];

        // Where segment k sits, in words: "top edge, 3 of 6 from the left".
        public string Describe(int k) =>
            SideNames[_side[k]] + " edge, " + (_index[k] + 1) + " of " + _sides[_side[k]] +
            (_side[k] == Top || _side[k] == Bottom ? " from the left" : " from the top");

        // The run of segments [first, last] (0-based) that packet colour j covers.
        public void PacketRange(int j, out int first, out int last)
        {
            first = j * Count / PacketCount;
            last = Math.Max(first, (j + 1) * Count / PacketCount - 1);
        }

        // Folds zone colours (Count triples) into packet colours (PacketCount triples): each packet
        // colour is the mean of the segments it covers. A plain copy when the counts match.
        public void ToPacket(byte[] zones, byte[] packet)
        {
            if (PacketCount == Count)
            {
                if (!ReferenceEquals(zones, packet)) Buffer.BlockCopy(zones, 0, packet, 0, Count * 3);
                return;
            }
            for (int j = 0; j < PacketCount; j++)
            {
                PacketRange(j, out int first, out int last);
                int r = 0, g = 0, b = 0, cnt = last - first + 1;
                for (int k = first; k <= last; k++) { r += zones[k * 3]; g += zones[k * 3 + 1]; b += zones[k * 3 + 2]; }
                packet[j * 3] = (byte)(r / cnt);
                packet[j * 3 + 1] = (byte)(g / cnt);
                packet[j * 3 + 2] = (byte)(b / cnt);
            }
        }

        // The per-edge counts must add up to the segment total. When they do not, share the total
        // out in the same proportions (16:9 perimeter when all four are 0) and say so.
        private static int[] FitSides(int[] sides, int n, Action<string> log)
        {
            int sum = 0;
            for (int s = 0; s < 4; s++) { if (sides[s] < 0) sides[s] = 0; sum += sides[s]; }
            if (sum == n) return sides;

            double[] w = sum == 0 ? new[] { 16.0, 9, 16, 9 } : new[] { (double)sides[0], sides[1], sides[2], sides[3] };
            double total = w[0] + w[1] + w[2] + w[3];
            var fit = new int[4];
            var rest = new double[4];
            int used = 0;
            for (int s = 0; s < 4; s++)
            {
                double exact = n * w[s] / total;
                fit[s] = (int)Math.Floor(exact);
                rest[s] = exact - fit[s];
                used += fit[s];
            }
            for (; used < n; used++)   // hand the leftovers to the largest remainders
            {
                int best = 0;
                for (int s = 1; s < 4; s++) if (rest[s] > rest[best]) best = s;
                fit[best]++;
                rest[best] = -1;
            }
            log?.Invoke("Layout: SegmentsTop/Right/Bottom/Left add up to " + sum + ", not Segments=" + n +
                        " -> using " + fit[0] + "/" + fit[1] + "/" + fit[2] + "/" + fit[3]);
            return fit;
        }

        private static readonly string[] CornerNames = { "TopLeft", "TopRight", "BottomRight", "BottomLeft" };

        private static int ParseCorner(string s, Action<string> log)
        {
            string v = (s ?? "").Replace("-", "").Replace("_", "").Replace(" ", "");
            for (int i = 0; i < 4; i++)
                if (v.Equals(CornerNames[i], StringComparison.OrdinalIgnoreCase)) return i;
            log?.Invoke("Layout: StartCorner '" + s + "' is not TopLeft, TopRight, BottomRight or BottomLeft -> using TopLeft");
            return 0;
        }

        // Strip segment k -> perimeter position, walking from a corner in one direction.
        private static int[] WalkOrder(int[] sides, int corner, bool clockwise, int n)
        {
            int start = 0;                                   // first position after that corner, clockwise
            for (int s = 0; s < corner; s++) start += sides[s];
            var order = new int[n];
            for (int k = 0; k < n; k++)
                order[k] = clockwise ? (start + k) % n : ((start - 1 - k) % n + n) % n;
            return order;
        }

        // "7-10,1-6,17-20,11-16" -> 0-based positions, one per segment. A range may run downwards
        // ("6-1") for a strip mounted backwards. Returns null when blank or invalid.
        private static int[] ParseOrder(string text, int n, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var list = new List<int>();
            foreach (var token in text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int dash = token.IndexOf('-', 1);
                int a, b;
                bool ok;
                if (dash < 0) { ok = int.TryParse(token, out a); b = a; }
                else ok = int.TryParse(token.Substring(0, dash), out a) & int.TryParse(token.Substring(dash + 1), out b);
                if (!ok || a < 1 || a > n || b < 1 || b > n)
                {
                    log?.Invoke("Layout: SegmentOrder entry '" + token + "' is not a position 1-" + n + " -> ignoring SegmentOrder");
                    return null;
                }
                for (int v = a; ; v += a <= b ? 1 : -1) { list.Add(v - 1); if (v == b) break; }
            }
            if (list.Count != n)
            {
                log?.Invoke("Layout: SegmentOrder lists " + list.Count + " positions, Segments=" + n + " -> ignoring SegmentOrder");
                return null;
            }
            var seen = new bool[n];
            foreach (int v in list)
            {
                if (seen[v]) log?.Invoke("Layout: SegmentOrder uses position " + (v + 1) + " more than once");
                seen[v] = true;
            }
            return list.ToArray();
        }
    }
}
