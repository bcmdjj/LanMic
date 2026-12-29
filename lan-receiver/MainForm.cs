using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;

namespace LanMicReceiver
{
    internal sealed class MainForm : Form
    {
        internal static bool PreviewMode;
        internal static string PreviewPath;
        internal static string SnapPath;
        internal static int SnapAfterMs;

        private readonly Mixer _mixer = new Mixer();
        private LanLink _link;
        private IAudioOut _player;
        private string _outBackend = "-";
        private string _outError;
        private readonly Timer _timer = new Timer();

        private Button _btnRestart;
        private Button _btnFw;
        private string _fwState = "未检查";
        private TrackBar _trackTarget;
        private Label _lblTarget;
        private CheckBox _chkAuto;
        private TrackBar _trackGain;
        private Label _lblGain;
        private CheckBox _chkMute;
        private Panel _panelCh;
        private Label _lblStats;
        private Label _lblInfo;
        private CheckBox _chkAec;
        private CheckBox _chkNs;
        private ComboBox _cmbStrength;
        private ComboBox _cmbEnhance;
        private Label _lblDsp;

        private readonly Dictionary<string, ChannelRow> _rows = new Dictionary<string, ChannelRow>();

        private sealed class ChannelRow
        {
            public MixChannel Channel;
            public Label Head;
            public TrackBar Gain;
            public Label Db;
            public CheckBox Mute;
        }

