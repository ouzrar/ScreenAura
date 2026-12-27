using System;
using System.Collections.Generic;
using System.Globalization;

namespace ScreenAura
{
    // Learned colour fixes (window: Fix colours on a scene). A fix is one thing the user showed the
    // app: "where the picture has this colour, the strip is to show that colour", the second one
    // picked from the picture too, or from a colour chooser. From the fixes the app works out a
    // change for every picture colour:
    //   - a colour that was fixed comes out as the colour wanted for it;
    //   - a colour near a fixed one gets most of that fix, less the further away it is, and a
    //     colour between several fixes gets a blend of them, the nearest counting most;
    //   - a colour far from every fix is left as it was.
    // "Near" is about the kind of colour (hue and paleness) and, less so, its brightness: a fix
    // made on a bright orange also moves a dim orange, but only part of the way.
    // A fix changes the colour, never the brightness. Of the wanted colour only its kind counts
    // (hue and paleness); the strip shows it as bright as it would have shown the picture colour
    // without the fix. Picking a bright spot for a segment that reads dark must not teach the app
    // "dark means bright": that lit the strip white on a dark screen. For the same reason a picture
    // that is nearly black is changed less, and a black one not at all: it has no colour to go by.
    // Whatever the fixes, no colour comes out with a stronger channel than it had without them.
    // The change is kept as a share of the strip level, so a fixed colour stays fixed when it gets
    // brighter or darker, and it is worked out again whenever the picture settings change. The
    // wanted colour is a colour as the screen shows it; it goes through the gamma (Wanted), not
    // through the saturation boost, and then, like every colour, through the colour calibration:
    // the strip shows what was picked, as truly as the calibration allows, whatever the
    // saturation is. Screen mode only: the other modes have no picture colour.
    internal sealed class ColourFix
    {
        public const int Max = 64;          // fixes kept; past that the oldest goes
        public const int MinPicture = 16;   // a colour whose strongest channel is below this is too dark to judge, or to pick
        private const double Same = 0.05;   // two fixes closer than this are for the same colour: the newer one replaces the older
        private const double Reach = 0.15;  // how far a fix carries: about half of it is left at a distance of 0.25
        private const double Fade = 4;      // pull towards "no change" where no fix is near
        private const double Exact = 1e-4;  // makes a fix win outright at its own colour
        private const double Brightness = 0.25;   // weight of brightness against the kind of colour

        private readonly int _n;
        private readonly double[] _at;       // per fix: where its picture colour sits (4 numbers, see Point)
        private readonly double[] _change;   // per fix: (the wanted colour at the same level - the colour without the fix) / level, R,G,B

        // The colour for the strip, before the colour calibration, for a picture colour when there are
        // no fixes (x, y, z: 0-255), and its level: the strongest of the three.
        public delegate void Plain(double r, double g, double b, out double x, out double y, out double z, out double level);

        // The colour for the strip, before the colour calibration, that shows a colour the user asked
        // for by name, r, g, b as the screen shows it; and its level, as in Plain.
        public delegate void Wanted(double r, double g, double b, out double x, out double y, out double z, out double level);

        // A wanted colour at full brightness: only its kind is kept. False when it is too dark to have one.
        public static bool Kind(int r, int g, int b, out int kr, out int kg, out int kb)
        {
            int top = Math.Max(r, Math.Max(g, b));
            kr = kg = kb = 0;
            if (top < MinPicture) return false;
            kr = (r * 255 + top / 2) / top; kg = (g * 255 + top / 2) / top; kb = (b * 255 + top / 2) / top;
            return true;
        }

        private ColourFix(int n, double[] at, double[] change) { _n = n; _at = at; _change = change; }

        // A picture colour as a point: its three channels as a share of the strongest one (the kind
        // of colour), and its brightness, scaled down.
        private static void Point(double r, double g, double b, out double x, out double y, out double z, out double v)
        {
            double top = Math.Max(r, Math.Max(g, b));
            if (top <= 0) { x = y = z = 1; v = 0; return; }   // black counts as a grey
            x = r / top; y = g / top; z = b / top; v = Brightness * top / 255;
        }

        private static double Gap2(int[] fixes, int i, double x, double y, double z, double v)
        {
            Point(fixes[6 * i], fixes[6 * i + 1], fixes[6 * i + 2], out double a, out double b, out double c, out double d);
            return (a - x) * (a - x) + (b - y) * (b - y) + (c - z) * (c - z) + (d - v) * (d - v);
        }

