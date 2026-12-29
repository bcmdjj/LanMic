using System;

namespace LanMicReceiver
{
    /// <summary>RBJ 双二阶滤波器（低架 / 峰值 / 高通），Direct Form I。</summary>
    internal sealed class Biquad
    {
        private double _b0 = 1, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        private void Set(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            if (Math.Abs(a0) < 1e-12) a0 = 1.0;
            _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0;
            _a1 = a1 / a0; _a2 = a2 / a0;
        }

        public void Reset() { _x1 = _x2 = _y1 = _y2 = 0; }

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x;
            _y2 = _y1; _y1 = y;
            return y;
        }

        public static Biquad HighPass(int rate, double freq, double q)
        {
            double w0 = 2.0 * Math.PI * freq / rate;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin / (2.0 * q);
            double b0 = (1 + cos) / 2, b1 = -(1 + cos), b2 = (1 + cos) / 2;
            double a0 = 1 + alpha, a1 = -2 * cos, a2 = 1 - alpha;
            Biquad b = new Biquad(); b.Set(b0, b1, b2, a0, a1, a2); return b;
        }

        public static Biquad Peak(int rate, double freq, double gainDb, double q)
        {
            double A = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freq / rate;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin / (2.0 * q);
            double b0 = 1 + alpha * A, b1 = -2 * cos, b2 = 1 - alpha * A;
            double a0 = 1 + alpha / A, a1 = -2 * cos, a2 = 1 - alpha / A;
            Biquad b = new Biquad(); b.Set(b0, b1, b2, a0, a1, a2); return b;
        }

        public static Biquad LowShelf(int rate, double freq, double gainDb, double slope)
        {
            double A = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freq / rate;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin / 2.0 * Math.Sqrt((A + 1.0 / A) * (1.0 / slope - 1.0) + 2.0);
            double twoSqrtAalpha = 2.0 * Math.Sqrt(A) * alpha;
            double b0 = A * ((A + 1) - (A - 1) * cos + twoSqrtAalpha);
            double b1 = 2 * A * ((A - 1) - (A + 1) * cos);
            double b2 = A * ((A + 1) - (A - 1) * cos - twoSqrtAalpha);
            double a0 = (A + 1) + (A - 1) * cos + twoSqrtAalpha;
            double a1 = -2 * ((A - 1) + (A + 1) * cos);
            double a2 = (A + 1) + (A - 1) * cos - twoSqrtAalpha;
            Biquad b = new Biquad(); b.Set(b0, b1, b2, a0, a1, a2); return b;
        }
    }

    /// <summary>
    /// 人声增强链：高通 → 音色 EQ → AGC → 压缩 → 软限幅。
    /// 关 / 轻（EQ + AGC）/ 强（全链 + 压缩），全部在 44.1k 域内做，CPU 很低。
    /// </summary>
    internal sealed class VoiceChain
    {
        public const int Off = 0, Light = 1, Strong = 2;

        private int _rate;
        private int _mode = Off;

        private Biquad _hpf;
        private Biquad _shelf;
        private Biquad _peak;

        private double _agcEnv;
        private double _agcGain = 1.0;
        private double _compEnv;
        private double _compGain = 1.0;

        public int Mode { get { return _mode; } }
        public bool Enabled { get { return _mode != Off; } }

        /// <summary>AGC 当前增益（dB），用于界面观察。</summary>
        public double AgcGainDb { get { return 20.0 * Math.Log10(_agcGain <= 1e-6 ? 1e-6 : _agcGain); } }

        public void SetMode(int mode)
        {
            _mode = mode < 0 ? 0 : (mode > 2 ? 2 : mode);
        }

        private int _appliedRate = -1;
        private int _appliedMode = -1;

        private void Ensure(int rate)
        {
            if (rate == _appliedRate && _mode == _appliedMode && _hpf != null) return;
            _appliedRate = rate;
            _appliedMode = _mode;
            _rate = rate;
            _hpf = Biquad.HighPass(rate, 80.0, 0.707);
            _peak = Biquad.Peak(rate, 3000.0, _mode == Strong ? 4.0 : 2.5, 0.8);
            _shelf = Biquad.LowShelf(rate, 300.0, -2.5, 1.0);
            _agcEnv = 0; _agcGain = 1.0; _compEnv = 0; _compGain = 1.0;
        }

        public void Process(short[] buf, int off, int count, int rate)
        {
            if (_mode == Off) return;
            Ensure(rate);

            bool strong = _mode == Strong;

            for (int i = 0; i < count; i++)
            {
                double x = buf[off + i] / 32768.0;

                x = _hpf.Process(x);
                if (strong) x = _shelf.Process(x);
                x = _peak.Process(x);

                buf[off + i] = ToShort(x);   // 先写回，后面 AGC 在整块上做
            }

            // ---- AGC：按块统计电平，慢放快收，目标 -18 dBFS ----
            double sum = 0;
            for (int i = 0; i < count; i++) { double v = buf[off + i] / 32768.0; sum += v * v; }
            double rms = Math.Sqrt(sum / Math.Max(1, count));
            _agcEnv = _agcEnv * 0.6 + rms * 0.4;

            double blockMs = count * 1000.0 / rate;
            double target = 0.125;                                  // ≈ -18 dBFS
            double desired = _agcEnv > 1e-4 ? target / _agcEnv : 1.0;
            if (desired > 8.0) desired = 8.0;                        // 最多 +18 dB
            if (desired < 0.25) desired = 0.25;                      // 最多 -12 dB

            double tau = desired < _agcGain ? 10.0 : 400.0;          // 快压慢放
            double a = 1.0 - Math.Exp(-blockMs / tau);
            _agcGain += (desired - _agcGain) * a;

            for (int i = 0; i < count; i++)
            {
                double v = buf[off + i] / 32768.0 * _agcGain;
                buf[off + i] = ToShort(v);
            }

            if (!strong) return;

            // ---- 压缩：阈值 -20 dBFS、3:1 ----
            double thr = 0.1, ratio = 3.0;
            sum = 0;
            for (int i = 0; i < count; i++) { double v = buf[off + i] / 32768.0; sum += v * v; }
            rms = Math.Sqrt(sum / Math.Max(1, count));
            _compEnv = _compEnv * 0.7 + rms * 0.3;

            double gainDb = 0.0;
            if (_compEnv > 1e-5)
            {
                double lvlDb = 20.0 * Math.Log10(_compEnv);
                double thrDb = 20.0 * Math.Log10(thr);
                if (lvlDb > thrDb) gainDb = -(lvlDb - thrDb) * (1.0 - 1.0 / ratio);
                gainDb += 2.0;                                       // 少量补偿，音量由 AGC 定
            }
            double want = Math.Pow(10.0, gainDb / 20.0);
            _compGain += (want - _compGain) * 0.3;

            for (int i = 0; i < count; i++)
            {
                double v = buf[off + i] / 32768.0 * _compGain;
                buf[off + i] = ToShort(v);
            }
        }

        /// <summary>软限幅：|x| ≤ 0.85 直通，超出部分压缩到 1.0 以内，不再硬裁出“破音”。</summary>
        public static short ToShort(double x)
        {
            const double knee = 0.85;
            double a = x < 0 ? -x : x;
            if (a > knee)
            {
                double over = (a - knee) / (1.0 - knee);       // 0..∞
                a = knee + (1.0 - knee) * (over / (1.0 + over));
            }
            if (x < 0) a = -a;
            double v = a * 32767.0;
            if (v > 32767.0) v = 32767.0;
            else if (v < -32768.0) v = -32768.0;
            return (short)v;
        }
    }
}
