# LanMic — 把安卓 4.4 老手机变成电脑麦克风

一套自用的低延迟无线麦克风方案：**安卓手机采集麦克风 → 局域网 UDP 传回 Windows → 电脑实时播放**。
专为跑 Android 4.4 的老机器（小屏、单麦、Wi-Fi 一般）设计，接收端支持多台手机同时推流并混音。

- 端到端延迟 **约 30–50 ms**（5ms 打包 + WASAPI 输出 + 默认 20ms 抖动缓冲，两端都可调）
- 单路上行带宽 **0.29 Mbps（16kHz）/ 0.74 Mbps（44.1kHz）**，最多 **8 路混音**
- 电脑端集成了 **回声消除（SpeexDSP AEC）+ 降噪 + 人声增强（高通 / EQ / AGC / 压缩）+ 软限幅 + 丢包补偿**
- 手机端适配 **240×240** 这种极小屏，全部控件可滚动点到

## 目录结构

```text
android-lanmic/    手机端（Java + 原生 AudioRecord，Android 4.4+，无第三方依赖）
  java/com/lanmic/app/MainActivity.java   界面 / 自动发现 / 手填 IP
  java/com/lanmic/app/LanMicService.java  采集 + 打包 + 发送（前台服务）
  res/layout/activity_main.xml            240×240 可滚动布局
  build.sh                                aapt2 + javac + d8 + zipalign + apksigner（不需要 Gradle）

lan-receiver/      电脑端（C# / .NET Framework 4.8，WinForms）
  LanLink.cs          UDP 收包（50001 发现 / 50002 音频）、帧解析、按来源 IP 分发
  Mixer.cs            多路混音、每路增益/静音、抖动缓冲、丢包补偿、sinc 重采样、软限幅
  WasapiPlayer.cs     WASAPI 共享模式事件驱动输出（主用，10ms 一个设备周期），失败自动回退 waveOut
  WaveOutPlayer.cs    winmm waveOut 输出（WASAPI 不可用时自动回退）
  SincResampler.cs    24 抽头 / 256 相位多相 sinc 重采样
  VoiceChain.cs       人声增强链：80Hz 高通 → 音色 EQ → AGC → 3:1 压缩 → 软限幅
  DspBridge.cs        SpeexDSP 原生库 P/Invoke
  Firewall.cs         一键放行 UDP 50001/50002（含“公用网络”配置，电脑开热点时必需）
  MainForm.cs         界面

dsp/               LanMicDsp.dll 的原生源码
  src/lanmic_dsp.c     封装层：每路一个 SpeexEchoState + SpeexPreprocessState
  libspeexdsp/         Xiph.Org SpeexDSP 源码（BSD-3-Clause）
  config.h             编译配置（FLOATING_POINT / USE_KISS_FFT / VAR_ARRAYS）
```

## 快速开始

1. 手机装 `LanMic.apk`（Release 页有），连到和电脑同一个 Wi-Fi。
2. 电脑双击 `LanMicReceiver.exe`，**第一次运行点一次“放行防火墙”**（会弹 UAC）。
3. 手机点“发现电脑”，或直接在输入框手填电脑局域网 IP（例如 `192.168.10.3`），点“开始推流”。
4. 电脑端每台手机会自动出现一行，可单独调增益 / 静音；混音后统一播放。

> `LanMicDsp.dll` 必须和 `LanMicReceiver.exe` 放在同一个目录，否则界面会提示“缺少 LanMicDsp.dll”（AEC/降噪/人声增强不可用，其余功能正常）。

## 协议（10 字节帧头 + 原始 PCM）

| 用途 | 端口 | 说明 |
| --- | --- | --- |
| 发现 | UDP 50001 | 手机广播 `LANMIC?/1`；电脑应答 `LANMIC-PC/1 50002`，并每秒广播一次，供收不到单播应答的场景被动发现 |
| 音频 | UDP 50002 | 每 5ms（默认）或 10ms 一包 |

帧头（小端）：`A5 5A | seq(u16) | len(u16) | rate(u16) | tick(u16)`，其后为 `len` 字节单声道 PCM16。
5ms 档：16kHz 每包 170 字节、44.1kHz 每包 450 字节；10ms 档翻倍（330 / 890 字节）。多台手机靠**来源 IP** 区分，各自独立缓冲与增益。

## 延迟与带宽

