package com.lanmic.app;

import android.app.Notification;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.net.wifi.WifiManager;
import android.os.IBinder;
import android.os.PowerManager;
import android.os.Process;
import android.os.SystemClock;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;

/**
 * 手机麦克风 -> 局域网 UDP -> 电脑实时播放。
 * 包格式： A5 5A | seq(u16) | len(u16) | rate(u16) | tick(u16) | PCM16 单声道
 * 每包 5ms（默认）或 10ms，界面上可选；接收端按 len 字段自适应。
 */
public class LanMicService extends Service {

    public static final String ACTION_START = "com.lanmic.app.START";
    public static final String ACTION_STOP = "com.lanmic.app.STOP";
    public static final String EXTRA_IP = "ip";
    public static final String EXTRA_PORT = "port";
    public static final String EXTRA_RATE = "rate";
    public static final String EXTRA_PACKET_MS = "packet_ms";
    public static final String EXTRA_BUF_LOW = "buf_low";

    private static final int HEADER = 10;
    private static final int NOTIFY_ID = 2001;

    static volatile boolean running = false;
    static volatile String targetIp = "-";
    static volatile int targetPort = 0;
    static volatile long packets = 0;
    static volatile int packetMs = 5;
    static volatile boolean bufLow = true;
    static volatile int bufBytesUsed = 0;
    static volatile String errorMsg = null;

    private Thread worker;
    private volatile boolean stopRequested = false;
    private PowerManager.WakeLock wakeLock;
    private WifiManager.WifiLock wifiLock;

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent == null ? ACTION_START : intent.getAction();
        if (ACTION_STOP.equals(action)) {
            stopAll();
            stopSelf();
            return START_NOT_STICKY;
        }

        String ip = intent == null ? null : intent.getStringExtra(EXTRA_IP);
        int port = intent == null ? MainActivity.AUDIO_PORT : intent.getIntExtra(EXTRA_PORT, MainActivity.AUDIO_PORT);
        int rate = intent == null ? 16000 : intent.getIntExtra(EXTRA_RATE, 16000);
        int pktMs = intent == null ? 5 : intent.getIntExtra(EXTRA_PACKET_MS, 5);
        boolean lowBuf = intent == null || intent.getBooleanExtra(EXTRA_BUF_LOW, true);
        if (pktMs != 5 && pktMs != 10) pktMs = 5;

        if (ip == null || ip.length() == 0) {
            errorMsg = "没有目标地址，先在界面上点“发现电脑”";
            stopSelf();
            return START_NOT_STICKY;
        }

        if (running) {
            stopAll();
            try { Thread.sleep(200); } catch (InterruptedException ignored) { }
        }

        startForegroundSafe();
        acquireLocks();

        running = true;
        stopRequested = false;
        errorMsg = null;
        targetIp = ip;
        targetPort = port;
        packets = 0;
        packetMs = pktMs;
        bufLow = lowBuf;

        final String fIp = ip;
        final int fPort = port;
        final int fRate = rate;
        final int fPkt = pktMs;
        final boolean fLow = lowBuf;
        worker = new Thread(new Runnable() {
            public void run() { streamLoop(fIp, fPort, fRate, fPkt, fLow); }
        }, "lanmic-stream");
        worker.start();

