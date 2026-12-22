using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace AirWaveReceiver
{
    /// <summary>
    /// Zero-dependency UPnP/DLNA MediaRenderer:1 server + Windows MediaPlayer playback backend.
    /// Android cast apps (BubbleUPnP, Hi-Fi Cast, Symfonium, Neutron, mConnect, VLC, etc.)
    /// discover this Windows PC on Wi-Fi and stream lossless FLAC/WAV/M4A/AAC/MP3 directly —
    /// with ZERO phone speaker audio, ZERO recording prompt, and ZERO Wireless Debugging.
    /// </summary>
    public class DlnaRenderer : IDisposable
    {
        public const int HttpPort = 48912;
        private const string SsdpAddress = "239.255.255.250";
        private const int SsdpPort = 1900;

        private readonly Func<string> _ipProvider;
        private readonly string _friendlyName;
        private readonly string _udn;
        private readonly Action<string> _log;
        private readonly Action _onStateChanged;
        private readonly MediaPlayer _player;

        private volatile bool _running = false;
        private TcpListener _httpListener;
        private UdpClient _ssdpSocket;
        private Thread _httpThread;
        private Thread _ssdpListenThread;
        private Thread _ssdpNotifyThread;

        private readonly object _stateLock = new object();
        private string _transportState = "STOPPED"; // STOPPED, PLAYING, PAUSED_PLAYBACK, TRANSITIONING
        private string _currentUri = "";
        private string _currentMeta = "";
        private string _trackTitle = "";
        private string _trackArtist = "";
        private int _volume = 100;
        private bool _muted = false;

        public bool IsActive { get { return _running; } }
        public string FriendlyName { get { return _friendlyName; } }
        public string TransportState { get { lock (_stateLock) return _transportState; } }
        public string TrackTitle { get { lock (_stateLock) return _trackTitle; } }
        public string TrackArtist { get { lock (_stateLock) return _trackArtist; } }
        public bool HasActiveTrack { get { lock (_stateLock) return !string.IsNullOrEmpty(_currentUri) && _transportState != "STOPPED"; } }

        public DlnaRenderer(string machineName, Func<string> ipProvider, Action<string> log, Action onStateChanged)
        {
            _friendlyName = "AirWave Lossless (" + machineName + ")";
            _udn = DlnaXml.BuildDeterministicUdn(machineName);
            _ipProvider = ipProvider;
            _log = log;
            _onStateChanged = onStateChanged;

            _player = new MediaPlayer();
            _player.AudioCategory = MediaPlayerAudioCategory.Media;
            _player.AutoPlay = false;
            _player.Volume = 1.0;
            _player.MediaOpened += (s, e) =>
            {
                lock (_stateLock)
                {
                    if (_transportState == "TRANSITIONING") _transportState = "PLAYING";
                }
                NotifyUi();
            };
            _player.MediaEnded += (s, e) =>
            {
                lock (_stateLock) _transportState = "STOPPED";
                NotifyUi();
            };
            _player.MediaFailed += (s, e) =>
            {
                _log("DLNA playback failed: " + e.ErrorMessage);
                lock (_stateLock) _transportState = "STOPPED";
                NotifyUi();
            };
            _player.PlaybackSession.PlaybackStateChanged += (s, e) =>
            {
                lock (_stateLock)
                {
                    switch (s.PlaybackState)
                    {
                        case MediaPlaybackState.Playing:
                            _transportState = "PLAYING";
                            break;
                        case MediaPlaybackState.Paused:
                            if (_transportState != "STOPPED") _transportState = "PAUSED_PLAYBACK";
                            break;
                        case MediaPlaybackState.Buffering:
                        case MediaPlaybackState.Opening:
                            _transportState = "TRANSITIONING";
                            break;
                        case MediaPlaybackState.None:
                            _transportState = "STOPPED";
                            break;
                    }
                }
                NotifyUi();
            };
        }

        public void SetLocalVolume(int percent, bool muted)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            lock (_stateLock)
            {
                _volume = clamped;
                _muted = muted;
            }
            try
            {
                _player.Volume = clamped / 100.0;
                _player.IsMuted = muted;
            }
            catch { }
        }

        public void TogglePlayPause()
        {
            string st;
            lock (_stateLock) st = _transportState;
            if (st == "PLAYING") Pause();
            else if (st == "PAUSED_PLAYBACK") Play();
        }

        public void Play()
        {
            try
            {
                _player.Play();
                lock (_stateLock) _transportState = "PLAYING";
                NotifyUi();
            }
            catch (Exception ex) { _log("DLNA play error: " + ex.Message); }
        }

        public void Pause()
        {
            try
            {
                _player.Pause();
                lock (_stateLock) _transportState = "PAUSED_PLAYBACK";
                NotifyUi();
            }
            catch { }
        }

        public void Stop()
        {
            try
            {
                _player.Pause();
                _player.Source = null;
            }
            catch { }
            lock (_stateLock)
            {
                _transportState = "STOPPED";
            }
            NotifyUi();
        }

        public void Start()
        {
            if (_running) return;
            _running = true;

            _httpThread = new Thread(RunHttpServer) { IsBackground = true };
            _httpThread.Start();

            _ssdpListenThread = new Thread(RunSsdpListener) { IsBackground = true };
            _ssdpListenThread.Start();

            _ssdpNotifyThread = new Thread(RunSsdpNotifier) { IsBackground = true };
            _ssdpNotifyThread.Start();

            _log("DLNA/UPnP Lossless Wi-Fi Renderer LIVE as '" + _friendlyName + "' (port " + HttpPort + ")");
        }

        private string DescriptionUrl()
        {
            return "http://" + _ipProvider() + ":" + HttpPort + "/description.xml";
        }

        private void RunHttpServer()
        {
            try
            {
                _httpListener = new TcpListener(IPAddress.Any, HttpPort);
                _httpListener.Start();
                while (_running)
                {
                    TcpClient client = _httpListener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ => HandleHttpClient(client));
                }
            }
            catch (Exception ex)
            {
                if (_running) _log("DLNA HTTP server error: " + ex.Message);
            }
        }

        private void HandleHttpClient(TcpClient client)
        {
            try
            {
                using (client)
                using (NetworkStream ns = client.GetStream())
                {
                    ns.ReadTimeout = 8000;
                    ns.WriteTimeout = 8000;

                    // Read HTTP headers
                    MemoryStream headerBuf = new MemoryStream();
                    byte[] tmp = new byte[1];
                    int matchState = 0;
                    while (headerBuf.Length < 32768)
                    {
                        int n = ns.Read(tmp, 0, 1);
                        if (n <= 0) return;
                        byte b = tmp[0];
                        headerBuf.WriteByte(b);
                        if ((matchState == 0 || matchState == 2) && b == '\r') matchState++;
                        else if ((matchState == 1 || matchState == 3) && b == '\n') matchState++;
                        else matchState = (b == '\r') ? 1 : 0;
                        if (matchState == 4) break;
                    }

                    string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
                    string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;

                    string[] reqParts = lines[0].Split(' ');
                    if (reqParts.Length < 2) return;
                    string method = reqParts[0].ToUpperInvariant();
                    string path = reqParts[1];
                    int qIdx = path.IndexOf('?');
                    if (qIdx >= 0) path = path.Substring(0, qIdx);

                    Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                        }
                    }

                    int contentLen = 0;
                    if (headers.TryGetValue("Content-Length", out string clStr)) int.TryParse(clStr, out contentLen);
                    if (contentLen < 0 || contentLen > 512 * 1024) contentLen = 0;

                    string body = "";
                    if (contentLen > 0)
                    {
                        byte[] bodyBytes = new byte[contentLen];
                        int got = 0;
                        while (got < contentLen)
                        {
                            int n = ns.Read(bodyBytes, got, contentLen - got);
                            if (n <= 0) break;
                            got += n;
                        }
                        body = Encoding.UTF8.GetString(bodyBytes, 0, got);
                    }

                    if (method == "SUBSCRIBE")
                    {
                        string sid = headers.TryGetValue("SID", out string oldSid) && !string.IsNullOrEmpty(oldSid)
                            ? oldSid
                            : "uuid:" + Guid.NewGuid().ToString();
                        string resp = "HTTP/1.1 200 OK\r\n" +
                                      "SID: " + sid + "\r\n" +
                                      "TIMEOUT: Second-1800\r\n" +
                                      "Content-Length: 0\r\n" +
                                      "Connection: close\r\n\r\n";
                        byte[] rb = Encoding.ASCII.GetBytes(resp);
                        ns.Write(rb, 0, rb.Length);
                        return;
                    }
                    if (method == "UNSUBSCRIBE")
                    {
                        byte[] rb = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        ns.Write(rb, 0, rb.Length);
                        return;
                    }

                    if (method == "GET" || method == "HEAD")
                    {
                        string xml = null;
                        if (path == "/description.xml") xml = DlnaXml.BuildDeviceDescription(_udn, _friendlyName);
                        else if (path == "/avtransport.xml") xml = DlnaXml.BuildAvTransportScpd();
                        else if (path == "/renderingcontrol.xml") xml = DlnaXml.BuildRenderingControlScpd();
                        else if (path == "/connectionmanager.xml") xml = DlnaXml.BuildConnectionManagerScpd();

                        if (xml != null)
                        {
                            SendHttp(ns, "200 OK", "text/xml; charset=\"utf-8\"", xml, includeBody: method != "HEAD");
                        }
                        else
                        {
                            SendHttp(ns, "404 Not Found", "text/plain", "Not Found");
                        }
                        return;
                    }

                    if (method == "POST")
                    {
                        headers.TryGetValue("SOAPACTION", out string soapAction);
                        soapAction = (soapAction ?? "").Trim('"');
                        int hash = soapAction.LastIndexOf('#');
                        string action = hash >= 0 ? soapAction.Substring(hash + 1) : "";

                        string respXml;
                        bool isFault = false;
                        if (path == "/control/avtransport")
                            respXml = HandleAvTransport(action, body, out isFault);
                        else if (path == "/control/renderingcontrol")
                            respXml = HandleRenderingControl(action, body, out isFault);
                        else if (path == "/control/connectionmanager")
                            respXml = HandleConnectionManager(action, body, out isFault);
                        else
                        {
                            SendHttp(ns, "404 Not Found", "text/plain", "Not Found");
                            return;
                        }

                        SendHttp(ns, isFault ? "500 Internal Server Error" : "200 OK", "text/xml; charset=\"utf-8\"", respXml);
                        return;
                    }

                    SendHttp(ns, "405 Method Not Allowed", "text/plain", "Method Not Allowed");
                }
            }
            catch { }
        }

        private string HandleAvTransport(string action, string body, out bool isFault)
        {
            const string svc = "urn:schemas-upnp-org:service:AVTransport:1";
            isFault = false;

            switch (action)
            {
                case "SetAVTransportURI":
                {
                    string uri = DlnaXml.ExtractSoapArg(body, "CurrentURI");
                    string meta = DlnaXml.ExtractSoapArg(body, "CurrentURIMetaData");
                    if (string.IsNullOrWhiteSpace(uri))
                    {
                        isFault = true;
                        return DlnaXml.SoapFault(716, "Resource not found");
                    }

                    DlnaXml.ParseDidlMeta(meta, out string title, out string artist);
                    if (string.IsNullOrEmpty(title))
                    {
                        try { title = Path.GetFileName(new Uri(uri).LocalPath); } catch { title = "Wi-Fi Audio Stream"; }
                    }

                    lock (_stateLock)
                    {
                        _currentUri = uri;
                        _currentMeta = meta;
                        _trackTitle = title;
                        _trackArtist = artist;
                        _transportState = "STOPPED";
                    }

                    try
                    {
                        _player.Source = MediaSource.CreateFromUri(new Uri(uri));
                        _log("DLNA queued: " + title + (string.IsNullOrEmpty(artist) ? "" : " — " + artist));
                    }
                    catch (Exception ex)
                    {
                        _log("DLNA URI error: " + ex.Message);
                        isFault = true;
                        return DlnaXml.SoapFault(714, "Illegal MIME-type");
                    }

                    NotifyUi();
                    return DlnaXml.SoapResponse(svc, action, "");
                }
                case "Play":
                    Play();
                    return DlnaXml.SoapResponse(svc, action, "");
                case "Pause":
                    Pause();
                    return DlnaXml.SoapResponse(svc, action, "");
                case "Stop":
                    Stop();
                    return DlnaXml.SoapResponse(svc, action, "");
                case "Seek":
                {
                    string target = DlnaXml.ExtractSoapArg(body, "Target");
                    if (DlnaXml.TryParseDuration(target, out TimeSpan pos))
                    {
                        try { _player.PlaybackSession.Position = pos; } catch { }
                    }
                    return DlnaXml.SoapResponse(svc, action, "");
                }
                case "GetTransportInfo":
                {
                    string st;
                    lock (_stateLock) st = _transportState;
                    return DlnaXml.SoapResponse(svc, action,
                        "<CurrentTransportState>" + st + "</CurrentTransportState>" +
                        "<CurrentTransportStatus>OK</CurrentTransportStatus>" +
                        "<CurrentSpeed>1</CurrentSpeed>");
                }
                case "GetPositionInfo":
                {
                    string uri, meta;
                    lock (_stateLock) { uri = _currentUri; meta = _currentMeta; }
                    TimeSpan dur = TimeSpan.Zero;
                    TimeSpan pos = TimeSpan.Zero;
                    try
                    {
                        dur = _player.PlaybackSession.NaturalDuration;
                        pos = _player.PlaybackSession.Position;
                    }
                    catch { }
                    string durStr = DlnaXml.FormatDuration(dur);
                    string posStr = DlnaXml.FormatDuration(pos);
                    return DlnaXml.SoapResponse(svc, action,
                        "<Track>1</Track>" +
                        "<TrackDuration>" + durStr + "</TrackDuration>" +
                        "<TrackMetaData>" + DlnaXml.EscapeXml(meta) + "</TrackMetaData>" +
                        "<TrackURI>" + DlnaXml.EscapeXml(uri) + "</TrackURI>" +
                        "<RelTime>" + posStr + "</RelTime>" +
                        "<AbsTime>" + posStr + "</AbsTime>" +
                        "<RelCount>2147483647</RelCount>" +
                        "<AbsCount>2147483647</AbsCount>");
                }
                case "GetMediaInfo":
                {
                    string uri, meta;
                    lock (_stateLock) { uri = _currentUri; meta = _currentMeta; }
                    TimeSpan dur = TimeSpan.Zero;
                    try { dur = _player.PlaybackSession.NaturalDuration; } catch { }
                    return DlnaXml.SoapResponse(svc, action,
                        "<NrTracks>" + (string.IsNullOrEmpty(uri) ? 0 : 1) + "</NrTracks>" +
                        "<MediaDuration>" + DlnaXml.FormatDuration(dur) + "</MediaDuration>" +
                        "<CurrentURI>" + DlnaXml.EscapeXml(uri) + "</CurrentURI>" +
                        "<CurrentURIMetaData>" + DlnaXml.EscapeXml(meta) + "</CurrentURIMetaData>" +
                        "<NextURI></NextURI><NextURIMetaData></NextURIMetaData>" +
                        "<PlayMedium>NETWORK</PlayMedium><RecordMedium>NOT_IMPLEMENTED</RecordMedium><WriteStatus>NOT_IMPLEMENTED</WriteStatus>");
                }
                case "GetCurrentTransportActions":
                    return DlnaXml.SoapResponse(svc, action, "<Actions>Play,Pause,Stop,Seek</Actions>");
                case "GetDeviceCapabilities":
                    return DlnaXml.SoapResponse(svc, action,
                        "<PlayMedia>NETWORK</PlayMedia><RecMedia>NOT_IMPLEMENTED</RecMedia><RecQualityModes>NOT_IMPLEMENTED</RecQualityModes>");
                default:
                    isFault = true;
                    return DlnaXml.SoapFault(401, "Invalid Action");
            }
        }

        private string HandleRenderingControl(string action, string body, out bool isFault)
        {
            const string svc = "urn:schemas-upnp-org:service:RenderingControl:1";
            isFault = false;

            switch (action)
            {
                case "GetVolume":
                {
                    int v;
                    lock (_stateLock) v = _volume;
                    return DlnaXml.SoapResponse(svc, action, "<CurrentVolume>" + v + "</CurrentVolume>");
                }
                case "SetVolume":
                {
                    string val = DlnaXml.ExtractSoapArg(body, "DesiredVolume");
                    if (int.TryParse(val, out int v))
                    {
                        v = Math.Max(0, Math.Min(100, v));
                        lock (_stateLock) _volume = v;
                        try { _player.Volume = v / 100.0; } catch { }
                        NotifyUi();
                    }
                    return DlnaXml.SoapResponse(svc, action, "");
                }
                case "GetMute":
                {
                    bool m;
                    lock (_stateLock) m = _muted;
                    return DlnaXml.SoapResponse(svc, action, "<CurrentMute>" + (m ? "1" : "0") + "</CurrentMute>");
                }
                case "SetMute":
                {
                    string val = (DlnaXml.ExtractSoapArg(body, "DesiredMute") ?? "").Trim();
                    bool m = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                    lock (_stateLock) _muted = m;
                    try { _player.IsMuted = m; } catch { }
                    NotifyUi();
                    return DlnaXml.SoapResponse(svc, action, "");
                }
                case "ListPresets":
                    return DlnaXml.SoapResponse(svc, action, "<CurrentPresetNameList>FactoryDefaults</CurrentPresetNameList>");
                case "SelectPreset":
                    return DlnaXml.SoapResponse(svc, action, "");
                default:
                    isFault = true;
                    return DlnaXml.SoapFault(401, "Invalid Action");
            }
        }

        private string HandleConnectionManager(string action, string body, out bool isFault)
        {
            const string svc = "urn:schemas-upnp-org:service:ConnectionManager:1";
            isFault = false;

            switch (action)
            {
                case "GetProtocolInfo":
                    return DlnaXml.SoapResponse(svc, action,
                        "<Source></Source><Sink>" + DlnaXml.EscapeXml(DlnaXml.SinkProtocolInfo) + "</Sink>");
                case "GetCurrentConnectionIDs":
                    return DlnaXml.SoapResponse(svc, action, "<ConnectionIDs>0</ConnectionIDs>");
                case "GetCurrentConnectionInfo":
                    return DlnaXml.SoapResponse(svc, action,
                        "<RcsID>0</RcsID><AVTransportID>0</AVTransportID><ProtocolInfo></ProtocolInfo>" +
                        "<PeerConnectionManager></PeerConnectionManager><PeerConnectionID>-1</PeerConnectionID>" +
                        "<Direction>Input</Direction><Status>OK</Status>");
                default:
                    isFault = true;
                    return DlnaXml.SoapFault(401, "Invalid Action");
            }
        }

        private static void SendHttp(NetworkStream ns, string status, string contentType, string body, bool includeBody = true)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body ?? "");
            string hdr = "HTTP/1.1 " + status + "\r\n" +
                         "Content-Type: " + contentType + "\r\n" +
                         "Content-Length: " + bodyBytes.Length + "\r\n" +
                         "EXT:\r\n" +
                         "Server: Windows/10 UPnP/1.0 AirWave/2.0\r\n" +
                         "Connection: close\r\n\r\n";
            byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
            ns.Write(hdrBytes, 0, hdrBytes.Length);
            if (includeBody && bodyBytes.Length > 0) ns.Write(bodyBytes, 0, bodyBytes.Length);
            ns.Flush();
        }

        private void RunSsdpListener()
        {
            try
            {
                _ssdpSocket = new UdpClient();
                _ssdpSocket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _ssdpSocket.Client.Bind(new IPEndPoint(IPAddress.Any, SsdpPort));
                _ssdpSocket.JoinMulticastGroup(IPAddress.Parse(SsdpAddress));

                IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                while (_running)
                {
                    byte[] data = _ssdpSocket.Receive(ref remote);
                    string text = Encoding.ASCII.GetString(data);
                    if (!text.StartsWith("M-SEARCH ", StringComparison.OrdinalIgnoreCase)) continue;

                    string st = "";
                    foreach (string line in text.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("ST:", StringComparison.OrdinalIgnoreCase))
                        {
                            st = line.Substring(3).Trim();
                            break;
                        }
                    }

                    string[] matchTargets = new string[]
                    {
                        "ssdp:all",
                        "upnp:rootdevice",
                        _udn,
                        "urn:schemas-upnp-org:device:MediaRenderer:1",
                        "urn:schemas-upnp-org:service:AVTransport:1",
                        "urn:schemas-upnp-org:service:RenderingControl:1",
                        "urn:schemas-upnp-org:service:ConnectionManager:1"
                    };

                    bool matched = false;
                    foreach (string t in matchTargets)
                    {
                        if (string.Equals(st, t, StringComparison.OrdinalIgnoreCase)) { matched = true; break; }
                    }
                    if (!matched) continue;

                    string loc = DescriptionUrl();
                    string[] replies = string.Equals(st, "ssdp:all", StringComparison.OrdinalIgnoreCase)
                        ? new string[]
                        {
                            "upnp:rootdevice",
                            _udn,
                            "urn:schemas-upnp-org:device:MediaRenderer:1",
                            "urn:schemas-upnp-org:service:AVTransport:1",
                            "urn:schemas-upnp-org:service:RenderingControl:1",
                            "urn:schemas-upnp-org:service:ConnectionManager:1"
                        }
                        : new string[] { st };

                    foreach (string target in replies)
                    {
                        string usn = target == _udn ? _udn : _udn + "::" + target;
                        string resp = "HTTP/1.1 200 OK\r\n" +
                                      "CACHE-CONTROL: max-age=1800\r\n" +
                                      "EXT:\r\n" +
                                      "LOCATION: " + loc + "\r\n" +
                                      "SERVER: Windows/10 UPnP/1.0 AirWave/2.0\r\n" +
                                      "ST: " + target + "\r\n" +
                                      "USN: " + usn + "\r\n\r\n";
                        byte[] bytes = Encoding.ASCII.GetBytes(resp);
                        try { _ssdpSocket.Send(bytes, bytes.Length, remote); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running) _log("DLNA SSDP note: " + ex.Message + " (Wi-Fi discovery may need Allow Firewall)");
            }
        }

        private void RunSsdpNotifier()
        {
            try
            {
                using (UdpClient client = new UdpClient())
                {
                    IPEndPoint mcast = new IPEndPoint(IPAddress.Parse(SsdpAddress), SsdpPort);
                    while (_running)
                    {
                        SendNotify(client, mcast, "ssdp:alive");
                        for (int i = 0; i < 30 && _running; i++) Thread.Sleep(500);
                    }
                    SendNotify(client, mcast, "ssdp:byebye");
                }
            }
            catch { }
        }

        private void SendNotify(UdpClient client, IPEndPoint mcast, string nts)
        {
            string loc = DescriptionUrl();
            string[] types = new string[]
            {
                "upnp:rootdevice",
                _udn,
                "urn:schemas-upnp-org:device:MediaRenderer:1",
                "urn:schemas-upnp-org:service:AVTransport:1",
                "urn:schemas-upnp-org:service:RenderingControl:1",
                "urn:schemas-upnp-org:service:ConnectionManager:1"
            };
            foreach (string nt in types)
            {
                string usn = nt == _udn ? _udn : _udn + "::" + nt;
                string msg = "NOTIFY * HTTP/1.1\r\n" +
                             "HOST: 239.255.255.250:1900\r\n" +
                             "CACHE-CONTROL: max-age=1800\r\n" +
                             "LOCATION: " + loc + "\r\n" +
                             "NT: " + nt + "\r\n" +
                             "NTS: " + nts + "\r\n" +
                             "SERVER: Windows/10 UPnP/1.0 AirWave/2.0\r\n" +
                             "USN: " + usn + "\r\n\r\n";
                byte[] bytes = Encoding.ASCII.GetBytes(msg);
                try { client.Send(bytes, bytes.Length, mcast); } catch { }
            }
        }

        private void NotifyUi()
        {
            try { _onStateChanged?.Invoke(); } catch { }
        }

        public void Dispose()
        {
            _running = false;
            try { _httpListener?.Stop(); } catch { }
            try { _ssdpSocket?.Close(); } catch { }
            try { _player?.Dispose(); } catch { }
        }
    }
}
