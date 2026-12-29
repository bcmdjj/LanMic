using System;
using System.Runtime.InteropServices;

namespace LanMicReceiver
{
    /// <summary>SpeexDSP（BSD）原生库封装：回声消除 AEC + 降噪。</summary>
    internal static class DspBridge
    {
        private const string Dll = "LanMicDsp.dll";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr lm_create(int rate, int frame, int tailMs, int aec, int ns, int strength);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void lm_free(IntPtr h);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void lm_config(IntPtr h, int aec, int ns, int strength);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void lm_process(IntPtr h, [In, Out] short[] mic, [In] short[] reference, int n);

        public static bool Available;
        public static string Status = "未初始化";

        public static void Init()
        {
            try
            {
                IntPtr probe = lm_create(44100, 441, 500, 0, 0, 1);
                if (probe == IntPtr.Zero)
                {
                    Available = false;
                    Status = "库已加载但初始化失败";
                    return;
                }
                lm_free(probe);
                Available = true;
                Status = "SpeexDSP 已加载";
            }
            catch (Exception ex)
            {
                Available = false;
                Status = "缺少 LanMicDsp.dll（降噪/回声消除不可用）：" + ex.Message;
            }
        }

        public static IntPtr Create(int rate, int frame, int tailMs, bool aec, bool ns, int strength)
        {
            if (!Available) return IntPtr.Zero;
            try
            {
                return lm_create(rate, frame, tailMs, aec ? 1 : 0, ns ? 1 : 0, strength);
            }
            catch
            {
                Available = false;
                return IntPtr.Zero;
            }
        }

        public static void Config(IntPtr h, bool aec, bool ns, int strength)
        {
            if (h == IntPtr.Zero || !Available) return;
            try { lm_config(h, aec ? 1 : 0, ns ? 1 : 0, strength); } catch { }
        }

        public static void Process(IntPtr h, short[] mic, short[] reference, int n)
        {
            if (h == IntPtr.Zero || !Available) return;
            try { lm_process(h, mic, reference, n); } catch { }
        }

        public static void Free(IntPtr h)
        {
            if (h == IntPtr.Zero) return;
            try { lm_free(h); } catch { }
        }
    }
}