        // fixes: six numbers each, the picture colour R,G,B then the colour wanted for it R,G,B (0-255);
        // of the second only its kind counts, not how bright it is.
        // Null when there is nothing to apply.
        public static ColourFix Build(int[] fixes, Plain plain, Wanted wanted)
        {
            int count = fixes == null ? 0 : fixes.Length / 6;
            var at = new double[4 * count];
            var change = new double[3 * count];
            int n = 0;
            for (int i = 0; i < count; i++)
            {
                int o = 6 * i;
                plain(fixes[o], fixes[o + 1], fixes[o + 2], out double x, out double y, out double z, out double level);
                if (level < 1) continue;   // with these settings that picture colour is sent as off: nothing to scale
                Point(fixes[o], fixes[o + 1], fixes[o + 2], out at[4 * n], out at[4 * n + 1], out at[4 * n + 2], out at[4 * n + 3]);
                int top = Math.Max(fixes[o + 3], Math.Max(fixes[o + 4], fixes[o + 5]));
                if (top < MinPicture) continue;   // nothing was wanted: too dark to be a colour
                double k = 255.0 / top;           // its kind: the wanted colour at full brightness
                wanted(fixes[o + 3] * k, fixes[o + 4] * k, fixes[o + 5] * k, out double wx, out double wy, out double wz, out double full);
                if (full < 1) continue;
                // The wanted colour at the level the picture colour has on the strip: same brightness, other colour.
                change[3 * n] = wx / full - x / level;
                change[3 * n + 1] = wy / full - y / level;
                change[3 * n + 2] = wz / full - z / level;
                n++;
            }
            return n == 0 ? null : new ColourFix(n, at, change);
        }

        // Adds what was learned to r,g,b, Plain's colour for the picture colour pr,pg,pb. level: as in
        // Plain. The result has no channel above level: a fix changes the colour, not the brightness.
        public void Apply(double pr, double pg, double pb, double level, ref double r, ref double g, ref double b)
        {
            if (level <= 0) return;
            Point(pr, pg, pb, out double x, out double y, out double z, out double v);
            double sum = Fade, cr = 0, cg = 0, cb = 0;
            for (int i = 0; i < _n; i++)
            {
                double dx = _at[4 * i] - x, dy = _at[4 * i + 1] - y, dz = _at[4 * i + 2] - z, dv = _at[4 * i + 3] - v;
                double d2 = dx * dx + dy * dy + dz * dz + dv * dv;
                double w = Math.Exp(-d2 / (2 * Reach * Reach)) / (d2 + Exact);
                sum += w;
                cr += w * _change[3 * i];
                cg += w * _change[3 * i + 1];
                cb += w * _change[3 * i + 2];
            }
            // A picture darker than MinPicture has less and less of a colour to go by: black gets nothing.
            double top = Math.Max(pr, Math.Max(pg, pb));
            double share = (top >= MinPicture ? 1 : top / MinPicture) * level / sum;
            r = Math.Max(0, r + share * cr);
            g = Math.Max(0, g + share * cg);
            b = Math.Max(0, b + share * cb);
            // Between fixes the blend can leave a channel above the level the colour had: bring it back.
            double now = Math.Max(r, Math.Max(g, b));
            if (now > level) { double back = level / now; r *= back; g *= back; b *= back; }
        }

        // ---- the list of fixes, as kept in the config and edited by the window ----

        public static int Count(int[] fixes) => fixes == null ? 0 : fixes.Length / 6;

        // The fix made for this picture colour (or one that counts as the same), or -1.
        public static int Find(int[] fixes, int pr, int pg, int pb)
        {
            Point(pr, pg, pb, out double x, out double y, out double z, out double v);
            int best = -1;
            double nearest = Same * Same;
            for (int i = 0; i < Count(fixes); i++)
            {
                double d2 = Gap2(fixes, i, x, y, z, v);
                if (d2 < nearest) { nearest = d2; best = i; }
            }
            return best;
        }

        // The list without the fixes for this picture colour.
        public static int[] Remove(int[] fixes, int pr, int pg, int pb)
        {
            Point(pr, pg, pb, out double x, out double y, out double z, out double v);
            var kept = new List<int>();
            for (int i = 0; i < Count(fixes); i++)
                if (Gap2(fixes, i, x, y, z, v) >= Same * Same)
                    for (int k = 0; k < 6; k++) kept.Add(fixes[6 * i + k]);
            return kept.ToArray();
        }

        // The list with this fix as its newest: it replaces any fix for the same colour, and the
        // oldest fixes go when there are more than Max.
        public static int[] Add(int[] fixes, int pr, int pg, int pb, int wr, int wg, int wb)
        {
            var kept = new List<int>(Remove(fixes, pr, pg, pb));
            kept.AddRange(new[] { pr, pg, pb, wr, wg, wb });
            if (kept.Count > 6 * Max) kept.RemoveRange(0, kept.Count - 6 * Max);
            return kept.ToArray();
        }

        // "r,g,b>r,g,b;r,g,b>r,g,b": picture colour > wanted colour, one entry per fix.
        public static string Format(int[] fixes)
        {
            var parts = new string[Count(fixes)];
            for (int i = 0; i < parts.Length; i++)
            {
                int o = 6 * i;
                parts[i] = fixes[o] + "," + fixes[o + 1] + "," + fixes[o + 2] + ">" + fixes[o + 3] + "," + fixes[o + 4] + "," + fixes[o + 5];
            }
            return string.Join(";", parts);
        }

        // Reads Format's text. Entries that are not six numbers are left out.
        public static int[] Parse(string text)
        {
            var list = new List<int>();
            foreach (var entry in (text ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split(',', '>');
                var six = new int[6];
                bool ok = parts.Length == 6;
                for (int k = 0; ok && k < 6; k++)
                {
                    ok = int.TryParse(parts[k].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out six[k]);
                    six[k] = six[k] < 0 ? 0 : (six[k] > 255 ? 255 : six[k]);
                }
                if (ok && list.Count < 6 * Max) list.AddRange(six);
            }
            return list.ToArray();
        }
    }
}
