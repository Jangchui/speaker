// AirWave Receiver 2.0 — Portable Windows Wireless Speaker (.NET 8 + WinRT)
// Combines ALL 3 wireless speaker modes with ZERO Wireless Debugging & ZERO recording prompts:
//   1. Native Bluetooth A2DP Speaker (AudioPlaybackConnection) — ALL phone apps (Spotify, YouTube, etc.),
//      mutes phone speaker automatically, zero phone app needed!
//   2. Lossless Wi-Fi DLNA/UPnP MediaRenderer (port 48912 + SSDP 1900) — stream lossless FLAC/WAV/M4A
//      directly from BubbleUPnP, Hi-Fi Cast, Symfonium, Neutron, mConnect, VLC, etc.
//   3. Lossless Wi-Fi Direct PCM (AWLP TCP port 48911 + UDP beacon 48910) — plays uncompressed 16/24-bit
//      PCM directly from AirWaveSender.apk (no screen recording, no phone speaker audio!).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;

namespace AirWaveReceiver
{
    public static class Protocol
    {
        public const int UdpDiscoveryPort = 48910;
        public const int TcpAudioPort = 48911;
        public const uint Magic = 0x504C5741; // "AWLP" little-endian
        public const byte Version = 1;
        public const byte FlagAudio = 0;
        public const byte FlagMeta = 1;
        public const byte FlagPing = 2;
        public const int HeaderSize = 20;
        public static readonly Guid BtServiceGuid = new Guid("8d9d2b50-8f4d-4d6e-9d8a-7f1e6b3c2a10");
    }

    public class DiscoveredDevice
    {
        public string Key;
        public string Name;
        public string Detail;
        public bool ViaWifi;
        public bool ViaBluetooth;
        public DateTime LastSeen;
    }

