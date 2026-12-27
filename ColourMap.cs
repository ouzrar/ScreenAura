using System;

namespace ScreenAura
{
    // Manual colour calibration (window: Calibrate colours). For each of the seven basic colours the
    // user sets, by eye, what the strip has to be sent so that its light matches that colour on the
    // screen. Any other colour is a mix of at most three of them: its white part (the lowest
    // channel), the two-channel colour of its two strongest channels (the middle channel above the
    // lowest), and its strongest primary (the rest). The corrected colour is the same mix of the
    // calibrated values. So each basic colour comes out exactly as set, greys follow white, and a
    // colour keeps its correction at every brightness.
    internal static class ColourMap
    {
        public const int White = 0, Red = 1, Green = 2, Blue = 3, Yellow = 4, Cyan = 5, Magenta = 6;
        public const int Count = 7;
        public static readonly string[] Names = { "White", "Red", "Green", "Blue", "Yellow", "Cyan", "Magenta" };
        public static readonly string[] Keys = { "CalWhite", "CalRed", "CalGreen", "CalBlue", "CalYellow", "CalCyan", "CalMagenta" };

        // The colours themselves, R,G,B each: what a strip with perfect colours would be sent.
        private static readonly int[] Pure = { 255, 255, 255, 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 0, 0, 255, 255, 255, 0, 255 };
        // The two-channel colour that lacks red, green, blue: cyan, magenta, yellow.
        private static readonly int[] Without = { Cyan, Magenta, Yellow };

        // A calibration that changes nothing: Count colours of R,G,B.
        public static int[] Identity() => (int[])Pure.Clone();

        public static bool IsIdentity(int[] map)
        {
            if (map == null || map.Length != Pure.Length) return true;
            for (int i = 0; i < Pure.Length; i++)
                if (map[i] != Pure[i]) return false;
            return true;
        }

        // One basic colour as it is on the screen.
        public static System.Drawing.Color Screen(int colour) =>
            System.Drawing.Color.FromArgb(Pure[3 * colour], Pure[3 * colour + 1], Pure[3 * colour + 2]);

        // The colour r,g,b (0-255) through the calibration: what to send to the strip, 0-255.
        public static void Apply(int[] map, double r, double g, double b, out double outR, out double outG, out double outB)
        {
            int hi = r >= g ? (r >= b ? 0 : 2) : (g >= b ? 1 : 2);   // strongest channel
            int lo = r <= g ? (r <= b ? 0 : 2) : (g <= b ? 1 : 2);   // weakest channel
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), mid = r + g + b - max - min;
            double w = min / 255, s = (mid - min) / 255, p = (max - mid) / 255;
            int two = 3 * Without[lo], one = 3 * (Red + hi);
            outR = w * map[0] + s * map[two] + p * map[one];
            outG = w * map[1] + s * map[two + 1] + p * map[one + 1];
            outB = w * map[2] + s * map[two + 2] + p * map[one + 2];
        }
    }
}