| 档位 | 每秒包数 × 包长（5ms 默认） | 带宽 | 说明 |
| --- | --- | --- | --- |
| 16kHz | 200 × 170 B | ≈ 0.27 Mbps | 语音够用，延迟最低 |
| 44.1kHz | 200 × 450 B | ≈ 0.72 Mbps | 全带宽，受手机麦克风限制 |
| 16kHz（10ms 档） | 100 × 330 B | ≈ 0.26 Mbps | 包数减半，老机更省 CPU |

8 路同时推流：16kHz ≈ 2.2 Mbps，44.1kHz ≈ 5.8 Mbps。走的是局域网本地流量，不经过外网。
真正需要关注的是**抖动**：抖动超过目标缓冲会欠载，接收端状态栏“静音块”会持续增长，把缓冲滑条加 10–20ms 即可。

## 两端可调的低延迟参数

手机端（240×240 界面，向下滑动可见）：

- **打包间隔**：`5ms 更快`（默认）/ `10ms 稳` —— 5ms 把“攒满一包”的固定等待砍半。
- **采集缓冲**：`低延迟`（默认，压到 20ms 以内）/ `稳健`（用系统 `getMinBufferSize`）—— 廉价机的 minBuf 常是 40–80ms，那是白送的延迟；低延迟开不出来会自动回退。
- UDP 发送开启 `IPTOS_LOWDELAY`，让 AP 优先转发音频包。

电脑端：

- 目标缓冲滑条 **10–150ms**，步进 5ms，默认 **20ms**；状态栏实时显示输出块 / 静音块 / 缓冲目标。

## 电脑端处理链

```text
每路手机：UDP 收包 → 抖动缓冲(默认 20ms) → [丢包补偿] → sinc 重采样到 44.1k
        → AEC + 降噪(SpeexDSP, 可选) → 人声增强(可选) → 单路增益
逐路相加 → 软限幅 → WASAPI(waveOut 回退) 输出
```

- **回声消除**：参考信号直接用电脑正在播放的混音输出（也就是上面那条链的输出），所以无论哪路手机拾到了扬声器的声音都能消掉；每路一个独立 AEC 实例。
- **人声增强**三档：关 / 轻（80Hz 高通 + 3kHz +2.5dB + AGC）/ 强（再加 300Hz −2.5dB、3kHz +4dB、3:1 压缩）；AGC 目标 −18 dBFS。
- **丢包补偿**：缺失处重复最近 20ms 波形并线性淡出，避免“咔哒”。
- **软限幅**：超过 −1 dBFS 的部分平滑压缩，代替硬裁方波。

## 构建

手机端（不需要 Gradle，Linux/macOS 或 Git Bash 均可）：

```bash
cd android-lanmic && ./build.sh
# 需要 JDK 17、Android build-tools（aapt2/d8/zipalign/apksigner）、android.jar
# 产物：build/LanMic.apk（自签名）
```

电脑端：

```bash
cd lan-receiver
dotnet build -c Release        # .NET SDK 6+，net48 目标，EnableWindowsTargeting
# 产物：bin/Release/net48/LanMicReceiver.exe
```

DSP 原生库（需要 mingw-w64，也可用 msys2）：

```bash
cd dsp
x86_64-w64-mingw32-gcc -O2 -shared -static-libgcc -o LanMicDsp.dll \
  -I. -Iinclude -Ilibspeexdsp -DHAVE_CONFIG_H \
  src/lanmic_dsp.c libspeexdsp/*.c
```

导出符号：`lm_create / lm_free / lm_config / lm_process`（对应 `lan-receiver/DspBridge.cs`）。

## 已知限制

- 只支持**单声道**；采样率两档（16k / 44.1k）。
- 不做加密与鉴权，只适合可信的家庭 / 办公局域网。
- Windows 不能直接当系统麦克风；需要的话装 VB-Cable，把默认播放设备指向它，就能在会议软件里选中它作为“麦克风”。
- 电脑开热点时，热点虚拟网卡默认被判定为“公用网络”，必须放行防火墙（程序里有按钮）。
- 同一台电脑只允许运行一个接收器实例（两个实例会抢 UDP 包，表现为“有包但全是静音块”）。
- 老机器的麦克风与 ADC 是音质天花板，软件端已尽量补偿（AGC/EQ/降噪）。

## 第三方组件

- [SpeexDSP](https://github.com/xiph/speexdsp)（Xiph.Org，BSD-3-Clause）——回声消除与降噪，源码在 `dsp/libspeexdsp/`，许可证见 `dsp/libspeexdsp/COPYING`。

## License

MIT，见 [LICENSE](LICENSE)。
