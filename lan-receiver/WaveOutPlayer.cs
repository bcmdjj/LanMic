using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace LanMicReceiver
{
    /// <summary>winmm waveOut 低延迟播放器，固定 44.1k 单声道，数据由 Mixer 提供。</summary>
    internal sealed class WaveOutPlayer : IAudioOut
    {
        private const int BufferCount = 5;

        private readonly Mixer _mixer;
        private readonly int _frameSamples;
        private readonly int _frameBytes;

        public const int SampleRate = 44100;

        private IntPtr _hwo = IntPtr.Zero;
        private readonly IntPtr[] _hdrPtr = new IntPtr[BufferCount];
        private readonly IntPtr[] _dataPtr = new IntPtr[BufferCount];
        private short[] _readBuf;
        private Thread _thread;
        private volatile bool _run;

        public long FrameCount;
        public long Underruns;
        public long WriteErrors;

        public string Backend { get { return "waveOut " + SampleRate + "Hz/1ch"; } }
        int IAudioOut.GainDb { get { return GainDb; } }
        long IAudioOut.FrameCount { get { return FrameCount; } }
        long IAudioOut.Underruns { get { return Underruns; } }
        long IAudioOut.WriteErrors { get { return WriteErrors; } }

        public volatile int GainDb = 0;      // 总增益（0 = 混音原始音量）
        public volatile bool Muted = false;
        bool IAudioOut.Muted { get { return Muted; } set { Muted = value; } }
        private float _gain = 1f;

        public void SetGainDb(int db)
        {
            if (db < -20) db = -20;
            if (db > 30) db = 30;
            GainDb = db;
            _gain = (float)Math.Pow(10.0, db / 20.0);
        }

        private const int WHDR_DONE = 0x00000001;
        private const int WHDR_PREPARED = 0x00000002;
        private const int WHDR_INQUEUE = 0x00000010;

        public WaveOutPlayer(Mixer mixer)
        {
            _mixer = mixer;
            _frameSamples = SampleRate / 100;   // 10ms
            _frameBytes = _frameSamples * 2;
            _readBuf = new short[_frameSamples];
        }

        public void Open()
        {
            WAVEFORMATEX fmt = new WAVEFORMATEX();
            fmt.wFormatTag = 1;
            fmt.nChannels = 1;
            fmt.nSamplesPerSec = (uint)SampleRate;
            fmt.wBitsPerSample = 16;
            fmt.nBlockAlign = 2;
            fmt.nAvgBytesPerSec = (uint)(SampleRate * 2);

            int rc = waveOutOpen(out _hwo, 0, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if (rc != 0)
            {
                _hwo = IntPtr.Zero;
                throw new InvalidOperationException("waveOutOpen 失败，错误码 " + rc);
            }

            for (int i = 0; i < BufferCount; i++)
            {
                _dataPtr[i] = Marshal.AllocHGlobal(_frameBytes);
                WAVEHDR hdr = new WAVEHDR();
                hdr.lpData = _dataPtr[i];
                hdr.dwBufferLength = (uint)_frameBytes;
                _hdrPtr[i] = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WAVEHDR)));
                Marshal.StructureToPtr(hdr, _hdrPtr[i], false);
                waveOutPrepareHeader(_hwo, _hdrPtr[i], Marshal.SizeOf(typeof(WAVEHDR)));
            }

            _run = true;
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Priority = ThreadPriority.Highest;
            _thread.Start();
        }

        private void Loop()
        {
            byte[] payload = new byte[_frameBytes];

            while (_run)
            {
                for (int i = 0; i < BufferCount; i++)
                {
                    if (!_run) break;

                    WAVEHDR hdr = (WAVEHDR)Marshal.PtrToStructure(_hdrPtr[i], typeof(WAVEHDR));
                    bool inQueue = (hdr.dwFlags & WHDR_INQUEUE) != 0 && (hdr.dwFlags & WHDR_DONE) == 0;
                    if (inQueue) continue;

                    if (!_mixer.Fill(_readBuf, _frameSamples))
                    {
                        Underruns++;
                        Array.Clear(_readBuf, 0, _frameSamples);
                    }
                    else if (Muted)
                    {
                        Array.Clear(_readBuf, 0, _frameSamples);
                    }
                    else if (_gain != 1f)
                    {
                        float g = _gain;
                        for (int s = 0; s < _frameSamples; s++)
                        {
                            int v = (int)(_readBuf[s] * g);
                            if (v > 32767) v = 32767;
                            else if (v < -32768) v = -32768;
                            _readBuf[s] = (short)v;
                        }
                    }

                    Buffer.BlockCopy(_readBuf, 0, payload, 0, _frameBytes);
                    Marshal.Copy(payload, 0, _dataPtr[i], _frameBytes);
                    hdr.lpData = _dataPtr[i];
                    hdr.dwBufferLength = (uint)_frameBytes;
                    hdr.dwBytesRecorded = 0;
                    hdr.dwFlags = WHDR_PREPARED;
                    Marshal.StructureToPtr(hdr, _hdrPtr[i], false);
                    int rc = waveOutWrite(_hwo, _hdrPtr[i], Marshal.SizeOf(typeof(WAVEHDR)));
                    if (rc != 0) WriteErrors++; else FrameCount++;
                }
                Thread.Sleep(1);
            }
        }

        public void Close()
        {
            _run = false;
            Thread t = _thread;
            _thread = null;
            if (t != null && t.IsAlive) t.Join(500);

            if (_hwo != IntPtr.Zero)
            {
                waveOutReset(_hwo);
                for (int i = 0; i < BufferCount; i++)
                {
                    if (_hdrPtr[i] != IntPtr.Zero)
                    {
                        waveOutUnprepareHeader(_hwo, _hdrPtr[i], Marshal.SizeOf(typeof(WAVEHDR)));
                        Marshal.FreeHGlobal(_hdrPtr[i]);
                        _hdrPtr[i] = IntPtr.Zero;
                    }
                    if (_dataPtr[i] != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(_dataPtr[i]);
                        _dataPtr[i] = IntPtr.Zero;
                    }
                }
                waveOutClose(_hwo);
                _hwo = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            Close();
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

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll", SetLastError = true)]
        private static extern int waveOutOpen(out IntPtr hWaveOut, uint uDeviceID, ref WAVEFORMATEX lpFormat,
            IntPtr dwCallback, IntPtr dwInstance, uint dwFlags);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);
    }
}
