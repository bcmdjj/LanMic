using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace LanMicReceiver
{
    /// <summary>输出后端的统一接口（WASAPI 主用，waveOut 回退）。</summary>
    internal interface IAudioOut : IDisposable
    {
        string Backend { get; }
        long FrameCount { get; }
        long Underruns { get; }
        long WriteErrors { get; }
        int GainDb { get; }
        bool Muted { get; set; }
        void SetGainDb(int db);
        void Open();
        void Close();
    }

    /// <summary>
    /// WASAPI 共享模式 + 事件驱动输出。相比 winmm waveOut 少了 40–60ms 的内核排队，
    /// 输出侧延迟只剩一个设备周期（通常 10ms）。设备混音格式常见是 48k float32 立体声，
    /// 这里把混音器输出的 44.1k 单声道重采样并铺到各声道。
    /// </summary>
    internal sealed class WasapiPlayer : IAudioOut
    {
        // ---- COM 常量 ----
        private const int CLSCTX_ALL = 23;
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        private const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        private readonly Mixer _mixer;
        private int _deviceRate = 48000;
        private int _channels = 2;
        private bool _isFloat = true;
        private int _bits = 32;
        private int _bufFrames = 480;

        private Thread _thread;
        private volatile bool _run;
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private volatile string _initError;

        private short[] _mono = new short[4096];
        private short[] _res = new short[4096];
        private float[] _fBuf = new float[8192];
        private short[] _sBuf = new short[8192];
        private SincResampler _rs;

        public long FrameCount;
        public long Underruns;
        public long WriteErrors;

        public volatile int GainDb = 0;
        public volatile bool Muted;
        private float _gain = 1f;

        public string Backend
        {
            get { return "WASAPI " + _deviceRate + "Hz/" + _channels + "ch"; }
        }

        int IAudioOut.GainDb { get { return GainDb; } }
        bool IAudioOut.Muted { get { return Muted; } set { Muted = value; } }
        long IAudioOut.FrameCount { get { return FrameCount; } }
        long IAudioOut.Underruns { get { return Underruns; } }
        long IAudioOut.WriteErrors { get { return WriteErrors; } }

        public WasapiPlayer(Mixer mixer)
        {
            _mixer = mixer;
        }

        public void SetGainDb(int db)
        {
            if (db < -20) db = -20;
            if (db > 30) db = 30;
            GainDb = db;
            _gain = (float)Math.Pow(10.0, db / 20.0);
        }

        public void Open()
        {
            _run = true;
            _ready.Reset();
            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Priority = ThreadPriority.Highest;
            _thread.Start();

            if (!_ready.Wait(5000))
            {
                _run = false;
                throw new Exception("WASAPI 初始化超时");
            }
            if (_initError != null)
            {
                _run = false;
                throw new Exception(_initError);
            }
        }

        private void Run()
        {
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IntPtr hEvent = IntPtr.Zero;
            bool com = false;

            try
            {
                CoInitializeEx(IntPtr.Zero, 0);   // MTA：COM 对象在创建线程上使用
                com = true;

                IMMDeviceEnumerator en = (IMMDeviceEnumerator)(new MMDeviceEnumerator());
                IMMDevice dev;
                int hr = en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out dev);
                if (hr != 0) throw new Exception("GetDefaultAudioEndpoint 失败 0x" + hr.ToString("X8"));

                Guid iidClient = typeof(IAudioClient).GUID;
                object o;
                hr = dev.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out o);
                if (hr != 0) throw new Exception("Activate(IAudioClient) 失败 0x" + hr.ToString("X8"));
                client = (IAudioClient)o;

                IntPtr pFormat;
                hr = client.GetMixFormat(out pFormat);
                if (hr != 0) throw new Exception("GetMixFormat 失败 0x" + hr.ToString("X8"));

                WAVEFORMATEX wf = (WAVEFORMATEX)Marshal.PtrToStructure(pFormat, typeof(WAVEFORMATEX));
                _channels = wf.nChannels;
                _deviceRate = (int)wf.nSamplesPerSec;
                _bits = wf.wBitsPerSample;
                _isFloat = wf.wFormatTag == 3;
                if (wf.wFormatTag == 0xFFFE)
                {
                    WAVEFORMATEXTENSIBLE we = (WAVEFORMATEXTENSIBLE)Marshal.PtrToStructure(pFormat, typeof(WAVEFORMATEXTENSIBLE));
                    _isFloat = we.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                    if (we.wValidBitsPerSample > 0) _bits = we.wValidBitsPerSample;
                }
                if (!_isFloat && _bits != 16)
                    throw new Exception("设备混音格式不支持（" + _bits + "bit " + (_isFloat ? "float" : "pcm") + "），已回退");

                hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                                       0, 0, pFormat, IntPtr.Zero);
                if (hr != 0) throw new Exception("Initialize 失败 0x" + hr.ToString("X8"));

                int frames;
                hr = client.GetBufferSize(out frames);
                if (hr != 0) throw new Exception("GetBufferSize 失败 0x" + hr.ToString("X8"));
                _bufFrames = frames;

                Guid iidRender = typeof(IAudioRenderClient).GUID;
                object ro;
                hr = client.GetService(ref iidRender, out ro);
                if (hr != 0) throw new Exception("GetService(IAudioRenderClient) 失败 0x" + hr.ToString("X8"));
                render = (IAudioRenderClient)ro;

                hEvent = CreateEvent(IntPtr.Zero, false, false, null);
                if (hEvent == IntPtr.Zero) throw new Exception("CreateEvent 失败");
                hr = client.SetEventHandle(hEvent);
                if (hr != 0) throw new Exception("SetEventHandle 失败 0x" + hr.ToString("X8"));

                hr = client.Start();
                if (hr != 0) throw new Exception("Start 失败 0x" + hr.ToString("X8"));

                _rs = new SincResampler(Mixer.OutputRate, _deviceRate);
                _initError = null;
                _ready.Set();

                while (_run)
                {
                    if (WaitForSingleObject(hEvent, 500) != 0) continue;
                    if (!_run) break;

                    int pad;
                    if (client.GetCurrentPadding(out pad) != 0) continue;
                    int avail = _bufFrames - pad;
                    if (avail <= 0) continue;

                    int need = (int)Math.Round((double)avail * Mixer.OutputRate / _deviceRate);
                    if (need < 1) need = 1;
                    if (_mono.Length < need) _mono = new short[need * 2];

                    bool ok = _mixer.Fill(_mono, need);
                    if (!ok)
                    {
                        Underruns++;
                        Array.Clear(_mono, 0, need);
                    }
                    if (Muted) Array.Clear(_mono, 0, need);

                    if (_res.Length < avail) _res = new short[avail * 2];
                    _rs.Push(_mono, 0, need);
                    _rs.Produce(_res, 0, avail);

                    IntPtr ptr;
                    int hr2 = render.GetBuffer(avail, out ptr);
                    if (hr2 != 0 || ptr == IntPtr.Zero) { WriteErrors++; continue; }

                    float g = _gain;
                    if (_isFloat)
                    {
                        int total = avail * _channels;
                        if (_fBuf.Length < total) _fBuf = new float[total * 2];
                        for (int i = 0; i < avail; i++)
                        {
                            float v = _res[i] / 32768f * g;
                            if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                            for (int c = 0; c < _channels; c++) _fBuf[i * _channels + c] = v;
                        }
                        Marshal.Copy(_fBuf, 0, ptr, total);
                    }
                    else
                    {
                        int total = avail * _channels;
                        if (_sBuf.Length < total) _sBuf = new short[total * 2];
                        for (int i = 0; i < avail; i++)
                        {
                            float v = _res[i] * g;
                            if (v > 32767f) v = 32767f; else if (v < -32768f) v = -32768f;
                            short sv = (short)v;
                            for (int c = 0; c < _channels; c++) _sBuf[i * _channels + c] = sv;
                        }
                        Marshal.Copy(_sBuf, 0, ptr, total);
                    }

                    hr2 = render.ReleaseBuffer(avail, 0);
                    if (hr2 != 0) WriteErrors++; else FrameCount++;
                }
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
            }
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                try { if (hEvent != IntPtr.Zero) CloseHandle(hEvent); } catch { }
                if (render != null && Marshal.IsComObject(render)) { try { Marshal.ReleaseComObject(render); } catch { } }
                if (client != null && Marshal.IsComObject(client)) { try { Marshal.ReleaseComObject(client); } catch { } }
                if (com) { try { CoUninitialize(); } catch { } }
                _ready.Set();
            }
        }

        public void Close()
        {
            _run = false;
            Thread t = _thread;
            _thread = null;
            if (t != null && t.IsAlive) t.Join(1500);
        }

        public void Dispose()
        {
            Close();
        }

        // ---------------- COM 定义 ----------------

        private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT =
            new Guid("00000003-0000-0010-8000-00aa00389b71");

        private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
        private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            int RegisterEndpointNotificationCallback(IntPtr client);
            int UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                         [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            int OpenPropertyStore(int access, out IntPtr properties);
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            int GetState(out int state);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
        private interface IAudioClient
        {
            int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
                           IntPtr format, IntPtr sessionGuid);
            int GetBufferSize(out int frames);
            int GetStreamLatency(out long latency);
            int GetCurrentPadding(out int padding);
            int IsFormatSupported(IntPtr format, out IntPtr closest);
            int GetMixFormat(out IntPtr format);
            int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr handle);
            int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
        private interface IAudioRenderClient
        {
            int GetBuffer(int frames, out IntPtr data);
            int ReleaseBuffer(int frames, int flags);
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WAVEFORMATEXTENSIBLE
        {
            public WAVEFORMATEX Format;
            public ushort wValidBitsPerSample;
            public uint dwChannelMask;
            public Guid SubFormat;
        }

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, int dwCoInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateEvent(IntPtr attr, bool manualReset, bool initialState, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int WaitForSingleObject(IntPtr h, int ms);
    }
}