        public MainForm()
        {
            Text = "局域网麦克风接收器 (UDP · 多路混音)";
            ClientSize = new Size(640, 700);
            MinimumSize = new Size(660, 620);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            Label lblDelay = new Label();
            lblDelay.Text = "目标缓冲：";
            lblDelay.Location = new Point(16, 20);
            lblDelay.AutoSize = true;

            _trackTarget = new TrackBar();
            _trackTarget.Minimum = 10;
            _trackTarget.Maximum = 150;
            _trackTarget.TickFrequency = 10;
            _trackTarget.SmallChange = 5;
            _trackTarget.LargeChange = 10;
            _trackTarget.Value = 20;
            _trackTarget.Location = new Point(96, 12);
            _trackTarget.Width = 320;
            _trackTarget.ValueChanged += delegate { UpdateTargetLabel(); };

            _lblTarget = new Label();
            _lblTarget.Location = new Point(424, 20);
            _lblTarget.AutoSize = true;
            _lblTarget.Text = "20 ms";

            _chkAuto = new CheckBox();
            _chkAuto.Text = "自适应";
            _chkAuto.Checked = true;
            _chkAuto.Location = new Point(424, 44);
            _chkAuto.AutoSize = true;
            _chkAuto.CheckedChanged += delegate
            {
                _mixer.AutoBuffer = _chkAuto.Checked;
                UpdateTargetLabel();
            };

            Label lblGain = new Label();
            lblGain.Text = "总增益：";
            lblGain.Location = new Point(16, 66);
            lblGain.AutoSize = true;

            _trackGain = new TrackBar();
            _trackGain.Minimum = -20;
            _trackGain.Maximum = 30;
            _trackGain.TickFrequency = 5;
            _trackGain.SmallChange = 1;
            _trackGain.LargeChange = 5;
            _trackGain.Value = 0;
            _trackGain.Location = new Point(96, 58);
            _trackGain.Width = 320;
            _trackGain.ValueChanged += delegate { ApplyGain(); };

            _lblGain = new Label();
            _lblGain.Location = new Point(424, 66);
            _lblGain.AutoSize = false;
            _lblGain.Size = new Size(70, 20);
            _lblGain.Text = "0 dB";

            _chkMute = new CheckBox();
            _chkMute.Text = "静音";
            _chkMute.Location = new Point(500, 64);
            _chkMute.AutoSize = true;
            _chkMute.CheckedChanged += delegate
            {
                if (_player != null) _player.Muted = _chkMute.Checked;
            };

            _chkAec = new CheckBox();
            _chkAec.Text = "回声消除";
            _chkAec.Location = new Point(16, 100);
            _chkAec.AutoSize = true;
            _chkAec.CheckedChanged += delegate { ApplyDsp(); };

            _chkNs = new CheckBox();
            _chkNs.Text = "降噪";
            _chkNs.Location = new Point(104, 100);
            _chkNs.AutoSize = true;
            _chkNs.Checked = true;
            _chkNs.CheckedChanged += delegate { ApplyDsp(); };

            _cmbStrength = new ComboBox();
            _cmbStrength.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbStrength.Location = new Point(160, 98);
            _cmbStrength.Size = new Size(96, 24);
            _cmbStrength.Items.AddRange(new object[] { "弱", "中", "强" });
            _cmbStrength.SelectedIndex = 1;
            _cmbStrength.SelectedIndexChanged += delegate { ApplyDsp(); };

            _cmbEnhance = new ComboBox();
            _cmbEnhance.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbEnhance.Location = new Point(264, 98);
            _cmbEnhance.Size = new Size(100, 24);
            _cmbEnhance.Items.AddRange(new object[] { "人声增强关", "人声增强轻", "人声增强强" });
            _cmbEnhance.SelectedIndex = 0;
            _cmbEnhance.SelectedIndexChanged += delegate { ApplyEnhance(); };

            _lblDsp = new Label();
            _lblDsp.Location = new Point(372, 100);
            _lblDsp.Size = new Size(252, 20);
            _lblDsp.ForeColor = Color.DimGray;
            _lblDsp.Text = "DSP：检测中…";

            Label lblChHeader = new Label();
            lblChHeader.Text = "输入通道（每台手机单独一行，可独立调音量 / 静音）：";
            lblChHeader.Location = new Point(16, 134);
            lblChHeader.AutoSize = true;
            lblChHeader.ForeColor = Color.DimGray;

            _panelCh = new Panel();
            _panelCh.Location = new Point(16, 158);
            _panelCh.Size = new Size(600, 192);
            _panelCh.AutoScroll = true;
            _panelCh.BorderStyle = BorderStyle.FixedSingle;

            _btnRestart = new Button();
            _btnRestart.Text = "重新监听";
            _btnRestart.Location = new Point(16, 360);
            _btnRestart.Size = new Size(108, 32);
            _btnRestart.Click += delegate { RestartLink(); };

            _btnFw = new Button();
            _btnFw.Text = "放行防火墙";
            _btnFw.Location = new Point(130, 360);
            _btnFw.Size = new Size(108, 32);
            _btnFw.Click += delegate { FixFirewall(); };

            _lblInfo = new Label();
            _lblInfo.Location = new Point(248, 364);
            _lblInfo.Size = new Size(370, 26);
            _lblInfo.ForeColor = Color.DimGray;
            _lblInfo.Text = "";

            _lblStats = new Label();
            _lblStats.Location = new Point(16, 402);
            _lblStats.Size = new Size(608, 282);
            _lblStats.Font = new Font("Consolas", 10f);
            _lblStats.Text = "启动中…";

            Controls.Add(lblDelay);
            Controls.Add(_trackTarget);
            Controls.Add(_lblTarget);
            Controls.Add(_chkAuto);
            Controls.Add(lblGain);
            Controls.Add(_trackGain);
            Controls.Add(_lblGain);
            Controls.Add(_chkMute);
            Controls.Add(_chkAec);
            Controls.Add(_chkNs);
            Controls.Add(_cmbStrength);
            Controls.Add(_cmbEnhance);
            Controls.Add(_lblDsp);
            Controls.Add(lblChHeader);
            Controls.Add(_panelCh);
            Controls.Add(_btnRestart);
            Controls.Add(_btnFw);
            Controls.Add(_lblInfo);
            Controls.Add(_lblStats);

            _timer.Interval = 250;
            _timer.Tick += delegate { Tick(); };

            Load += delegate
            {
                if (PreviewMode)
                {
                    _lblInfo.Text = "本机 IP：192.168.10.3（预览）";
                    InjectPreviewChannels();
                    _timer.Start();
                    for (int i = 0; i < 25; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(60); }
                    try { SnapshotTo(PreviewPath); }
                    catch (Exception ex) { System.IO.File.WriteAllText(PreviewPath + ".err.txt", ex.ToString()); }
                    BeginInvoke((Action)delegate { Close(); });
                    return;
                }

                _lblInfo.Text = "本机 IP：" + string.Join(", ", LocalIPv4());
                DspBridge.Init();
                ApplyDsp();
                ApplyGain();
                ApplyEnhance();
                CheckFirewallOnStart();
                OpenPlayer();
                RestartLink();
                _timer.Start();

                if (SnapPath != null)
                {
                    Timer snap = new Timer();
                    snap.Interval = SnapAfterMs;
                    snap.Tick += delegate
                    {
                        snap.Stop();
                        try { SnapshotTo(SnapPath); }
                        catch (Exception ex) { System.IO.File.WriteAllText(SnapPath + ".err.txt", ex.ToString()); }
                        Close();
                    };
                    snap.Start();
                }
            };
            FormClosing += delegate { StopAll(); };
        }

