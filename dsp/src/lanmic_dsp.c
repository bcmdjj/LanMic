/*
 * LanMicDsp —— 用 SpeexDSP（BSD，Xiph.Org）实现的回声消除 + 降噪封装
 *
 * 每个手机通道一个实例：
 *   参考信号 ref = 电脑正在播放的混音输出（44.1k）
 *   mic         = 手机传回来的音频（同一采样率、同一长度）
 * 处理流程：AEC（自适应滤波 + 残留回声抑制）→ 降噪 → 原地写回 mic
 */
#include <stdlib.h>
#include <string.h>
#include "speex/speex_echo.h"
#include "speex/speex_preprocess.h"

#ifdef _WIN32
#define LM_EXPORT __declspec(dllexport)
#else
#define LM_EXPORT __attribute__((visibility("default")))
#endif

LM_EXPORT void lm_free(void *h);

typedef struct {
    SpeexEchoState *echo;
    SpeexPreprocessState *pre;
    int frame_size;
    int rate;
    int aec_on;
    int ns_on;
    short *aec_out;
} LmDsp;

/* tail_ms：自适应滤波尾长（覆盖“电脑放出来 → 手机拾到 → 传回来”的整段延迟） */
LM_EXPORT void *lm_create(int rate, int frame_size, int tail_ms, int aec_on, int ns_on, int strength)
{
    if (rate < 8000 || frame_size < 64) return NULL;

    LmDsp *d = (LmDsp *)calloc(1, sizeof(LmDsp));
    if (!d) return NULL;

    d->rate = rate;
    d->frame_size = frame_size;
    d->aec_on = aec_on ? 1 : 0;
    d->ns_on = ns_on ? 1 : 0;

    int tail = rate * tail_ms / 1000;
    /* Speex 要求尾长是 frame_size 的整数倍 */
    if (tail < frame_size * 2) tail = frame_size * 2;
    tail = (tail / frame_size) * frame_size;

    d->echo = speex_echo_state_init(frame_size, tail);
    if (d->echo) speex_echo_ctl(d->echo, SPEEX_ECHO_SET_SAMPLING_RATE, &rate);

    d->pre = speex_preprocess_state_init(frame_size, rate);
    if (d->pre) {
        int on = 1, off = 0;
        speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_DENOISE, &on);
        speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_AGC, &off);
        speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_DEREVERB, &off);
        /* strength 0/1/2 → 降噪量 -12 / -22 / -32 dB */
        int ns = strength <= 0 ? -12 : (strength == 1 ? -22 : -32);
        speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_NOISE_SUPPRESS, &ns);
        if (d->echo)
            speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_ECHO_STATE, d->echo);
    }

    d->aec_out = (short *)calloc((size_t)frame_size, sizeof(short));
    if (!d->aec_out) { lm_free(d); return NULL; }
    return d;
}

LM_EXPORT void lm_free(void *h)
{
    LmDsp *d = (LmDsp *)h;
    if (!d) return;
    if (d->echo) speex_echo_state_destroy(d->echo);
    if (d->pre) speex_preprocess_state_destroy(d->pre);
    free(d->aec_out);
    free(d);
}

LM_EXPORT void lm_config(void *h, int aec_on, int ns_on, int strength)
{
    LmDsp *d = (LmDsp *)h;
    if (!d) return;
    int turning_on = (aec_on && !d->aec_on);
    d->aec_on = aec_on ? 1 : 0;
    d->ns_on = ns_on ? 1 : 0;
    if (turning_on && d->echo) speex_echo_state_reset(d->echo);
    if (d->pre) {
        int on = 1, off = 0;
        speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_DENOISE, d->ns_on ? &on : &off);
        int ns = strength <= 0 ? -12 : (strength == 1 ? -22 : -32);
        speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_NOISE_SUPPRESS, &ns);
    }
}

/* 原地处理一帧；ref 可为 NULL（不消回声时） */
LM_EXPORT void lm_process(void *h, short *mic, const short *ref, int n)
{
    LmDsp *d = (LmDsp *)h;
    if (!d || !mic) return;
    if (n != d->frame_size) return;

    short *work = mic;
    if (d->aec_on && d->echo && ref) {
        speex_echo_cancellation(d->echo, mic, ref, d->aec_out);
        work = d->aec_out;
        /* 让降噪器知道当前回声路径，做残留回声抑制 */
        if (d->pre) speex_preprocess_ctl(d->pre, SPEEX_PREPROCESS_SET_ECHO_STATE, d->echo);
    }

    if (d->ns_on && d->pre) speex_preprocess_run(d->pre, work);

    if (work != mic) memcpy(mic, work, (size_t)n * sizeof(short));
}
