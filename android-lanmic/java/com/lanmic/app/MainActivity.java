package com.lanmic.app;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.net.wifi.WifiManager;
import android.os.Bundle;
import android.os.Handler;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.RadioButton;
import android.widget.TextView;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketTimeoutException;

public class MainActivity extends Activity {

    public static final int DISCOVERY_PORT = 50001;
    public static final int AUDIO_PORT = 50002;

    private TextView statusView;
    private RadioButton rb16;
    private RadioButton rb44;
    private RadioButton rbP5;
    private RadioButton rbP10;
    private RadioButton rbBufLow;
    private RadioButton rbBufSafe;
    private EditText etIp;
    private final Handler handler = new Handler();

    private volatile String peerIp = null;
    private volatile int peerPort = AUDIO_PORT;
    private volatile boolean discovering = false;

    private final Runnable poller = new Runnable() {
        public void run() {
            renderStatus();
            handler.postDelayed(this, 500);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        setContentView(R.layout.activity_main);
        statusView = (TextView) findViewById(R.id.status);
        rb16 = (RadioButton) findViewById(R.id.rb16);
        rb44 = (RadioButton) findViewById(R.id.rb44);
        rbP5 = (RadioButton) findViewById(R.id.rbP5);
        rbP10 = (RadioButton) findViewById(R.id.rbP10);
        rbBufLow = (RadioButton) findViewById(R.id.rbBufLow);
        rbBufSafe = (RadioButton) findViewById(R.id.rbBufSafe);
        etIp = (EditText) findViewById(R.id.etIp);

        ((Button) findViewById(R.id.btnDiscover)).setOnClickListener(new View.OnClickListener() {
            public void onClick(View v) {
                discover();
            }
        });

        ((Button) findViewById(R.id.btnStart)).setOnClickListener(new View.OnClickListener() {
            public void onClick(View v) {
                String manual = etIp.getText().toString().trim();
                String ip;
                int port;
                if (manual.length() > 0) {
                    ip = manual;
                    port = AUDIO_PORT;
                } else {
                    ip = peerIp;
                    port = peerPort;
                }
                if (ip == null) {
                    statusView.setText("还没有找到电脑。\n点“发现电脑”，或者直接在上面的输入框里填电脑 IP（例如 192.168.10.3）。");
                    return;
                }
                int rate = rb44.isChecked() ? LanMicService.nativeRate(MainActivity.this) : 16000;
                int pktMs = rbP10.isChecked() ? 10 : 5;
                boolean lowBuf = !rbBufSafe.isChecked();
                Intent i = new Intent(MainActivity.this, LanMicService.class);
                i.setAction(LanMicService.ACTION_START);
                i.putExtra(LanMicService.EXTRA_IP, ip);
                i.putExtra(LanMicService.EXTRA_PORT, peerPort);
                i.putExtra(LanMicService.EXTRA_RATE, rate);
                i.putExtra(LanMicService.EXTRA_PACKET_MS, pktMs);
                i.putExtra(LanMicService.EXTRA_BUF_LOW, lowBuf);
                startService(i);
            }
        });

        ((Button) findViewById(R.id.btnStop)).setOnClickListener(new View.OnClickListener() {
            public void onClick(View v) {
                Intent i = new Intent(MainActivity.this, LanMicService.class);
                i.setAction(LanMicService.ACTION_STOP);
                startService(i);
            }
        });
    }

    @Override
    protected void onResume() {
        super.onResume();
        handler.post(poller);
    }

    @Override
    protected void onPause() {
        super.onPause();
        handler.removeCallbacks(poller);
    }

    private String localIp() {
        try {
            WifiManager wm = (WifiManager) getSystemService(Context.WIFI_SERVICE);
            int ip = wm.getConnectionInfo().getIpAddress();
            if (ip == 0) return "未连接 Wi-Fi";
            return ((ip & 0xff) + "." + ((ip >> 8) & 0xff) + "." + ((ip >> 16) & 0xff) + "." + ((ip >> 24) & 0xff));
        } catch (Throwable t) {
            return "未知";
        }
    }

    private InetAddress subnetBroadcastAddress() {
        try {
            WifiManager wm = (WifiManager) getSystemService(Context.WIFI_SERVICE);
            android.net.DhcpInfo info = wm.getDhcpInfo();
            int ip = info.ipAddress;
            int mask = info.netmask;
            if (ip == 0 || mask == 0) return null;
            int bc = (ip & mask) | ~mask;
            byte[] addr = new byte[]{
                    (byte) (bc & 0xff), (byte) ((bc >> 8) & 0xff),
                    (byte) ((bc >> 16) & 0xff), (byte) ((bc >> 24) & 0xff)
            };
            return InetAddress.getByAddress(addr);
        } catch (Throwable t) {
            return null;
        }
    }

    private void discover() {
        if (discovering) return;
        discovering = true;
        statusView.setText("正在搜索电脑…（约 3 秒，同时在听电脑的广播）");

        new Thread(new Runnable() {
            public void run() {
                String foundIp = null;
                int foundPort = AUDIO_PORT;
                String err = null;
                DatagramSocket socket = null;
                try {
                    // 绑定 50001：既能主动发探测，也能被动收到电脑每秒一次的广播
                    socket = new DatagramSocket(null);
                    socket.setReuseAddress(true);
                    socket.bind(new InetSocketAddress(DISCOVERY_PORT));
                    socket.setBroadcast(true);

                    byte[] q = "LANMIC?/1".getBytes("US-ASCII");
                    InetAddress global = InetAddress.getByName("255.255.255.255");
                    socket.send(new DatagramPacket(q, q.length, global, DISCOVERY_PORT));
                    InetAddress subnet = subnetBroadcastAddress();
                    if (subnet != null) {
                        socket.send(new DatagramPacket(q, q.length, subnet, DISCOVERY_PORT));
                    }

                    socket.setSoTimeout(500);
                    byte[] buf = new byte[256];
                    long deadline = System.currentTimeMillis() + 3000;
                    while (System.currentTimeMillis() < deadline) {
                        DatagramPacket r = new DatagramPacket(buf, buf.length);
                        try {
                            socket.receive(r);
                        } catch (SocketTimeoutException te) {
                            continue;
                        }
                        String resp = new String(buf, 0, r.getLength(), "US-ASCII").trim();
                        if (resp.startsWith("LANMIC-PC/1")) {
                            foundIp = r.getAddress().getHostAddress();
                            String[] parts = resp.split("\\s+");
                            if (parts.length > 1) {
                                try { foundPort = Integer.parseInt(parts[1].trim()); } catch (Throwable ignored) { }
                            }
                            break;
                        }
                    }
                } catch (Throwable t) {
                    err = t.toString();
                } finally {
                    if (socket != null) socket.close();
                }

                final String fIp = foundIp;
                final int fPort = foundPort;
                final String fErr = err;
                runOnUiThread(new Runnable() {
                    public void run() {
                        discovering = false;
                        if (fIp != null) {
                            peerIp = fIp;
                            peerPort = fPort;
                        } else {
                            peerIp = null;
                            String why = fErr == null ? "" : ("\n错误：" + fErr);
                            statusView.setText("没找到电脑。" + why
                                    + "\n\n可以直接在上面的输入框里手填电脑 IP（如 192.168.10.3），"
                                    + "再点“开始推流”；电脑端必须已打开。");
                        }
                        renderStatus();
                    }
                });
            }
        }, "lanmic-discover").start();
    }

    private void renderStatus() {
        StringBuilder sb = new StringBuilder();
        sb.append("本机 Wi-Fi IP：").append(localIp()).append("\n");
        sb.append("采样率：").append(rb44.isChecked() ? "44.1kHz" : "16kHz").append(" 单声道 16bit\n");
        sb.append("打包：").append(rbP10.isChecked() ? "10ms" : "5ms")
                .append("   采集缓冲：").append(rbBufSafe.isChecked() ? "稳健" : "低延迟").append("\n\n");
        sb.append("发现的电脑：").append(peerIp == null ? "尚未发现" : (peerIp + ":" + peerPort)).append("\n\n");

        if (LanMicService.errorMsg != null) {
            sb.append("错误：").append(LanMicService.errorMsg).append("\n\n");
        }

        if (LanMicService.running) {
            sb.append("状态：推流中\n");
            sb.append("发送包数：").append(LanMicService.packets)
                    .append("  (").append(LanMicService.packetMs).append("ms/包)");
            if (LanMicService.bufBytesUsed > 0) {
                sb.append("  缓冲 ").append(LanMicService.bufBytesUsed / 2).append(" 样本");
            }
            sb.append("\n");
            sb.append("目标：").append(LanMicService.targetIp).append(":").append(LanMicService.targetPort).append("\n");
        } else {
            sb.append("状态：未推流\n\n");
            sb.append("步骤：\n");
            sb.append("1. 电脑上先打开 LanMicReceiver.exe（自动开始监听）；\n");
            sb.append("2. 这里点“发现电脑”；\n");
            sb.append("3. 选采样率后点“开始推流”。\n");
        }
        statusView.setText(sb.toString());
    }
}
