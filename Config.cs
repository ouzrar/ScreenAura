using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ScreenAura
{
    // Flat key=value config saved next to the exe. Kept dependency-free (no JSON lib)
    // so the binary stays tiny and runs on a stock net48 install.
    internal sealed class Config
    {
        public string DeviceIp = "";        // last-known IPv4 (auto-updated); empty => discover
        public string DeviceMac = "";       // fixed hardware MAC; resolved to current IP so DHCP changes don't break us
        public int Fps = 30;                // colour frames sent per second
        public int Brightness = 100;        // 0-100, sent once when streaming starts
        public bool StretchToFit = false;   // true stretches the N colours across all LEDs (some devices only)
        public double Smoothing = 0.75;     // temporal EMA 0..1 (0 = none, higher = steadier/laggier)
        public double Saturation = 1.25;    // >1 boosts colour vividness
        public double Gamma = 2.2;          // >1 darkens dark/mid tones so dark areas stay dark
        public int MonitorIndex = 0;        // which display to capture (0 = primary)
        public bool StreamEvenIfGoveeDesktop = false;  // false = don't auto-stream while Govee's own desktop app runs (they fight over the strip); true = stream anyway
        public bool KillGoveeDesktop = false;          // true = kill GoveeDesktop.exe on every start instead of stepping aside
        public bool PauseOnDisplayOff = true;          // true = power the strip off while Windows has the display off
        public bool LightsOff = false;      // true = the lights were turned off in the app: stay off until turned on again

        // --- strip layout (see Layout.cs) ---
        public int Segments = 20;           // segments on the strip = colours per packet
        public int SegmentsTop = 6;         // segments along each screen edge; the four add up to Segments
        public int SegmentsRight = 4;
        public int SegmentsBottom = 6;
        public int SegmentsLeft = 4;
        public string StartCorner = "TopLeft";   // corner where segment 1 starts
        public bool Clockwise = true;       // direction the segments run, facing the screen
        public string SegmentOrder = "";    // explicit segment -> position list; overrides StartCorner + Clockwise
        public int PacketSegments = 0;      // colours actually sent; 0 = Segments, 10 = strip ignores longer packets

        // --- picture sampling and colour ---
        public double EdgeDepth = 0.15;     // depth of the sampled band along each edge, share of the picture height
        public bool BlackBars = true;       // find letterbox/pillarbox bars and sample inside the picture
        public int BlackBarThreshold = 20;  // 0-255: a pixel at or below this on every channel counts as bar black
        public bool AdaptiveSmoothing = true;   // big colour changes (scene cuts) skip the smoothing
        public int SceneCutDelta = 48;      // 0-255: a zone change this large jumps straight to the new colour
        public int MinGlow = 0;             // 0-255 strip level kept in dark scenes; 0 = off
        public double DarkCutoff = 0.0;     // 0-0.9: picture darker than this share of full brightness is sent as off
        public double GainR = 1.0;          // per-channel output gain, corrects a tinted white
        public double GainG = 1.0;
        public double GainB = 1.0;

        // --- capture ---
        public string CaptureMode = "gdi";  // gdi = GDI StretchBlt; dxgi = Desktop Duplication (HDR, fullscreen games, fast at 4K)
        public string Mode = "screen";      // what drives the lights: screen, music, mic, colour, rainbow
        public string MusicStyle = "spectrum";   // music and mic modes: spectrum, pulse, ripple
        public double MusicSensitivity = 1.0;    // music and mic modes: how easily sound lights the strip
        public int ColourR = 255, ColourG = 140, ColourB = 40;   // Mode=colour
        public double EffectSpeed = 1.0;    // Mode=rainbow: how fast the colours travel
        public int HdrPaperWhiteNits = 0;   // dxgi + HDR: brightness that maps to full strip output; 0 = Windows' SDR white level

        // --- colour correction (filled in by tray -> Calibrate colours) ---
        public double[] Ccm = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };   // 3x3 row-major, applied after gamma
        // Manual colour calibration (Calibrate colours): for white, red, green, blue, yellow, cyan and
        // magenta, the R,G,B the strip is sent to show that colour. See ColourMap.
        public int[] ColourCal = ColourMap.Identity();
        // Fixes learned on scenes (Fix colours on a scene): six numbers each, the picture colour
        // R,G,B and the colour wanted for it R,G,B. See ColourFix.
        public int[] ColourFixes = new int[0];
        public int CalibPort = 8443;        // HTTPS port for the phone calibration page

        public static string FilePath =>
            Path.Combine(AppContext.BaseDirectory, "config.ini");

        public static readonly string[] Modes = { "screen", "music", "mic", "colour", "rainbow" };
        public static readonly string[] ModeNames = { "Screen", "Music (PC sound)", "Microphone", "One colour", "Rainbow" };
        public static readonly string[] MusicStyles = { "spectrum", "pulse", "ripple" };

        // Mode and MusicStyle as one of the known keys (anything else reads as the first).
        public string ModeKey => Known(Mode, Modes);
        public string MusicStyleKey => Known(MusicStyle, MusicStyles);
        private static string Known(string value, string[] keys)
        {
            string v = (value ?? "").Trim().ToLowerInvariant();
            if (v == "color") v = "colour";
            return Array.IndexOf(keys, v) >= 0 ? v : keys[0];
        }

        public static Config Load()
        {
            var c = new Config();
            if (!File.Exists(FilePath))
            {
                c.Save();
                return c;
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(FilePath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }

            c.DeviceIp = Get(map, "DeviceIp", c.DeviceIp);
            c.DeviceMac = Get(map, "DeviceMac", c.DeviceMac);
            c.Fps = Clamp(GetInt(map, "Fps", c.Fps), 1, 120);
            c.Brightness = Clamp(GetInt(map, "Brightness", c.Brightness), 1, 100);
            c.StretchToFit = GetBool(map, "StretchToFit", c.StretchToFit);
            c.Smoothing = ClampD(GetDouble(map, "Smoothing", c.Smoothing), 0.0, 0.95);
            c.Saturation = ClampD(GetDouble(map, "Saturation", c.Saturation), 0.0, 3.0);
            c.Gamma = ClampD(GetDouble(map, "Gamma", c.Gamma), 0.1, 5.0);
            c.MonitorIndex = Math.Max(0, GetInt(map, "MonitorIndex", c.MonitorIndex));
            c.StreamEvenIfGoveeDesktop = GetBool(map, "StreamEvenIfGoveeDesktop", c.StreamEvenIfGoveeDesktop);
            c.KillGoveeDesktop = GetBool(map, "KillGoveeDesktop", c.KillGoveeDesktop);
            c.PauseOnDisplayOff = GetBool(map, "PauseOnDisplayOff", c.PauseOnDisplayOff);
            c.LightsOff = GetBool(map, "LightsOff", c.LightsOff);
            c.Segments = Clamp(GetInt(map, "Segments", c.Segments), 1, 84);   // 84: the packet length byte holds 2 + 3N
            c.SegmentsTop = Clamp(GetInt(map, "SegmentsTop", c.SegmentsTop), 0, 84);
            c.SegmentsRight = Clamp(GetInt(map, "SegmentsRight", c.SegmentsRight), 0, 84);
            c.SegmentsBottom = Clamp(GetInt(map, "SegmentsBottom", c.SegmentsBottom), 0, 84);
            c.SegmentsLeft = Clamp(GetInt(map, "SegmentsLeft", c.SegmentsLeft), 0, 84);
            c.StartCorner = Get(map, "StartCorner", c.StartCorner);
            c.Clockwise = GetBool(map, "Clockwise", c.Clockwise);
            c.SegmentOrder = Get(map, "SegmentOrder", c.SegmentOrder);
            c.PacketSegments = Clamp(GetInt(map, "PacketSegments", c.PacketSegments), 0, 84);
            c.EdgeDepth = ClampD(GetDouble(map, "EdgeDepth", c.EdgeDepth), 0.02, 0.5);
            c.BlackBars = GetBool(map, "BlackBars", c.BlackBars);
            c.BlackBarThreshold = Clamp(GetInt(map, "BlackBarThreshold", c.BlackBarThreshold), 0, 128);
            c.AdaptiveSmoothing = GetBool(map, "AdaptiveSmoothing", c.AdaptiveSmoothing);
            c.SceneCutDelta = Clamp(GetInt(map, "SceneCutDelta", c.SceneCutDelta), 4, 255);
            c.MinGlow = Clamp(GetInt(map, "MinGlow", c.MinGlow), 0, 255);
            c.DarkCutoff = ClampD(GetDouble(map, "DarkCutoff", c.DarkCutoff), 0.0, 0.9);
            c.GainR = ClampD(GetDouble(map, "GainR", c.GainR), 0.0, 2.0);
            c.GainG = ClampD(GetDouble(map, "GainG", c.GainG), 0.0, 2.0);
            c.GainB = ClampD(GetDouble(map, "GainB", c.GainB), 0.0, 2.0);
            c.CaptureMode = Get(map, "CaptureMode", c.CaptureMode);
            c.HdrPaperWhiteNits = Clamp(GetInt(map, "HdrPaperWhiteNits", c.HdrPaperWhiteNits), 0, 10000);
            c.Mode = Get(map, "Mode", c.Mode);
            c.MusicStyle = Get(map, "MusicStyle", c.MusicStyle);
            c.MusicSensitivity = ClampD(GetDouble(map, "MusicSensitivity", c.MusicSensitivity), 0.2, 5.0);
            if (GetRgb(map, "Colour", out int cr, out int cg, out int cb)) { c.ColourR = cr; c.ColourG = cg; c.ColourB = cb; }
            c.EffectSpeed = ClampD(GetDouble(map, "EffectSpeed", c.EffectSpeed), 0.1, 5.0);
            c.Ccm = GetDoubles(map, "Ccm", c.Ccm, 9);
            for (int i = 0; i < ColourMap.Count; i++)
                if (GetRgb(map, ColourMap.Keys[i], out int r, out int g, out int b))
                {
                    c.ColourCal[3 * i] = r; c.ColourCal[3 * i + 1] = g; c.ColourCal[3 * i + 2] = b;
                }
            c.ColourFixes = ColourFix.Parse(Get(map, "ColourFixes", ""));
            c.CalibPort = Clamp(GetInt(map, "CalibPort", c.CalibPort), 1024, 65535);

            // A file written by an older version lacks the newer keys. Write it again so they show
            // up, with their comments, the next time the file is opened. Values are kept.
            foreach (var line in c.Text().Split('\n'))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0 || line[0] == '#' || map.ContainsKey(line.Substring(0, eq))) continue;
                try { c.Save(); } catch { /* read-only folder: run with what was loaded */ }
                break;
            }
            return c;
        }

        public void Save() => File.WriteAllText(FilePath, Text());

        // The whole config file: every key with its comment.
        private string Text()
        {
            return
                "# ScreenAura config. Edit, then use the tray menu 'Reload config'.\n" +
                "# DeviceIp: last-known IP (auto-updated). DeviceMac: fixed device MAC, resolved to the\n" +
                "# current IP each start so DHCP changes can't lose the device. Set either, or leave both blank to scan.\n" +
                "DeviceIp=" + DeviceIp + "\n" +
                "DeviceMac=" + DeviceMac + "\n" +
                "Fps=" + Fps + "\n" +
                "Brightness=" + Brightness + "\n" +
                "# StretchToFit: true stretches the colours across all LEDs (only some devices support it).\n" +
                "StretchToFit=" + (StretchToFit ? "true" : "false") + "\n" +
                "# Smoothing: 0 = instant/jittery, 0.75 = steady, 0.9 = very smooth. With AdaptiveSmoothing=true\n" +
                "# this only damps small changes, so high values do not make scene cuts lag.\n" +
                "Smoothing=" + Smoothing.ToString(CultureInfo.InvariantCulture) + "\n" +
                "# AdaptiveSmoothing: true = a zone whose colour jumps (scene cut, explosion) follows at once and\n" +
                "# Smoothing only steadies small flicker. false = Smoothing applies to every change alike.\n" +
                "AdaptiveSmoothing=" + (AdaptiveSmoothing ? "true" : "false") + "\n" +
                "# SceneCutDelta: 0-255. A zone change of this size or more is followed at once; changes under a\n" +
                "# quarter of it get the full Smoothing; in between it blends. Lower = snappier, higher = calmer.\n" +
                "SceneCutDelta=" + SceneCutDelta + "\n" +
                "Saturation=" + Saturation.ToString(CultureInfo.InvariantCulture) + "\n" +
                "# Gamma: contrast between dark and bright scenes. 2.2 typical; raise (e.g. 2.8) for darker blacks.\n" +
                "# Lower lifts dim scenes; below about 1.4 the strip hardly dims any more. Full-bright colours stay\n" +
                "# at full power at any value.\n" +
                "Gamma=" + Gamma.ToString(CultureInfo.InvariantCulture) + "\n" +
                "MonitorIndex=" + MonitorIndex + "\n" +
                "# StreamEvenIfGoveeDesktop: false = don't auto-stream while Govee's own desktop app is\n" +
                "# running (both drive the strip and it blinks). true = stream anyway. Manual start always works.\n" +
                "StreamEvenIfGoveeDesktop=" + (StreamEvenIfGoveeDesktop ? "true" : "false") + "\n" +
                "# KillGoveeDesktop: true kills GoveeDesktop.exe on every start instead of stepping aside.\n" +
                "KillGoveeDesktop=" + (KillGoveeDesktop ? "true" : "false") + "\n" +
                "# PauseOnDisplayOff: true powers the strip off while Windows has the display off, on again after.\n" +
                "PauseOnDisplayOff=" + (PauseOnDisplayOff ? "true" : "false") + "\n" +
                "# LightsOff: true = the lights were turned off in the app (Turn lights off). The strip then stays\n" +
                "# off, also after a restart, until Turn lights on or Start.\n" +
                "LightsOff=" + (LightsOff ? "true" : "false") + "\n" +
                "\n" +
                "# --- Strip layout. Tray -> 'Test segments' lights the segments in strip order, 1 second each. ---\n" +
                "# Segments: how many segments the strip has (H6168 TV backlight: 20, H6609 monitor strip: 10).\n" +
                "Segments=" + Segments + "\n" +
                "# SegmentsTop/Right/Bottom/Left: segments along each screen edge. They must add up to Segments\n" +
                "# (H6168: 6/4/6/4, H6609: 4/1/4/1). If they do not, the total is shared out in the same proportions.\n" +
                "SegmentsTop=" + SegmentsTop + "\n" +
                "SegmentsRight=" + SegmentsRight + "\n" +
                "SegmentsBottom=" + SegmentsBottom + "\n" +
                "SegmentsLeft=" + SegmentsLeft + "\n" +
                "# StartCorner: the corner where segment 1 starts, facing the screen:\n" +
                "# TopLeft, TopRight, BottomRight or BottomLeft.\n" +
                "StartCorner=" + StartCorner + "\n" +
                "# Clockwise: true = the segments run clockwise facing the screen (from TopLeft: along the top\n" +
                "# edge first). false = counter-clockwise (from TopLeft: down the left edge first).\n" +
                "Clockwise=" + (Clockwise ? "true" : "false") + "\n" +
                "# SegmentOrder: leave blank unless the strips are wired in an order StartCorner + Clockwise cannot\n" +
                "# describe. One entry per segment, in the order 'Test segments' lights them: the position that\n" +
                "# segment sits at. Positions count 1..Segments clockwise from the top-left corner, facing the\n" +
                "# screen: top edge left to right, right edge top to bottom, bottom edge right to left, left edge\n" +
                "# bottom to top (6/4/6/4: top 1-6, right 7-10, bottom 11-16, left 17-20). Ranges work and may run\n" +
                "# backwards, e.g. SegmentOrder=7-10,1-6,17-20,11-16 or 6-1,7-20. Overrides StartCorner and Clockwise.\n" +
                "SegmentOrder=" + SegmentOrder + "\n" +
                "# PacketSegments: how many colours each packet carries. 0 = one per segment. 'Test segments' sets\n" +
                "# 10 when you answer that the strip ignored the full packet: neighbouring segments then share a colour.\n" +
                "PacketSegments=" + PacketSegments + "\n" +
                "\n" +
                "\n" +
                "# --- Picture ---\n" +
                "# EdgeDepth: how deep the band along each screen edge is that feeds the strip, as a share of the\n" +
                "# picture height (0.02-0.5). 0.15 = the outer 15%. Smaller follows the very edge, larger is calmer.\n" +
                "EdgeDepth=" + EdgeDepth.ToString(CultureInfo.InvariantCulture) + "\n" +
                "# BlackBars: true = detect letterbox and pillarbox bars and sample inside the real picture.\n" +
                "BlackBars=" + (BlackBars ? "true" : "false") + "\n" +
                "# BlackBarThreshold: 0-255. Pixels at or below this on every channel count as bar black. Raise it\n" +
                "# if bars are not found (video with grey-ish black), lower it if dark scenes get cropped.\n" +
                "BlackBarThreshold=" + BlackBarThreshold + "\n" +
                "# MinGlow: 0-255. Dark parts of the picture never go below this level: they glow dim white instead\n" +
                "# of going off. Bright colours are not touched. 0 = off (a dark screen gives a dark strip).\n" +
                "# Try 4-12.\n" +
                "MinGlow=" + MinGlow + "\n" +
                "# DarkCutoff: 0-0.9. A part of the picture darker than this share of full brightness is sent as\n" +
                "# off, and everything above it is stretched to fill the range, so bright parts stay as bright.\n" +
                "# Raise it when dark parts of the screen still light the strip (a low Gamma does that). 0 = off.\n" +
                "# Try 0.10-0.25. Use it with MinGlow=0: a MinGlow floor lights the dark parts again.\n" +
                "DarkCutoff=" + DarkCutoff.ToString(CultureInfo.InvariantCulture) + "\n" +
                "# GainR/GainG/GainB: 0-2, multiplies each colour channel of everything sent to the strip. The strip\n" +
                "# has no white LED, so white is mixed from R+G+B and can look tinted: lower the channel that is too\n" +
                "# strong (bluish white: GainB=0.85). Set these before 'Calibrate colours'; the calibration measures\n" +
                "# the strip with the gains applied.\n" +
                "GainR=" + GainR.ToString(CultureInfo.InvariantCulture) + "\n" +
                "GainG=" + GainG.ToString(CultureInfo.InvariantCulture) + "\n" +
                "GainB=" + GainB.ToString(CultureInfo.InvariantCulture) + "\n" +
                "\n" +
                "# --- Capture ---\n" +
                "# CaptureMode: gdi (default) or dxgi. gdi works everywhere, but takes about 50 ms per frame on a 4K\n" +
                "# display (so about 20 fps), shows exclusive-fullscreen games as black and clips HDR. dxgi (DXGI\n" +
                "# Desktop Duplication) takes a few ms, sees fullscreen games and reads HDR properly. If dxgi cannot\n" +
                "# start, the app says so in govee.log and uses gdi.\n" +
                "CaptureMode=" + CaptureMode + "\n" +
                "# HdrPaperWhiteNits: only for CaptureMode=dxgi on an HDR display. The screen brightness, in nits,\n" +
                "# that counts as full white for the strip; brighter HDR highlights are compressed above it.\n" +
                "# 0 = use Windows' 'SDR content brightness' for that display. Raise it (e.g. 300) if HDR films look\n" +
                "# too bright or washed out on the strip, lower it (e.g. 150) if they look dim.\n" +
                "HdrPaperWhiteNits=" + HdrPaperWhiteNits + "\n" +
                "\n" +
                "# Mode: what drives the lights.\n" +
                "#   screen  = the edges of the screen (everything above applies)\n" +
                "#   music   = the sound the PC is playing\n" +
                "#   mic     = the microphone\n" +
                "#   colour  = one fixed colour (Colour below)\n" +
                "#   rainbow = colours travelling around the screen\n" +
                "# In every mode but screen the colours go to the strip as they are: only Brightness, the\n" +
                "# manual colour calibration (Cal... below) and GainR/G/B still apply.\n" +
                "Mode=" + ModeKey + "\n" +
                "# MusicStyle: for Mode=music and Mode=mic.\n" +
                "#   spectrum = bass at the bottom of the screen, treble at the top, each pitch its own colour\n" +
                "#   pulse    = the whole strip beats with the bass and changes colour on each beat\n" +
                "#   ripple   = each beat starts at the bottom and runs up both sides\n" +
                "MusicStyle=" + MusicStyleKey + "\n" +
                "# MusicSensitivity: 0.2-5. How easily sound lights the strip. The app already adjusts to the\n" +
                "# volume by itself; raise this if the lights stay low, lower it if they are always full.\n" +
                "MusicSensitivity=" + MusicSensitivity.ToString(CultureInfo.InvariantCulture) + "\n" +
                "# Colour: red,green,blue (0-255 each) for Mode=colour.\n" +
                "Colour=" + ColourR + "," + ColourG + "," + ColourB + "\n" +
                "# EffectSpeed: 0.1-5. How fast the rainbow travels (1 = one turn in 9 seconds).\n" +
                "EffectSpeed=" + EffectSpeed.ToString(CultureInfo.InvariantCulture) + "\n" +
                "\n" +
                "# --- Colour calibration ---\n" +
                "# CalWhite ... CalMagenta: the manual calibration, set in the window under Calibrate colours.\n" +
                "# For each basic colour: the red,green,blue (0-255 each) the strip is sent when the picture shows\n" +
                "# that colour at full strength. Every other colour is mixed from these. It applies in every mode,\n" +
                "# before GainR/G/B. A bluish white: lower the blue of CalWhite, e.g. CalWhite=255,255,170.\n" +
                "# The values below change nothing: CalWhite=255,255,255, CalRed=255,0,0, CalGreen=0,255,0,\n" +
                "# CalBlue=0,0,255, CalYellow=255,255,0, CalCyan=0,255,255, CalMagenta=255,0,255.\n" +
                CalText() +
                "# ColourFixes: what the window under Fix colours on a scene has learned. One entry per fix,\n" +
                "# entries separated by ';': picture red,green,blue > wanted red,green,blue. Where the picture has\n" +
                "# that colour the strip shows this one, as bright as the picture is there: only the kind of\n" +
                "# colour counts, not its brightness. Picture colours like it follow, the more alike the more.\n" +
                "# Screen mode only. Blank = none.\n" +
                "ColourFixes=" + ColourFix.Format(ColourFixes) + "\n" +
                "# Ccm: 3x3 colour-correction matrix (row-major), set by Calibrate with phone camera. Screen mode\n" +
                "# only. Saving a manual calibration sets it back to 1,0,0,0,1,0,0,0,1 (no correction).\n" +
                "Ccm=" + Join(Ccm) + "\n" +
                "# CalibPort: HTTPS port for the phone calibration page.\n" +
                "CalibPort=" + CalibPort + "\n";
        }

        private string CalText()
        {
            string text = "";
            for (int i = 0; i < ColourMap.Count; i++)
                text += ColourMap.Keys[i] + "=" + ColourCal[3 * i] + "," + ColourCal[3 * i + 1] + "," + ColourCal[3 * i + 2] + "\n";
            return text;
        }

        // A "red,green,blue" value, each 0-255. False when the key is missing or is not three numbers.
        private static bool GetRgb(Dictionary<string, string> m, string k, out int r, out int g, out int b)
        {
            r = g = b = 0;
            var parts = Get(m, k, "").Split(',');
            if (parts.Length != 3 || !int.TryParse(parts[0].Trim(), out r) || !int.TryParse(parts[1].Trim(), out g) || !int.TryParse(parts[2].Trim(), out b)) return false;
            r = Clamp(r, 0, 255); g = Clamp(g, 0, 255); b = Clamp(b, 0, 255);
            return true;
        }

        // True when the phone-camera matrix changes nothing.
        public bool CcmIsIdentity
        {
            get
            {
                for (int i = 0; i < 9; i++)
                    if (Math.Abs(Ccm[i] - (i % 4 == 0 ? 1 : 0)) > 1e-9) return false;
                return true;
            }
        }

        private static string Get(Dictionary<string, string> m, string k, string d) =>
            m.TryGetValue(k, out var v) && v.Length > 0 ? v : d;

        private static int GetInt(Dictionary<string, string> m, string k, int d) =>
            m.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : d;

        private static double GetDouble(Dictionary<string, string> m, string k, double d) =>
            m.TryGetValue(k, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : d;

        private static bool GetBool(Dictionary<string, string> m, string k, bool d) =>
            m.TryGetValue(k, out var v) ? (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) : d;

        private static string Join(double[] a)
        {
            var parts = new string[a.Length];
            for (int i = 0; i < a.Length; i++) parts[i] = a[i].ToString(CultureInfo.InvariantCulture);
            return string.Join(",", parts);
        }

        private static double[] GetDoubles(Dictionary<string, string> m, string k, double[] d, int n)
        {
            if (!m.TryGetValue(k, out var v)) return d;
            var parts = v.Split(',');
            if (parts.Length != n) return d;
            var r = new double[n];
            for (int i = 0; i < n; i++)
                if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out r[i])) return d;
            return r;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
        private static double ClampD(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