        private static string[] LocalIPv4()
        {
            var kept = new List<string>();
            try
            {
                var list = new List<string>();
                foreach (IPAddress ip in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork) list.Add(ip.ToString());
                }
                for (int i = 0; i < list.Count && i < 3; i++) kept.Add(list[i]);
                if (kept.Count > 0) return kept.ToArray();
                return new string[] { "未知" };
            }
            catch
            {
                return new string[] { "未知" };
            }
        }

        private void UpdateTargetLabel()
        {
            _mixer.TargetBufferMs = _trackTarget.Value;
            _lblTarget.Text = _chkAuto.Checked
                ? _trackTarget.Value + " ms（自动 " + _mixer.EffectiveTargetMs + "）"
                : _trackTarget.Value + " ms";
            _mixer.MaxBufferMs = _trackTarget.Value + 110;
        }

        private void ApplyGain()
        {
            int db = _trackGain.Value;
            _lblGain.Text = (db > 0 ? "+" + db : db.ToString()) + " dB";
            if (_player != null) _player.SetGainDb(db);
        }

        private void OpenPlayer()
        {
            if (_player != null) return;
            _mixer.TargetBufferMs = _trackTarget.Value;
            _mixer.MaxBufferMs = _trackTarget.Value + 110;

            // 首选 WASAPI（输出侧只多一个设备周期），失败再退回 waveOut
            try
            {
                WasapiPlayer w = new WasapiPlayer(_mixer);
                w.SetGainDb(_trackGain.Value);
                w.Muted = _chkMute.Checked;
                w.Open();
                _player = w;
                _outBackend = w.Backend;
                _outError = null;
                return;
            }
            catch (Exception ex1)
            {
                _outError = "WASAPI 不可用：" + ex1.Message;
            }

            try
            {
                WaveOutPlayer wo = new WaveOutPlayer(_mixer);
                wo.SetGainDb(_trackGain.Value);
                wo.Muted = _chkMute.Checked;
                wo.Open();
                _player = wo;
                _outBackend = wo.Backend + "（回退）";
            }
            catch (Exception ex2)
            {
                _player = null;
                if (_link != null) _link.LastError = "播放设备打开失败：" + ex2.Message;
                else _lblInfo.Text = "播放设备打开失败：" + ex2.Message;
            }
        }

        private static long ConcealTotal(MixChannel[] chs)
        {
            long n = 0;
            for (int i = 0; i < chs.Length; i++) n += chs[i].Concealed;
            return n;
        }

        private void ApplyEnhance()
        {
            if (_mixer == null || _cmbEnhance == null) return;
            _mixer.Enhance = _cmbEnhance.SelectedIndex < 0 ? 0 : _cmbEnhance.SelectedIndex;
        }

        private void ApplyDsp()
        {
            if (_chkAec == null || _mixer == null) return;
            _mixer.AecEnabled = _chkAec.Checked;
            _mixer.NsEnabled = _chkNs.Checked;
            _mixer.NsStrength = _cmbStrength.SelectedIndex < 0 ? 1 : _cmbStrength.SelectedIndex;
            _mixer.SyncDspConfig();

            string state = (DspBridge.Available ? "SpeexDSP 已加载" : "未加载");
            _lblDsp.Text = "DSP：" + state
                + (DspBridge.Available ? "  AEC " + (_chkAec.Checked ? "开" : "关") + " / 降噪 " + (_chkNs.Checked ? _cmbStrength.SelectedItem.ToString() : "关") : "");
            if (!DspBridge.Available) _lblDsp.Text = "DSP：" + DspBridge.Status;
        }

        private void CheckFirewallOnStart()
        {
            if (!Firewall.IsElevated())
            {
                _fwState = Firewall.RuleExists(50001) && Firewall.RuleExists(50002)
                    ? "已放行" : "未放行（点“放行防火墙”）";
                return;
            }

            string log;
            bool ok = Firewall.EnsureRules(out log);
            _fwState = ok ? "已放行（所有网络类型）" : "放行失败";
        }

