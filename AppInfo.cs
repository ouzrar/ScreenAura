using System;
using System.IO;

namespace ScreenAura
{
    // What the app says about itself: its name, version and author, and the strips it knows.
    internal static class AppInfo
    {
        public const string Name = "ScreenAura";
        public const string Author = "A. Ouzrar";
        public const string Tagline = "Screen sync for the Govee H6168 TV backlight";

        // Major.minor.patch of the exe, set by <Version> in the project file.
        public static string Version
        {
            get { var v = typeof(AppInfo).Assembly.GetName().Version; return v.Major + "." + v.Minor + "." + v.Build; }
        }

        // A strip the app has a layout for. Tested = run on the real hardware with this version.
        internal sealed class Model
        {
            public readonly string Sku, Kind;
            public readonly int Segments, Top, Right, Bottom, Left;
            public readonly bool Tested;

            public Model(string sku, string kind, bool tested, int segments, int top, int right, int bottom, int left)
            {
                Sku = sku; Kind = kind; Tested = tested;
                Segments = segments; Top = top; Right = right; Bottom = bottom; Left = left;
            }

            public string Label => Sku + " " + Kind + ", " + Segments + " segments" + (Tested ? "" : " (not tested)");
        }

        public static readonly Model[] Models =
        {
            new Model("H6168", "TV backlight", true, 20, 6, 4, 6, 4),
            new Model("H6609", "monitor light strip", false, 10, 4, 1, 4, 1),
        };

        public const string OtherModel = "Other strip (not tested)";

        // The known model with this SKU, or null.
        public static Model Find(string sku)
        {
            foreach (var m in Models)
                if (string.Equals(m.Sku, (sku ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) return m;
            return null;
        }

        // Index in Models of the model whose segment counts the config holds; Models.Length when none does.
        public static int IndexMatching(Config c)
        {
            for (int i = 0; i < Models.Length; i++)
            {
                var m = Models[i];
                if (c.Segments == m.Segments && c.SegmentsTop == m.Top && c.SegmentsRight == m.Right &&
                    c.SegmentsBottom == m.Bottom && c.SegmentsLeft == m.Left) return i;
            }
            return Models.Length;
        }

        // For the About window: which strips are supported and which are not tested.
        public static string Support
        {
            get
            {
                string yes = "", no = "";
                foreach (var m in Models)
                {
                    string one = "Govee " + m.Sku + " " + m.Kind + " (" + m.Segments + " segments)";
                    if (m.Tested) yes += (yes == "" ? "" : ", ") + one;
                    else no += (no == "" ? "" : ", ") + one;
                }
                return "Supported: " + yes + ".\n" +
                       "Not tested: " + no + (no == "" ? "" : ", and ") + "other Govee strips with LAN Control. " +
                       "They may work: pick the model under Strip layout, then run Test segments.";
            }
        }

        // The licence text that travels with the exe (the LICENSE file, embedded at build time).
        public static string Licence
        {
            get
            {
                try
                {
                    using (var s = typeof(AppInfo).Assembly.GetManifestResourceStream("LICENSE"))
                        if (s != null)
                            using (var r = new StreamReader(s))
                                return r.ReadToEnd().Replace("\r\n", "\n").Replace("\n", "\r\n");
                }
                catch { }
                return "MIT License. See the LICENSE file of the project.";
            }
        }
    }
}
