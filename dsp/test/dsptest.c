/* 离屏验证：AEC 的 ERLE + 降噪的噪声抑制量（Linux 上直接跑同一份 C 代码） */
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

void *lm_create(int rate, int frame_size, int tail_ms, int aec_on, int ns_on, int strength);
void lm_free(void *h);
void lm_config(void *h, int aec_on, int ns_on, int strength);
void lm_process(void *h, short *mic, const short *ref, int n);

#define RATE 44100
#define FRAME 441
#define SECONDS 8
#define FRAMES (SECONDS * 100)

static unsigned int seed = 12345;
static double rnd(void) { seed = seed * 1103515245u + 12345u; return ((seed >> 8) & 0xFFFF) / 32768.0 - 1.0; }

/* 拟人声：基频 + 谐波，带包络起伏 */
static double voice(double t, double f0) {
    double v = 0, env = 0.55 + 0.45 * sin(2 * M_PI * 0.7 * t);
    for (int k = 1; k <= 5; k++) v += sin(2 * M_PI * f0 * k * t) / k;
    return v * env;
}

int main(void) {
    int delay_ms = 120;
    int delay = RATE * delay_ms / 1000;
    static short hist[44100];      /* 参考信号历史，环形 */
    int histpos = 0;
    static short mic[FRAME], ref[FRAME], out[FRAME];
    static double echo_taps[4] = {0.30, 0.12, 0.05, 0.02};

    /* ---------- 1) AEC ---------- */
    void *h = lm_create(RATE, FRAME, 300, 1, 0, 1);
    if (!h) { printf("create failed\n"); return 1; }

    double m2 = 0, o2 = 0;
    double t = 0;
    for (int f = 0; f < FRAMES; f++) {
        for (int i = 0; i < FRAME; i++) {
            double v = voice(t, 180.0) * 6000.0 + rnd() * 800.0;
            ref[i] = (short)(v > 32000 ? 32000 : (v < -32000 ? -32000 : v));
            hist[histpos] = ref[i];
            histpos = (histpos + 1) % 44100;
            t += 1.0 / RATE;

            /* 远端回声：延迟 delay 样本 + 少量多径 + 300 的底噪（SNR≈26dB） */
            double e = 0;
            for (int k = 0; k < 4; k++) {
                int idx = (histpos - delay - k * 37 + 44100 * 2) % 44100;
                e += echo_taps[k] * hist[idx];
            }
            double m = e + rnd() * 300.0;
            mic[i] = (short)(m > 32000 ? 32000 : (m < -32000 ? -32000 : m));
        }
        memcpy(out, mic, sizeof(mic));
        lm_process(h, out, ref, FRAME);

        if (f > 400) {   /* 只统计收敛后的 4 秒 */
            for (int i = 0; i < FRAME; i++) {
                m2 += (double)mic[i] * mic[i];
                o2 += (double)out[i] * out[i];
            }
        }
    }
    double erle = 10 * log10(m2 / (o2 + 1e-9));
    printf("AEC: 收敛后 ERLE = %.1f dB （回声被压低多少；>12dB 算可用）\n", erle);
    lm_free(h);

    /* ---------- 2) 降噪 ---------- */
    h = lm_create(RATE, FRAME, 300, 0, 1, 2);
    if (!h) return 1;
    static short ns[FRAME];
    double n_in = 0, n_out = 0;
    t = 0;
    for (int f = 0; f < 500; f++) {
        for (int i = 0; i < FRAME; i++) {
            /* 前 2 秒纯噪声（模拟没人说话的底噪），用来量降噪量 */
            double s = 0;
            if (f >= 200) s = voice(t, 180.0) * 5000.0;
            double v = s + rnd() * 700.0 + 300.0 * sin(2 * M_PI * 50 * t); /* 白噪 + 50Hz 电源哼声 */
            ns[i] = (short)(v > 32000 ? 32000 : (v < -32000 ? -32000 : v));
            t += 1.0 / RATE;
        }
        memcpy(out, ns, sizeof(ns));
        lm_process(h, out, NULL, FRAME);
        if (f > 150 && f < 200) {  /* 纯噪声段，跳过前 1.5 秒适应期 */
            for (int i = 0; i < FRAME; i++) {
                n_in += (double)ns[i] * ns[i];
                n_out += (double)out[i] * out[i];
            }
        }
    }
    printf("降噪: 底噪下降 %.1f dB（>10dB 算可用）\n", 10 * log10(n_in / (n_out + 1e-9)));
    lm_free(h);
    return 0;
}
