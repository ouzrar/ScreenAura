using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScreenAura
{
    // DXGI Desktop Duplication capture (config CaptureMode=dxgi). Reads the composed desktop
    // image straight from the GPU, so it sees fullscreen games and HDR output, which GDI does not,
    // and it costs a fraction of a GDI read at 4K.
    //
    // Each frame: copy the desktop texture into our own texture, let the GPU build its mip chain
    // (a box-filtered downscale), copy the mip that is about 100 cells wide to a CPU-readable
    // texture and read that. Only those few kilobytes ever cross to the CPU.
    //
    // HDR: an HDR desktop is duplicated as 16-bit float scRGB (linear, 1.0 = 80 nits) and tone-mapped
    // here to the sRGB bytes the rest of the pipeline expects. See ToneMapRow.
    //
    // No DirectX wrapper library: the COM methods are called through their vtable slots. The slot
    // numbers are the method positions in d3d11.h / dxgi*.h.
    internal sealed class DxgiCapture : ScreenCapture
    {
        private const int WaitTimeout = unchecked((int)0x887A0027);   // DXGI_ERROR_WAIT_TIMEOUT: no new frame
        private const int FormatRgba16Float = 10;                    // DXGI_FORMAT_R16G16B16A16_FLOAT
        private const int FormatBgra8 = 87;                          // DXGI_FORMAT_B8G8R8A8_UNORM
        private const int FormatBgra8Srgb = 91;                      // DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
        private const int ColorSpaceHdr10 = 12;                      // DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020
        private const int MinGridWidth = 96, MinGridHeight = 48;     // smallest mip we read

        private static Guid IID_Factory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static Guid IID_Output1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static Guid IID_Output5 = new Guid("80A07424-AB52-42EB-833C-0C42FD282D98");
        private static Guid IID_Output6 = new Guid("068346e8-aaec-4b84-add7-137f513f77a1");
        private static Guid IID_Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        private readonly object _gate = new object();   // Capture runs on the stream thread, Dispose on the UI thread
        private readonly string _deviceName;            // GDI name of the monitor, e.g. \\.\DISPLAY1
        private readonly int _paperWhiteCfg;            // config HdrPaperWhiteNits; 0 = ask Windows
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _retryAt;
        private bool _disposed;
        private string _lastError;

        private IntPtr _device, _context, _dupl, _mipTex, _mipView, _staging;
        private IntPtr _detail;         // CPU-readable texture for Detail(); made when first asked for
        private int _srcW, _srcH;       // desktop size in pixels
        private uint _level;            // mip level we read
        private uint _detailLevel;      // mip level Detail() reads: the smallest that is at least DetailWidth x DetailHeight
        private int _detailW, _detailH;
        private string _detailError;
        private int _format;            // pixel format of the textures above; 0 = not created yet
        private bool _hdrOutput;        // Windows has HDR switched on for this display
        private bool _float;            // frames are 16-bit float scRGB (HDR), not 8-bit BGRA
        private double _nitsScale;      // scRGB value -> multiples of paper white
        private short[] _row;           // one mapped row of float16 texels
        private static byte[] _srgb;    // linear 0..1 (4096 steps) -> sRGB byte

        // Context and duplication methods used every frame.
        private AcquireNextFrameFn _acquire;
        private ReleaseFrameFn _releaseFrame;
        private CopySubresourceRegionFn _copyRegion;
        private GenerateMipsFn _generateMips;
        private MapFn _map;
        private UnmapFn _unmap;

public DxgiCapture(int monitorIndex, int hdrPaperWhiteNits)
        {
            _deviceName = MonitorAt(monitorIndex).DeviceName;
            _paperWhiteCfg = hdrPaperWhiteNits;
            try
            {
                Open();
                WaitForPicture();
            }
            catch
            {
                Close();
                throw;
            }
        }

        public override void Capture()
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_dupl == IntPtr.Zero)
                {
                    // Lost (mode change, HDR toggle, fullscreen switch, UAC desktop). Keep the last
                    // grid on the strip and try to reopen a few times a second.
                    if (_clock.ElapsedMilliseconds < _retryAt) return;
                    _retryAt = _clock.ElapsedMilliseconds + 300;
                    try
                    {
                        Open();
                        WaitForPicture();
                        Log.Write("Capture restored: " + Description);
                        _lastError = null;
                    }
                    catch (Exception ex)
                    {
                        Close();
                        if (ex.Message != _lastError) Log.Write("Capture reopen failed: " + ex.Message + " (retrying)");
                        _lastError = ex.Message;
                        return;
                    }
                }
                Grab(0);
            }
        }

        // A new duplication delivers the whole desktop once, a moment after it starts. Wait for it:
        // on a still desktop no second frame follows, and the grid would stay black.
        private void WaitForPicture()
        {
            long until = _clock.ElapsedMilliseconds + 1000;
            while (_dupl != IntPtr.Zero && !Grab(100) && _clock.ElapsedMilliseconds < until) { }
        }

        public override void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                Close();
            }
        }

        // The frame the last Capture() read, from a larger mip of the same texture: the GPU has
        // built it already, so the cost is the copy to the CPU (8 MB for 1920x1080).
        public override bool Detail(ref byte[] bits, out int width, out int height)
        {
            lock (_gate)
            {
                width = _detailW;
                height = _detailH;
                if (_disposed || _dupl == IntPtr.Zero || _format == 0) return false;   // no frame yet, or the capture is being reopened
                try
                {
                    if (_detail == IntPtr.Zero)
                    {
                        var sd = new Texture2DDesc
                        {
                            Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                            Format = _format == FormatBgra8 ? FormatBgra8Srgb : _format, SampleCount = 1,
                            Usage = 3,                 // D3D11_USAGE_STAGING
                            CpuAccessFlags = 0x20000,  // D3D11_CPU_ACCESS_READ
                        };
                        Check(Fn<CreateTexture2DFn>(_device, 5)(_device, ref sd, IntPtr.Zero, out _detail), "CreateTexture2D (detail)");
                    }
                    if (bits == null || bits.Length != width * height * 4) bits = new byte[width * height * 4];
                    byte[] target = bits;
                    int w = width, h = height;
                    _copyRegion(_context, _detail, 0, 0, 0, 0, _mipTex, _detailLevel, IntPtr.Zero);
                    Check(_map(_context, _detail, 0, 1 /* D3D11_MAP_READ */, 0, out Mapped mapped), "Map (detail)");
                    try
                    {
                        if (_float)
                        {
                            // Tone mapping two million texels takes a while on one core: rows are shared out.
                            double scale = _nitsScale;
                            System.Threading.Tasks.Parallel.For(0, h, () => new short[w * 4], (y, loop, row) =>
                            {
                                Marshal.Copy(IntPtr.Add(mapped.Data, y * mapped.RowPitch), row, 0, w * 4);
                                ToneMapRow(row, target, y * w * 4, w, scale);
                                return row;
                            }, row => { });
                        }
                        else
                            for (int y = 0; y < h; y++)
                                Marshal.Copy(IntPtr.Add(mapped.Data, y * mapped.RowPitch), target, y * w * 4, w * 4);   // already BGRA sRGB bytes
                    }
                    finally { _unmap(_context, _detail, 0); }
                    _detailError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    if (ex.Message != _detailError) Log.Write("Sharp picture: " + ex.Message);
                    _detailError = ex.Message;
                    Free(ref _detail);
                    return false;
                }
            }
        }

        public override void DropDetail()
        {
            lock (_gate) Free(ref _detail);
        }

        // ---- setup ----

        private void Open()
        {
            IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, o6 = IntPtr.Zero, o5 = IntPtr.Zero, o1 = IntPtr.Zero;
            try
            {
                Check(CreateDXGIFactory1(ref IID_Factory1, out factory), "CreateDXGIFactory1");

                // The output (monitor) and the adapter (GPU) that drives it. Duplication only works
                // from a device created on that adapter.
                var desc = new OutputDesc();
                for (uint a = 0; output == IntPtr.Zero; a++)
                {
                    if (Fn<EnumFn>(factory, 12)(factory, a, out adapter) < 0) break;   // IDXGIFactory1::EnumAdapters1
                    for (uint o = 0; ; o++)
                    {
                        if (Fn<EnumFn>(adapter, 7)(adapter, o, out IntPtr candidate) < 0) break;   // IDXGIAdapter::EnumOutputs
                        if (Fn<GetOutputDescFn>(candidate, 7)(candidate, out desc) >= 0 &&          // IDXGIOutput::GetDesc
                            string.Equals(desc.DeviceName, _deviceName, StringComparison.OrdinalIgnoreCase))
                        {
                            output = candidate;
                            break;
                        }
                        Marshal.Release(candidate);
                    }
                    if (output == IntPtr.Zero) { Marshal.Release(adapter); adapter = IntPtr.Zero; }
                }
                if (output == IntPtr.Zero) throw new Exception("no DXGI output for " + _deviceName);
                if (desc.Rotation > 1) throw new Exception("rotated displays are not supported");

                Check(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out _device, out _, out _context), "D3D11CreateDevice");

                // HDR on this output? (IDXGIOutput6, Windows 10 1803+.)
                bool hdr = false;
                if (Marshal.QueryInterface(output, ref IID_Output6, out o6) >= 0)
                {
                    IntPtr buf = Marshal.AllocHGlobal(256);   // DXGI_OUTPUT_DESC1
                    try
                    {
                        if (Fn<GetRawFn>(o6, 27)(o6, buf) >= 0)                               // IDXGIOutput6::GetDesc1
                            hdr = Marshal.ReadInt32(buf, 88 + IntPtr.Size + 4) == ColorSpaceHdr10;   // .ColorSpace
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }

                // DuplicateOutput1 lets us ask for the float format an HDR desktop is composed in.
                // The older DuplicateOutput always hands back 8-bit BGRA, with HDR clipped by Windows.
                int hr = -1;
                if (Marshal.QueryInterface(output, ref IID_Output5, out o5) >= 0)
                {
                    var formats = hdr ? new[] { FormatRgba16Float, FormatBgra8 } : new[] { FormatBgra8 };
                    hr = Fn<DuplicateOutput1Fn>(o5, 26)(o5, _device, 0, (uint)formats.Length, formats, out _dupl);   // IDXGIOutput5::DuplicateOutput1
                }
                if (hr < 0)
                {
                    Check(Marshal.QueryInterface(output, ref IID_Output1, out o1), "IDXGIOutput1");
                    Check(Fn<DuplicateOutputFn>(o1, 22)(o1, _device, out _dupl), "DuplicateOutput");                  // IDXGIOutput1::DuplicateOutput
                }

                Fn<GetDuplDescFn>(_dupl, 7)(_dupl, out DuplDesc dd);                         // IDXGIOutputDuplication::GetDesc
                _hdrOutput = hdr;
                _srcW = dd.Width;
                _srcH = dd.Height;
                _format = 0;   // textures are made on the first frame, in the format that frame really has

                // We read the smallest mip that is still at least MinGridWidth x MinGridHeight.
                _level = 0;
                while ((_srcW >> (int)(_level + 1)) >= MinGridWidth && (_srcH >> (int)(_level + 1)) >= MinGridHeight) _level++;
                _detailLevel = 0;
                while (_detailLevel < _level && (_srcW >> (int)(_detailLevel + 1)) >= DetailWidth && (_srcH >> (int)(_detailLevel + 1)) >= DetailHeight) _detailLevel++;
                _detailW = Math.Max(1, _srcW >> (int)_detailLevel);
                _detailH = Math.Max(1, _srcH >> (int)_detailLevel);
                int w = Math.Max(1, _srcW >> (int)_level), h = Math.Max(1, _srcH >> (int)_level);
                if (w != _w || h != _h || _bits == null)
                {
                    var bits = new byte[w * h * 4];
                    for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;
                    _bits = bits; _w = w; _h = h;
                }
                Aspect = (double)_srcW / _srcH;
                Description = "DXGI " + _srcW + "x" + _srcH + ", grid " + w + "x" + h + " (no frame yet)";

                _acquire = Fn<AcquireNextFrameFn>(_dupl, 8);           // IDXGIOutputDuplication::AcquireNextFrame
                _releaseFrame = Fn<ReleaseFrameFn>(_dupl, 14);         // IDXGIOutputDuplication::ReleaseFrame
                _map = Fn<MapFn>(_context, 14);                        // ID3D11DeviceContext::Map
                _unmap = Fn<UnmapFn>(_context, 15);                    // ID3D11DeviceContext::Unmap
                _copyRegion = Fn<CopySubresourceRegionFn>(_context, 46);   // ID3D11DeviceContext::CopySubresourceRegion
                _generateMips = Fn<GenerateMipsFn>(_context, 54);      // ID3D11DeviceContext::GenerateMips
            }
            finally
            {
                foreach (var p in new[] { o1, o5, o6, output, adapter, factory })
                    if (p != IntPtr.Zero) Marshal.Release(p);
            }
        }

        // Our copy of the desktop with a mip chain the GPU can fill, and the small CPU-readable
        // texture one mip is copied to. Made for the format of the frames that actually arrive: the
        // duplication's own description names the display mode, which is not always that format.
        private void CreateTargets(int format)
        {
            if (format != FormatRgba16Float && format != FormatBgra8)
                throw new Exception("unsupported desktop format " + format);
            Free(ref _detail);
            Free(ref _staging);
            Free(ref _mipView);
            Free(ref _mipTex);
            _format = 0;

            // 8-bit frames go into sRGB-typed textures (same bytes, same family, so the copy is legal):
            // the GPU then decodes, averages in linear light and re-encodes while it builds the mips.
            // Float frames are linear already. Either way a zone reads as the light that part of the
            // screen really emits, and SDR and HDR output give the strip the same brightness.
            int own = format == FormatBgra8 ? FormatBgra8Srgb : format;
            var td = new Texture2DDesc
            {
                Width = _srcW, Height = _srcH, MipLevels = 0, ArraySize = 1, Format = own, SampleCount = 1,
                Usage = 0,                 // D3D11_USAGE_DEFAULT
                BindFlags = 0x8 | 0x20,    // SHADER_RESOURCE | RENDER_TARGET, both needed for GenerateMips
                MiscFlags = 0x1,           // D3D11_RESOURCE_MISC_GENERATE_MIPS
            };
            Check(Fn<CreateTexture2DFn>(_device, 5)(_device, ref td, IntPtr.Zero, out _mipTex), "CreateTexture2D");          // ID3D11Device::CreateTexture2D
            Check(Fn<CreateViewFn>(_device, 7)(_device, _mipTex, IntPtr.Zero, out _mipView), "CreateShaderResourceView");     // ID3D11Device::CreateShaderResourceView
            var sd = new Texture2DDesc
            {
                Width = _w, Height = _h, MipLevels = 1, ArraySize = 1, Format = own, SampleCount = 1,
                Usage = 3,                 // D3D11_USAGE_STAGING
                CpuAccessFlags = 0x20000,  // D3D11_CPU_ACCESS_READ
            };
            Check(Fn<CreateTexture2DFn>(_device, 5)(_device, ref sd, IntPtr.Zero, out _staging), "CreateTexture2D (staging)");
            _format = format;

            _float = format == FormatRgba16Float;
            _row = _float ? new short[_w * 4] : null;
            string mode = "SDR";
            if (_float)
            {
                double white = _paperWhiteCfg > 0 ? _paperWhiteCfg : SdrWhiteNits(_deviceName);
                bool asked = white > 0 && _paperWhiteCfg <= 0;
                if (white <= 0) white = 200;   // Windows did not say: the usual HDR reference white
                _nitsScale = 80.0 / white;
                mode = "HDR, paper white " + Math.Round(white) + " nits" + (_paperWhiteCfg > 0 ? " (config)" : asked ? " (Windows)" : " (default)");
            }
            else if (_hdrOutput) mode = "HDR read as 8-bit (Windows clips highlights)";
            Description = "DXGI " + _srcW + "x" + _srcH + " " + mode + ", grid " + _w + "x" + _h;
        }

        private void Close()
        {
            _format = 0;
            Free(ref _detail);
            Free(ref _staging);
            Free(ref _mipView);
            Free(ref _mipTex);
            Free(ref _dupl);
            Free(ref _context);
            Free(ref _device);
        }

        private static void Free(ref IntPtr p)
        {
            if (p != IntPtr.Zero) Marshal.Release(p);
            p = IntPtr.Zero;
        }

        // ---- per frame ----

        // Reads the newest desktop frame into the grid and returns true. No new picture within
        // timeoutMs: returns false and the grid keeps its contents (a still desktop produces no frames).
        private bool Grab(uint timeoutMs)
        {
            IntPtr resource;
            for (int attempt = 0; ; attempt++)
            {
                int hr = _acquire(_dupl, attempt == 0 ? timeoutMs : 0, out FrameInfo info, out resource);
                if (hr == WaitTimeout) return false;
                if (hr < 0)
                {
                    // ACCESS_LOST and device removal both end this duplication: rebuild from scratch.
                    Log.Write("Capture lost (0x" + hr.ToString("X8") + "), reopening");
                    Close();
                    _retryAt = _clock.ElapsedMilliseconds + 100;
                    return false;
                }
                if (info.LastPresentTime != 0) break;

                // A frame with no present time is a mouse-pointer update (or the empty first frame of
                // a new duplication). Its texture is not a current picture: black or several frames
                // old. Drop it and look once more for a real frame behind it.
                Marshal.Release(resource);
                _releaseFrame(_dupl);
                if (attempt == 3) return false;
            }

            IntPtr texture = IntPtr.Zero;
            try
            {
                Check(Marshal.QueryInterface(resource, ref IID_Texture2D, out texture), "frame texture");
                Fn<GetTextureDescFn>(texture, 10)(texture, out Texture2DDesc frame);   // ID3D11Texture2D::GetDesc
                if (frame.Width != _srcW || frame.Height != _srcH)
                    throw new Exception("frame is " + frame.Width + "x" + frame.Height + ", expected " + _srcW + "x" + _srcH);
                if (frame.Format != _format) CreateTargets(frame.Format);
                _copyRegion(_context, _mipTex, 0, 0, 0, 0, texture, 0, IntPtr.Zero);
            }
            finally
            {
                if (texture != IntPtr.Zero) Marshal.Release(texture);
                Marshal.Release(resource);
                _releaseFrame(_dupl);   // hand the frame back before the slower steps
            }

            _generateMips(_context, _mipView);
            _copyRegion(_context, _staging, 0, 0, 0, 0, _mipTex, _level, IntPtr.Zero);
            Check(_map(_context, _staging, 0, 1 /* D3D11_MAP_READ */, 0, out Mapped mapped), "Map");
            try
            {
                for (int y = 0; y < _h; y++)
                {
                    IntPtr src = IntPtr.Add(mapped.Data, y * mapped.RowPitch);
                    if (_float)
                    {
                        Marshal.Copy(src, _row, 0, _w * 4);
                        ToneMapRow(_row, _bits, y * _w * 4, _w, _nitsScale);
                    }
                    else Marshal.Copy(src, _bits, y * _w * 4, _w * 4);   // already BGRA sRGB bytes
                }
            }
            finally { _unmap(_context, _staging, 0); }
            return true;
        }

        // ---- HDR tone mapping ----

        private const double Knee = 0.8;   // share of full output where highlight compression starts

        // One row of float16 RGBA scRGB texels -> BGRA sRGB bytes.
        //   1. Scale so paper white (the SDR white level Windows uses on this HDR display) is 1.0.
        //      SDR windows, the desktop and SDR video then come out as they would without HDR.
        //   2. Compress luminance above the knee towards 1.0, keeping the colour: a 1000-nit sky
        //      stays blue instead of clipping to white.
        //   3. Scale down a colour that still has a channel above 1.0 (a saturated highlight), which
        //      keeps its hue and saturation, then encode as sRGB.
        // Colours outside sRGB (negative scRGB values) are clipped to the sRGB gamut edge.
        internal static void ToneMapRow(short[] row, byte[] bits, int offset, int width, double nitsScale)
        {
            if (_srgb == null) _srgb = BuildSrgbTable();
            for (int x = 0, i = 0, o = offset; x < width; x++, i += 4, o += 4)
            {
                double r = HalfToDouble(row[i]) * nitsScale;
                double g = HalfToDouble(row[i + 1]) * nitsScale;
                double b = HalfToDouble(row[i + 2]) * nitsScale;
                if (!(r > 0)) r = 0;   // also catches NaN
                if (!(g > 0)) g = 0;
                if (!(b > 0)) b = 0;

                double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                if (lum > Knee)
                {
                    double over = lum - Knee;
                    double k = (Knee + over / (1 + over / (1 - Knee))) / lum;   // new luminance approaches 1.0, never reaches it
                    r *= k; g *= k; b *= k;
                }
                double max = r > g ? (r > b ? r : b) : (g > b ? g : b);
                if (max > 1) { r /= max; g /= max; b /= max; }
                bits[o] = _srgb[Math.Min(4096, (int)(b * 4096 + 0.5))];
                bits[o + 1] = _srgb[Math.Min(4096, (int)(g * 4096 + 0.5))];
                bits[o + 2] = _srgb[Math.Min(4096, (int)(r * 4096 + 0.5))];
                bits[o + 3] = 255;
            }
        }

        private static byte[] BuildSrgbTable()
        {
            var t = new byte[4097];
            for (int i = 0; i <= 4096; i++)
            {
                double v = i / 4096.0;
                double s = v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;
                t[i] = (byte)(s * 255 + 0.5);
            }
            return t;
        }

        // IEEE 754 half precision -> double. Infinity becomes a large finite value.
        internal static double HalfToDouble(short half)
        {
            int h = half & 0xFFFF;
            int exp = (h >> 10) & 0x1F, man = h & 0x3FF;
            double v;
            if (exp == 0) v = man * (1.0 / 16777216);                       // subnormal: man * 2^-24
            else if (exp == 31) v = man == 0 ? 65504 : double.NaN;
            else v = (1 + man * (1.0 / 1024)) * Pow2[exp];
            return (h & 0x8000) != 0 ? -v : v;
        }

        private static readonly double[] Pow2 = BuildPow2();

        private static double[] BuildPow2()
        {
            var p = new double[31];
            for (int e = 0; e < 31; e++) p[e] = Math.Pow(2, e - 15);
            return p;
        }

        // The SDR white level Windows uses on an HDR display (Settings -> Display -> HDR ->
        // "SDR content brightness"), in nits. 0 when Windows does not report it.
        private static double SdrWhiteNits(string gdiName)
        {
            const int PathSize = 72, ModeSize = 64;   // DISPLAYCONFIG_PATH_INFO, DISPLAYCONFIG_MODE_INFO
            const uint OnlyActivePaths = 2;
            if (GetDisplayConfigBufferSizes(OnlyActivePaths, out uint paths, out uint modes) != 0 || paths == 0) return 0;
            IntPtr pathBuf = Marshal.AllocHGlobal((int)paths * PathSize);
            IntPtr modeBuf = Marshal.AllocHGlobal(Math.Max(1, (int)modes) * ModeSize);
            IntPtr req = Marshal.AllocHGlobal(128);
            try
            {
                if (QueryDisplayConfig(OnlyActivePaths, ref paths, pathBuf, ref modes, modeBuf, IntPtr.Zero) != 0) return 0;
                for (int i = 0; i < paths; i++)
                {
                    IntPtr p = IntPtr.Add(pathBuf, i * PathSize);

                    // Which GDI display is this path's source? (DISPLAYCONFIG_SOURCE_DEVICE_NAME)
                    Request(req, 1, 84, Marshal.ReadInt64(p, 0), Marshal.ReadInt32(p, 8));
                    if (DisplayConfigGetDeviceInfo(req) != 0) continue;
                    string name = Marshal.PtrToStringUni(IntPtr.Add(req, 20));
                    if (!string.Equals(name, gdiName, StringComparison.OrdinalIgnoreCase)) continue;

                    // Its target's SDR white level, in thousandths of 80 nits. (DISPLAYCONFIG_SDR_WHITE_LEVEL)
                    Request(req, 11, 24, Marshal.ReadInt64(p, 20), Marshal.ReadInt32(p, 28));
                    if (DisplayConfigGetDeviceInfo(req) != 0) return 0;
                    return Marshal.ReadInt32(req, 20) / 1000.0 * 80.0;
                }
                return 0;
            }
            finally
            {
                Marshal.FreeHGlobal(req);
                Marshal.FreeHGlobal(modeBuf);
                Marshal.FreeHGlobal(pathBuf);
            }
        }

        // Fills a DISPLAYCONFIG_DEVICE_INFO_HEADER {type, size, adapter LUID, id}; the rest is zeroed.
        private static void Request(IntPtr req, int type, int size, long adapter, int id)
        {
            for (int i = 0; i < 128; i += 8) Marshal.WriteInt64(req, i, 0);
            Marshal.WriteInt32(req, 0, type);
            Marshal.WriteInt32(req, 4, size);
            Marshal.WriteInt64(req, 8, adapter);
            Marshal.WriteInt32(req, 16, id);
        }

        // ---- interop ----

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new Exception(what + " failed (0x" + hr.ToString("X8") + ")");
        }

        // The method in vtable slot `slot` of COM object `obj`, as a delegate.
        private static T Fn<T>(IntPtr obj, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumFn(IntPtr self, uint index, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOutputDescFn(IntPtr self, out OutputDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRawFn(IntPtr self, IntPtr buffer);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutputFn(IntPtr self, IntPtr device, out IntPtr duplication);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutput1Fn(IntPtr self, IntPtr device, uint flags, uint formatCount, int[] formats, out IntPtr duplication);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetDuplDescFn(IntPtr self, out DuplDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireNextFrameFn(IntPtr self, uint timeoutMs, out FrameInfo info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrameFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture2DFn(IntPtr self, ref Texture2DDesc desc, IntPtr initialData, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetTextureDescFn(IntPtr self, out Texture2DDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateViewFn(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopySubresourceRegionFn(IntPtr self, IntPtr dst, uint dstSubresource, uint x, uint y, uint z, IntPtr src, uint srcSubresource, IntPtr box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GenerateMipsFn(IntPtr self, IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapFn(IntPtr self, IntPtr resource, uint subresource, int mapType, uint flags, out Mapped mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapFn(IntPtr self, IntPtr resource, uint subresource);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OutputDesc   // DXGI_OUTPUT_DESC
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom;
            public int AttachedToDesktop;
            public int Rotation;    // 1 = not rotated
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DuplDesc   // DXGI_OUTDUPL_DESC
        {
            public int Width, Height, RefreshNumerator, RefreshDenominator, Format, ScanlineOrdering, Scaling;
            public int Rotation;
            public int DesktopImageInSystemMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FrameInfo   // DXGI_OUTDUPL_FRAME_INFO
        {
            public long LastPresentTime, LastMouseUpdateTime;
            public int AccumulatedFrames, RectsCoalesced, ProtectedContentMaskedOut;
            public int PointerX, PointerY, PointerVisible;
            public int TotalMetadataBufferSize, PointerShapeBufferSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Texture2DDesc   // D3D11_TEXTURE2D_DESC
        {
            public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
            public int Usage, BindFlags, CpuAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Mapped   // D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr Data;
            public int RowPitch, DepthPitch;
        }

        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);
        [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, IntPtr pathBuf, ref uint modes, IntPtr modeBuf, IntPtr topology);
        [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(IntPtr request);
    }
}
