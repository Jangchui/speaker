// AirWave Receiver 2.1 — Portable Windows Wireless Speaker (.NET 8)
// Architecture:
//   - Bluetooth RFCOMM (SDP) is used ONLY to discover paired devices and exchange Wi-Fi IP/port info.
//   - Audio is NEVER sent over Bluetooth (no A2DP Sink / AudioPlaybackConnection).
//   - All audio streams exclusively over Wi-Fi TCP (uncompressed lossless 16/24-bit PCM, port 48911).
//   - Zero Wireless Debugging, zero recording prompt, zero extra manual steps once BT is paired.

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
        public const byte FlagVolume = 3;
        public const int HeaderSize = 20;
        public static readonly Guid BtServiceGuid = new Guid("8d9d2b50-8f4d-4d6e-9d8a-7f1e6b3c2a10");

        public static byte[] BuildHeader(byte bits, byte channels, byte flags, int sampleRate, int seq, int payloadLen)
        {
            byte[] buf = new byte[HeaderSize];
            Buffer.BlockCopy(BitConverter.GetBytes(Magic), 0, buf, 0, 4);
            buf[4] = Version;
            buf[5] = bits;
            buf[6] = channels;
            buf[7] = flags;
            Buffer.BlockCopy(BitConverter.GetBytes(sampleRate), 0, buf, 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, buf, 12, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(payloadLen), 0, buf, 16, 4);
            return buf;
        }
    }

    // =========================================================================
    // Windows Core Audio Master Volume Helper (COM IAudioEndpointVolume)
    // Exact vtable order (slots 0..12 after IUnknown) from endpointvolume.h
    // =========================================================================
    public static class WindowsMasterVolume
    {
        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, [MarshalAs(UnmanagedType.IUnknown)] out object ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            // 0: RegisterControlChangeNotify
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
            // 1: UnregisterControlChangeNotify
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
            // 2: GetChannelCount
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            // 3: SetMasterVolumeLevel
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, [In] ref Guid pguidEventContext);
            // 4: SetMasterVolumeLevelScalar
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, [In] ref Guid pguidEventContext);
            // 5: GetMasterVolumeLevel
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            // 6: GetMasterVolumeLevelScalar
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            // 7: SetChannelVolumeLevel
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, [In] ref Guid pguidEventContext);
            // 8: SetChannelVolumeLevelScalar
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, [In] ref Guid pguidEventContext);
            // 9: GetChannelVolumeLevel
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            // 10: GetChannelVolumeLevelScalar
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            // 11: SetMute
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, [In] ref Guid pguidEventContext);
            // 12: GetMute
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        private const int eRender = 0;
        private const int eMultimedia = 1;
        private const int CLSCTX_ALL = 23;

        private static bool WithEndpoint(Func<IAudioEndpointVolume, bool> action)
        {
            object enumeratorObj = null;
            IMMDevice device = null;
            object volObj = null;
            try
            {
                enumeratorObj = new MMDeviceEnumeratorComObject();
                IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)enumeratorObj;
                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device) != 0 || device == null)
                    return false;

                Guid iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 || volObj == null)
                    return false;

                return action((IAudioEndpointVolume)volObj);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (volObj != null && Marshal.IsComObject(volObj)) try { Marshal.ReleaseComObject(volObj); } catch { }
                if (device != null && Marshal.IsComObject(device)) try { Marshal.ReleaseComObject(device); } catch { }
                if (enumeratorObj != null && Marshal.IsComObject(enumeratorObj)) try { Marshal.ReleaseComObject(enumeratorObj); } catch { }
            }
        }

        public static bool TryGet(out int percent, out bool muted)
        {
            int p = 100;
            bool m = false;
            bool ok = WithEndpoint(ep =>
            {
                if (ep.GetMasterVolumeLevelScalar(out float level) != 0) return false;
                if (ep.GetMute(out bool isMuted) != 0) isMuted = false;
                p = Math.Max(0, Math.Min(100, (int)Math.Round(level * 100.0f)));
                m = isMuted;
                return true;
            });
            percent = p;
            muted = m;
            return ok;
        }

        public static bool TrySet(int percent, bool muted)
        {
            float scalar = Math.Max(0, Math.Min(100, percent)) / 100.0f;
            return WithEndpoint(ep =>
            {
                Guid ctx = Guid.Empty;
                int hr1 = ep.SetMasterVolumeLevelScalar(scalar, ref ctx);
                int hr2 = ep.SetMute(muted, ref ctx);
                return hr1 == 0 && hr2 == 0;
            });
        }
    }

    public class DiscoveredDevice
    {
        public string Key;
        public string Name;
        public string Ip;
        public string Detail;
        public bool ViaBluetooth;
        public bool ViaWifi;
        public bool WifiConnected;
        public bool IsStreaming;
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
    // Native Win32 Bluetooth RFCOMM Discovery & Wi-Fi Handshake ONLY (NO audio!)
    // =========================================================================
    public class BluetoothBeacon
    {
        private const ushort AF_BTH = 32;
        private const int SOCK_STREAM = 1;
        private const int BTHPROTO_RFCOMM = 3;
        private const int NS_BTH = 16;
        private const int RNRSERVICE_REGISTER = 0;
        private const uint BT_PORT_ANY = 0xFFFFFFFF;
        private const int SOL_SOCKET = 0xFFFF;
        private const int SO_RCVTIMEO = 0x1006;
        private const int SO_SNDTIMEO = 0x1005;
        private const int SD_SEND = 1;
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
        [DllImport("ws2_32.dll")]
        private static extern int WSAGetLastError();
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
        private static extern int recv(IntPtr s, byte[] buf, int len, int flags);
        [DllImport("ws2_32.dll")]
        private static extern int shutdown(IntPtr s, int how);
        [DllImport("ws2_32.dll")]
        private static extern int setsockopt(IntPtr s, int level, int optname, ref int optval, int optlen);
        [DllImport("ws2_32.dll")]
        private static extern int closesocket(IntPtr s);
        [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int WSASetService(ref WSAQUERYSET lpqsRegInfo, int essoperation, int dwControlFlags);

        private IntPtr _listenSock = INVALID_SOCKET;
        private volatile bool _running = false;
        private readonly Func<string> _handshakeJsonProvider;
        private readonly Action<string, string, string> _onPeerHandshake; // name, phoneIp, status
        private readonly Action<string> _log;

        public bool IsActive { get; private set; }
        public string StatusText { get; private set; }

        public BluetoothBeacon(
            Func<string> handshakeJsonProvider,
            Action<string, string, string> onPeerHandshake,
            Action<string> log)
        {
            _handshakeJsonProvider = handshakeJsonProvider;
            _onPeerHandshake = onPeerHandshake;
            _log = log;
            StatusText = "Starting…";
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            new Thread(RunServerLoop) { IsBackground = true }.Start();
        }

        private void RunServerLoop()
        {
            WSAStartup(0x0202, out WSADATA _);
            bool loggedError = false;

            while (_running)
            {
                try
                {
                    IntPtr sock = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
                    if (sock == INVALID_SOCKET)
                    {
                        int err = WSAGetLastError();
                        StatusText = "Unavailable (WSA " + err + ")";
                        if (!loggedError)
                        {
                            loggedError = true;
                            _log("Bluetooth discovery socket unavailable (WSA error " + err + "). Check Bluetooth adapter is ON.");
                        }
                        Thread.Sleep(5000);
                        continue;
                    }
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
                        int err = WSAGetLastError();
                        StatusText = "Bind failed (WSA " + err + ")";
                        if (!loggedError)
                        {
                            loggedError = true;
                            _log("Bluetooth RFCOMM bind/listen failed (WSA error " + err + "). Retrying…");
                        }
                        closesocket(sock);
                        _listenSock = INVALID_SOCKET;
                        Thread.Sleep(5000);
                        continue;
                    }

                    if (RegisterSdp(local.btAddr, local.port))
                    {
                        IsActive = true;
                        loggedError = false;
                        StatusText = "LIVE (ch " + local.port + " · no audio)";
                        _log("Bluetooth discovery beacon LIVE (RFCOMM ch " + local.port + " — discovery only, ZERO BT audio).");
                    }
                    else
                    {
                        int err = WSAGetLastError();
                        StatusText = "SDP failed (WSA " + err + ")";
                        _log("Bluetooth SDP registration failed (WSA error " + err + "). Retrying…");
                        closesocket(sock);
                        _listenSock = INVALID_SOCKET;
                        Thread.Sleep(5000);
                        continue;
                    }

                    while (_running)
                    {
                        IntPtr client = accept(sock, IntPtr.Zero, IntPtr.Zero);
                        if (client == INVALID_SOCKET) break;
                        IntPtr captured = client;
                        ThreadPool.QueueUserWorkItem(_ => HandleClient(captured));
                    }
                }
                catch (Exception ex)
                {
                    if (_running && !loggedError)
                    {
                        loggedError = true;
                        _log("Bluetooth discovery error: " + ex.Message);
                    }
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

                if (_running) Thread.Sleep(3000);
            }
        }

        private void HandleClient(IntPtr client)
        {
            try
            {
                int timeoutMs = 4000;
                setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, ref timeoutMs, 4);
                setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, ref timeoutMs, 4);

                // 1) Send PC's Wi-Fi IP list + TCP port to the phone over Bluetooth
                string payload = _handshakeJsonProvider() + "\n";
                byte[] outBytes = Encoding.UTF8.GetBytes(payload);
                send(client, outBytes, outBytes.Length, 0);

                // 2) Read optional reply JSON from phone (name, phone IP, wifi_status)
                byte[] buf = new byte[2048];
                MemoryStream ms = new MemoryStream();
                while (ms.Length < 4096)
                {
                    int n = recv(client, buf, buf.Length, 0);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    string soFar = Encoding.UTF8.GetString(ms.ToArray());
                    int nl = soFar.IndexOf('\n');
                    if (nl >= 0)
                    {
                        ParsePeerReply(soFar.Substring(0, nl).Trim());
                        break;
                    }
                }

                if (ms.Length == 0)
                {
                    _onPeerHandshake?.Invoke("Bluetooth Phone", "", "BT discovered — waiting for Wi-Fi…");
                }

                shutdown(client, SD_SEND);
                Thread.Sleep(120);
            }
            catch { }
            finally
            {
                try { closesocket(client); } catch { }
            }
        }

        private void ParsePeerReply(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    JsonElement root = doc.RootElement;
                    string name = root.TryGetProperty("name", out JsonElement nEl) ? (nEl.GetString() ?? "Android Phone") : "Android Phone";
                    string phoneIp = root.TryGetProperty("ip", out JsonElement ipEl) ? (ipEl.GetString() ?? "") : "";
                    string status = root.TryGetProperty("wifi_status", out JsonElement stEl) ? (stEl.GetString() ?? "") : "";
                    _onPeerHandshake?.Invoke(name, phoneIp, status);
                }
            }
            catch { }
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
                    lpszServiceInstanceName = "AirWave Wi-Fi Discovery",
                    lpszComment = "Bluetooth discovery handshake for Wi-Fi-only lossless speaker",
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
    // Main Dark-Theme Windows Wireless Speaker GUI (BT Discovery → Wi-Fi Audio)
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

        private readonly string _appDir;
        private readonly string _recordingsDir;
        private readonly string _pcName;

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
        private volatile int _targetBufferChunks = 4;

        private long _activeAudioClientId = 0;
        private TcpClient _activeAudioClient = null;
        private NetworkStream _activeAudioStream = null;
        private readonly object _activeClientLock = new object();
        private readonly object _activeWriteLock = new object();
        private int _txSeq = 1;

        private volatile bool _masterVolAvailable = false;
        private int _lastSyncedVol = -1;
        private bool _lastSyncedMuted = false;
        private DateTime _suppressVolEchoUntil = DateTime.MinValue;
        private System.Windows.Forms.Timer _volSyncTimer;

        private string _activeSenderName = "";
        private string _activeSenderIp = "";
        private string _activeFormat = "Waiting for Wi-Fi connection via Bluetooth…";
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
            StartEngines();
        }

        private void BuildUi()
        {
            this.Text = "AirWave Receiver — Bluetooth Discovery, Wi-Fi Only Audio";
            this.Size = new Size(740, 720);
            this.MinimumSize = new Size(680, 640);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ColBg;
            this.ForeColor = ColText;
            this.Font = new Font("Segoe UI", 9.0f);

            int pad = 18;
            int w = 688;
            int y = 14;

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
                Text = "Bluetooth discovers & pairs  ·  Audio flows ONLY over Wi-Fi (NEVER Bluetooth)",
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
                Size = new Size(134, 28),
                Location = new Point(pad + w - 134, y + 10),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            this.Controls.Add(_statusPill);
            y += 60;

            // Hero Status Card
            Panel hero = CreateBorderedPanel(pad, y, w, 124, ColCard);
            hero.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _heroTitle = new Label
            {
                Text = "Waiting for Phone via Bluetooth…",
                Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
                ForeColor = ColText,
                AutoSize = true,
                Location = new Point(16, 14)
            };
            hero.Controls.Add(_heroTitle);

            _heroSub = new Label
            {
                Text = "Open AirWave Direct on your paired phone — it auto-connects over Wi-Fi.",
                ForeColor = ColDim,
                AutoSize = true,
                Location = new Point(18, 42)
            };
            hero.Controls.Add(_heroSub);

            _formatPill = new Label
            {
                Text = "BT DISCOVERY ONLY  ·  WI-FI LOSSLESS PCM AUDIO ONLY",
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
                Text = "Wi-Fi IP: " + DetectLocalIp() + "  ·  PCM :" + Protocol.TcpAudioPort,
                Font = new Font("Consolas", 8.0f),
                ForeColor = ColFaint,
                AutoSize = true,
                Location = new Point(18, 95)
            };
            hero.Controls.Add(_statsLabel);

            _disconnectBtn = MakeButton("Stop Stream", ColCardAlt, ColDim, 116, 32);
            _disconnectBtn.Location = new Point(w - 132, 22);
            _disconnectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _disconnectBtn.Enabled = false;
            _disconnectBtn.Click += delegate { DropActiveAudioClient(); };
            hero.Controls.Add(_disconnectBtn);

            Button fwBtn = MakeButton("Allow Firewall", Color.FromArgb(12, 45, 66), ColCyan, 116, 32);
            fwBtn.Location = new Point(w - 132, 64);
            fwBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            fwBtn.Click += delegate { AllowWindowsFirewall(); };
            hero.Controls.Add(fwBtn);

            this.Controls.Add(hero);
            y += 134;

            // Radio pills
            _btPill = new Label
            {
                Text = "BT Discovery (No Audio): Starting…",
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                BackColor = ColCardAlt,
                ForeColor = ColAmber,
                Padding = new Padding(8, 4, 8, 4),
                AutoSize = true,
                Location = new Point(pad, y)
            };
            this.Controls.Add(_btPill);

            _wifiPill = new Label
            {
                Text = "Wi-Fi Audio Server: Starting…",
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                BackColor = ColCardAlt,
                ForeColor = ColCyan,
                Padding = new Padding(8, 4, 8, 4),
                AutoSize = true,
                Location = new Point(pad + 340, y)
            };
            this.Controls.Add(_wifiPill);
            y += 32;

            // Card 1: Bluetooth-Discovered & Wi-Fi-Connected Devices
            Panel devCard = CreateCard(pad, y, w, 178, "Discovered Phones (Bluetooth Discovery → Automatic Wi-Fi Connection)");
            _deviceList = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BackColor = Color.FromArgb(11, 16, 24),
                ForeColor = ColText,
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(12, 42),
                Size = new Size(w - 24, 102),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _deviceList.Columns.Add("Phone", 190);
            _deviceList.Columns.Add("Discovery / Link", 145);
            _deviceList.Columns.Add("Status", 310);
            devCard.Controls.Add(_deviceList);

            Label devHint = new Label
            {
                Text = "Pair phone once in Windows Bluetooth Settings. Audio NEVER uses Bluetooth — it connects automatically over Wi-Fi.",
                ForeColor = ColFaint,
                Font = new Font("Segoe UI", 7.9f),
                AutoSize = true,
                Location = new Point(14, 150)
            };
            devCard.Controls.Add(devHint);
            this.Controls.Add(devCard);
            y += 188;

            // Card 2: Speaker Controls
            Panel audioCard = CreateCard(pad, y, w, 114, "Speaker Controls (Wi-Fi Audio Volume, Buffer & Optional Recording)");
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
                int pct = _volBar.Value;
                _volume = pct / 100.0f;
                _volVal.Text = pct + "%";
                int sysPct = Math.Min(100, pct);
                ApplyLocalVolumeChange(sysPct, _muted, sendToPhone: true);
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
                UpdateMuteButtonUi();
                ApplyLocalVolumeChange(Math.Min(100, _volBar.Value), _muted, sendToPhone: true);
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

            _autoAcceptChk = MakeCheck("Auto-connect Wi-Fi streams", 336, 80, true);
            _autoAcceptChk.CheckedChanged += delegate { _autoAccept = _autoAcceptChk.Checked; };
            audioCard.Controls.Add(_autoAcceptChk);

            _recordChk = MakeCheck("Record WAV (optional)", 520, 80, false);
            _recordChk.CheckedChanged += delegate { _recordEnabled = _recordChk.Checked; };
            audioCard.Controls.Add(_recordChk);
            this.Controls.Add(audioCard);
            y += 124;

            // Card 3: Activity Log
            Panel logCard = CreateCard(pad, y, w, 134, "Activity Log");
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
                Size = new Size(w - 24, 84),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            logCard.Controls.Add(_logBox);
            this.Controls.Add(logCard);

            _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _uiTimer.Tick += OnUiTick;
            _uiTimer.Start();

            // Initialize Windows master volume sync (200 ms poll for taskbar/laptop volume keys)
            if (WindowsMasterVolume.TryGet(out int initVol, out bool initMuted))
            {
                _masterVolAvailable = true;
                _lastSyncedVol = initVol;
                _lastSyncedMuted = initMuted;
                _muted = initMuted;
                _volume = initVol / 100.0f;
                _volBar.Value = Math.Max(_volBar.Minimum, Math.Min(_volBar.Maximum, initVol));
                _volVal.Text = initVol + "%";
                UpdateMuteButtonUi();
            }
            _volSyncTimer = new System.Windows.Forms.Timer { Interval = 200 };
            _volSyncTimer.Tick += OnVolumeSyncTick;
            _volSyncTimer.Start();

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

        private static bool IsVirtualAdapter(NetworkInterface ni)
        {
            string d = ((ni.Description ?? "") + " " + (ni.Name ?? "")).ToLowerInvariant();
            string[] skip = new string[]
            {
                "wsl", "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox",
                "docker", "tailscale", "zerotier", "hamachi", "bluetooth", "npcap", "tap-", "tun"
            };
            for (int i = 0; i < skip.Length; i++)
            {
                if (d.Contains(skip[i])) return true;
            }
            return false;
        }

        private static bool IsPrivateIpv4(string ip)
        {
            if (ip.StartsWith("192.168.") || ip.StartsWith("10.")) return true;
            if (ip.StartsWith("172."))
            {
                string[] parts = ip.Split('.');
                if (parts.Length == 4 && int.TryParse(parts[1], out int second))
                {
                    return second >= 16 && second <= 31;
                }
            }
            return false;
        }

        private List<string> DetectAllLocalIps()
        {
            List<string> wifiPrivate = new List<string>();
            List<string> lanPrivate = new List<string>();
            List<string> other = new List<string>();

            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (IsVirtualAdapter(ni)) continue;

                    bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                    bool isEth = ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet;

                    foreach (UnicastIPAddressInformation ipInfo in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ipInfo.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ipInfo.Address.ToString();
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;

                        if (isWifi && IsPrivateIpv4(ip))
                        {
                            if (!wifiPrivate.Contains(ip)) wifiPrivate.Add(ip);
                        }
                        else if (isEth && IsPrivateIpv4(ip))
                        {
                            if (!lanPrivate.Contains(ip)) lanPrivate.Add(ip);
                        }
                        else if (IsPrivateIpv4(ip))
                        {
                            if (!other.Contains(ip)) other.Add(ip);
                        }
                    }
                }
            }
            catch { }

            List<string> result = new List<string>();
            result.AddRange(wifiPrivate);
            result.AddRange(lanPrivate);
            result.AddRange(other);

            if (result.Count == 0)
            {
                try
                {
                    using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                    {
                        s.Connect("10.255.255.255", 1);
                        string ip = ((IPEndPoint)s.LocalEndPoint).Address.ToString();
                        if (!string.IsNullOrEmpty(ip) && !ip.StartsWith("127.")) result.Add(ip);
                    }
                }
                catch { }
            }

            if (result.Count == 0) result.Add("127.0.0.1");
            return result;
        }

        private string DetectLocalIp()
        {
            List<string> ips = DetectAllLocalIps();
            return ips.Count > 0 ? ips[0] : "127.0.0.1";
        }

        private string BuildBeaconJson()
        {
            List<string> ips = DetectAllLocalIps();
            var obj = new Dictionary<string, object>
            {
                ["app"] = "airwave",
                ["role"] = "receiver",
                ["name"] = _pcName,
                ["ip"] = ips[0],
                ["ips"] = ips,
                ["tcp_port"] = Protocol.TcpAudioPort,
                ["bt_audio"] = false,
                ["wifi_only"] = true,
                ["ver"] = 3
            };
            return JsonSerializer.Serialize(obj);
        }

        private void StartEngines()
        {
            List<string> ips = DetectAllLocalIps();
            Log("AirWave Receiver ready — Wi-Fi IP(s): " + string.Join(", ", ips) + "  (TCP :" + Protocol.TcpAudioPort + ")");
            Log("Bluetooth is strictly for discovery & Wi-Fi handshake. Audio NEVER goes through Bluetooth.");

            // 1. Wi-Fi Lossless PCM TCP Server (audio only!)
            new Thread(RunTcpServer) { IsBackground = true }.Start();

            // 2. UDP LAN discovery helper (secondary backup behind Bluetooth discovery)
            new Thread(RunUdpBroadcaster) { IsBackground = true }.Start();
            new Thread(RunUdpListener) { IsBackground = true }.Start();

            // 3. Bluetooth RFCOMM Discovery & Wi-Fi Handshake beacon (NO A2DP / NO audio!)
            _btBeacon = new BluetoothBeacon(BuildBeaconJson, OnBluetoothPeerHandshake, Log);
            _btBeacon.Start();

            // 4. Non-admin check to warn clearly if Windows Firewall might block Wi-Fi TCP 48911
            ThreadPool.QueueUserWorkItem(_ => CheckFirewallRuleSilently());
        }

        private void CheckFirewallRuleSilently()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = "advfirewall firewall show rule name=\"AirWave Receiver\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(4000);
                    if (output.IndexOf("48911", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        Log("NOTE: No Windows Firewall rule found for TCP 48911. If Wi-Fi cannot connect, click 'Allow Firewall'.");
                    }
                }
            }
            catch { }
        }

        private void OnBluetoothPeerHandshake(string name, string phoneIp, string status)
        {
            string key = string.IsNullOrEmpty(phoneIp) ? ("bt:" + name) : ("peer:" + phoneIp);
            string displayStatus = string.IsNullOrWhiteSpace(status) ? "Discovered via BT — connecting over Wi-Fi…" : status;

            lock (_devLock)
            {
                if (_devices.TryGetValue(key, out DiscoveredDevice existing))
                {
                    existing.Name = string.IsNullOrWhiteSpace(name) ? existing.Name : name;
                    existing.ViaBluetooth = true;
                    if (!existing.IsStreaming && !existing.WifiConnected) existing.Detail = displayStatus;
                    else if (!string.IsNullOrWhiteSpace(status) && status.StartsWith("Wi-Fi failed", StringComparison.OrdinalIgnoreCase))
                        existing.Detail = status;
                    existing.LastSeen = DateTime.Now;
                }
                else
                {
                    _devices[key] = new DiscoveredDevice
                    {
                        Key = key,
                        Name = string.IsNullOrWhiteSpace(name) ? "Android Phone" : name,
                        Ip = phoneIp,
                        Detail = displayStatus,
                        ViaBluetooth = true,
                        ViaWifi = false,
                        WifiConnected = false,
                        IsStreaming = false,
                        LastSeen = DateTime.Now
                    };
                }
            }

            if (!string.IsNullOrWhiteSpace(status) && status.StartsWith("Wi-Fi failed", StringComparison.OrdinalIgnoreCase))
            {
                Log("Bluetooth handshake [" + name + "]: " + status);
            }
            else
            {
                Log("Bluetooth handshake [" + name + "]: " + displayStatus);
            }
            UiInvoke(RefreshStatusAndLists);
        }

        private void RunUdpBroadcaster()
        {
            try
            {
                _udpBroadcaster = new UdpClient { EnableBroadcast = true };
                IPEndPoint bcastEp = new IPEndPoint(IPAddress.Broadcast, Protocol.UdpDiscoveryPort);
                while (_running)
                {
                    try
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(BuildBeaconJson());
                        _udpBroadcaster.Send(bytes, bytes.Length, bcastEp);
                    }
                    catch { }
                    Thread.Sleep(1500);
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
                            UpsertWifiPeer(name, ip, "Seen on Wi-Fi (awaiting link)", connected: false, streaming: false);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void UpsertWifiPeer(string name, string ip, string detail, bool connected, bool streaming)
        {
            string key = "peer:" + ip;
            lock (_devLock)
            {
                bool viaBt = false;
                string btKey = "bt:" + name;
                if (_devices.TryGetValue(btKey, out DiscoveredDevice btOnly))
                {
                    viaBt = btOnly.ViaBluetooth;
                    _devices.Remove(btKey);
                }

                if (_devices.TryGetValue(key, out DiscoveredDevice existing))
                {
                    existing.Name = string.IsNullOrWhiteSpace(name) ? existing.Name : name;
                    existing.Ip = ip;
                    existing.ViaBluetooth = existing.ViaBluetooth || viaBt;
                    existing.ViaWifi = true;
                    existing.WifiConnected = existing.WifiConnected || connected;
                    existing.IsStreaming = streaming;
                    existing.Detail = detail;
                    existing.LastSeen = DateTime.Now;
                }
                else
                {
                    _devices[key] = new DiscoveredDevice
                    {
                        Key = key,
                        Name = string.IsNullOrWhiteSpace(name) ? ip : name,
                        Ip = ip,
                        Detail = detail,
                        ViaBluetooth = viaBt,
                        ViaWifi = true,
                        WifiConnected = connected,
                        IsStreaming = streaming,
                        LastSeen = DateTime.Now
                    };
                }
            }
            UiInvoke(RefreshStatusAndLists);
        }

        private void RunTcpServer()
        {
            try
            {
                _tcpListener = new TcpListener(IPAddress.Any, Protocol.TcpAudioPort);
                _tcpListener.Start();
                Log("Wi-Fi lossless PCM receiver listening on TCP port " + Protocol.TcpAudioPort);
                while (_running)
                {
                    TcpClient client = _tcpListener.AcceptTcpClient();
                    client.NoDelay = true;
                    client.ReceiveBufferSize = 256 * 1024;
                    // CRITICAL: Handle every connection on its own thread so probes/stalls never block AcceptTcpClient!
                    ThreadPool.QueueUserWorkItem(_ => HandleSenderClient(client));
                }
            }
            catch (Exception ex) { if (_running) Log("Wi-Fi TCP server error: " + ex.Message); }
        }

        private void DropActiveAudioClient()
        {
            TcpClient old;
            lock (_activeClientLock)
            {
                _activeAudioClientId++;
                old = _activeAudioClient;
                _activeAudioClient = null;
                _activeAudioStream = null;
            }
            try { old?.Close(); } catch { }
        }

        private void UpdateMuteButtonUi()
        {
            _muteBtn.Text = _muted ? "Muted" : "Mute";
            _muteBtn.BackColor = _muted ? Color.FromArgb(69, 10, 24) : ColCardAlt;
            _muteBtn.ForeColor = _muted ? Color.FromArgb(253, 164, 175) : ColText;
        }

        private void ApplyLocalVolumeChange(int sysPercent, bool muted, bool sendToPhone)
        {
            int clamped = Math.Max(0, Math.Min(100, sysPercent));
            _suppressVolEchoUntil = DateTime.UtcNow.AddMilliseconds(500);
            _lastSyncedVol = clamped;
            _lastSyncedMuted = muted;
            if (WindowsMasterVolume.TrySet(clamped, muted))
            {
                _masterVolAvailable = true;
            }
            if (sendToPhone)
            {
                SendVolumeToActivePhone(clamped, muted);
            }
        }

        private void OnVolumeSyncTick(object sender, EventArgs e)
        {
            if (!_running || this.IsDisposed) return;
            if (DateTime.UtcNow < _suppressVolEchoUntil) return;
            if (!WindowsMasterVolume.TryGet(out int winVol, out bool winMuted)) return;

            _masterVolAvailable = true;
            if (winVol != _lastSyncedVol || winMuted != _lastSyncedMuted)
            {
                _lastSyncedVol = winVol;
                _lastSyncedMuted = winMuted;
                _muted = winMuted;
                _volume = winVol / 100.0f;
                int barVal = Math.Max(_volBar.Minimum, Math.Min(_volBar.Maximum, winVol));
                _volBar.Value = barVal;
                _volVal.Text = winVol + "%";
                UpdateMuteButtonUi();
                SendVolumeToActivePhone(winVol, winMuted);
            }
        }

        private void SendVolumeToActivePhone(int percent, bool muted)
        {
            NetworkStream stream;
            lock (_activeClientLock)
            {
                stream = _activeAudioStream;
            }
            if (stream == null) return;

            int clamped = Math.Max(0, Math.Min(100, percent));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var obj = new Dictionary<string, object>
                    {
                        ["volume"] = clamped,
                        ["muted"] = muted,
                        ["source"] = "windows"
                    };
                    byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
                    int seq = Interlocked.Increment(ref _txSeq);
                    byte[] hdr = Protocol.BuildHeader(16, 2, Protocol.FlagVolume, 48000, seq, payload.Length);
                    lock (_activeWriteLock)
                    {
                        stream.Write(hdr, 0, hdr.Length);
                        stream.Write(payload, 0, payload.Length);
                        stream.Flush();
                    }
                }
                catch { }
            });
        }

        private void ApplyRemotePhoneVolume(int percent, bool muted)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            _suppressVolEchoUntil = DateTime.UtcNow.AddMilliseconds(500);
            _lastSyncedVol = clamped;
            _lastSyncedMuted = muted;
            _muted = muted;
            _volume = clamped / 100.0f;
            if (WindowsMasterVolume.TrySet(clamped, muted))
            {
                _masterVolAvailable = true;
            }
            UiInvoke(delegate
            {
                if (this.IsDisposed) return;
                _volBar.Value = Math.Max(_volBar.Minimum, Math.Min(_volBar.Maximum, clamped));
                _volVal.Text = clamped + "%";
                UpdateMuteButtonUi();
            });
        }

        private void WritePlayerPcm(byte[] data, int offset, int length)
        {
            // Avoid double-attenuation: when Windows master volume is active, keep software gain at 1.0
            // (except manual boost > 100% on the slider).
            float gain;
            bool softMute;
            if (_masterVolAvailable)
            {
                gain = _volume > 1.0f ? _volume : 1.0f;
                softMute = false;
            }
            else
            {
                gain = _volume;
                softMute = _muted;
            }
            _player.WritePcm(data, offset, length, gain, softMute);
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
            string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
            string senderName = remoteIp;
            bool isAudioSession = false;
            long myAudioId = 0;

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

                    while (_running)
                    {
                        if (isAudioSession && Interlocked.Read(ref _activeAudioClientId) != myAudioId) break;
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

                        if (flags == Protocol.FlagVolume)
                        {
                            try
                            {
                                string vJson = Encoding.UTF8.GetString(payload, 0, payloadLen);
                                using (JsonDocument doc = JsonDocument.Parse(vJson))
                                {
                                    JsonElement root = doc.RootElement;
                                    int vol = root.TryGetProperty("volume", out JsonElement vEl) ? vEl.GetInt32() : _lastSyncedVol;
                                    bool muted = root.TryGetProperty("muted", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.True;
                                    ApplyRemotePhoneVolume(vol, muted);
                                }
                            }
                            catch { }
                            continue;
                        }

                        if (flags == Protocol.FlagMeta)
                        {
                            string trackTitle = "";
                            bool isProbe = false;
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
                                    if (root.TryGetProperty("probe", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.True)
                                        isProbe = true;
                                }
                            }
                            catch { }

                            if (isProbe)
                            {
                                var replyObj = new Dictionary<string, object>
                                {
                                    ["accepted"] = true,
                                    ["role"] = "receiver",
                                    ["name"] = _pcName,
                                    ["wifi_only"] = true,
                                    ["ready"] = true
                                };
                                byte[] reply = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(replyObj) + "\n");
                                ns.Write(reply, 0, reply.Length);
                                ns.Flush();

                                bool wasNew = false;
                                lock (_devLock)
                                {
                                    string key = "peer:" + remoteIp;
                                    wasNew = !_devices.TryGetValue(key, out DiscoveredDevice existing) || !existing.WifiConnected;
                                }
                                UpsertWifiPeer(senderName, remoteIp, "Connected over Wi-Fi (" + remoteIp + ") — Ready", connected: true, streaming: false);
                                if (wasNew) Log("Wi-Fi link established with " + senderName + " (" + remoteIp + ") via Bluetooth discovery!");
                                return; // Keep any active audio stream untouched
                            }

                            if (!handshakeDone)
                            {
                                handshakeDone = true;
                                if (!_autoAccept)
                                {
                                    DialogResult dr = DialogResult.No;
                                    this.Invoke(new Action(delegate
                                    {
                                        dr = MessageBox.Show(
                                            "Allow '" + senderName + "' (" + remoteIp + ") to play lossless Wi-Fi audio on this speaker?",
                                            "AirWave Wi-Fi Connection",
                                            MessageBoxButtons.YesNo,
                                            MessageBoxIcon.Question);
                                    }));
                                    accepted = (dr == DialogResult.Yes);
                                }

                                byte[] reply = Encoding.UTF8.GetBytes("{\"accepted\":" + (accepted ? "true" : "false") + "}\n");
                                lock (_activeWriteLock)
                                {
                                    ns.Write(reply, 0, reply.Length);
                                    ns.Flush();
                                }

                                if (!accepted) { Log("Wi-Fi stream declined for " + senderName); break; }

                                // Promote this client to active audio stream (supersedes any previous stream)
                                TcpClient previous;
                                lock (_activeClientLock)
                                {
                                    myAudioId = Interlocked.Increment(ref _activeAudioClientId);
                                    previous = _activeAudioClient;
                                    _activeAudioClient = client;
                                    _activeAudioStream = ns;
                                }
                                isAudioSession = true;
                                try { previous?.Close(); } catch { }

                                _activeSenderName = senderName;
                                _activeSenderIp = remoteIp;
                                Log("Wi-Fi audio stream connected: " + senderName + " (" + remoteIp + ")" +
                                    (string.IsNullOrEmpty(trackTitle) ? "" : " — " + trackTitle));
                            }
                            else if (!string.IsNullOrEmpty(trackTitle))
                            {
                                _activeFormat = "WI-FI PCM  ·  " + trackTitle;
                                Log("Now playing (Wi-Fi): " + trackTitle);
                                preBuffering = true;
                                preBuffer.Clear();
                            }

                            UpsertWifiPeer(
                                senderName,
                                remoteIp,
                                string.IsNullOrEmpty(trackTitle) ? "Streaming over Wi-Fi (" + remoteIp + ")" : "Playing: " + trackTitle,
                                connected: true,
                                streaming: true);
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
                                _activeFormat = string.Format("WI-FI LOSSLESS PCM  ·  {0}-bit / {1:0.#} kHz  ·  {2}", bits, sampleRate / 1000.0, chText);
                                Log("Wi-Fi audio format: " + _activeFormat);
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
                                    WritePlayerPcm(chunk, 0, chunk.Length);
                                }
                            }
                        }
                        else
                        {
                            WritePlayerPcm(payload, 0, payloadLen);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running && isAudioSession && Interlocked.Read(ref _activeAudioClientId) == myAudioId)
                {
                    Log("Wi-Fi stream ended: " + ex.Message);
                }
            }
            finally
            {
                if (isAudioSession && Interlocked.Read(ref _activeAudioClientId) == myAudioId)
                {
                    lock (_activeClientLock)
                    {
                        if (_activeAudioClient == client)
                        {
                            _activeAudioClient = null;
                            _activeAudioStream = null;
                        }
                    }
                    _recorder.Stop();
                    _player.Close();
                    _activeSenderName = "";
                    _activeSenderIp = "";
                    _activeFormat = "Waiting for Wi-Fi audio…";
                    UpsertWifiPeer(senderName, remoteIp, "Connected over Wi-Fi (" + remoteIp + ") — Ready", connected: true, streaming: false);
                    Log("Wi-Fi stream finished from " + senderName);
                    UiInvoke(RefreshStatusAndLists);
                }
            }
        }

        private void AllowWindowsFirewall()
        {
            try
            {
                string ps =
                    "Remove-NetFirewallRule -DisplayName 'AirWave Receiver','AirWave Discovery','AirWave DLNA','AirWave SSDP' -ErrorAction SilentlyContinue; " +
                    "New-NetFirewallRule -DisplayName 'AirWave Receiver' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 48911 -Profile Any; " +
                    "New-NetFirewallRule -DisplayName 'AirWave Discovery' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 48910 -Profile Any";
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"" + ps + "\"",
                    Verb = "runas",
                    UseShellExecute = true
                });
                Log("Requested Windows Firewall rule for ALL profiles (TCP 48911, UDP 48910).");
            }
            catch (Exception ex) { Log("Firewall prompt canceled: " + ex.Message); }
        }

        private void OnUiTick(object sender, EventArgs e)
        {
            long bytes = Interlocked.Exchange(ref _bytesSinceLastStat, 0);
            double mbps = (bytes * 8.0) / 1000000.0;
            _statsLabel.Text = string.Format("Wi-Fi IP: {0}  ·  TCP :{1}  ·  {2:0.00} Mbps  ·  {3} pkts",
                string.Join(", ", DetectAllLocalIps()), Protocol.TcpAudioPort, mbps, Interlocked.Read(ref _totalPackets));
            RefreshStatusAndLists();
        }

        private void RefreshStatusAndLists()
        {
            if (this.IsDisposed) return;

            bool streaming = !string.IsNullOrEmpty(_activeSenderName);
            DiscoveredDevice connectedPeer = null;
            List<DiscoveredDevice> snap = new List<DiscoveredDevice>();

            lock (_devLock)
            {
                List<string> stale = new List<string>();
                foreach (var kv in _devices)
                {
                    double age = (DateTime.Now - kv.Value.LastSeen).TotalSeconds;
                    if (age > 60 && !kv.Value.IsStreaming)
                    {
                        stale.Add(kv.Key);
                    }
                    else
                    {
                        snap.Add(kv.Value);
                        if (kv.Value.WifiConnected && connectedPeer == null) connectedPeer = kv.Value;
                    }
                }
                foreach (string k in stale) _devices.Remove(k);
            }

            if (streaming)
            {
                _statusPill.Text = "WI-FI AUDIO LIVE";
                _statusPill.BackColor = ColEmeraldDark;
                _statusPill.ForeColor = Color.FromArgb(110, 231, 183);
                _heroTitle.Text = "Playing from " + _activeSenderName;
                _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                _heroSub.Text = "Lossless Wi-Fi PCM (" + _activeSenderIp + ")  ·  Bluetooth NOT carrying audio";
                _formatPill.Text = _activeFormat;
                _disconnectBtn.Enabled = true;
            }
            else if (connectedPeer != null)
            {
                _statusPill.Text = "WI-FI READY";
                _statusPill.BackColor = ColEmeraldDark;
                _statusPill.ForeColor = Color.FromArgb(110, 231, 183);
                _heroTitle.Text = "Connected via Wi-Fi: " + connectedPeer.Name;
                _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                _heroSub.Text = "Discovered via Bluetooth · Connected over Wi-Fi (" + connectedPeer.Ip + ") · Audio Wi-Fi only";
                _formatPill.Text = "BT DISCOVERY COMPLETE  ·  WI-FI LINK ACTIVE (READY)";
                _disconnectBtn.Enabled = false;
            }
            else
            {
                _statusPill.Text = "WAITING";
                _statusPill.BackColor = Color.FromArgb(12, 45, 66);
                _statusPill.ForeColor = ColCyan;
                _heroTitle.Text = "Waiting for Phone via Bluetooth…";
                _heroTitle.ForeColor = ColText;
                _heroSub.Text = "Open AirWave Direct on your paired phone — Bluetooth hands off directly to Wi-Fi.";
                _formatPill.Text = "BT DISCOVERY ONLY  ·  WI-FI LOSSLESS PCM AUDIO ONLY";
                _disconnectBtn.Enabled = false;
            }

            if (_btBeacon != null)
            {
                _btPill.Text = "BT Discovery (No Audio): " + _btBeacon.StatusText;
                _btPill.ForeColor = _btBeacon.IsActive ? Color.FromArgb(110, 231, 183) : ColAmber;
            }

            _wifiPill.Text = "Wi-Fi Audio Server: LIVE (" + DetectLocalIp() + ":" + Protocol.TcpAudioPort + ")";
            _wifiPill.ForeColor = Color.FromArgb(110, 231, 183);

            // Refresh device list without flickering
            StringBuilder sig = new StringBuilder();
            foreach (DiscoveredDevice d in snap)
            {
                string link = d.ViaBluetooth && d.WifiConnected ? "BT → Wi-Fi"
                    : (d.ViaBluetooth ? "BT (Connecting…)"
                    : (d.WifiConnected ? "Wi-Fi" : "Wi-Fi (Seen)"));
                sig.Append(d.Key).Append('|').Append(d.Name).Append('|').Append(link).Append('|').Append(d.Detail).Append('\n');
            }
            string newSig = sig.ToString();
            if (!string.Equals(_deviceList.Tag as string, newSig, StringComparison.Ordinal))
            {
                _deviceList.BeginUpdate();
                _deviceList.Items.Clear();
                foreach (DiscoveredDevice d in snap)
                {
                    string link = d.ViaBluetooth && d.WifiConnected ? "BT → Wi-Fi"
                        : (d.ViaBluetooth ? "BT (Connecting…)"
                        : (d.WifiConnected ? "Wi-Fi" : "Wi-Fi (Seen)"));
                    ListViewItem item = new ListViewItem(d.Name);
                    item.SubItems.Add(link);
                    item.SubItems.Add(d.Detail);
                    _deviceList.Items.Add(item);
                }
                _deviceList.Tag = newSig;
                _deviceList.EndUpdate();
            }
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            _running = false;
            try { _volSyncTimer?.Stop(); } catch { }
            DropActiveAudioClient();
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
