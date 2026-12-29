using System;
using System.Collections.Generic;

namespace LanMicReceiver
{
    /// <summary>一路手机输入：独立环形缓冲、独立增益/静音、独立统计。</summary>
    internal sealed class MixChannel
    {
        public readonly string Ip;
        public readonly SampleRing Ring;
        public volatile int Rate;
        public int LastSeq = -1;
        public long Packets;
        public long Lost;
        public long Underruns;
        public volatile int GainDb;
        public volatile bool Muted;
        public long LastSeen;
        internal bool Primed;
        internal short Carry;
        internal IntPtr Dsp;
        internal int DspFrame;
        internal short[] ChBuf = new short[2048];
        internal short[] InBuf = new short[4096];
        internal SincResampler Rs;
        internal VoiceChain Voice;
        internal short[] Plc = new short[0];
        internal int PlcPos;
        internal long Concealed;

        private float _gain = 1f;

        public MixChannel(string ip, int capacitySamples)
        {
            Ip = ip;
            Ring = new SampleRing(capacitySamples);
            LastSeen = Environment.TickCount;
        }

        public float Gain { get { return _gain; } }

        public void SetGainDb(int db)
        {
            if (db < -20) db = -20;
            if (db > 30) db = 30;
            GainDb = db;
            _gain = (float)Math.Pow(10.0, db / 20.0);
        }

        /// <summary>按目标水位裁剪，防止延迟越积越大。</summary>
        public void Trim(int targetMs, int maxMs)
        {
            int rate = Rate;
            if (rate <= 0) return;
            if (Ring.Count > rate * maxMs / 1000) Ring.TrimTo(rate * (targetMs + 40) / 1000);
        }
    }

    /// <summary>把多路不同采样率的手机音频混成一条 48k 单声道流（对齐 Windows 默认混音率，省一次重采样）。</summary>
    internal sealed class Mixer
    {
        public const int OutputRate = 48000;
        public const int MaxChannels = 8;

        private readonly List<MixChannel> _channels = new List<MixChannel>();
        private readonly object _gate = new object();
        private int[] _acc = new int[8192];
        private short[] _src = new short[8192];

        public volatile bool AecEnabled;
        public volatile bool NsEnabled = true;
        public volatile int NsStrength = 1;
        private short[] _refBuf = new short[8192];   // 上一块交给声卡播放的混音输出，作为 AEC 参考

        public volatile int TargetBufferMs = 20;
        public volatile int MaxBufferMs = 110;
        public volatile int Enhance;                 // 0 关 / 1 轻 / 2 强
        public long Limited;                         // 软限幅触发次数
        public long Clipped;
        public volatile bool Changed;

        /// <summary>
        /// 自适应抖动缓冲（SonoBus 的做法）：从最小 10ms 起步，一旦发生欠载就 +5ms（上限=滑条值），
        /// 稳定每 200ms 回缩 1ms。比固定缓冲更敢往小里用。
        /// </summary>
        public volatile bool AutoBuffer = true;
        private int _effTargetMs = 10;
        private long _prevUnder;
        private int _prevTick;

        public int EffectiveTargetMs { get { return AutoBuffer ? _effTargetMs : TargetBufferMs; } }

        private void Adapt()
        {
            int now = Environment.TickCount;
            if (_prevTick == 0) { _prevTick = now; return; }
            if (now - _prevTick < 200) return;

            long sum = 0;
            foreach (MixChannel c in Snapshot()) sum += c.Underruns;
            if (sum - _prevUnder >= 2) _effTargetMs = Math.Min(TargetBufferMs, _effTargetMs + 5);
            else if (sum == _prevUnder && _effTargetMs > 10) _effTargetMs--;
            _prevUnder = sum;
            _prevTick = now;
        }

        public MixChannel[] Snapshot()
        {
            lock (_gate) { return _channels.ToArray(); }
        }

        public void Clear()
        {
            MixChannel[] old;
            lock (_gate) { old = _channels.ToArray(); _channels.Clear(); }
            foreach (MixChannel c in old) DspBridge.Free(c.Dsp);
            Changed = true;
        }

        /// <summary>开关变化后同步到每一路。</summary>
        public void SyncDspConfig()
        {
            foreach (MixChannel c in Snapshot()) DspBridge.Config(c.Dsp, AecEnabled, NsEnabled, NsStrength);
        }

        public void Feed(string ip, short[] samples, int count, int rate, int seq)
        {
            MixChannel ch = null;
            lock (_gate)
            {
                for (int i = 0; i < _channels.Count; i++)
                {
                    if (_channels[i].Ip == ip) { ch = _channels[i]; break; }
                }
                if (ch == null)
                {
                    if (_channels.Count >= MaxChannels) return;
                    ch = new MixChannel(ip, OutputRate * 3);
                    _channels.Add(ch);
                    Changed = true;
                }
            }

            ch.Rate = rate;
            ch.Ring.Write(samples, count);
            if (ch.LastSeq >= 0)
            {
                int diff = (seq - ch.LastSeq) & 0xFFFF;
                if (diff > 1 && diff < 200) ch.Lost += diff - 1;
            }
            ch.LastSeq = seq;
            ch.Packets++;
            ch.LastSeen = Environment.TickCount;
        }

