using System;
using System.Runtime.InteropServices;

namespace ScreenAura
{
    // Reads sound through WASAPI in shared mode: either what the PC is playing (loopback of the
    // default output device) or the default microphone. Samples are only held in memory for the
    // light show; nothing is stored or sent anywhere.
    internal sealed class AudioCapture : IDisposable
    {
        public readonly int SampleRate;
        public readonly string Description;

        private IAudioClient _client;
        private IAudioCaptureClient _capture;
        private readonly int _channels;
        private readonly int _kind;        // 0 = float32, 1 = int16, 2 = int32
        private float[] _floats = new float[0];
        private short[] _shorts = new short[0];
        private int[] _ints = new int[0];

        private const int Loopback = 0x00020000;   // AUDCLNT_STREAMFLAGS_LOOPBACK
        private const int Silent = 2;              // AUDCLNT_BUFFERFLAGS_SILENT

        // Throws when there is no such device or its format cannot be read.
        public AudioCapture(bool microphone)
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice device = null;
            IntPtr format = IntPtr.Zero;
            try
            {
                Check(enumerator.GetDefaultAudioEndpoint(microphone ? 1 : 0, 0, out device), microphone ? "no microphone" : "no sound output");
                var iid = typeof(IAudioClient).GUID;
                Check(device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object client), "open the device");
                _client = (IAudioClient)client;
                Check(_client.GetMixFormat(out format), "read the sound format");

                int tag = (ushort)Marshal.ReadInt16(format, 0);
                _channels = Marshal.ReadInt16(format, 2);
                SampleRate = Marshal.ReadInt32(format, 4);
                int bits = Marshal.ReadInt16(format, 14);
                int extra = Marshal.ReadInt16(format, 16);
                if (tag == 0xFFFE && extra >= 22) tag = Marshal.ReadInt32(format, 24);   // WAVEFORMATEXTENSIBLE: first part of SubFormat
                if (tag == 3 && bits == 32) _kind = 0;
                else if (tag == 1 && bits == 16) _kind = 1;
                else if (tag == 1 && bits == 32) _kind = 2;
                else throw new NotSupportedException("sound format " + tag + "/" + bits + " bit is not supported");
                if (_channels < 1 || SampleRate < 8000) throw new NotSupportedException("unusable sound format");

                // 200 ms buffer, in 100 ns units. The stream loop reads it every frame.
                Check(_client.Initialize(0, microphone ? 0 : Loopback, 2000000, 0, format, IntPtr.Zero), "start listening");
                var captureId = typeof(IAudioCaptureClient).GUID;
                Check(_client.GetService(ref captureId, out object capture), "start listening");
                _capture = (IAudioCaptureClient)capture;
                Check(_client.Start(), "start listening");
                Description = (microphone ? "microphone" : "PC sound") + ", " + SampleRate + " Hz, " + _channels + " channel(s)";
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new InvalidOperationException("Cannot " + what + " (0x" + hr.ToString("X8") + ")");
        }

        // Appends the sound that arrived since the last call to `ring`, mixed down to mono, moving
        // `head` on (it wraps). Returns the number of samples added, or -1 when the device is gone.
        public int Read(float[] ring, ref int head)
        {
            if (_capture == null) return -1;
            int total = 0;
            while (true)
            {
                if (_capture.GetNextPacketSize(out uint frames) < 0) return -1;
                if (frames == 0) return total;
                if (_capture.GetBuffer(out IntPtr data, out frames, out uint flags, out _, out _) < 0) return -1;
                int count = (int)frames, values = count * _channels;
                try
                {
                    if ((flags & Silent) != 0)
                    {
                        for (int i = 0; i < count; i++) { ring[head] = 0; if (++head == ring.Length) head = 0; }
                    }
                    else if (_kind == 0)
                    {
                        if (_floats.Length < values) _floats = new float[values];
                        Marshal.Copy(data, _floats, 0, values);
                        for (int i = 0, at = 0; i < count; i++)
                        {
                            float sum = 0;
                            for (int c = 0; c < _channels; c++) sum += _floats[at++];
                            ring[head] = sum / _channels;
                            if (++head == ring.Length) head = 0;
                        }
                    }
                    else if (_kind == 1)
                    {
                        if (_shorts.Length < values) _shorts = new short[values];
                        Marshal.Copy(data, _shorts, 0, values);
                        for (int i = 0, at = 0; i < count; i++)
                        {
                            float sum = 0;
                            for (int c = 0; c < _channels; c++) sum += _shorts[at++];
                            ring[head] = sum / _channels / 32768f;
                            if (++head == ring.Length) head = 0;
                        }
                    }
                    else
                    {
                        if (_ints.Length < values) _ints = new int[values];
                        Marshal.Copy(data, _ints, 0, values);
                        for (int i = 0, at = 0; i < count; i++)
                        {
                            double sum = 0;
                            for (int c = 0; c < _channels; c++) sum += _ints[at++];
                            ring[head] = (float)(sum / _channels / 2147483648.0);
                            if (++head == ring.Length) head = 0;
                        }
                    }
                }
                finally { _capture.ReleaseBuffer(frames); }
                total += count;
            }
        }

        public void Dispose()
        {
            try { _client?.Stop(); } catch { }
            if (_capture != null) { Marshal.ReleaseComObject(_capture); _capture = null; }
            if (_client != null) { Marshal.ReleaseComObject(_client); _client = null; }
        }

        // ---- the WASAPI interfaces used above, methods in vtable order ----
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }
    }
}