        return START_NOT_STICKY;
    }

    @Override
    public void onDestroy() {
        stopAll();
        super.onDestroy();
    }

    private void startForegroundSafe() {
        PendingIntent pi = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), 0);
        Notification n = new Notification.Builder(this)
                .setSmallIcon(R.drawable.ic_stat)
                .setContentTitle("Wi-Fi 麦克风")
                .setContentText("正在向电脑推流")
                .setContentIntent(pi)
                .setOngoing(true)
                .build();
        startForeground(NOTIFY_ID, n);
    }

    private void acquireLocks() {
        if (wakeLock == null) {
            PowerManager pm = (PowerManager) getSystemService(POWER_SERVICE);
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "lanmic");
            wakeLock.setReferenceCounted(false);
        }
        if (!wakeLock.isHeld()) wakeLock.acquire();

        if (wifiLock == null) {
            WifiManager wm = (WifiManager) getSystemService(Context.WIFI_SERVICE);
            wifiLock = wm.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "lanmic");
            wifiLock.setReferenceCounted(false);
        }
        if (!wifiLock.isHeld()) wifiLock.acquire();
    }

    private void stopAll() {
        stopRequested = true;
        running = false;
        if (wakeLock != null && wakeLock.isHeld()) wakeLock.release();
        if (wifiLock != null && wifiLock.isHeld()) wifiLock.release();
        stopForeground(true);
    }

    /**
     * 开麦克风。lowLatency=true 时把 AudioRecord 缓冲压到 20ms 以内（很多廉价机的
     * getMinBufferSize 会给 40~80ms，那是白送的延迟），开不出来就退回 minBuf。
     */
    private AudioRecord openRecorder(int rate, int frameBytes, boolean lowLatency) {
        int minBuf = AudioRecord.getMinBufferSize(rate,
                AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
        if (minBuf <= 0) return null;

        int want = minBuf;
        if (lowLatency) {
            int cap = (int) (rate * 0.015f) * 2;         // 15ms 上限（再小容易在廉价机上丢块）
            want = Math.min(minBuf, cap);
            want = Math.max(want, frameBytes * 2);       // 至少两帧，避免读不出来
        } else {
            want = Math.max(minBuf, frameBytes * 4);
        }

        AudioRecord rec = tryOpen(MediaRecorder.AudioSource.VOICE_RECOGNITION, rate, want);
        if (rec == null) rec = tryOpen(MediaRecorder.AudioSource.MIC, rate, want);
        if (rec == null && want != minBuf) {
            rec = tryOpen(MediaRecorder.AudioSource.VOICE_RECOGNITION, rate, minBuf);
            if (rec == null) rec = tryOpen(MediaRecorder.AudioSource.MIC, rate, minBuf);
        }
        if (rec != null) bufBytesUsed = want;
        return rec;
    }

    private AudioRecord tryOpen(int source, int rate, int bufBytes) {
        AudioRecord rec;
        try {
            rec = new AudioRecord(source, rate,
                    AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, bufBytes);
        } catch (Throwable t) {
            return null;
        }
        if (rec.getState() != AudioRecord.STATE_INITIALIZED) {
            try { rec.release(); } catch (Throwable ignored) { }
            return null;
        }
        return rec;
    }

    /** 设备原生输出采样率（Android 4.4 上也基本是 44100/48000），拿不到就按 48k */
    static int nativeRate(Context ctx) {
        try {
            AudioManager am = (AudioManager) ctx.getSystemService(Context.AUDIO_SERVICE);
            if (am != null) {
                String sr = am.getProperty(AudioManager.PROPERTY_OUTPUT_SAMPLE_RATE);
                if (sr != null) {
                    int v = Integer.parseInt(sr.trim());
                    if (v >= 16000 && v <= 96000) return v;
                }
            }
        } catch (Throwable ignored) { }
        return 48000;
    }

    private void streamLoop(String ip, int port, int rate, int pktMs, boolean lowLatency) {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);

        int frameSamples = rate * pktMs / 1000;   // 5ms → 80(16k) / 220(44.1k)
        int frameBytes = frameSamples * 2;

        AudioRecord record = openRecorder(rate, frameBytes, lowLatency);
        if (record == null) {
            errorMsg = "麦克风打开失败（权限或设备被占用）";
            running = false;
            return;
        }

        DatagramSocket socket = null;
        try {
            socket = new DatagramSocket();
            socket.setSendBufferSize(65536);
            // IPTOS_LOWDELAY：让 AP / 路由器优先转发音频包，减少 Wi-Fi 排队抖动
            try { socket.setTrafficClass(0x10); } catch (Throwable ignored) { }
            InetAddress addr = InetAddress.getByName(ip);

            byte[] frame = new byte[HEADER + frameBytes];
            frame[0] = (byte) 0xA5;
            frame[1] = (byte) 0x5A;
            frame[4] = (byte) (frameBytes & 0xFF);
            frame[5] = (byte) ((frameBytes >> 8) & 0xFF);
            frame[6] = (byte) (rate & 0xFF);
            frame[7] = (byte) ((rate >> 8) & 0xFF);

            short[] samples = new short[frameSamples];
            DatagramPacket packet = new DatagramPacket(frame, frame.length, addr, port);

            record.startRecording();
            long t0 = SystemClock.elapsedRealtime();
            int seq = 0;

            while (!stopRequested) {
                int got = 0;
                while (got < frameSamples) {
                    int n = record.read(samples, got, frameSamples - got);
                    if (n > 0) {
                        got += n;
                    } else if (n < 0) {
                        throw new IOException("AudioRecord read error " + n);
                    }
                }
                if (stopRequested) break;

                frame[2] = (byte) (seq & 0xFF);
                frame[3] = (byte) ((seq >> 8) & 0xFF);
                int tick = (int) (SystemClock.elapsedRealtime() - t0);
                frame[8] = (byte) (tick & 0xFF);
                frame[9] = (byte) ((tick >> 8) & 0xFF);

                int p = HEADER;
                for (int i = 0; i < frameSamples; i++) {
                    short v = samples[i];
                    frame[p++] = (byte) (v & 0xFF);
                    frame[p++] = (byte) ((v >> 8) & 0xFF);
                }

                socket.send(packet);
                seq = (seq + 1) & 0xFFFF;
                packets++;
            }
        } catch (Throwable t) {
            if (!stopRequested) {
                errorMsg = "推流中断：" + t;
            }
        } finally {
            try { record.stop(); } catch (Throwable ignored) { }
            try { record.release(); } catch (Throwable ignored) { }
            if (socket != null) socket.close();
            running = false;
            if (!stopRequested) stopSelf();
        }
    }
}
