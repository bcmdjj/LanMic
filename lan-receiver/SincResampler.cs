using System;

namespace LanMicReceiver
{
    /// <summary>
    /// 流式多相 sinc 重采样器（单声道 short 进 short 出）。
    /// 用来替换原来的线性插值：16k → 44.1k 时高频不再发毛，混叠也压得住。
    /// </summary>
    internal sealed class SincResampler
    {
        private const int HalfTaps = 12;      // 每侧 12 抽头，共 24 抽头
        private const int Phases = 256;       // 相位量化档数

        private readonly double _ratio;       // 每个输出样本消耗的输入样本数
        private readonly float[][] _taps;

        private float[] _buf = new float[8192];
        private int _len;
        private double _pos;

        public SincResampler(int inRate, int outRate)
        {
            if (inRate <= 0 || outRate <= 0) throw new ArgumentException("rate");
            _ratio = (double)inRate / outRate;

            double cut = outRate < inRate ? (double)outRate / inRate : 1.0;  // 降采样时收窄带宽防混叠
            _taps = new float[Phases + 1][];
            for (int p = 0; p <= Phases; p++)
            {
                double frac = (double)p / Phases;
                float[] t = new float[HalfTaps * 2];
                double sum = 0.0;
                for (int k = 0; k < HalfTaps * 2; k++)
                {
                    double x = (k - HalfTaps + 1) - frac;             // 相对当前输出点的距离
                    double s = x == 0.0 ? 1.0 : Math.Sin(Math.PI * x * cut) / (Math.PI * x * cut);
                    double w = 0.42 + 0.5 * Math.Cos(Math.PI * x / HalfTaps)
                                    + 0.08 * Math.Cos(2.0 * Math.PI * x / HalfTaps);
                    if (w < 0) w = 0;
                    double v = s * w;
                    t[k] = (float)v;
                    sum += v;
                }
                if (Math.Abs(sum) < 1e-9) sum = 1.0;
                for (int k = 0; k < t.Length; k++) t[k] = (float)(t[k] / sum);   // 直流增益归一到 1
                _taps[p] = t;
            }
        }

        public void Reset()
        {
            _len = 0;
            _pos = 0.0;
        }

        private void Ensure(int need)
        {
            if (_buf.Length >= need) return;
            int cap = _buf.Length;
            while (cap < need) cap *= 2;
            float[] nb = new float[cap];
            Array.Copy(_buf, nb, _len);
            _buf = nb;
        }

        /// <summary>压入输入样本（原始 16bit 范围）。</summary>
        public void Push(short[] src, int off, int count)
        {
            Ensure(_len + count + 64);
            for (int i = 0; i < count; i++) _buf[_len + i] = src[off + i] / 32768f;
            _len += count;
        }

        /// <summary>压入静音（丢包时保持时间轴连续）。</summary>
        public void PushSilence(int count)
        {
            Ensure(_len + count + 64);
            Array.Clear(_buf, _len, count);
            _len += count;
        }

        /// <summary>产出恰好 count 个输出样本；输入不够时补零（尾部瞬态，不影响主体）。</summary>
        public void Produce(short[] dst, int off, int count)
        {
            Ensure(_len + HalfTaps * 2 + 64);
            for (int i = 0; i < count; i++)
            {
                int baseIdx = (int)_pos;
                double frac = _pos - baseIdx;
                int ph = (int)(frac * Phases + 0.5);
                if (ph > Phases) ph = Phases;
                float[] t = _taps[ph];

                int start = baseIdx - HalfTaps + 1;
                double acc = 0.0;
                for (int k = 0; k < t.Length; k++)
                {
                    int idx = start + k;
                    if (idx < 0 || idx >= _len) continue;   // 边界外按 0 处理
                    acc += _buf[idx] * t[k];
                }

                double v = acc * 32768.0;
                if (v > 32767.0) v = 32767.0;
                else if (v < -32768.0) v = -32768.0;
                dst[off + i] = (short)v;

                _pos += _ratio;
            }

            // 丢掉已经用不到的输入，避免缓冲无限增长
            int drop = (int)_pos - (HalfTaps - 1);
            if (drop > 0)
            {
                if (drop > _len) drop = _len;
                int keep = _len - drop;
                if (keep > 0) Buffer.BlockCopy(_buf, drop * 4, _buf, 0, keep * 4);
                _len = keep;
                _pos -= drop;
            }
        }
    }
}
