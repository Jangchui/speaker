// AirWave Receiver — Portable Single-File Windows Lossless Wireless Speaker
// Pure C# 5.0 (compiles with built-in .NET Framework 4.x csc.exe into a tiny standalone EXE).
// Discovery: Bluetooth RFCOMM SDP + Wi-Fi UDP broadcast beacon (port 48910)
// Transport: Bit-exact uncompressed 16-bit / 24-bit PCM over Wi-Fi TCP (port 48911)
// Playback:  Native Win32 winmm.dll waveOut (zero external DLLs required)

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
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AirWaveReceiver
{
    // Shared AirWave Lossless Protocol (AWLP) constants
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
        private const int HeaderStructSize = 48; // safe >= sizeof(WAVEHDR) on x64 (48 bytes)

        private IntPtr _hWaveOut = IntPtr.Zero;
        private int _sampleRate = 0;
        private int _bits = 0;
        private int _channels = 0;
        private int _outputBits = 0; // may fall back 24->16 if a legacy driver rejects 24-bit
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
                // Graceful fallback to 16-bit if a driver rejects 24-bit WAVE_FORMAT_PCM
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
                    // Down-convert 24-bit LE to 16-bit LE with volume applied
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

                // Cap in-flight buffers to avoid runaway latency if sender bursts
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

        public int InFlightCount
        {
            get
            {
                lock (_lock)
                {
                    if (_hWaveOut != IntPtr.Zero) ReapFinishedBuffers();
                    return _inFlightHeaders.Count;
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
    // Native Win32 Bluetooth RFCOMM Discovery Advertiser + Paired Scanner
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

        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public int dwSize;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fReturnAuthenticated;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fReturnRemembered;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fReturnUnknown;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fReturnConnected;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_DEVICE_INFO
        {
            public int dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAuthenticated;
            public SYSTEMTIME stLastSeen;
            public SYSTEMTIME stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            public string szName;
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

        [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)]
        private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);
        [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)]
        private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);
        [DllImport("bthprops.cpl")]
        private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

        private IntPtr _listenSock = INVALID_SOCKET;
        private volatile bool _running = false;
        private Func<string> _handshakeJsonProvider;
        private Action<string> _log;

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
            Thread t = new Thread(RunServer);
            t.IsBackground = true;
            t.Start();
        }

        private void RunServer()
        {
            try
            {
                WSADATA wsa;
                WSAStartup(0x0202, out wsa);

                IntPtr sock = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
                if (sock == INVALID_SOCKET)
                {
                    _log("Bluetooth RFCOMM unavailable (error " + Marshal.GetLastWin32Error() + "). Wi-Fi discovery remains active.");
                    return;
                }
                _listenSock = sock;

                SOCKADDR_BTH local = new SOCKADDR_BTH();
                local.addressFamily = AF_BTH;
                local.btAddr = 0;
                local.serviceClassId = Guid.Empty;
                local.port = BT_PORT_ANY;

                int size = Marshal.SizeOf(typeof(SOCKADDR_BTH));
                if (bind(sock, ref local, size) != 0)
                {
                    _log("Bluetooth bind failed (error " + Marshal.GetLastWin32Error() + "). Is Bluetooth turned ON?");
                    closesocket(sock);
                    _listenSock = INVALID_SOCKET;
                    return;
                }

                if (getsockname(sock, ref local, ref size) != 0)
                {
                    closesocket(sock);
                    _listenSock = INVALID_SOCKET;
                    return;
                }

                if (listen(sock, 4) != 0)
                {
                    closesocket(sock);
                    _listenSock = INVALID_SOCKET;
                    return;
                }

                if (RegisterSdp(local.btAddr, local.port))
                {
                    IsActive = true;
                    _log("Bluetooth discovery beacon LIVE (RFCOMM channel " + local.port + ")");
                }
                else
                {
                    _log("Bluetooth SDP registration warning — Wi-Fi discovery remains active.");
                }

                while (_running)
                {
                    IntPtr client = accept(sock, IntPtr.Zero, IntPtr.Zero);
                    if (client == INVALID_SOCKET) break;
                    try
                    {
                        string json = _handshakeJsonProvider() + "\n";
                        byte[] bytes = Encoding.UTF8.GetBytes(json);
                        send(client, bytes, bytes.Length, 0);
                        _log("Sent Wi-Fi stream info to Android phone over Bluetooth!");
                        Thread.Sleep(150);
                    }
                    catch { }
                    finally
                    {
                        closesocket(client);
                    }
                }
            }
            catch (Exception ex)
            {
                _log("Bluetooth beacon note: " + ex.Message);
            }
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
            SOCKADDR_BTH sa = new SOCKADDR_BTH();
            sa.addressFamily = AF_BTH;
            sa.btAddr = btAddr;
            sa.serviceClassId = Protocol.BtServiceGuid;
            sa.port = rfcommPort;

            int saSize = Marshal.SizeOf(typeof(SOCKADDR_BTH));
            IntPtr pSa = Marshal.AllocHGlobal(saSize);
            IntPtr pCsa = IntPtr.Zero;
            IntPtr pGuid = IntPtr.Zero;
            try
            {
                Marshal.StructureToPtr(sa, pSa, false);
                CSADDR_INFO csa = new CSADDR_INFO();
                csa.LocalAddr = new SOCKET_ADDRESS { lpSockaddr = pSa, iSockaddrLength = saSize };
                csa.RemoteAddr = new SOCKET_ADDRESS { lpSockaddr = IntPtr.Zero, iSockaddrLength = 0 };
                csa.iSocketType = SOCK_STREAM;
                csa.iProtocol = BTHPROTO_RFCOMM;

                pCsa = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(CSADDR_INFO)));
                Marshal.StructureToPtr(csa, pCsa, false);

                pGuid = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Guid)));
                Marshal.StructureToPtr(Protocol.BtServiceGuid, pGuid, false);

                WSAQUERYSET wqs = new WSAQUERYSET();
                wqs.dwSize = Marshal.SizeOf(typeof(WSAQUERYSET));
                wqs.lpszServiceInstanceName = "AirWave Lossless Speaker";
                wqs.lpszComment = "Bluetooth discovery for Wi-Fi lossless PCM speaker";
                wqs.lpServiceClassId = pGuid;
                wqs.dwNameSpace = NS_BTH;
                wqs.dwNumberOfCsAddrs = 1;
                wqs.lpcsaBuffer = pCsa;

                int r = WSASetService(ref wqs, RNRSERVICE_REGISTER, 0);
                return r == 0;
            }
            finally
            {
                Marshal.FreeHGlobal(pSa);
                if (pCsa != IntPtr.Zero) Marshal.FreeHGlobal(pCsa);
                if (pGuid != IntPtr.Zero) Marshal.FreeHGlobal(pGuid);
            }
        }

        public List<KeyValuePair<string, string>> ScanPairedDevices()
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
            try
            {
                BLUETOOTH_DEVICE_SEARCH_PARAMS sp = new BLUETOOTH_DEVICE_SEARCH_PARAMS();
                sp.dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_SEARCH_PARAMS));
                sp.fReturnAuthenticated = true;
                sp.fReturnRemembered = true;
                sp.fReturnConnected = true;
                sp.fReturnUnknown = false;
                sp.fIssueInquiry = false;
                sp.cTimeoutMultiplier = 1;
                sp.hRadio = IntPtr.Zero;

                BLUETOOTH_DEVICE_INFO info = new BLUETOOTH_DEVICE_INFO();
                info.dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO));

                IntPtr hFind = BluetoothFindFirstDevice(ref sp, ref info);
                if (hFind == IntPtr.Zero) return list;
                try
                {
                    do
                    {
                        string name = string.IsNullOrEmpty(info.szName) ? "Bluetooth Device" : info.szName;
                        string addr = info.Address.ToString("X12");
                        string formatted = string.Format("{0}:{1}:{2}:{3}:{4}:{5}",
                            addr.Substring(0, 2), addr.Substring(2, 2), addr.Substring(4, 2),
                            addr.Substring(6, 2), addr.Substring(8, 2), addr.Substring(10, 2));
                        list.Add(new KeyValuePair<string, string>(name, formatted));
                    } while (BluetoothFindNextDevice(hFind, ref info));
                }
                finally
                {
                    BluetoothFindDeviceClose(hFind);
                }
            }
            catch { }
            return list;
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
    // Simple Lossless RIFF WAVE Recorder
    // =========================================================================
    public class WavRecorder : IDisposable
    {
        private FileStream _fs;
        private int _sampleRate;
        private int _bits;
        private int _channels;
        private long _dataBytes;
        private readonly object _lock = new object();

        public string FilePath { get; private set; }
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
                FilePath = path;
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
            bw.Write((short)1); // PCM
            bw.Write((short)_channels);
            bw.Write(_sampleRate);
            bw.Write(_sampleRate * blockAlign);
            bw.Write((short)blockAlign);
            bw.Write((short)_bits);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write((int)dataLen);
            bw.Flush();
        }

        public void Stop()
        {
            lock (_lock) { StopInternal(); }
        }

        private void StopInternal()
        {
            if (_fs != null)
            {
                try
                {
                    WriteHeader(_dataBytes);
                    _fs.Flush();
                    _fs.Close();
                }
                catch { }
                _fs = null;
            }
        }

        public void Dispose() { Stop(); }
    }

    // =========================================================================
    // Main Dark-Theme Windows Portable Receiver GUI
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
        private readonly JavaScriptSerializer _js = new JavaScriptSerializer();

        private readonly WaveOutPlayer _player = new WaveOutPlayer();
        private readonly WavRecorder _recorder = new WavRecorder();
        private BluetoothBeacon _btBeacon;
        private TcpListener _tcpListener;
        private UdpClient _udpBroadcaster;
        private UdpClient _udpListener;

        private volatile bool _running = true;
        private volatile bool _muted = false;
        private volatile float _volume = 1.0f;
        private volatile bool _autoAccept = true;
        private volatile bool _recordEnabled = false;
        private volatile int _targetBufferChunks = 4; // ~160ms pre-buffer before playback
        private volatile bool _dropCurrentClient = false;

        private string _activeSenderName = "";
        private string _activeSenderIp = "";
        private string _activeFormat = "Waiting for phone…";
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
        private Label _btPill;
        private Label _wifiPill;
        private Button _disconnectBtn;
        private ListView _deviceList;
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
            StartNetworking();
        }

        private void BuildUi()
        {
            this.Text = "AirWave Receiver — Lossless Bluetooth + Wi-Fi Speaker";
            this.Size = new Size(700, 740);
            this.MinimumSize = new Size(640, 660);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ColBg;
            this.ForeColor = ColText;
            this.Font = new Font("Segoe UI", 9.0f);

            int pad = 18;
            int w = 648;
            int y = 14;

            // Header
            Label title = new Label();
            title.Text = "AirWave Receiver";
            title.Font = new Font("Segoe UI", 16.5f, FontStyle.Bold);
            title.ForeColor = ColText;
            title.AutoSize = true;
            title.Location = new Point(pad, y);
            this.Controls.Add(title);

            Label sub = new Label();
            sub.Text = "Bluetooth discovery  ·  Lossless uncompressed PCM over Wi-Fi";
            sub.ForeColor = ColDim;
            sub.AutoSize = true;
            sub.Location = new Point(pad + 2, y + 32);
            this.Controls.Add(sub);

            _statusPill = new Label();
            _statusPill.Text = "LISTENING";
            _statusPill.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _statusPill.ForeColor = ColCyan;
            _statusPill.BackColor = Color.FromArgb(12, 45, 66);
            _statusPill.TextAlign = ContentAlignment.MiddleCenter;
            _statusPill.Size = new Size(106, 28);
            _statusPill.Location = new Point(pad + w - 106, y + 10);
            _statusPill.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            this.Controls.Add(_statusPill);
            y += 62;

            // Hero Status Card
            Panel hero = CreateBorderedPanel(pad, y, w, 122, ColCard);
            hero.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _heroTitle = new Label();
            _heroTitle.Text = "Waiting for Phone to Connect…";
            _heroTitle.Font = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            _heroTitle.ForeColor = ColText;
            _heroTitle.AutoSize = true;
            _heroTitle.Location = new Point(16, 14);
            hero.Controls.Add(_heroTitle);

            _heroSub = new Label();
            _heroSub.Text = "Open AirWave Sender on your phone and tap " + _pcName;
            _heroSub.ForeColor = ColDim;
            _heroSub.AutoSize = true;
            _heroSub.Location = new Point(18, 42);
            hero.Controls.Add(_heroSub);

            _formatPill = new Label();
            _formatPill.Text = "LOSSLESS PCM READY  ·  16 / 24-BIT";
            _formatPill.Font = new Font("Consolas", 8.0f, FontStyle.Bold);
            _formatPill.ForeColor = Color.FromArgb(110, 231, 183);
            _formatPill.BackColor = ColEmeraldDark;
            _formatPill.AutoSize = true;
            _formatPill.Padding = new Padding(6, 3, 6, 3);
            _formatPill.Location = new Point(18, 66);
            hero.Controls.Add(_formatPill);

            _statsLabel = new Label();
            _statsLabel.Text = "Wi-Fi IP: " + DetectLocalIp() + ":" + Protocol.TcpAudioPort + "  ·  0.00 Mbps";
            _statsLabel.Font = new Font("Consolas", 8.0f);
            _statsLabel.ForeColor = ColFaint;
            _statsLabel.AutoSize = true;
            _statsLabel.Location = new Point(18, 94);
            hero.Controls.Add(_statsLabel);

            _disconnectBtn = MakeButton("Disconnect", ColCardAlt, ColDim, 108, 34);
            _disconnectBtn.Location = new Point(w - 124, 22);
            _disconnectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _disconnectBtn.Enabled = false;
            _disconnectBtn.Click += delegate { _dropCurrentClient = true; };
            hero.Controls.Add(_disconnectBtn);

            Button fwBtn = MakeButton("Allow Firewall", Color.FromArgb(12, 45, 66), ColCyan, 108, 30);
            fwBtn.Location = new Point(w - 124, 64);
            fwBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            fwBtn.Click += delegate { AllowWindowsFirewall(); };
            hero.Controls.Add(fwBtn);

            this.Controls.Add(hero);
            y += 134;

            // Radio badges row
            _wifiPill = new Label();
            _wifiPill.Text = "Wi-Fi Beacon: Starting…";
            _wifiPill.Font = new Font("Consolas", 8.0f, FontStyle.Bold);
            _wifiPill.BackColor = ColCardAlt;
            _wifiPill.ForeColor = ColCyan;
            _wifiPill.Padding = new Padding(8, 4, 8, 4);
            _wifiPill.AutoSize = true;
            _wifiPill.Location = new Point(pad, y);
            this.Controls.Add(_wifiPill);

            _btPill = new Label();
            _btPill.Text = "Bluetooth Beacon: Starting…";
            _btPill.Font = new Font("Consolas", 8.0f, FontStyle.Bold);
            _btPill.BackColor = ColCardAlt;
            _btPill.ForeColor = ColAmber;
            _btPill.Padding = new Padding(8, 4, 8, 4);
            _btPill.AutoSize = true;
            _btPill.Location = new Point(pad + 260, y);
            this.Controls.Add(_btPill);
            y += 34;

            // Discovered Devices Card
            Panel devCard = CreateCard(pad, y, w, 178, "Discovered Devices (Bluetooth + Same Wi-Fi)");
            Button refreshBtn = MakeButton("Refresh Scan", ColCardAlt, ColText, 104, 24);
            refreshBtn.Location = new Point(w - 118, 6);
            refreshBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            refreshBtn.Click += delegate { RefreshBluetoothDevices(); };
            devCard.Controls.Add(refreshBtn);

            _deviceList = new ListView();
            _deviceList.View = View.Details;
            _deviceList.FullRowSelect = true;
            _deviceList.GridLines = false;
            _deviceList.BackColor = Color.FromArgb(11, 16, 24);
            _deviceList.ForeColor = ColText;
            _deviceList.BorderStyle = BorderStyle.FixedSingle;
            _deviceList.Location = new Point(12, 42);
            _deviceList.Size = new Size(w - 24, 124);
            _deviceList.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _deviceList.Columns.Add("Device Name", 230);
            _deviceList.Columns.Add("Discovery", 130);
            _deviceList.Columns.Add("Address / Info", 240);
            devCard.Controls.Add(_deviceList);
            this.Controls.Add(devCard);
            y += 190;

            // Audio Controls Card
            Panel audioCard = CreateCard(pad, y, w, 126, "Speaker Controls");

            audioCard.Controls.Add(MakeDim("Volume", 14, 48));
            _volBar = new TrackBar();
            _volBar.Minimum = 0;
            _volBar.Maximum = 150;
            _volBar.Value = 100;
            _volBar.TickFrequency = 25;
            _volBar.BackColor = ColCard;
            _volBar.Location = new Point(84, 40);
            _volBar.Size = new Size(w - 252, 32);
            _volBar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _volBar.Scroll += delegate
            {
                _volume = _volBar.Value / 100.0f;
                _volVal.Text = _volBar.Value + "%";
            };
            audioCard.Controls.Add(_volBar);

            _volVal = new Label();
            _volVal.Text = "100%";
            _volVal.Font = new Font("Consolas", 9.0f, FontStyle.Bold);
            _volVal.ForeColor = ColText;
            _volVal.TextAlign = ContentAlignment.MiddleRight;
            _volVal.Size = new Size(52, 24);
            _volVal.Location = new Point(w - 162, 46);
            _volVal.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            audioCard.Controls.Add(_volVal);

            _muteBtn = MakeButton("Mute", ColCardAlt, ColText, 86, 28);
            _muteBtn.Location = new Point(w - 102, 43);
            _muteBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _muteBtn.Click += delegate
            {
                _muted = !_muted;
                _muteBtn.Text = _muted ? "Muted" : "Mute";
                _muteBtn.BackColor = _muted ? Color.FromArgb(69, 10, 24) : ColCardAlt;
                _muteBtn.ForeColor = _muted ? Color.FromArgb(253, 164, 175) : ColText;
            };
            audioCard.Controls.Add(_muteBtn);

            audioCard.Controls.Add(MakeDim("Buffer", 14, 86));
            _bufBar = new TrackBar();
            _bufBar.Minimum = 1;
            _bufBar.Maximum = 12;
            _bufBar.Value = 4;
            _bufBar.TickFrequency = 1;
            _bufBar.BackColor = ColCard;
            _bufBar.Location = new Point(84, 78);
            _bufBar.Size = new Size(180, 32);
            _bufBar.Scroll += delegate
            {
                _targetBufferChunks = _bufBar.Value;
                _bufVal.Text = (_bufBar.Value * 40) + " ms";
            };
            audioCard.Controls.Add(_bufBar);

            _bufVal = new Label();
            _bufVal.Text = "160 ms";
            _bufVal.Font = new Font("Consolas", 8.5f, FontStyle.Bold);
            _bufVal.ForeColor = ColDim;
            _bufVal.AutoSize = true;
            _bufVal.Location = new Point(268, 86);
            audioCard.Controls.Add(_bufVal);

            _autoAcceptChk = MakeCheck("Auto-accept connections", 352, 84, true);
            _autoAcceptChk.CheckedChanged += delegate { _autoAccept = _autoAcceptChk.Checked; };
            audioCard.Controls.Add(_autoAcceptChk);

            _recordChk = MakeCheck("Record WAV", 528, 84, false);
            _recordChk.CheckedChanged += delegate { _recordEnabled = _recordChk.Checked; };
            audioCard.Controls.Add(_recordChk);

            this.Controls.Add(audioCard);
            y += 138;

            // Activity Log
            Panel logCard = CreateCard(pad, y, w, 134, "Activity Log");
            logCard.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Button clearBtn = MakeButton("Clear", ColCardAlt, ColDim, 60, 23);
            clearBtn.Location = new Point(w - 74, 6);
            clearBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            clearBtn.Click += delegate { _logBox.Clear(); };
            logCard.Controls.Add(clearBtn);

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.BackColor = Color.FromArgb(9, 13, 19);
            _logBox.ForeColor = Color.FromArgb(203, 213, 225);
            _logBox.Font = new Font("Consolas", 8.0f);
            _logBox.BorderStyle = BorderStyle.FixedSingle;
            _logBox.Location = new Point(12, 38);
            _logBox.Size = new Size(w - 24, 86);
            _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            logCard.Controls.Add(_logBox);
            this.Controls.Add(logCard);

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = 1000;
            _uiTimer.Tick += OnUiTick;
            _uiTimer.Start();

            this.FormClosing += OnClosing;
        }

        private Panel CreateBorderedPanel(int x, int y, int w, int h, Color bg)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = bg;
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(ColBorder, 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private Panel CreateCard(int x, int y, int w, int h, string titleText)
        {
            Panel p = CreateBorderedPanel(x, y, w, h, ColCard);
            p.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label lbl = new Label();
            lbl.Text = titleText;
            lbl.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
            lbl.ForeColor = ColText;
            lbl.AutoSize = true;
            lbl.Location = new Point(14, 9);
            p.Controls.Add(lbl);
            Panel sep = new Panel();
            sep.BackColor = ColBorder;
            sep.Location = new Point(1, 33);
            sep.Size = new Size(w - 2, 1);
            sep.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            p.Controls.Add(sep);
            return p;
        }

        private Label MakeDim(string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = ColDim;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            return l;
        }

        private Button MakeButton(string text, Color bg, Color fg, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.BackColor = bg;
            b.ForeColor = fg;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = ColBorder;
            b.FlatAppearance.BorderSize = 1;
            b.Cursor = Cursors.Hand;
            b.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            b.Size = new Size(w, h);
            return b;
        }

        private CheckBox MakeCheck(string text, int x, int y, bool initial)
        {
            CheckBox cb = new CheckBox();
            cb.Text = text;
            cb.Checked = initial;
            cb.ForeColor = ColDim;
            cb.BackColor = ColCard;
            cb.Font = new Font("Segoe UI", 8.2f);
            cb.AutoSize = true;
            cb.Location = new Point(x, y);
            return cb;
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

        // ---- Network & Bluetooth Startup ----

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
                            if (s.StartsWith("192.168.") || s.StartsWith("10.") || s.StartsWith("172."))
                            {
                                return s;
                            }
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
            Dictionary<string, object> obj = new Dictionary<string, object>();
            obj["app"] = "airwave";
            obj["role"] = "receiver";
            obj["name"] = _pcName;
            obj["ip"] = DetectLocalIp();
            obj["tcp_port"] = Protocol.TcpAudioPort;
            obj["ver"] = 1;
            return _js.Serialize(obj);
        }

        private void StartNetworking()
        {
            // 1. TCP lossless PCM server
            Thread tcpThread = new Thread(RunTcpServer);
            tcpThread.IsBackground = true;
            tcpThread.Start();

            // 2. Wi-Fi UDP broadcast beacon (every 1s)
            Thread bcastThread = new Thread(RunUdpBroadcaster);
            bcastThread.IsBackground = true;
            bcastThread.Start();

            // 3. Wi-Fi UDP discovery listener (sees phones with app open)
            Thread ulistThread = new Thread(RunUdpListener);
            ulistThread.IsBackground = true;
            ulistThread.Start();

            // 4. Bluetooth RFCOMM SPP discovery beacon + paired devices
            _btBeacon = new BluetoothBeacon(BuildBeaconJson, Log);
            _btBeacon.Start();
            RefreshBluetoothDevices();
        }

        private void RefreshBluetoothDevices()
        {
            Thread t = new Thread(delegate()
            {
                if (_btBeacon == null) return;
                List<KeyValuePair<string, string>> btList = _btBeacon.ScanPairedDevices();
                lock (_devLock)
                {
                    foreach (KeyValuePair<string, string> kv in btList)
                    {
                        string key = "bt:" + kv.Value;
                        if (!_devices.ContainsKey(key))
                        {
                            _devices[key] = new DiscoveredDevice
                            {
                                Key = key,
                                Name = kv.Key,
                                Detail = kv.Value,
                                ViaBluetooth = true,
                                LastSeen = DateTime.Now
                            };
                        }
                        else
                        {
                            _devices[key].ViaBluetooth = true;
                            _devices[key].LastSeen = DateTime.Now;
                        }
                    }
                }
                UiInvoke(RenderDeviceList);
            });
            t.IsBackground = true;
            t.Start();
        }

        private void RunUdpBroadcaster()
        {
            try
            {
                _udpBroadcaster = new UdpClient();
                _udpBroadcaster.EnableBroadcast = true;
                IPEndPoint bcastEp = new IPEndPoint(IPAddress.Broadcast, Protocol.UdpDiscoveryPort);
                Log("Wi-Fi UDP discovery beacon started on port " + Protocol.UdpDiscoveryPort);
                UiInvoke(delegate
                {
                    _wifiPill.Text = "Wi-Fi Beacon: LIVE (" + DetectLocalIp() + ")";
                    _wifiPill.ForeColor = Color.FromArgb(110, 231, 183);
                });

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
            catch (Exception ex)
            {
                Log("UDP beacon error: " + ex.Message);
            }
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
                        Dictionary<string, object> msg = _js.Deserialize<Dictionary<string, object>>(json);
                        if (msg == null || !msg.ContainsKey("app") || Convert.ToString(msg["app"]) != "airwave") continue;
                        string role = msg.ContainsKey("role") ? Convert.ToString(msg["role"]) : "";
                        if (role != "sender") continue;

                        string name = msg.ContainsKey("name") ? Convert.ToString(msg["name"]) : "Android Phone";
                        string ip = remote.Address.ToString();
                        string key = "wifi:" + ip;

                        lock (_devLock)
                        {
                            _devices[key] = new DiscoveredDevice
                            {
                                Key = key,
                                Name = name,
                                Detail = ip,
                                ViaWifi = true,
                                LastSeen = DateTime.Now
                            };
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
                Log("Lossless Wi-Fi PCM receiver listening on TCP port " + Protocol.TcpAudioPort);

                while (_running)
                {
                    TcpClient client = _tcpListener.AcceptTcpClient();
                    client.NoDelay = true;
                    client.ReceiveBufferSize = 256 * 1024;
                    HandleSenderClient(client);
                }
            }
            catch (Exception ex)
            {
                if (_running) Log("TCP server error: " + ex.Message);
            }
        }

        private bool ReadExact(Stream s, byte[] buf, int count)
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
            Log("Incoming Wi-Fi connection from " + remoteIp);

            try
            {
                using (client)
                using (NetworkStream ns = client.GetStream())
                {
                    ns.ReadTimeout = 10000;
                    byte[] hdr = new byte[Protocol.HeaderSize];
                    byte[] payload = new byte[65536];
                    bool accepted = _autoAccept;
                    bool handshakeDone = false;

                    Queue<byte[]> preBuffer = new Queue<byte[]>();
                    bool preBuffering = true;

                    while (_running && !_dropCurrentClient)
                    {
                        if (!ReadExact(ns, hdr, Protocol.HeaderSize)) break;

                        uint magic = BitConverter.ToUInt32(hdr, 0);
                        if (magic != Protocol.Magic)
                        {
                            Log("Invalid AWLP packet magic — closing connection.");
                            break;
                        }
                        byte bits = hdr[5];
                        byte channels = hdr[6];
                        byte flags = hdr[7];
                        // Exact 20-byte layout: 0:magic(u32), 4:ver(u8), 5:bits(u8), 6:ch(u8), 7:flags(u8), 8:sr(u32), 12:seq(u32), 16:len(u32)
                        int sampleRate = BitConverter.ToInt32(hdr, 8);
                        int payloadLen = BitConverter.ToInt32(hdr, 16);

                        if (payloadLen < 0 || payloadLen > 4 * 1024 * 1024) break;
                        if (payloadLen > payload.Length) payload = new byte[payloadLen];
                        if (payloadLen > 0 && !ReadExact(ns, payload, payloadLen)) break;

                        if (flags == Protocol.FlagPing) continue;

                        if (flags == Protocol.FlagMeta)
                        {
                            string json = Encoding.UTF8.GetString(payload, 0, payloadLen);
                            try
                            {
                                Dictionary<string, object> meta = _js.Deserialize<Dictionary<string, object>>(json);
                                if (meta != null && meta.ContainsKey("name")) senderName = Convert.ToString(meta["name"]);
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
                                            "Allow '" + senderName + "' (" + remoteIp + ") to stream lossless audio to this laptop?",
                                            "AirWave Connection Request",
                                            MessageBoxButtons.YesNo,
                                            MessageBoxIcon.Question);
                                    }));
                                    accepted = (dr == DialogResult.Yes);
                                }

                                byte[] reply = Encoding.UTF8.GetBytes("{\"accepted\":" + (accepted ? "true" : "false") + "}\n");
                                ns.Write(reply, 0, reply.Length);
                                ns.Flush();

                                if (!accepted)
                                {
                                    Log("Connection declined for " + senderName);
                                    break;
                                }

                                _activeSenderName = senderName;
                                _activeSenderIp = remoteIp;
                                Log("Connected: " + senderName + " (" + remoteIp + ")");
                                lock (_devLock)
                                {
                                    string key = "wifi:" + remoteIp;
                                    _devices[key] = new DiscoveredDevice
                                    {
                                        Key = key,
                                        Name = senderName,
                                        Detail = remoteIp + " (Streaming)",
                                        ViaWifi = true,
                                        LastSeen = DateTime.Now
                                    };
                                }
                                UiInvoke(delegate
                                {
                                    _statusPill.Text = "LIVE";
                                    _statusPill.BackColor = ColEmeraldDark;
                                    _statusPill.ForeColor = Color.FromArgb(110, 231, 183);
                                    _heroTitle.Text = "Playing from " + senderName;
                                    _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                                    _heroSub.Text = "Streaming uncompressed lossless PCM over Wi-Fi from " + remoteIp;
                                    _disconnectBtn.Enabled = true;
                                });
                            }
                            continue;
                        }

                        if (!accepted || flags != Protocol.FlagAudio || payloadLen <= 0) continue;
                        if (bits != 16 && bits != 24) continue;
                        if (channels != 1 && channels != 2) continue;
                        if (sampleRate < 8000 || sampleRate > 192000) continue;

                        if (!_player.IsOpen || _player.ActiveSampleRate != sampleRate || _player.ActiveChannels != channels)
                        {
                            if (_player.EnsureOpen(sampleRate, bits, channels))
                            {
                                string chText = channels == 1 ? "Mono" : "Stereo";
                                _activeFormat = string.Format("LOSSLESS PCM  ·  {0}-bit / {1:0.#} kHz  ·  {2}", bits, sampleRate / 1000.0, chText);
                                Log("Audio stream active: " + _activeFormat);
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

                        if (_recordEnabled && _recorder.IsRecording)
                        {
                            _recorder.WritePcm(payload, 0, payloadLen);
                        }
                        else if (!_recordEnabled && _recorder.IsRecording)
                        {
                            _recorder.Stop();
                        }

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
            catch (Exception ex)
            {
                if (_running && !_dropCurrentClient) Log("Stream ended: " + ex.Message);
            }
            finally
            {
                _recorder.Stop();
                _player.Close();
                _activeSenderName = "";
                _activeSenderIp = "";
                _activeFormat = "LOSSLESS PCM READY  ·  16 / 24-BIT";
                Log("Disconnected from " + senderName);
                UiInvoke(delegate
                {
                    _statusPill.Text = "LISTENING";
                    _statusPill.BackColor = Color.FromArgb(12, 45, 66);
                    _statusPill.ForeColor = ColCyan;
                    _heroTitle.Text = "Waiting for Phone to Connect…";
                    _heroTitle.ForeColor = ColText;
                    _heroSub.Text = "Open AirWave Sender on your phone and tap " + _pcName;
                    _disconnectBtn.Enabled = false;
                });
            }
        }

        private void AllowWindowsFirewall()
        {
            try
            {
                string ps =
                    "Remove-NetFirewallRule -DisplayName 'AirWave Receiver' -ErrorAction SilentlyContinue; " +
                    "New-NetFirewallRule -DisplayName 'AirWave Receiver' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 48911 -Profile Private; " +
                    "New-NetFirewallRule -DisplayName 'AirWave Discovery' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 48910 -Profile Private";
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "powershell.exe";
                psi.Arguments = "-NoProfile -Command \"" + ps + "\"";
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                Log("Requested Windows Firewall permission for ports 48910/UDP & 48911/TCP.");
            }
            catch (Exception ex)
            {
                Log("Firewall prompt canceled: " + ex.Message);
            }
        }

        private void OnUiTick(object sender, EventArgs e)
        {
            long bytes = Interlocked.Exchange(ref _bytesSinceLastStat, 0);
            double mbps = (bytes * 8.0) / 1000000.0;
            _formatPill.Text = _activeFormat;
            _statsLabel.Text = string.Format("Wi-Fi IP: {0}:{1}  ·  {2:0.00} Mbps  ·  {3} pkts",
                DetectLocalIp(), Protocol.TcpAudioPort, mbps, Interlocked.Read(ref _totalPackets));

            if (_btBeacon != null && _btBeacon.IsActive)
            {
                _btPill.Text = "Bluetooth Beacon: LIVE (SDP)";
                _btPill.ForeColor = Color.FromArgb(110, 231, 183);
            }
            else
            {
                _btPill.Text = "Bluetooth Beacon: Standby / Off";
                _btPill.ForeColor = ColAmber;
            }

            RenderDeviceList();
        }

        private void RenderDeviceList()
        {
            List<DiscoveredDevice> snapshot = new List<DiscoveredDevice>();
            lock (_devLock)
            {
                List<string> stale = new List<string>();
                foreach (KeyValuePair<string, DiscoveredDevice> kv in _devices)
                {
                    if (kv.Value.ViaWifi && !kv.Value.ViaBluetooth && (DateTime.Now - kv.Value.LastSeen).TotalSeconds > 15)
                    {
                        stale.Add(kv.Key);
                    }
                    else
                    {
                        snapshot.Add(kv.Value);
                    }
                }
                foreach (string k in stale) _devices.Remove(k);
            }

            _deviceList.BeginUpdate();
            _deviceList.Items.Clear();
            foreach (DiscoveredDevice d in snapshot)
            {
                string via = (d.ViaBluetooth && d.ViaWifi) ? "BT + Wi-Fi" : (d.ViaWifi ? "Wi-Fi" : "Bluetooth");
                ListViewItem item = new ListViewItem(d.Name);
                item.SubItems.Add(via);
                item.SubItems.Add(d.Detail);
                _deviceList.Items.Add(item);
            }
            _deviceList.EndUpdate();
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            _running = false;
            _dropCurrentClient = true;
            try { if (_btBeacon != null) _btBeacon.Stop(); } catch { }
            try { if (_tcpListener != null) _tcpListener.Stop(); } catch { }
            try { if (_udpBroadcaster != null) _udpBroadcaster.Close(); } catch { }
            try { if (_udpListener != null) _udpListener.Close(); } catch { }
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
