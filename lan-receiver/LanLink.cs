using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LanMicReceiver
{
    /// <summary>UDP 接收：50001 应答手机广播探测，50002 收 10ms 一包的 PCM。</summary>
    internal sealed class LanLink : IDisposable
    {
        public const int DiscoveryPort = 50001;
        public const int AudioPort = 50002;

        private const byte Magic1 = 0xA5;
        private const byte Magic2 = 0x5A;
        private const int Header = 10;

        private readonly Mixer _mixer;
        private Socket _audio;
        private Socket _disc;
        private Thread _audioThread;
        private Thread _discThread;
        private Thread _beaconThread;
        private volatile bool _run;

        private readonly short[] _samples = new short[2048];

        public long Packets;
        public long RawPackets;
        public volatile string LastAudioFrom = "-";
        public volatile int LastAudioLen;
        public long Bad;
        public long Probes;
        public volatile int Rate;
        public volatile int FrameSamples;
        public volatile bool AudioListening;
        public volatile bool DiscoveryListening;
        public volatile string PeerIp = "-";
        public volatile string LastError;
        public volatile int PeerCount;

        public LanLink(Mixer mixer)
        {
            _mixer = mixer;
        }

        public void Open()
        {
            LastError = null;

            _audio = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _audio.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _audio.ReceiveBufferSize = 512 * 1024;
            _audio.ReceiveTimeout = 300;
            _audio.Bind(new IPEndPoint(IPAddress.Any, AudioPort));

            _disc = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _disc.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _disc.ReceiveBufferSize = 64 * 1024;
            _disc.ReceiveTimeout = 300;
            _disc.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));

            AudioListening = true;
            DiscoveryListening = true;
            _run = true;

            _audioThread = new Thread(AudioLoop);
            _audioThread.IsBackground = true;
            _audioThread.Priority = ThreadPriority.AboveNormal;
            _audioThread.Start();

            _discThread = new Thread(DiscoveryLoop);
            _discThread.IsBackground = true;
            _discThread.Start();

            _beaconThread = new Thread(BeaconLoop);
            _beaconThread.IsBackground = true;
            _beaconThread.Start();
        }

        /// <summary>每秒广播一次自己的存在，手机即使收不到单播应答也能被动发现。</summary>
        private void BeaconLoop()
        {
            byte[] msg = Encoding.ASCII.GetBytes("LANMIC-PC/1 " + AudioPort);
            while (_run)
            {
                try
                {
                    _disc.SendTo(msg, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                }
                catch { }

                try
                {
                    foreach (IPAddress bc in LocalBroadcasts())
                    {
                        try { _disc.SendTo(msg, new IPEndPoint(bc, DiscoveryPort)); } catch { }
                    }
                }
                catch { }

                for (int i = 0; i < 10 && _run; i++) Thread.Sleep(100);
            }
        }

        private static System.Collections.Generic.List<IPAddress> LocalBroadcasts()
        {
            var result = new System.Collections.Generic.List<IPAddress>();
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface ni in
                         System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in
                             ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        if (mask.Length != 4) continue;

                        byte[] bc = new byte[4];
                        bool any = false;
                        for (int i = 0; i < 4; i++)
                        {
                            bc[i] = (byte)(ip[i] | (byte)~mask[i]);
                            if ((byte)~mask[i] != 0) any = true;
                        }
                        if (any) result.Add(new IPAddress(bc));
                    }
                }
            }
            catch { }
            return result;
        }

        private void DiscoveryLoop()
        {
            byte[] buf = new byte[512];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            byte[] reply = Encoding.ASCII.GetBytes("LANMIC-PC/1 " + AudioPort);

            while (_run)
            {
                try
                {
                    int n = _disc.ReceiveFrom(buf, ref remote);
                    if (n <= 0) continue;
                    string text = Encoding.ASCII.GetString(buf, 0, n);
                    if (text.StartsWith("LANMIC?", StringComparison.Ordinal))
                    {
                        Probes++;
                        _disc.SendTo(reply, remote);
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode != SocketError.TimedOut && _run) LastError = se.Message;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_run) LastError = ex.Message;
                }
            }
            DiscoveryListening = false;
        }

        private void AudioLoop()
        {
            byte[] buf = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

            while (_run)
            {
                try
                {
                    int n = _audio.ReceiveFrom(buf, ref remote);
                    if (n > 0)
                    {
                        RawPackets++;
                        LastAudioFrom = remote.ToString();
                        LastAudioLen = n;
                        Parse(buf, n, remote);
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode != SocketError.TimedOut && _run) LastError = se.Message;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_run) LastError = ex.Message;
                }
            }
            AudioListening = false;
        }

        private void Parse(byte[] buf, int n, EndPoint remote)
        {
            if (n < Header || buf[0] != Magic1 || buf[1] != Magic2)
            {
                Bad++;
                return;
            }

            int seq = buf[2] | (buf[3] << 8);
            int len = buf[4] | (buf[5] << 8);
            int rate = buf[6] | (buf[7] << 8);

            if (len <= 0 || len > 1800 || (len & 1) != 0 || n < Header + len || rate < 4000 || rate > 96000)
            {
                Bad++;
                return;
            }

            int count = len / 2;
            int p = Header;
            for (int i = 0; i < count; i++)
            {
                _samples[i] = (short)(buf[p] | (buf[p + 1] << 8));
                p += 2;
            }
            IPEndPoint from = remote as IPEndPoint;
            string ip = from != null ? from.Address.ToString() : "unknown";
            _mixer.Feed(ip, _samples, count, rate, seq);

            Packets++;
            Rate = rate;
            FrameSamples = count;
            PeerIp = ip;
            PeerCount = _mixer.Snapshot().Length;
        }

        public void Close()
        {
            _run = false;
            try { if (_audio != null) _audio.Close(); } catch { }
            try { if (_disc != null) _disc.Close(); } catch { }
            Thread t1 = _audioThread;
            Thread t2 = _discThread;
            Thread t3 = _beaconThread;
            _audioThread = null;
            _discThread = null;
            _beaconThread = null;
            if (t1 != null && t1.IsAlive) t1.Join(300);
            if (t2 != null && t2.IsAlive) t2.Join(300);
            if (t3 != null && t3.IsAlive) t3.Join(300);
            AudioListening = false;
            DiscoveryListening = false;
        }

        public void Dispose()
        {
            Close();
            if (_audio != null) { _audio.Dispose(); _audio = null; }
            if (_disc != null) { _disc.Dispose(); _disc = null; }
        }
    }
}