    // =========================================================================
    // Native Win32 winmm.dll WaveOut Lossless Audio Player (16-bit / 24-bit PCM)
    // =========================================================================
    public class WaveOutPlayer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr hWaveOut, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);
        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);
        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);
        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);
        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);

        private const uint WAVE_MAPPER = 0xFFFFFFFF;
        private const uint WHDR_DONE = 0x00000001;
        private const int HeaderStructSize = 48;

        private IntPtr _hWaveOut = IntPtr.Zero;
        private int _sampleRate = 0;
        private int _bits = 0;
        private int _channels = 0;
        private int _outputBits = 0;
        private readonly object _lock = new object();
        private readonly List<IntPtr> _inFlightHeaders = new List<IntPtr>();
        private readonly List<IntPtr> _inFlightData = new List<IntPtr>();
        private readonly int _hdrSize;

        public bool IsOpen { get { return _hWaveOut != IntPtr.Zero; } }
        public int ActiveSampleRate { get { return _sampleRate; } }
        public int ActiveBits { get { return _outputBits; } }
        public int ActiveChannels { get { return _channels; } }

        public WaveOutPlayer()
        {
            _hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
            if (_hdrSize < 32) _hdrSize = HeaderStructSize;
        }

        public bool EnsureOpen(int sampleRate, int bits, int channels)
        {
            lock (_lock)
            {
                if (_hWaveOut != IntPtr.Zero && _sampleRate == sampleRate && _bits == bits && _channels == channels)
                {
                    return true;
                }
                CloseInternal();

                int targetBits = bits == 24 ? 24 : 16;
                if (TryOpen(sampleRate, targetBits, channels))
                {
                    _sampleRate = sampleRate;
                    _bits = bits;
                    _outputBits = targetBits;
                    _channels = channels;
                    return true;
                }
                if (targetBits == 24 && TryOpen(sampleRate, 16, channels))
                {
                    _sampleRate = sampleRate;
                    _bits = bits;
                    _outputBits = 16;
                    _channels = channels;
                    return true;
                }
                return false;
            }
        }

        private bool TryOpen(int sampleRate, int bits, int channels)
        {
            WAVEFORMATEX fmt = new WAVEFORMATEX();
            fmt.wFormatTag = 1; // WAVE_FORMAT_PCM
            fmt.nChannels = (ushort)channels;
            fmt.nSamplesPerSec = (uint)sampleRate;
            fmt.wBitsPerSample = (ushort)bits;
            fmt.nBlockAlign = (ushort)(channels * (bits / 8));
            fmt.nAvgBytesPerSec = (uint)(sampleRate * fmt.nBlockAlign);
            fmt.cbSize = 0;

            IntPtr handle;
            int res = waveOutOpen(out handle, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if (res == 0 && handle != IntPtr.Zero)
            {
                _hWaveOut = handle;
                return true;
            }
            return false;
        }

        public void WritePcm(byte[] pcm, int offset, int length, float volume, bool muted)
        {
            lock (_lock)
            {
                if (_hWaveOut == IntPtr.Zero || length <= 0) return;
                ReapFinishedBuffers();

                byte[] outBytes;
                if (_bits == 24 && _outputBits == 16)
                {
                    int samples = length / 3;
                    outBytes = new byte[samples * 2];
                    float gain = muted ? 0f : volume;
                    int op = 0;
                    for (int i = 0; i < samples; i++)
                    {
                        int ip = offset + i * 3;
                        int v = pcm[ip] | (pcm[ip + 1] << 8) | (pcm[ip + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        int scaled = (int)((v >> 8) * gain);
                        if (scaled > 32767) scaled = 32767;
                        else if (scaled < -32768) scaled = -32768;
                        outBytes[op++] = (byte)(scaled & 0xFF);
                        outBytes[op++] = (byte)((scaled >> 8) & 0xFF);
                    }
                }
                else
                {
                    outBytes = new byte[length];
                    if (muted)
                    {
                        // Leave zeroed (silence)
                    }
                    else if (Math.Abs(volume - 1.0f) < 0.005f)
                    {
                        Buffer.BlockCopy(pcm, offset, outBytes, 0, length);
                    }
                    else if (_outputBits == 16)
                    {
                        int samples = length / 2;
                        for (int i = 0; i < samples; i++)
                        {
                            int p = offset + i * 2;
                            short s = (short)(pcm[p] | (pcm[p + 1] << 8));
                            int scaled = (int)(s * volume);
                            if (scaled > 32767) scaled = 32767;
                            else if (scaled < -32768) scaled = -32768;
                            outBytes[i * 2] = (byte)(scaled & 0xFF);
                            outBytes[i * 2 + 1] = (byte)((scaled >> 8) & 0xFF);
                        }
                    }
                    else
                    {
                        int samples = length / 3;
                        for (int i = 0; i < samples; i++)
                        {
                            int p = offset + i * 3;
                            int v = pcm[p] | (pcm[p + 1] << 8) | (pcm[p + 2] << 16);
                            if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                            int scaled = (int)(v * volume);
                            if (scaled > 8388607) scaled = 8388607;
                            else if (scaled < -8388608) scaled = -8388608;
                            outBytes[i * 3] = (byte)(scaled & 0xFF);
                            outBytes[i * 3 + 1] = (byte)((scaled >> 8) & 0xFF);
                            outBytes[i * 3 + 2] = (byte)((scaled >> 16) & 0xFF);
                        }
                    }
                }

                if (_inFlightHeaders.Count > 40) return;

                IntPtr pData = Marshal.AllocHGlobal(outBytes.Length);
                Marshal.Copy(outBytes, 0, pData, outBytes.Length);

                WAVEHDR hdr = new WAVEHDR();
                hdr.lpData = pData;
                hdr.dwBufferLength = (uint)outBytes.Length;

                IntPtr pHdr = Marshal.AllocHGlobal(_hdrSize);
                Marshal.StructureToPtr(hdr, pHdr, false);

                if (waveOutPrepareHeader(_hWaveOut, pHdr, _hdrSize) == 0)
                {
                    if (waveOutWrite(_hWaveOut, pHdr, _hdrSize) == 0)
                    {
                        _inFlightHeaders.Add(pHdr);
                        _inFlightData.Add(pData);
                        return;
                    }
                    waveOutUnprepareHeader(_hWaveOut, pHdr, _hdrSize);
                }
                Marshal.FreeHGlobal(pHdr);
                Marshal.FreeHGlobal(pData);
            }
        }

        private void ReapFinishedBuffers()
        {
            for (int i = _inFlightHeaders.Count - 1; i >= 0; i--)
            {
                IntPtr pHdr = _inFlightHeaders[i];
                WAVEHDR hdr = (WAVEHDR)Marshal.PtrToStructure(pHdr, typeof(WAVEHDR));
                if ((hdr.dwFlags & WHDR_DONE) != 0)
                {
                    waveOutUnprepareHeader(_hWaveOut, pHdr, _hdrSize);
                    Marshal.FreeHGlobal(pHdr);
                    Marshal.FreeHGlobal(_inFlightData[i]);
                    _inFlightHeaders.RemoveAt(i);
                    _inFlightData.RemoveAt(i);
                }
            }
        }

        public void Close()
        {
            lock (_lock) { CloseInternal(); }
        }

        private void CloseInternal()
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
                for (int i = 0; i < _inFlightHeaders.Count; i++)
                {
                    try { waveOutUnprepareHeader(_hWaveOut, _inFlightHeaders[i], _hdrSize); } catch { }
                    Marshal.FreeHGlobal(_inFlightHeaders[i]);
                    Marshal.FreeHGlobal(_inFlightData[i]);
                }
                _inFlightHeaders.Clear();
                _inFlightData.Clear();
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = IntPtr.Zero;
            }
            _sampleRate = 0;
            _bits = 0;
            _outputBits = 0;
            _channels = 0;
        }

        public void Dispose() { Close(); }
    }

    // =========================================================================
    // Native Win32 Bluetooth RFCOMM Discovery Advertiser (for AirWaveSender.apk)
    // =========================================================================
    public class BluetoothBeacon
    {
        private const ushort AF_BTH = 32;
        private const int SOCK_STREAM = 1;
        private const int BTHPROTO_RFCOMM = 3;
        private const int NS_BTH = 16;
        private const int RNRSERVICE_REGISTER = 0;
        private const uint BT_PORT_ANY = 0xFFFFFFFF;
        private static readonly IntPtr INVALID_SOCKET = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct SOCKADDR_BTH
        {
            public ushort addressFamily;
            public ulong btAddr;
            public Guid serviceClassId;
            public uint port;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SOCKET_ADDRESS
        {
            public IntPtr lpSockaddr;
            public int iSockaddrLength;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CSADDR_INFO
        {
            public SOCKET_ADDRESS LocalAddr;
            public SOCKET_ADDRESS RemoteAddr;
            public int iSocketType;
            public int iProtocol;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WSAQUERYSET
        {
            public int dwSize;
            public string lpszServiceInstanceName;
            public IntPtr lpServiceClassId;
            public IntPtr lpVersion;
            public string lpszComment;
            public int dwNameSpace;
            public IntPtr lpNSProviderId;
            public string lpszContext;
            public int dwNumberOfProtocols;
            public IntPtr lpafpProtocols;
            public string lpszQueryString;
            public int dwNumberOfCsAddrs;
            public IntPtr lpcsaBuffer;
            public int dwOutputFlags;
            public IntPtr lpBlob;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WSADATA
        {
            public short wVersion;
            public short wHighVersion;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 400)]
            public byte[] filler;
        }

        [DllImport("ws2_32.dll")]
        private static extern int WSAStartup(short wVersionRequested, out WSADATA lpWSAData);
        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern IntPtr socket(int af, int type, int protocol);
        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int bind(IntPtr s, ref SOCKADDR_BTH addr, int namelen);
        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int getsockname(IntPtr s, ref SOCKADDR_BTH addr, ref int namelen);
        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int listen(IntPtr s, int backlog);
        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern IntPtr accept(IntPtr s, IntPtr addr, IntPtr addrlen);
        [DllImport("ws2_32.dll")]
        private static extern int send(IntPtr s, byte[] buf, int len, int flags);
        [DllImport("ws2_32.dll")]
        private static extern int closesocket(IntPtr s);
        [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int WSASetService(ref WSAQUERYSET lpqsRegInfo, int essoperation, int dwControlFlags);

        private IntPtr _listenSock = INVALID_SOCKET;
        private volatile bool _running = false;
        private readonly Func<string> _handshakeJsonProvider;
        private readonly Action<string> _log;

        public bool IsActive { get; private set; }

        public BluetoothBeacon(Func<string> handshakeJsonProvider, Action<string> log)
        {
            _handshakeJsonProvider = handshakeJsonProvider;
            _log = log;
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            new Thread(RunServer) { IsBackground = true }.Start();
        }

        private void RunServer()
        {
            try
            {
                WSAStartup(0x0202, out WSADATA _);
                IntPtr sock = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
                if (sock == INVALID_SOCKET) return;
                _listenSock = sock;

                SOCKADDR_BTH local = new SOCKADDR_BTH
                {
                    addressFamily = AF_BTH,
                    btAddr = 0,
                    serviceClassId = Guid.Empty,
                    port = BT_PORT_ANY
                };

                int size = Marshal.SizeOf(typeof(SOCKADDR_BTH));
                if (bind(sock, ref local, size) != 0 || getsockname(sock, ref local, ref size) != 0 || listen(sock, 4) != 0)
                {
                    closesocket(sock);
                    _listenSock = INVALID_SOCKET;
                    return;
                }

                if (RegisterSdp(local.btAddr, local.port))
                {
                    IsActive = true;
                    _log("Bluetooth RFCOMM discovery beacon LIVE (channel " + local.port + ")");
                }

                while (_running)
                {
                    IntPtr client = accept(sock, IntPtr.Zero, IntPtr.Zero);
                    if (client == INVALID_SOCKET) break;
                    try
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(_handshakeJsonProvider() + "\n");
                        send(client, bytes, bytes.Length, 0);
                        Thread.Sleep(150);
                    }
                    catch { }
                    finally { closesocket(client); }
                }
            }
            catch { }
            finally
            {
                IsActive = false;
                if (_listenSock != INVALID_SOCKET)
                {
                    try { closesocket(_listenSock); } catch { }
                    _listenSock = INVALID_SOCKET;
                }
            }
        }

        private bool RegisterSdp(ulong btAddr, uint rfcommPort)
        {
            SOCKADDR_BTH sa = new SOCKADDR_BTH
            {
                addressFamily = AF_BTH,
                btAddr = btAddr,
                serviceClassId = Protocol.BtServiceGuid,
                port = rfcommPort
            };
            int saSize = Marshal.SizeOf(typeof(SOCKADDR_BTH));
            IntPtr pSa = Marshal.AllocHGlobal(saSize);
            IntPtr pCsa = IntPtr.Zero;
            IntPtr pGuid = IntPtr.Zero;
            try
            {
                Marshal.StructureToPtr(sa, pSa, false);
                CSADDR_INFO csa = new CSADDR_INFO
                {
                    LocalAddr = new SOCKET_ADDRESS { lpSockaddr = pSa, iSockaddrLength = saSize },
                    RemoteAddr = new SOCKET_ADDRESS { lpSockaddr = IntPtr.Zero, iSockaddrLength = 0 },
                    iSocketType = SOCK_STREAM,
                    iProtocol = BTHPROTO_RFCOMM
                };
                pCsa = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(CSADDR_INFO)));
                Marshal.StructureToPtr(csa, pCsa, false);
                pGuid = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Guid)));
                Marshal.StructureToPtr(Protocol.BtServiceGuid, pGuid, false);

                WSAQUERYSET wqs = new WSAQUERYSET
                {
                    dwSize = Marshal.SizeOf(typeof(WSAQUERYSET)),
                    lpszServiceInstanceName = "AirWave Lossless Speaker",
                    lpszComment = "Bluetooth discovery for Wi-Fi lossless PCM speaker",
                    lpServiceClassId = pGuid,
                    dwNameSpace = NS_BTH,
                    dwNumberOfCsAddrs = 1,
                    lpcsaBuffer = pCsa
                };
                return WSASetService(ref wqs, RNRSERVICE_REGISTER, 0) == 0;
            }
            finally
            {
                Marshal.FreeHGlobal(pSa);
                if (pCsa != IntPtr.Zero) Marshal.FreeHGlobal(pCsa);
                if (pGuid != IntPtr.Zero) Marshal.FreeHGlobal(pGuid);
            }
        }

        public void Stop()
        {
            _running = false;
            if (_listenSock != INVALID_SOCKET)
            {
                try { closesocket(_listenSock); } catch { }
                _listenSock = INVALID_SOCKET;
            }
        }
    }

    // =========================================================================
    // Optional Lossless RIFF WAVE Recorder (OFF by default)
    // =========================================================================
    public class WavRecorder : IDisposable
    {
        private FileStream _fs;
        private int _sampleRate;
        private int _bits;
        private int _channels;
        private long _dataBytes;
        private readonly object _lock = new object();

        public bool IsRecording { get { return _fs != null; } }

        public void Start(string path, int sampleRate, int bits, int channels)
        {
            lock (_lock)
            {
                StopInternal();
                _sampleRate = sampleRate;
                _bits = bits;
                _channels = channels;
                _dataBytes = 0;
                _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                WriteHeader(0);
            }
        }

        public void WritePcm(byte[] data, int offset, int count)
        {
            lock (_lock)
            {
                if (_fs == null) return;
                _fs.Write(data, offset, count);
                _dataBytes += count;
            }
        }

        private void WriteHeader(long dataLen)
        {
            _fs.Seek(0, SeekOrigin.Begin);
            BinaryWriter bw = new BinaryWriter(_fs, Encoding.ASCII);
            int blockAlign = _channels * (_bits / 8);
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write((int)(36 + dataLen));
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1);
            bw.Write((short)_channels);
            bw.Write(_sampleRate);
            bw.Write(_sampleRate * blockAlign);
            bw.Write((short)blockAlign);
            bw.Write((short)_bits);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write((int)dataLen);
            bw.Flush();
        }

        public void Stop() { lock (_lock) { StopInternal(); } }

        private void StopInternal()
        {
            if (_fs != null)
            {
                try { WriteHeader(_dataBytes); _fs.Flush(); _fs.Close(); } catch { }
                _fs = null;
            }
        }

        public void Dispose() { Stop(); }
    }

    // =========================================================================
    // Main Dark-Theme Windows Wireless Speaker GUI
    // =========================================================================
    public class MainForm : Form
    {
        private static readonly Color ColBg = Color.FromArgb(10, 14, 20);
        private static readonly Color ColCard = Color.FromArgb(18, 24, 34);
        private static readonly Color ColCardAlt = Color.FromArgb(26, 35, 50);
        private static readonly Color ColBorder = Color.FromArgb(36, 48, 68);
        private static readonly Color ColText = Color.FromArgb(241, 245, 249);
        private static readonly Color ColDim = Color.FromArgb(148, 163, 184);
        private static readonly Color ColFaint = Color.FromArgb(100, 116, 139);
        private static readonly Color ColEmerald = Color.FromArgb(16, 185, 129);
        private static readonly Color ColEmeraldDark = Color.FromArgb(6, 78, 59);
        private static readonly Color ColCyan = Color.FromArgb(56, 189, 248);
        private static readonly Color ColAmber = Color.FromArgb(245, 158, 11);
        private static readonly Color ColRose = Color.FromArgb(244, 63, 94);

        private readonly string _appDir;
        private readonly string _recordingsDir;
        private readonly string _pcName;

        private readonly WaveOutPlayer _player = new WaveOutPlayer();
        private readonly WavRecorder _recorder = new WavRecorder();
        private BluetoothBeacon _btBeacon;
        private BluetoothSpeakerManager _btSpeaker;
        private DlnaRenderer _dlna;
        private TcpListener _tcpListener;
        private UdpClient _udpBroadcaster;
        private UdpClient _udpListener;

        private volatile bool _running = true;
        private volatile bool _muted = false;
        private volatile float _volume = 1.0f;
        private volatile bool _autoAccept = true;
        private volatile bool _recordEnabled = false;
        private volatile int _targetBufferChunks = 4;
        private volatile bool _dropCurrentClient = false;

        private string _activeSenderName = "";
        private string _activeSenderIp = "";
        private string _activeFormat = "Ready — Wi-Fi Lossless & Bluetooth Speaker";
        private long _bytesSinceLastStat = 0;
        private long _totalPackets = 0;
        private readonly Dictionary<string, DiscoveredDevice> _devices = new Dictionary<string, DiscoveredDevice>();
        private readonly object _devLock = new object();

        // UI controls
        private Label _statusPill;
        private Label _heroTitle;
        private Label _heroSub;
        private Label _formatPill;
        private Label _statsLabel;
        private Label _wifiPill;
        private Label _btPill;
        private Button _disconnectBtn;
        private Button _playPauseBtn;

        private ListView _btList;
        private Button _btConnectBtn;
        private Button _btDisconnectBtn;
        private CheckBox _btAutoChk;

        private ListView _wifiList;
        private TrackBar _volBar;
        private Label _volVal;
        private Button _muteBtn;
        private CheckBox _autoAcceptChk;
        private CheckBox _recordChk;
        private TrackBar _bufBar;
        private Label _bufVal;
        private TextBox _logBox;
        private System.Windows.Forms.Timer _uiTimer;

        public MainForm()
        {
            _appDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(_appDir)) _appDir = Directory.GetCurrentDirectory();
            _recordingsDir = Path.Combine(_appDir, "recordings");
            _pcName = Environment.MachineName;

            BuildUi();
            StartEngines();
        }

        private void BuildUi()
        {
            this.Text = "AirWave Receiver — Bluetooth Speaker & Lossless Wi-Fi Receiver";
            this.Size = new Size(740, 820);
            this.MinimumSize = new Size(680, 740);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ColBg;
            this.ForeColor = ColText;
            this.Font = new Font("Segoe UI", 9.0f);

            int pad = 18;
            int w = 688;
            int y = 14;

            // Header
            Label title = new Label
            {
                Text = "AirWave Receiver",
                Font = new Font("Segoe UI", 16.5f, FontStyle.Bold),
                ForeColor = ColText,
                AutoSize = true,
                Location = new Point(pad, y)
            };
            this.Controls.Add(title);

            Label sub = new Label
            {
                Text = "No phone speaker audio  ·  No recording  ·  No Wireless Debugging",
                ForeColor = ColDim,
                AutoSize = true,
                Location = new Point(pad + 2, y + 32)
            };
            this.Controls.Add(sub);

            _statusPill = new Label
            {
                Text = "READY",
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = ColCyan,
                BackColor = Color.FromArgb(12, 45, 66),
                TextAlign = ContentAlignment.MiddleCenter,
                Size = new Size(124, 28),
                Location = new Point(pad + w - 124, y + 10),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            this.Controls.Add(_statusPill);
            y += 60;

            // Hero Status Card
            Panel hero = CreateBorderedPanel(pad, y, w, 124, ColCard);
            hero.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _heroTitle = new Label
            {
                Text = "Waiting for Phone Audio…",
                Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
                ForeColor = ColText,
                AutoSize = true,
                Location = new Point(16, 14)
            };
            hero.Controls.Add(_heroTitle);

            _heroSub = new Label
            {
                Text = "Bluetooth Speaker (all apps)  OR  Wi-Fi Lossless: AirWave Lossless (" + _pcName + ")",
                ForeColor = ColDim,
                AutoSize = true,
                Location = new Point(18, 42)
            };
            hero.Controls.Add(_heroSub);

            _formatPill = new Label
            {
                Text = "BLUETOOTH A2DP + WI-FI LOSSLESS (DLNA & DIRECT PCM)",
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                ForeColor = Color.FromArgb(110, 231, 183),
                BackColor = ColEmeraldDark,
                AutoSize = true,
                Padding = new Padding(6, 3, 6, 3),
                Location = new Point(18, 66)
            };
            hero.Controls.Add(_formatPill);

            _statsLabel = new Label
            {
                Text = "Wi-Fi IP: " + DetectLocalIp() + "  ·  PCM :" + Protocol.TcpAudioPort + "  ·  DLNA :" + DlnaRenderer.HttpPort,
                Font = new Font("Consolas", 8.0f),
                ForeColor = ColFaint,
                AutoSize = true,
                Location = new Point(18, 95)
            };
            hero.Controls.Add(_statsLabel);

            _playPauseBtn = MakeButton("Play / Pause", ColEmeraldDark, Color.FromArgb(110, 231, 183), 116, 30);
            _playPauseBtn.Location = new Point(w - 132, 16);
            _playPauseBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _playPauseBtn.Enabled = false;
            _playPauseBtn.Click += delegate { _dlna?.TogglePlayPause(); };
            hero.Controls.Add(_playPauseBtn);

            _disconnectBtn = MakeButton("Stop / Drop", ColCardAlt, ColDim, 116, 30);
            _disconnectBtn.Location = new Point(w - 132, 50);
            _disconnectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _disconnectBtn.Enabled = false;
            _disconnectBtn.Click += delegate
            {
                _dropCurrentClient = true;
                _dlna?.Stop();
                _btSpeaker?.DisconnectAll();
            };
            hero.Controls.Add(_disconnectBtn);

            Button fwBtn = MakeButton("Allow Firewall", Color.FromArgb(12, 45, 66), ColCyan, 116, 28);
            fwBtn.Location = new Point(w - 132, 84);
            fwBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            fwBtn.Click += delegate { AllowWindowsFirewall(); };
            hero.Controls.Add(fwBtn);

            this.Controls.Add(hero);
            y += 134;

            // Radio pills
            _wifiPill = new Label
            {
                Text = "Wi-Fi Lossless (DLNA + Direct): Starting…",
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                BackColor = ColCardAlt,
                ForeColor = ColCyan,
                Padding = new Padding(8, 4, 8, 4),
                AutoSize = true,
                Location = new Point(pad, y)
            };
            this.Controls.Add(_wifiPill);

            _btPill = new Label
            {
                Text = "Bluetooth Speaker (A2DP): Starting…",
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                BackColor = ColCardAlt,
                ForeColor = ColAmber,
                Padding = new Padding(8, 4, 8, 4),
                AutoSize = true,
                Location = new Point(pad + 340, y)
            };
            this.Controls.Add(_btPill);
            y += 32;

            // Card 1: Bluetooth Speaker Mode (ALL apps — Spotify, YouTube, Netflix)
            Panel btCard = CreateCard(pad, y, w, 152, "Bluetooth Speaker Mode — ALL Apps (Spotify, YouTube, Netflix — Phone Silent)");
            Button btRefresh = MakeButton("Refresh", ColCardAlt, ColText, 78, 23);
            btRefresh.Location = new Point(w - 92, 6);
            btRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btRefresh.Click += delegate { _ = _btSpeaker?.RefreshAsync(); };
            btCard.Controls.Add(btRefresh);

            _btList = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BackColor = Color.FromArgb(11, 16, 24),
                ForeColor = ColText,
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(12, 42),
                Size = new Size(w - 154, 78),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _btList.Columns.Add("Paired Bluetooth Phone", 270);
            _btList.Columns.Add("Status", 230);
            btCard.Controls.Add(_btList);

            _btConnectBtn = MakeButton("Connect", ColEmerald, Color.FromArgb(3, 26, 18), 118, 34);
            _btConnectBtn.Location = new Point(w - 130, 42);
            _btConnectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btConnectBtn.Click += async delegate
            {
                if (_btList.SelectedItems.Count == 0 && _btList.Items.Count > 0)
                    _btList.Items[0].Selected = true;
                if (_btList.SelectedItems.Count > 0)
                {
                    string id = _btList.SelectedItems[0].Tag as string;
                    if (!string.IsNullOrEmpty(id)) await _btSpeaker.ConnectAsync(id);
                }
                else
                {
                    Log("Pair your phone in Windows Bluetooth Settings first, then click Refresh.");
                }
            };
            btCard.Controls.Add(_btConnectBtn);

            _btDisconnectBtn = MakeButton("Disconnect", ColCardAlt, ColDim, 118, 34);
            _btDisconnectBtn.Location = new Point(w - 130, 84);
            _btDisconnectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btDisconnectBtn.Click += delegate
            {
                if (_btList.SelectedItems.Count > 0)
                {
                    string id = _btList.SelectedItems[0].Tag as string;
                    if (!string.IsNullOrEmpty(id)) _btSpeaker.Disconnect(id);
                }
                else
                {
                    _btSpeaker?.DisconnectAll();
                }
            };
            btCard.Controls.Add(_btDisconnectBtn);

            _btAutoChk = MakeCheck("Auto-connect paired phone as speaker", 14, 125, true);
            _btAutoChk.CheckedChanged += delegate { if (_btSpeaker != null) _btSpeaker.AutoConnect = _btAutoChk.Checked; };
            btCard.Controls.Add(_btAutoChk);

            Label btHint = new Label
            {
                Text = "Pair phone once in Windows Settings → Bluetooth",
                ForeColor = ColFaint,
                Font = new Font("Segoe UI", 8.0f),
                AutoSize = true,
                Location = new Point(282, 126)
            };
            btCard.Controls.Add(btHint);
            this.Controls.Add(btCard);
            y += 162;

            // Card 2: Wi-Fi Lossless Devices (DLNA + Direct Stream)
            Panel wifiCard = CreateCard(pad, y, w, 122, "Wi-Fi Lossless Mode — DLNA Cast & Direct Music (Zero Phone Audio, Zero Capture)");
            _wifiList = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BackColor = Color.FromArgb(11, 16, 24),
                ForeColor = ColText,
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(12, 42),
                Size = new Size(w - 24, 52),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _wifiList.Columns.Add("Device / Source", 240);
            _wifiList.Columns.Add("Mode", 150);
            _wifiList.Columns.Add("Details", 250);
            wifiCard.Controls.Add(_wifiList);

            Label dlnaHint = new Label
            {
                Text = "Cast FLAC/WAV from BubbleUPnP, Hi-Fi Cast, Symfonium, Neutron, or VLC → \"" + _pcName + "\" — or stream files from AirWave Sender.",
                ForeColor = ColFaint,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = true,
                Location = new Point(14, 98)
            };
            wifiCard.Controls.Add(dlnaHint);
            this.Controls.Add(wifiCard);
            y += 132;

            // Card 3: Speaker Controls
            Panel audioCard = CreateCard(pad, y, w, 114, "Speaker Controls (Wi-Fi Volume, Buffer & Recording)");
            audioCard.Controls.Add(MakeDim("Volume", 14, 46));
            _volBar = new TrackBar
            {
                Minimum = 0,
                Maximum = 150,
                Value = 100,
                TickFrequency = 25,
                BackColor = ColCard,
                Location = new Point(80, 38),
                Size = new Size(w - 248, 30),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _volBar.Scroll += delegate
            {
                _volume = _volBar.Value / 100.0f;
                _volVal.Text = _volBar.Value + "%";
                _dlna?.SetLocalVolume(Math.Min(100, _volBar.Value), _muted);
            };
            audioCard.Controls.Add(_volBar);

            _volVal = new Label
            {
                Text = "100%",
                Font = new Font("Consolas", 9.0f, FontStyle.Bold),
                ForeColor = ColText,
                TextAlign = ContentAlignment.MiddleRight,
                Size = new Size(52, 24),
                Location = new Point(w - 160, 44),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            audioCard.Controls.Add(_volVal);

            _muteBtn = MakeButton("Mute", ColCardAlt, ColText, 86, 28);
            _muteBtn.Location = new Point(w - 102, 41);
            _muteBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _muteBtn.Click += delegate
            {
                _muted = !_muted;
                _muteBtn.Text = _muted ? "Muted" : "Mute";
                _muteBtn.BackColor = _muted ? Color.FromArgb(69, 10, 24) : ColCardAlt;
                _muteBtn.ForeColor = _muted ? Color.FromArgb(253, 164, 175) : ColText;
                _dlna?.SetLocalVolume(Math.Min(100, _volBar.Value), _muted);
            };
            audioCard.Controls.Add(_muteBtn);

            audioCard.Controls.Add(MakeDim("Buffer", 14, 82));
            _bufBar = new TrackBar
            {
                Minimum = 1,
                Maximum = 12,
                Value = 4,
                TickFrequency = 1,
                BackColor = ColCard,
                Location = new Point(80, 74),
                Size = new Size(168, 30)
            };
            _bufBar.Scroll += delegate
            {
                _targetBufferChunks = _bufBar.Value;
                _bufVal.Text = (_bufBar.Value * 40) + " ms";
            };
            audioCard.Controls.Add(_bufBar);

            _bufVal = new Label
            {
                Text = "160 ms",
                Font = new Font("Consolas", 8.5f, FontStyle.Bold),
                ForeColor = ColDim,
                AutoSize = true,
                Location = new Point(252, 82)
            };
            audioCard.Controls.Add(_bufVal);

            _autoAcceptChk = MakeCheck("Auto-accept Direct Wi-Fi", 336, 80, true);
            _autoAcceptChk.CheckedChanged += delegate { _autoAccept = _autoAcceptChk.Checked; };
            audioCard.Controls.Add(_autoAcceptChk);

            _recordChk = MakeCheck("Record WAV (optional)", 520, 80, false);
            _recordChk.CheckedChanged += delegate { _recordEnabled = _recordChk.Checked; };
            audioCard.Controls.Add(_recordChk);
            this.Controls.Add(audioCard);
            y += 124;

            // Card 4: Activity Log
            Panel logCard = CreateCard(pad, y, w, 122, "Activity Log");
            logCard.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Button clearBtn = MakeButton("Clear", ColCardAlt, ColDim, 60, 23);
            clearBtn.Location = new Point(w - 74, 6);
            clearBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            clearBtn.Click += delegate { _logBox.Clear(); };
            logCard.Controls.Add(clearBtn);

            _logBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(9, 13, 19),
                ForeColor = Color.FromArgb(203, 213, 225),
                Font = new Font("Consolas", 8.0f),
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(12, 38),
                Size = new Size(w - 24, 74),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            logCard.Controls.Add(_logBox);
            this.Controls.Add(logCard);

            _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _uiTimer.Tick += OnUiTick;
            _uiTimer.Start();

            this.FormClosing += OnClosing;
        }

        private Panel CreateBorderedPanel(int x, int y, int w, int h, Color bg)
        {
            Panel p = new Panel { Location = new Point(x, y), Size = new Size(w, h), BackColor = bg };
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(ColBorder, 1)) e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            };
            return p;
        }

        private Panel CreateCard(int x, int y, int w, int h, string titleText)
        {
            Panel p = CreateBorderedPanel(x, y, w, h, ColCard);
            p.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            p.Controls.Add(new Label
            {
                Text = titleText,
                Font = new Font("Segoe UI", 9.0f, FontStyle.Bold),
                ForeColor = ColText,
                AutoSize = true,
                Location = new Point(14, 9)
            });
            p.Controls.Add(new Panel
            {
                BackColor = ColBorder,
                Location = new Point(1, 33),
                Size = new Size(w - 2, 1),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            });
            return p;
        }

        private Label MakeDim(string text, int x, int y)
        {
            return new Label { Text = text, ForeColor = ColDim, AutoSize = true, Location = new Point(x, y) };
        }

        private Button MakeButton(string text, Color bg, Color fg, int w, int h)
        {
            Button b = new Button
            {
                Text = text,
                BackColor = bg,
                ForeColor = fg,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                Size = new Size(w, h)
            };
            b.FlatAppearance.BorderColor = ColBorder;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private CheckBox MakeCheck(string text, int x, int y, bool initial)
        {
            return new CheckBox
            {
                Text = text,
                Checked = initial,
                ForeColor = ColDim,
                BackColor = ColCard,
                Font = new Font("Segoe UI", 8.2f),
                AutoSize = true,
                Location = new Point(x, y)
            };
        }

        private void UiInvoke(Action action)
        {
            if (this.IsDisposed) return;
            try
            {
                if (this.InvokeRequired) this.BeginInvoke(action);
                else action();
            }
            catch { }
        }

        private void Log(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + Environment.NewLine;
            UiInvoke(delegate { if (!_logBox.IsDisposed) _logBox.AppendText(line); });
        }

        private string DetectLocalIp()
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.Description.IndexOf("WSL", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (ni.Description.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    foreach (UnicastIPAddressInformation ip in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string s = ip.Address.ToString();
                            if (s.StartsWith("192.168.") || s.StartsWith("10.") || s.StartsWith("172.")) return s;
                        }
                    }
                }
            }
            catch { }
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    s.Connect("10.255.255.255", 1);
                    return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
                }
            }
            catch { return "127.0.0.1"; }
        }

        private string BuildBeaconJson()
        {
            var obj = new Dictionary<string, object>
            {
                ["app"] = "airwave",
                ["role"] = "receiver",
                ["name"] = _pcName,
                ["ip"] = DetectLocalIp(),
                ["tcp_port"] = Protocol.TcpAudioPort,
                ["dlna_port"] = DlnaRenderer.HttpPort,
                ["ver"] = 2
            };
            return JsonSerializer.Serialize(obj);
        }

        private void StartEngines()
        {
            // 1. Native Bluetooth A2DP Speaker Mode (ALL phone apps — Spotify, YouTube, Netflix!)
            _btSpeaker = new BluetoothSpeakerManager(Log, () => UiInvoke(RefreshStatusAndLists));
            _btSpeaker.Start();

            // 2. Lossless Wi-Fi DLNA/UPnP MediaRenderer (BubbleUPnP, Hi-Fi Cast, Symfonium, VLC, etc.)
            _dlna = new DlnaRenderer(_pcName, DetectLocalIp, Log, () => UiInvoke(RefreshStatusAndLists));
            _dlna.Start();

            // 3. Direct Lossless Wi-Fi PCM TCP Server (for AirWaveSender.apk direct music streaming)
            new Thread(RunTcpServer) { IsBackground = true }.Start();
            new Thread(RunUdpBroadcaster) { IsBackground = true }.Start();
            new Thread(RunUdpListener) { IsBackground = true }.Start();

            // 4. Optional Bluetooth RFCOMM discovery beacon for AirWaveSender.apk
            _btBeacon = new BluetoothBeacon(BuildBeaconJson, Log);
            _btBeacon.Start();
        }

        private void RunUdpBroadcaster()
        {
            try
            {
                _udpBroadcaster = new UdpClient { EnableBroadcast = true };
                IPEndPoint bcastEp = new IPEndPoint(IPAddress.Broadcast, Protocol.UdpDiscoveryPort);
                Log("Wi-Fi beacon started on UDP port " + Protocol.UdpDiscoveryPort);
                while (_running)
                {
                    try
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(BuildBeaconJson());
                        _udpBroadcaster.Send(bytes, bytes.Length, bcastEp);
                    }
                    catch { }
                    Thread.Sleep(1000);
                }
            }
            catch (Exception ex) { Log("UDP beacon error: " + ex.Message); }
        }

        private void RunUdpListener()
        {
            try
            {
                _udpListener = new UdpClient();
                _udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, Protocol.UdpDiscoveryPort));
                IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);

                while (_running)
                {
                    byte[] data = _udpListener.Receive(ref remote);
                    string json = Encoding.UTF8.GetString(data);
                    try
                    {
                        using (JsonDocument doc = JsonDocument.Parse(json))
                        {
                            JsonElement root = doc.RootElement;
                            if (!root.TryGetProperty("app", out JsonElement appEl) || appEl.GetString() != "airwave") continue;
                            if (!root.TryGetProperty("role", out JsonElement roleEl) || roleEl.GetString() != "sender") continue;
                            string name = root.TryGetProperty("name", out JsonElement nEl) ? (nEl.GetString() ?? "Android Phone") : "Android Phone";
                            string ip = remote.Address.ToString();
                            lock (_devLock)
                            {
                                _devices["wifi:" + ip] = new DiscoveredDevice
                                {
                                    Key = "wifi:" + ip,
                                    Name = name,
                                    Detail = ip + " (Ready)",
                                    ViaWifi = true,
                                    LastSeen = DateTime.Now
                                };
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void RunTcpServer()
        {
            try
            {
                _tcpListener = new TcpListener(IPAddress.Any, Protocol.TcpAudioPort);
                _tcpListener.Start();
                Log("Direct Lossless Wi-Fi PCM receiver listening on TCP port " + Protocol.TcpAudioPort);
                while (_running)
                {
                    TcpClient client = _tcpListener.AcceptTcpClient();
                    client.NoDelay = true;
                    client.ReceiveBufferSize = 256 * 1024;
                    HandleSenderClient(client);
                }
            }
            catch (Exception ex) { if (_running) Log("TCP server error: " + ex.Message); }
        }

        private static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        private void HandleSenderClient(TcpClient client)
        {
            _dropCurrentClient = false;
            string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
            string senderName = remoteIp;
            Log("Incoming Direct Wi-Fi stream from " + remoteIp);

            try
            {
                using (client)
                using (NetworkStream ns = client.GetStream())
                {
                    ns.ReadTimeout = 15000;
                    byte[] hdr = new byte[Protocol.HeaderSize];
                    byte[] payload = new byte[65536];
                    bool accepted = _autoAccept;
                    bool handshakeDone = false;

                    Queue<byte[]> preBuffer = new Queue<byte[]>();
                    bool preBuffering = true;
                    int lastSr = 0, lastBits = 0, lastCh = 0;

                    while (_running && !_dropCurrentClient)
                    {
                        if (!ReadExact(ns, hdr, Protocol.HeaderSize)) break;
                        uint magic = BitConverter.ToUInt32(hdr, 0);
                        if (magic != Protocol.Magic) break;

                        byte bits = hdr[5];
                        byte channels = hdr[6];
                        byte flags = hdr[7];
                        int sampleRate = BitConverter.ToInt32(hdr, 8);
                        int payloadLen = BitConverter.ToInt32(hdr, 16);

                        if (payloadLen < 0 || payloadLen > 4 * 1024 * 1024) break;
                        if (payloadLen > payload.Length) payload = new byte[payloadLen];
                        if (payloadLen > 0 && !ReadExact(ns, payload, payloadLen)) break;

                        if (flags == Protocol.FlagPing) continue;

                        if (flags == Protocol.FlagMeta)
                        {
                            string trackTitle = "";
                            string json = Encoding.UTF8.GetString(payload, 0, payloadLen);
                            try
                            {
                                using (JsonDocument doc = JsonDocument.Parse(json))
                                {
                                    JsonElement root = doc.RootElement;
                                    if (root.TryGetProperty("name", out JsonElement nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                                        senderName = nEl.GetString();
                                    if (root.TryGetProperty("track", out JsonElement tEl) && !string.IsNullOrWhiteSpace(tEl.GetString()))
                                        trackTitle = tEl.GetString();
                                }
                            }
                            catch { }

                            if (!handshakeDone)
                            {
                                handshakeDone = true;
                                if (!_autoAccept)
                                {
                                    DialogResult dr = DialogResult.No;
                                    this.Invoke(new Action(delegate
                                    {
                                        dr = MessageBox.Show(
                                            "Allow '" + senderName + "' (" + remoteIp + ") to play lossless audio on this speaker?",
                                            "AirWave Connection Request",
                                            MessageBoxButtons.YesNo,
                                            MessageBoxIcon.Question);
                                    }));
                                    accepted = (dr == DialogResult.Yes);
                                }

                                byte[] reply = Encoding.UTF8.GetBytes("{\"accepted\":" + (accepted ? "true" : "false") + "}\n");
                                ns.Write(reply, 0, reply.Length);
                                ns.Flush();

                                if (!accepted) { Log("Connection declined for " + senderName); break; }
                                _activeSenderName = senderName;
                                _activeSenderIp = remoteIp;
                                Log("Direct Wi-Fi connected: " + senderName + (string.IsNullOrEmpty(trackTitle) ? "" : " — " + trackTitle));
                            }
                            else if (!string.IsNullOrEmpty(trackTitle))
                            {
                                _activeFormat = "DIRECT PCM  ·  " + trackTitle;
                                Log("Now playing: " + trackTitle);
                                preBuffering = true;
                                preBuffer.Clear();
                            }

                            lock (_devLock)
                            {
                                _devices["wifi:" + remoteIp] = new DiscoveredDevice
                                {
                                    Key = "wifi:" + remoteIp,
                                    Name = senderName,
                                    Detail = string.IsNullOrEmpty(trackTitle) ? remoteIp + " (Streaming)" : trackTitle,
                                    ViaWifi = true,
                                    LastSeen = DateTime.Now
                                };
                            }
                            UiInvoke(RefreshStatusAndLists);
                            continue;
                        }

                        if (!accepted || flags != Protocol.FlagAudio || payloadLen <= 0) continue;
                        if (bits != 16 && bits != 24) continue;
                        if (channels != 1 && channels != 2) continue;
                        if (sampleRate < 8000 || sampleRate > 192000) continue;

                        if (lastSr != sampleRate || lastBits != bits || lastCh != channels || !_player.IsOpen)
                        {
                            if (_player.EnsureOpen(sampleRate, bits, channels))
                            {
                                lastSr = sampleRate;
                                lastBits = bits;
                                lastCh = channels;
                                string chText = channels == 1 ? "Mono" : "Stereo";
                                _activeFormat = string.Format("LOSSLESS PCM  ·  {0}-bit / {1:0.#} kHz  ·  {2}", bits, sampleRate / 1000.0, chText);
                                Log("Direct stream active: " + _activeFormat);
                                if (_recordEnabled)
                                {
                                    Directory.CreateDirectory(_recordingsDir);
                                    string path = Path.Combine(_recordingsDir, "airwave_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".wav");
                                    _recorder.Start(path, sampleRate, bits, channels);
                                    Log("Recording WAV: " + path);
                                }
                            }
                        }

                        Interlocked.Add(ref _bytesSinceLastStat, payloadLen);
                        Interlocked.Increment(ref _totalPackets);

                        if (_recordEnabled && _recorder.IsRecording) _recorder.WritePcm(payload, 0, payloadLen);
                        else if (!_recordEnabled && _recorder.IsRecording) _recorder.Stop();

                        if (preBuffering)
                        {
                            byte[] copy = new byte[payloadLen];
                            Buffer.BlockCopy(payload, 0, copy, 0, payloadLen);
                            preBuffer.Enqueue(copy);
                            if (preBuffer.Count >= Math.Max(1, _targetBufferChunks))
                            {
                                preBuffering = false;
                                while (preBuffer.Count > 0)
                                {
                                    byte[] chunk = preBuffer.Dequeue();
                                    _player.WritePcm(chunk, 0, chunk.Length, _volume, _muted);
                                }
                            }
                        }
                        else
                        {
                            _player.WritePcm(payload, 0, payloadLen, _volume, _muted);
                        }
                    }
                }
            }
            catch (Exception ex) { if (_running && !_dropCurrentClient) Log("Direct stream ended: " + ex.Message); }
            finally
            {
                _recorder.Stop();
                _player.Close();
                _activeSenderName = "";
                _activeSenderIp = "";
                _activeFormat = "Ready — Wi-Fi Lossless & Bluetooth Speaker";
                Log("Direct Wi-Fi disconnected from " + senderName);
                UiInvoke(RefreshStatusAndLists);
            }
        }

        private void AllowWindowsFirewall()
        {
            try
            {
                string ps =
                    "Remove-NetFirewallRule -DisplayName 'AirWave Receiver','AirWave Discovery','AirWave DLNA','AirWave SSDP' -ErrorAction SilentlyContinue; " +
                    "New-NetFirewallRule -DisplayName 'AirWave Receiver' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 48911 -Profile Private; " +
                    "New-NetFirewallRule -DisplayName 'AirWave DLNA' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 48912 -Profile Private; " +
                    "New-NetFirewallRule -DisplayName 'AirWave Discovery' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 48910 -Profile Private; " +
                    "New-NetFirewallRule -DisplayName 'AirWave SSDP' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 1900 -Profile Private";
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"" + ps + "\"",
                    Verb = "runas",
                    UseShellExecute = true
                });
                Log("Requested Windows Firewall access (TCP 48911/48912, UDP 48910/1900).");
            }
            catch (Exception ex) { Log("Firewall prompt canceled: " + ex.Message); }
        }

        private void OnUiTick(object sender, EventArgs e)
        {
            long bytes = Interlocked.Exchange(ref _bytesSinceLastStat, 0);
            double mbps = (bytes * 8.0) / 1000000.0;
            _statsLabel.Text = string.Format("Wi-Fi IP: {0}  ·  PCM :{1}  ·  DLNA :{2}  ·  {3:0.00} Mbps  ·  {4} pkts",
                DetectLocalIp(), Protocol.TcpAudioPort, DlnaRenderer.HttpPort, mbps, Interlocked.Read(ref _totalPackets));
            RefreshStatusAndLists();
        }

        private void RefreshStatusAndLists()
        {
            if (this.IsDisposed) return;

            bool directLive = !string.IsNullOrEmpty(_activeSenderName);
            bool dlnaLive = _dlna != null && _dlna.HasActiveTrack;
            bool btLive = _btSpeaker != null && _btSpeaker.HasActiveConnection;

            if (directLive)
            {
                _statusPill.Text = "WI-FI PCM LIVE";
                _statusPill.BackColor = ColEmeraldDark;
                _statusPill.ForeColor = Color.FromArgb(110, 231, 183);
                _heroTitle.Text = "Playing from " + _activeSenderName;
                _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                _heroSub.Text = "Lossless uncompressed PCM over Wi-Fi (" + _activeSenderIp + ") — phone silent";
                _formatPill.Text = _activeFormat;
                _disconnectBtn.Enabled = true;
                _playPauseBtn.Enabled = false;
            }
            else if (dlnaLive)
            {
                string st = _dlna.TransportState;
                _statusPill.Text = st == "PLAYING" ? "DLNA PLAYING" : (st == "PAUSED_PLAYBACK" ? "DLNA PAUSED" : "DLNA READY");
                _statusPill.BackColor = ColEmeraldDark;
                _statusPill.ForeColor = Color.FromArgb(110, 231, 183);
                _heroTitle.Text = string.IsNullOrEmpty(_dlna.TrackTitle) ? "Wi-Fi DLNA Stream" : _dlna.TrackTitle;
                _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                _heroSub.Text = string.IsNullOrEmpty(_dlna.TrackArtist)
                    ? "Streaming directly over Wi-Fi via DLNA — phone silent"
                    : _dlna.TrackArtist + "  ·  DLNA Lossless Wi-Fi — phone silent";
                _formatPill.Text = "DLNA LOSSLESS WI-FI  ·  " + st;
                _disconnectBtn.Enabled = true;
                _playPauseBtn.Enabled = true;
            }
            else if (btLive)
            {
                _statusPill.Text = "BT SPEAKER LIVE";
                _statusPill.BackColor = Color.FromArgb(12, 45, 66);
                _statusPill.ForeColor = ColCyan;
                _heroTitle.Text = "Bluetooth Speaker: " + _btSpeaker.ActiveDeviceName;
                _heroTitle.ForeColor = ColCyan;
                _heroSub.Text = "All phone apps (Spotify, YouTube, etc.) play here — phone speaker silent";
                _formatPill.Text = "NATIVE BLUETOOTH A2DP SINK  ·  ALL APPS";
                _disconnectBtn.Enabled = true;
                _playPauseBtn.Enabled = false;
            }
            else
            {
                _statusPill.Text = "READY";
                _statusPill.BackColor = Color.FromArgb(12, 45, 66);
                _statusPill.ForeColor = ColCyan;
                _heroTitle.Text = "Waiting for Phone Audio…";
                _heroTitle.ForeColor = ColText;
                _heroSub.Text = "Connect Bluetooth Speaker (all apps)  OR  cast over Wi-Fi to AirWave Lossless (" + _pcName + ")";
                _formatPill.Text = "BLUETOOTH A2DP + WI-FI LOSSLESS (DLNA & DIRECT PCM)";
                _disconnectBtn.Enabled = false;
                _playPauseBtn.Enabled = false;
            }

            _wifiPill.Text = "Wi-Fi Lossless: LIVE (" + DetectLocalIp() + ")";
            _wifiPill.ForeColor = Color.FromArgb(110, 231, 183);

            if (_btSpeaker != null && _btSpeaker.IsSupported)
            {
                _btPill.Text = btLive ? "Bluetooth Speaker: CONNECTED" : "Bluetooth Speaker: READY";
                _btPill.ForeColor = btLive ? Color.FromArgb(110, 231, 183) : ColCyan;
            }
            else
            {
                _btPill.Text = "Bluetooth Speaker: Unavailable";
                _btPill.ForeColor = ColAmber;
            }

            // Refresh Bluetooth paired devices list only when contents change (avoids click flicker)
            if (_btSpeaker != null)
            {
                List<BluetoothSinkDevice> btDevs = _btSpeaker.SnapshotDevices();
                StringBuilder sigBuilder = new StringBuilder();
                foreach (BluetoothSinkDevice d in btDevs)
                    sigBuilder.Append(d.Id).Append('|').Append(d.Name).Append('|').Append(d.StateText).Append('\n');
                string newSig = sigBuilder.ToString();
                if (!string.Equals(_btList.Tag as string, newSig, StringComparison.Ordinal))
                {
                    string selectedId = _btList.SelectedItems.Count > 0 ? (_btList.SelectedItems[0].Tag as string) : null;
                    _btList.BeginUpdate();
                    _btList.Items.Clear();
                    foreach (BluetoothSinkDevice d in btDevs)
                    {
                        ListViewItem item = new ListViewItem(d.Name) { Tag = d.Id };
                        item.SubItems.Add(d.StateText);
                        if (d.Id == selectedId) item.Selected = true;
                        _btList.Items.Add(item);
                    }
                    _btList.Tag = newSig;
                    _btList.EndUpdate();
                }
            }

            // Refresh Wi-Fi devices list
            List<DiscoveredDevice> wifiSnap = new List<DiscoveredDevice>();
            lock (_devLock)
            {
                List<string> stale = new List<string>();
                foreach (var kv in _devices)
                {
                    if ((DateTime.Now - kv.Value.LastSeen).TotalSeconds > 15 && kv.Value.Name != _activeSenderName)
                        stale.Add(kv.Key);
                    else
                        wifiSnap.Add(kv.Value);
                }
                foreach (string k in stale) _devices.Remove(k);
            }

            _wifiList.BeginUpdate();
            _wifiList.Items.Clear();
            if (dlnaLive)
            {
                ListViewItem dlnaItem = new ListViewItem(_dlna.TrackTitle);
                dlnaItem.SubItems.Add("DLNA Wi-Fi");
                dlnaItem.SubItems.Add(string.IsNullOrEmpty(_dlna.TrackArtist) ? _dlna.TransportState : _dlna.TrackArtist);
                _wifiList.Items.Add(dlnaItem);
            }
            foreach (DiscoveredDevice d in wifiSnap)
            {
                ListViewItem item = new ListViewItem(d.Name);
                item.SubItems.Add("Direct Wi-Fi PCM");
                item.SubItems.Add(d.Detail);
                _wifiList.Items.Add(item);
            }
            _wifiList.EndUpdate();
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            _running = false;
            _dropCurrentClient = true;
            try { _dlna?.Dispose(); } catch { }
            try { _btSpeaker?.Dispose(); } catch { }
            try { _btBeacon?.Stop(); } catch { }
            try { _tcpListener?.Stop(); } catch { }
            try { _udpBroadcaster?.Close(); } catch { }
            try { _udpListener?.Close(); } catch { }
            _recorder.Dispose();
            _player.Dispose();
        }

        [STAThread]
        public static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
