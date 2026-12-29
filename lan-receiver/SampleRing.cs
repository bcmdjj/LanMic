using System;

namespace LanMicReceiver
{
    /// <summary>PCM16 单声道采样环形缓冲，吸收网络抖动；超上限时丢最旧数据防延迟累积。</summary>
    internal sealed class SampleRing
    {
        private readonly short[] _buf;
        private readonly object _gate = new object();
        private int _head;
        private int _count;

        public SampleRing(int capacitySamples)
        {
            _buf = new short[capacitySamples];
        }

        public int Count
        {
            get { lock (_gate) { return _count; } }
        }

        public void Write(short[] src, int count)
        {
            lock (_gate)
            {
                for (int i = 0; i < count; i++)
                {
                    if (_count < _buf.Length)
                    {
                        _buf[(_head + _count) % _buf.Length] = src[i];
                        _count++;
                    }
                    else
                    {
                        _buf[_head] = src[i];
                        _head = (_head + 1) % _buf.Length;
                    }
                }
            }
        }

        public int Read(short[] dst, int want)
        {
            return Read(dst, 0, want);
        }

        public int Read(short[] dst, int offset, int want)
        {
            lock (_gate)
            {
                int n = Math.Min(want, _count);
                for (int i = 0; i < n; i++)
                {
                    dst[offset + i] = _buf[(_head + i) % _buf.Length];
                }
                _head = (_head + n) % _buf.Length;
                _count -= n;
                return n;
            }
        }

        public void TrimTo(int keep)
        {
            lock (_gate)
            {
                if (_count > keep)
                {
                    int drop = _count - keep;
                    _head = (_head + drop) % _buf.Length;
                    _count = keep;
                }
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _head = 0;
                _count = 0;
            }
        }
    }
}