        /// <summary>填充 count 个 44.1k 样本；返回 false 表示还没攒够，应输出静音。</summary>
        public bool Fill(short[] dst, int count)
        {
            if (_acc.Length < count) _acc = new int[count * 2];

            MixChannel[] chs = Snapshot();
            bool produced = false;

            short[] refBlock = AecEnabled ? _refBuf : null;
            int enhance = Enhance;

            for (int i = 0; i < count; i++) _acc[i] = 0;

            int effTarget = EffectiveTargetMs;
            if (AutoBuffer) Adapt();

            foreach (MixChannel ch in chs)
            {
                int rate = ch.Rate;
                if (rate <= 0) continue;

                ch.Trim(effTarget, MaxBufferMs);

                if (!ch.Primed)
                {
                    if (ch.Ring.Count < rate * effTarget / 1000) continue;
                    ch.Primed = true;
                }

                produced = true;
                if (ch.Muted) continue;

                // 1) 取一个 10ms 块的输入（丢包处做淡出补偿，不再补零出咔哒声）
                int need = rate == OutputRate ? count : (int)((long)count * rate / OutputRate);
                if (need < 1) need = 1;
                if (ch.InBuf.Length < need) ch.InBuf = new short[need * 2];

                int got = ch.Ring.Read(ch.InBuf, need);
                if (got < need)
                {
                    ch.Underruns++;
                    ch.Concealed += need - got;
                    Conceal(ch, ch.InBuf, got, need - got);
                }
                SavePlc(ch, ch.InBuf, need);

                if (ch.ChBuf.Length < count) ch.ChBuf = new short[count * 2];

                // 2) 重采样到 44.1k（sinc 多相，替代原来的线性插值）
                if (rate == OutputRate)
                {
                    Array.Copy(ch.InBuf, ch.ChBuf, count);
                }
                else
                {
                    if (ch.Rs == null) ch.Rs = new SincResampler(rate, OutputRate);
                    ch.Rs.Push(ch.InBuf, 0, need);
                    ch.Rs.Produce(ch.ChBuf, 0, count);
                }

                // 3) 回声消除 + 降噪（每路独立实例，参考信号=电脑正在播放的混音输出）
                if (DspBridge.Available)
                {
                    if (ch.DspFrame != count)
                    {
                        DspBridge.Free(ch.Dsp);
                        ch.Dsp = DspBridge.Create(OutputRate, count, 500, AecEnabled, NsEnabled, NsStrength);
                        ch.DspFrame = count;
                    }
                    DspBridge.Process(ch.Dsp, ch.ChBuf, refBlock, count);
                }

                // 4) 人声增强（高通 → EQ → AGC → 压缩 → 软限幅）
                if (enhance != 0)
                {
                    if (ch.Voice == null) ch.Voice = new VoiceChain();
                    ch.Voice.SetMode(enhance);
                    ch.Voice.Process(ch.ChBuf, 0, count, OutputRate);
                }

                // 5) 叠进混音累加器
                float g = ch.Gain;
                for (int i = 0; i < count; i++) _acc[i] += (int)(ch.ChBuf[i] * g);
            }

            if (!produced)
            {
                if (_refBuf.Length >= count) Array.Clear(_refBuf, 0, count);
                return false;
            }

            // 6) 软限幅：超过 -1dB 的部分平滑压下去，不再硬裁成方波
            for (int i = 0; i < count; i++)
            {
                int a = _acc[i];
                if (a > 29360 || a < -29491) Limited++;      // 0.895 满幅
                dst[i] = VoiceChain.ToShort(a / 32768.0);
            }

            if (_refBuf.Length < count) _refBuf = new short[count * 2];
            Array.Copy(dst, _refBuf, count);
            return true;
        }

        /// <summary>丢包补偿：重复最近 20ms 的波形并按缺口长度淡出，避免“咔哒”。</summary>
        private static void Conceal(MixChannel ch, short[] buf, int off, int missing)
        {
            int len = ch.PlcPos;
            if (len <= 0 || missing <= 0)
            {
                Array.Clear(buf, off, missing);
                return;
            }
            for (int i = 0; i < missing; i++)
            {
                double fade = 1.0 - (double)i / missing;
                buf[off + i] = (short)(ch.Plc[(i) % len] * fade);
            }
            ch.PlcPos = 0;
        }

        /// <summary>保存最近 20ms 的波形，供丢包补偿复用。</summary>
        private static void SavePlc(MixChannel ch, short[] buf, int count)
        {
            int keep = ch.Rate / 50;                 // 20ms
            if (keep <= 0) return;
            if (keep > count) keep = count;
            if (ch.Plc.Length < keep) ch.Plc = new short[keep];
            Array.Copy(buf, count - keep, ch.Plc, 0, keep);
            ch.PlcPos = keep;
        }
    }
}
