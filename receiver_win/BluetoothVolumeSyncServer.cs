using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AirWaveReceiver
{
    /// <summary>
    /// Lightweight Bluetooth RFCOMM server for bidirectional volume sync with AirWaveVolumeSync.apk.
    /// Carries NO audio (all audio stays on native Windows Bluetooth A2DP Sink).
    /// Exchanges simple newline-delimited JSON volume messages over RFCOMM.
    /// </summary>
    public class BluetoothVolumeSyncServer : IDisposable
    {
        public static readonly Guid VolumeSyncServiceGuid = new Guid("8d9d2b50-8f4d-4d6e-9d8a-7f1e6b3c2a11");

        private const ushort AF_BTH = 32;
        private const int SOCK_STREAM = 1;
        private const int BTHPROTO_RFCOMM = 3;
        private const int NS_BTH = 16;
        private const int RNRSERVICE_REGISTER = 0;
        private const uint BT_PORT_ANY = 0xFFFFFFFF;
        private const int SOL_SOCKET = 0xFFFF;
        private const int SO_SNDTIMEO = 0x1005;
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
        private static extern int setsockopt(IntPtr s, int level, int optname, ref int optval, int optlen);
        [DllImport("ws2_32.dll")]
        private static extern int closesocket(IntPtr s);
        [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int WSASetService(ref WSAQUERYSET lpqsRegInfo, int essoperation, int dwControlFlags);

        private readonly string _pcName;
        private readonly Action<int, bool> _onRemoteVolume;
        private readonly Action _onStateChanged;
        private readonly Action<string> _log;
        private readonly Func<bool> _hasAllowedDevice;

        private readonly object _clientLock = new object();
        private readonly object _writeLock = new object();
        private IntPtr _listenSock = INVALID_SOCKET;
        private IntPtr _activeClient = INVALID_SOCKET;
        private long _clientGen = 0;
        private volatile bool _running = false;

        public bool IsListening { get; private set; }
        public bool IsConnected { get { lock (_clientLock) return _activeClient != INVALID_SOCKET; } }
        public string ConnectedPhoneName { get; private set; }

        public BluetoothVolumeSyncServer(
            string pcName,
            Action<int, bool> onRemoteVolume,
            Action onStateChanged,
            Action<string> log,
            Func<bool> hasAllowedDevice = null)
        {
            _pcName = pcName;
            _onRemoteVolume = onRemoteVolume;
            _onStateChanged = onStateChanged;
            _log = log;
            _hasAllowedDevice = hasAllowedDevice;
            ConnectedPhoneName = "";
        }

        public void DisconnectClients()
        {
            IntPtr old;
            lock (_clientLock)
            {
                _clientGen++;
                old = _activeClient;
                _activeClient = INVALID_SOCKET;
                ConnectedPhoneName = "";
            }
            if (old != INVALID_SOCKET)
            {
                try { closesocket(old); } catch { }
            }
            NotifyState();
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            new Thread(RunLoop) { IsBackground = true }.Start();
        }

        public void SendVolume(int percent, bool muted)
        {
            IntPtr sock;
            lock (_clientLock) sock = _activeClient;
            if (sock == INVALID_SOCKET) return;

            int clamped = Math.Max(0, Math.Min(100, percent));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var obj = new Dictionary<string, object>
                    {
                        ["app"] = "airwave-vol",
                        ["name"] = _pcName,
                        ["volume"] = clamped,
                        ["muted"] = muted
                    };
                    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj) + "\n");
                    lock (_writeLock)
                    {
                        if (_activeClient != sock) return;
                        send(sock, bytes, bytes.Length, 0);
                    }
                }
                catch { }
            });
        }

        private void RunLoop()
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
                        if (!loggedError)
                        {
                            loggedError = true;
                            _log("Volume sync BT socket unavailable (WSA " + err + "). Retrying…");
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
                        if (!loggedError)
                        {
                            loggedError = true;
                            _log("Volume sync RFCOMM bind/listen failed (WSA " + err + "). Retrying…");
                        }
                        closesocket(sock);
                        _listenSock = INVALID_SOCKET;
                        Thread.Sleep(5000);
                        continue;
                    }

                    if (!RegisterSdp(local.btAddr, local.port))
                    {
                        int err = WSAGetLastError();
                        if (!loggedError)
                        {
                            loggedError = true;
                            _log("Volume sync SDP registration failed (WSA " + err + "). Retrying…");
                        }
                        closesocket(sock);
                        _listenSock = INVALID_SOCKET;
                        Thread.Sleep(5000);
                        continue;
                    }

                    IsListening = true;
                    loggedError = false;
                    _log("Bluetooth Volume Sync listener LIVE (RFCOMM ch " + local.port + " — ready for AirWaveVolumeSync.apk).");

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
                        _log("Volume sync server error: " + ex.Message);
                    }
                }
                finally
                {
                    IsListening = false;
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
            long myGen;
            IntPtr oldClient;
            lock (_clientLock)
            {
                myGen = ++_clientGen;
                oldClient = _activeClient;
                _activeClient = client;
            }
            if (oldClient != INVALID_SOCKET)
            {
                try { closesocket(oldClient); } catch { }
            }

            string peerName = "Phone";
            try
            {
                int sendTimeoutMs = 3000;
                setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, ref sendTimeoutMs, 4);

                // Send greeting line so the Android helper confirms this is AirWave Receiver
                var hello = new Dictionary<string, object>
                {
                    ["app"] = "airwave-vol",
                    ["name"] = _pcName
                };
                byte[] helloBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(hello) + "\n");
                lock (_writeLock)
                {
                    if (_activeClient == client) send(client, helloBytes, helloBytes.Length, 0);
                }

                NotifyState();

                byte[] buf = new byte[1024];
                StringBuilder sb = new StringBuilder();
                bool loggedConnect = false;

                while (_running)
                {
                    int n = recv(client, buf, buf.Length, 0);
                    if (n <= 0) break;

                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                    if (sb.Length > 16384) sb.Clear();

                    while (true)
                    {
                        string all = sb.ToString();
                        int nl = all.IndexOf('\n');
                        if (nl < 0) break;
                        string line = all.Substring(0, nl).Trim();
                        sb.Remove(0, nl + 1);
                        if (string.IsNullOrEmpty(line)) continue;

                        try
                        {
                            using (JsonDocument doc = JsonDocument.Parse(line))
                            {
                                JsonElement root = doc.RootElement;
                                if (root.TryGetProperty("name", out JsonElement nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                                {
                                    peerName = nEl.GetString();
                                    ConnectedPhoneName = peerName;
                                }
                                if (!loggedConnect)
                                {
                                    loggedConnect = true;
                                    _log("Volume Sync CONNECTED with " + peerName + " (Bluetooth RFCOMM).");
                                    NotifyState();
                                }
                                if (root.TryGetProperty("volume", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number)
                                {
                                    if (_hasAllowedDevice != null && !_hasAllowedDevice()) continue;
                                    int vol = Math.Max(0, Math.Min(100, vEl.GetInt32()));
                                    bool muted = root.TryGetProperty("muted", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.True;
                                    _onRemoteVolume?.Invoke(vol, muted);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            finally
            {
                bool wasActive = false;
                lock (_clientLock)
                {
                    if (_clientGen == myGen && _activeClient == client)
                    {
                        _activeClient = INVALID_SOCKET;
                        ConnectedPhoneName = "";
                        wasActive = true;
                    }
                }
                try { closesocket(client); } catch { }
                if (wasActive)
                {
                    _log("Volume Sync disconnected from " + peerName + ".");
                    NotifyState();
                }
            }
        }

        private bool RegisterSdp(ulong btAddr, uint rfcommPort)
        {
            SOCKADDR_BTH sa = new SOCKADDR_BTH
            {
                addressFamily = AF_BTH,
                btAddr = btAddr,
                serviceClassId = VolumeSyncServiceGuid,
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
                Marshal.StructureToPtr(VolumeSyncServiceGuid, pGuid, false);

                WSAQUERYSET wqs = new WSAQUERYSET
                {
                    dwSize = Marshal.SizeOf(typeof(WSAQUERYSET)),
                    lpszServiceInstanceName = "AirWave Volume Sync",
                    lpszComment = "Bluetooth RFCOMM bidirectional volume sync",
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

        private void NotifyState()
        {
            try { _onStateChanged?.Invoke(); } catch { }
        }

        public void Dispose()
        {
            _running = false;
            IntPtr old;
            lock (_clientLock)
            {
                old = _activeClient;
                _activeClient = INVALID_SOCKET;
            }
            if (old != INVALID_SOCKET) try { closesocket(old); } catch { }
            if (_listenSock != INVALID_SOCKET)
            {
                try { closesocket(_listenSock); } catch { }
                _listenSock = INVALID_SOCKET;
            }
        }
    }
}