        private void FixFirewall()
        {
            if (!Firewall.IsElevated())
            {
                if (!Firewall.RunSelfElevatedFix())
                {
                    MessageBox.Show(this, "提权被取消，可以用管理员身份手动运行本程序，或在命令行执行：\r\n" +
                        "netsh advfirewall firewall add rule name=\"LanMic UDP 50001\" dir=in action=allow protocol=UDP localport=50001 profile=any",
                        "需要管理员权限", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                System.Threading.Thread.Sleep(1500);
            }
            else
            {
                string log;
                Firewall.EnsureRules(out log);
            }

            _fwState = Firewall.RuleExists(50001) && Firewall.RuleExists(50002) ? "已放行（所有网络类型）" : "仍未放行";
            _lblInfo.Text = "防火墙：" + _fwState;
            Tick();
        }

        private void RestartLink()
        {
            StopLink();
            try
            {
                _link = new LanLink(_mixer);
                _link.Open();
            }
            catch (Exception ex)
            {
                _link = null;
                MessageBox.Show(this,
                    "端口监听失败：" + ex.Message +
                    "\r\n可能已有另一个实例在运行，或 50001/50002 端口被占用。",
                    "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        internal void InjectPreviewChannels()
        {
            string[] ips = { "192.168.10.9", "192.168.10.10", "192.168.10.11" };
            int[] rates = { 16000, 44100, 16000 };
            for (int k = 0; k < ips.Length; k++)
            {
                int n = rates[k] / 100;
                short[] buf = new short[n];
                for (int i = 0; i < n; i++) buf[i] = (short)(Math.Sin(i * 0.2) * 8000);
                for (int f = 0; f < 12; f++) _mixer.Feed(ips[k], buf, n, rates[k], f);
            }
        }

        internal void SnapshotTo(string path)
        {
            using (Bitmap bmp = new Bitmap(Width, Height))
            {
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                try { System.IO.File.WriteAllText(path + ".txt", _lblStats.Text + "\r\n---\r\n" + _lblInfo.Text); } catch { }
            }
        }

        private void Tick()
        {
            if (_player == null && !PreviewMode) OpenPlayer();
            SyncChannelRows();

            MixChannel[] chs = _mixer.Snapshot();

            string text = "";
            if (PreviewMode)
            {
                text = "（预览模式：未监听端口，仅用于检查界面）\r\n";
            }
            else if (_link == null)
            {
                text = "未在监听。点“重新监听”重试。\r\n";
            }
            else
            {
                text += "监听状态：探测口50001 " + (_link.DiscoveryListening ? "开" : "关")
                      + "   音频口50002 " + (_link.AudioListening ? "开" : "关")
                      + "   通道数：" + chs.Length + " / " + Mixer.MaxChannels + "\r\n";
                text += "收到探测：" + _link.Probes + " 次    最近推流：" + _link.PeerIp + "\r\n";
                text += "音频包：" + _link.Packets + "   异常包：" + _link.Bad
                      + "   音频口收包：" + _link.RawPackets + "\r\n";
                text += "音频口最近来源：" + _link.LastAudioFrom + "（" + _link.LastAudioLen + " 字节）"
                      + (chs.Length == 0 && _link.RawPackets > 0 ? "  ← 包到了但没建通道，看异常包是否在涨" : "") + "\r\n";

                text += "输出：" + _outBackend + (string.IsNullOrEmpty(_outError) ? "" : "  ← " + _outError) + "\r\n";
                text += "输出块：" + (_player != null ? _player.FrameCount : 0)
                      + "   静音块：" + (_player != null ? _player.Underruns : 0)
                      + "   缓冲目标：" + _mixer.EffectiveTargetMs + " ms" + (_mixer.AutoBuffer ? "(自适应/上限" + _mixer.TargetBufferMs + ")" : "") + "\r\n";
                text += "人声增强：" + (new string[] { "关", "轻", "强" }[_mixer.Enhance])
                      + "   软限幅：" + _mixer.Limited + "   丢包补偿样本：" + ConcealTotal(chs) + "\r\n";
                text += "DSP：" + (DspBridge.Available ? "AEC " + (_mixer.AecEnabled ? "开" : "关") + "  降噪 " + (_mixer.NsEnabled ? (new string[] { "弱", "中", "强" }[_mixer.NsStrength]) : "关") + "（SpeexDSP）" : DspBridge.Status) + "\r\n";
                text += "防火墙：" + _fwState + "\r\n";
                text += "混音削顶：" + _mixer.Clipped + "   写失败：" + (_player != null ? _player.WriteErrors : 0) + "\r\n";

                if (!string.IsNullOrEmpty(_link.LastError)) text += "错误：" + _link.LastError + "\r\n";
            }

            text += "\r\n使用：每台手机装 LanMic.apk → 填同一个电脑 IP（或用“发现电脑”）→ 开始推流。\r\n";
            text += "最多 " + Mixer.MaxChannels + " 台同时输入，声音自动叠加；每路行内可单独调音量或静音。\r\n";
            text += "首次运行若弹出防火墙提示，请勾选“专用网络”并允许，否则手机找不到电脑。\r\n";
            text += "缓冲偏大就把滑条调小；声音断续就调大。混音削顶持续增长说明总音量过大，降某路增益或总增益。\r\n";

            _lblStats.Text = text;
        }

        private void SyncChannelRows()
        {
            MixChannel[] chs = _mixer.Snapshot();
            bool need = chs.Length != _rows.Count;
            if (!need)
            {
                foreach (MixChannel c in chs)
                {
                    if (!_rows.ContainsKey(c.Ip)) { need = true; break; }
                }
            }
            if (need)
            {
                _panelCh.SuspendLayout();
                _panelCh.Controls.Clear();
                _rows.Clear();

                int y = 4;
                foreach (MixChannel c in chs)
                {
                    _panelCh.Controls.Add(BuildRow(c, y));
                    y += 38;
                }
                _panelCh.ResumeLayout();
            }

            int now = Environment.TickCount;
            foreach (ChannelRow r in _rows.Values)
            {
                MixChannel c = r.Channel;
                bool live = now - (int)c.LastSeen < 3000;
                r.Head.Text = c.Ip + "  " + (c.Rate > 0 ? (c.Rate / 1000) + "kHz" : "-")
                            + "  包" + c.Packets + " 丢" + c.Lost + (live ? "" : " [已停]");
                r.Head.ForeColor = live ? Color.Black : Color.Gray;
            }
        }

        private Control BuildRow(MixChannel c, int y)
        {
            Label head = new Label();
            head.Location = new Point(4, 10);
            head.Size = new Size(190, 20);
            head.Font = new Font("Microsoft YaHei UI", 8f);
            head.Text = c.Ip;

            TrackBar gain = new TrackBar();
            gain.Minimum = -20;
            gain.Maximum = 30;
            gain.TickFrequency = 10;
            gain.SmallChange = 1;
            gain.LargeChange = 5;
            gain.Value = 0;
            gain.Location = new Point(196, 2);
            gain.Width = 250;
            gain.Height = 32;

            Label db = new Label();
            db.Location = new Point(450, 10);
            db.Size = new Size(52, 20);
            db.Font = new Font("Microsoft YaHei UI", 8f);
            db.Text = "0 dB";

            CheckBox mute = new CheckBox();
            mute.Location = new Point(504, 9);
            mute.Size = new Size(60, 22);
            mute.Font = new Font("Microsoft YaHei UI", 8f);
            mute.Text = "静音";

            gain.ValueChanged += delegate
            {
                db.Text = (gain.Value > 0 ? "+" : "") + gain.Value + " dB";
                c.SetGainDb(gain.Value);
            };
            mute.CheckedChanged += delegate { c.Muted = mute.Checked; };

            ChannelRow row = new ChannelRow();
            row.Channel = c;
            row.Head = head;
            row.Gain = gain;
            row.Db = db;
            row.Mute = mute;
            _rows[c.Ip] = row;

            PanelRow rowPanel = new PanelRow(head, gain, db, mute);
            rowPanel.Location = new Point(0, y);
            rowPanel.Size = new Size(578, 36);
            return rowPanel;
        }

        /// <summary>把一行控件包成一个容器，方便整行加入面板。</summary>
        private sealed class PanelRow : Panel
        {
            public PanelRow(Control a, Control b, Control c, Control d)
            {
                Controls.AddRange(new Control[] { a, b, c, d });
            }
        }

        private void StopLink()
        {
            if (_link != null)
            {
                _link.Dispose();
                _link = null;
            }
        }

        private void StopAll()
        {
            StopLink();
            if (_player != null)
            {
                _player.Dispose();
                _player = null;
            }
        }
    }
}
