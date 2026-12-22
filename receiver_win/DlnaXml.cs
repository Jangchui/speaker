using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AirWaveReceiver
{
    public static class DlnaXml
    {
        public static string BuildDeterministicUdn(string machineName)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes("AirWave-DMR-v2:" + (machineName ?? "PC").ToUpperInvariant()));
                byte[] guidBytes = new byte[16];
                Array.Copy(hash, 0, guidBytes, 0, 16);
                // Set UUID version 4 / variant bits for broad UPnP compatibility
                guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x40);
                guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
                return "uuid:" + new Guid(guidBytes).ToString();
            }
        }

        public static string EscapeXml(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;")
                    .Replace("<", "&lt;")
                    .Replace(">", "&gt;")
                    .Replace("\"", "&quot;")
                    .Replace("'", "&apos;");
        }

        public static string BuildDeviceDescription(string udn, string friendlyName)
        {
            string name = EscapeXml(friendlyName);
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                   "<root xmlns=\"urn:schemas-upnp-org:device-1-0\">" +
                   "<specVersion><major>1</major><minor>0</minor></specVersion>" +
                   "<device>" +
                   "<deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>" +
                   "<friendlyName>" + name + "</friendlyName>" +
                   "<manufacturer>AirWave Audio</manufacturer>" +
                   "<manufacturerURL>https://github.com/Jangchui/speaker</manufacturerURL>" +
                   "<modelDescription>AirWave Lossless Wi-Fi Wireless Speaker</modelDescription>" +
                   "<modelName>AirWave Lossless Renderer</modelName>" +
                   "<modelNumber>2.0</modelNumber>" +
                   "<UDN>" + EscapeXml(udn) + "</UDN>" +
                   "<dlna:X_DLNADOC xmlns:dlna=\"urn:schemas-dlna-org:device-1-0\">DMR-1.50</dlna:X_DLNADOC>" +
                   "<serviceList>" +
                   "<service>" +
                   "<serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>" +
                   "<serviceId>urn:upnp-org:serviceId:AVTransport</serviceId>" +
                   "<SCPDURL>/avtransport.xml</SCPDURL>" +
                   "<controlURL>/control/avtransport</controlURL>" +
                   "<eventSubURL>/event/avtransport</eventSubURL>" +
                   "</service>" +
                   "<service>" +
                   "<serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>" +
                   "<serviceId>urn:upnp-org:serviceId:RenderingControl</serviceId>" +
                   "<SCPDURL>/renderingcontrol.xml</SCPDURL>" +
                   "<controlURL>/control/renderingcontrol</controlURL>" +
                   "<eventSubURL>/event/renderingcontrol</eventSubURL>" +
                   "</service>" +
                   "<service>" +
                   "<serviceType>urn:schemas-upnp-org:service:ConnectionManager:1</serviceType>" +
                   "<serviceId>urn:upnp-org:serviceId:ConnectionManager</serviceId>" +
                   "<SCPDURL>/connectionmanager.xml</SCPDURL>" +
                   "<controlURL>/control/connectionmanager</controlURL>" +
                   "<eventSubURL>/event/connectionmanager</eventSubURL>" +
                   "</service>" +
                   "</serviceList>" +
                   "</device>" +
                   "</root>";
        }

        public static string BuildAvTransportScpd()
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                   "<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\">" +
                   "<specVersion><major>1</major><minor>0</minor></specVersion>" +
                   "<actionList>" +
                   Action("SetAVTransportURI",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("CurrentURI", "AVTransportURI"),
                       InArg("CurrentURIMetaData", "AVTransportURIMetaData")) +
                   Action("Play",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("Speed", "TransportPlaySpeed")) +
                   Action("Pause", InArg("InstanceID", "A_ARG_TYPE_InstanceID")) +
                   Action("Stop", InArg("InstanceID", "A_ARG_TYPE_InstanceID")) +
                   Action("Seek",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("Unit", "A_ARG_TYPE_SeekMode"),
                       InArg("Target", "A_ARG_TYPE_SeekTarget")) +
                   Action("GetTransportInfo",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       OutArg("CurrentTransportState", "TransportState"),
                       OutArg("CurrentTransportStatus", "TransportStatus"),
                       OutArg("CurrentSpeed", "TransportPlaySpeed")) +
                   Action("GetPositionInfo",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       OutArg("Track", "CurrentTrack"),
                       OutArg("TrackDuration", "CurrentTrackDuration"),
                       OutArg("TrackMetaData", "CurrentTrackMetaData"),
                       OutArg("TrackURI", "CurrentTrackURI"),
                       OutArg("RelTime", "RelativeTimePosition"),
                       OutArg("AbsTime", "AbsoluteTimePosition"),
                       OutArg("RelCount", "RelativeCounterPosition"),
                       OutArg("AbsCount", "AbsoluteCounterPosition")) +
                   Action("GetMediaInfo",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       OutArg("NrTracks", "NumberOfTracks"),
                       OutArg("MediaDuration", "CurrentMediaDuration"),
                       OutArg("CurrentURI", "AVTransportURI"),
                       OutArg("CurrentURIMetaData", "AVTransportURIMetaData"),
                       OutArg("NextURI", "NextAVTransportURI"),
                       OutArg("NextURIMetaData", "NextAVTransportURIMetaData"),
                       OutArg("PlayMedium", "PlaybackStorageMedium"),
                       OutArg("RecordMedium", "RecordStorageMedium"),
                       OutArg("WriteStatus", "RecordMediumWriteStatus")) +
                   Action("GetCurrentTransportActions",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       OutArg("Actions", "CurrentTransportActions")) +
                   Action("GetDeviceCapabilities",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       OutArg("PlayMedia", "PossiblePlaybackStorageMedia"),
                       OutArg("RecMedia", "PossibleRecordStorageMedia"),
                       OutArg("RecQualityModes", "PossibleRecordQualityModes")) +
                   "</actionList>" +
                   "<serviceStateTable>" +
                   Var("TransportState", "string") +
                   Var("TransportStatus", "string") +
                   Var("TransportPlaySpeed", "string") +
                   Var("AVTransportURI", "string") +
                   Var("AVTransportURIMetaData", "string") +
                   Var("NextAVTransportURI", "string") +
                   Var("NextAVTransportURIMetaData", "string") +
                   Var("CurrentTrack", "ui4") +
                   Var("CurrentTrackDuration", "string") +
                   Var("CurrentTrackMetaData", "string") +
                   Var("CurrentTrackURI", "string") +
                   Var("RelativeTimePosition", "string") +
                   Var("AbsoluteTimePosition", "string") +
                   Var("RelativeCounterPosition", "i4") +
                   Var("AbsoluteCounterPosition", "i4") +
                   Var("NumberOfTracks", "ui4") +
                   Var("CurrentMediaDuration", "string") +
                   Var("PlaybackStorageMedium", "string") +
                   Var("RecordStorageMedium", "string") +
                   Var("RecordMediumWriteStatus", "string") +
                   Var("PossiblePlaybackStorageMedia", "string") +
                   Var("PossibleRecordStorageMedia", "string") +
                   Var("PossibleRecordQualityModes", "string") +
                   Var("CurrentTransportActions", "string") +
                   Var("A_ARG_TYPE_InstanceID", "ui4") +
                   Var("A_ARG_TYPE_SeekMode", "string") +
                   Var("A_ARG_TYPE_SeekTarget", "string") +
                   "</serviceStateTable>" +
                   "</scpd>";
        }

        public static string BuildRenderingControlScpd()
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                   "<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\">" +
                   "<specVersion><major>1</major><minor>0</minor></specVersion>" +
                   "<actionList>" +
                   Action("GetMute",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("Channel", "A_ARG_TYPE_Channel"),
                       OutArg("CurrentMute", "Mute")) +
                   Action("SetMute",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("Channel", "A_ARG_TYPE_Channel"),
                       InArg("DesiredMute", "Mute")) +
                   Action("GetVolume",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("Channel", "A_ARG_TYPE_Channel"),
                       OutArg("CurrentVolume", "Volume")) +
                   Action("SetVolume",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("Channel", "A_ARG_TYPE_Channel"),
                       InArg("DesiredVolume", "Volume")) +
                   Action("ListPresets",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       OutArg("CurrentPresetNameList", "PresetNameList")) +
                   Action("SelectPreset",
                       InArg("InstanceID", "A_ARG_TYPE_InstanceID"),
                       InArg("PresetName", "A_ARG_TYPE_PresetName")) +
                   "</actionList>" +
                   "<serviceStateTable>" +
                   Var("Mute", "boolean") +
                   "<stateVariable sendEvents=\"no\"><name>Volume</name><dataType>ui2</dataType><allowedValueRange><minimum>0</minimum><maximum>100</maximum><step>1</step></allowedValueRange></stateVariable>" +
                   Var("PresetNameList", "string") +
                   Var("A_ARG_TYPE_InstanceID", "ui4") +
                   Var("A_ARG_TYPE_Channel", "string") +
                   Var("A_ARG_TYPE_PresetName", "string") +
                   "</serviceStateTable>" +
                   "</scpd>";
        }

        public static string BuildConnectionManagerScpd()
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                   "<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\">" +
                   "<specVersion><major>1</major><minor>0</minor></specVersion>" +
                   "<actionList>" +
                   Action("GetProtocolInfo",
                       OutArg("Source", "SourceProtocolInfo"),
                       OutArg("Sink", "SinkProtocolInfo")) +
                   Action("GetCurrentConnectionIDs",
                       OutArg("ConnectionIDs", "CurrentConnectionIDs")) +
                   Action("GetCurrentConnectionInfo",
                       InArg("ConnectionID", "A_ARG_TYPE_ConnectionID"),
                       OutArg("RcsID", "A_ARG_TYPE_RcsID"),
                       OutArg("AVTransportID", "A_ARG_TYPE_AVTransportID"),
                       OutArg("ProtocolInfo", "A_ARG_TYPE_ProtocolInfo"),
                       OutArg("PeerConnectionManager", "A_ARG_TYPE_ConnectionManager"),
                       OutArg("PeerConnectionID", "A_ARG_TYPE_ConnectionID"),
                       OutArg("Direction", "A_ARG_TYPE_Direction"),
                       OutArg("Status", "A_ARG_TYPE_ConnectionStatus")) +
                   "</actionList>" +
                   "<serviceStateTable>" +
                   Var("SourceProtocolInfo", "string") +
                   Var("SinkProtocolInfo", "string") +
                   Var("CurrentConnectionIDs", "string") +
                   Var("A_ARG_TYPE_ConnectionID", "i4") +
                   Var("A_ARG_TYPE_RcsID", "i4") +
                   Var("A_ARG_TYPE_AVTransportID", "i4") +
                   Var("A_ARG_TYPE_ProtocolInfo", "string") +
                   Var("A_ARG_TYPE_ConnectionManager", "string") +
                   Var("A_ARG_TYPE_Direction", "string") +
                   Var("A_ARG_TYPE_ConnectionStatus", "string") +
                   "</serviceStateTable>" +
                   "</scpd>";
        }

        public static string SinkProtocolInfo
        {
            get
            {
                return string.Join(",", new string[]
                {
                    "http-get:*:audio/flac:*",
                    "http-get:*:audio/x-flac:*",
                    "http-get:*:audio/wav:*",
                    "http-get:*:audio/x-wav:*",
                    "http-get:*:audio/vnd.wave:*",
                    "http-get:*:audio/L16;rate=44100;channels=2:*",
                    "http-get:*:audio/L16;rate=48000;channels=2:*",
                    "http-get:*:audio/mp4:*",
                    "http-get:*:audio/x-m4a:*",
                    "http-get:*:audio/aac:*",
                    "http-get:*:audio/mpeg:*",
                    "http-get:*:audio/ogg:*",
                    "http-get:*:audio/opus:*",
                    "http-get:*:audio/*:*"
                });
            }
        }

        public static string SoapResponse(string serviceType, string action, string bodyXml)
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                   "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                   "<s:Body>" +
                   "<u:" + action + "Response xmlns:u=\"" + serviceType + "\">" +
                   bodyXml +
                   "</u:" + action + "Response>" +
                   "</s:Body>" +
                   "</s:Envelope>";
        }

        public static string SoapFault(int code, string description)
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                   "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                   "<s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring>" +
                   "<detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\">" +
                   "<errorCode>" + code + "</errorCode>" +
                   "<errorDescription>" + EscapeXml(description) + "</errorDescription>" +
                   "</UPnPError></detail></s:Fault></s:Body></s:Envelope>";
        }

        public static string ExtractSoapArg(string xml, string localName)
        {
            if (string.IsNullOrEmpty(xml)) return "";
            try
            {
                XDocument doc = XDocument.Parse(xml);
                foreach (XElement el in doc.Descendants())
                {
                    if (string.Equals(el.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                    {
                        return el.Value ?? "";
                    }
                }
            }
            catch
            {
                Match m = Regex.Match(xml, "<(?:[\\w-]+:)?" + Regex.Escape(localName) + "[^>]*>(.*?)</(?:[\\w-]+:)?" + Regex.Escape(localName) + ">", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (m.Success) return WebUtility.HtmlDecode(m.Groups[1].Value);
            }
            return "";
        }

        public static void ParseDidlMeta(string didlXml, out string title, out string artist)
        {
            title = "";
            artist = "";
            if (string.IsNullOrWhiteSpace(didlXml)) return;
            try
            {
                XDocument doc = XDocument.Parse(didlXml);
                foreach (XElement el in doc.Descendants())
                {
                    if (string.IsNullOrEmpty(title) && el.Name.LocalName == "title") title = (el.Value ?? "").Trim();
                    else if (string.IsNullOrEmpty(artist) && (el.Name.LocalName == "artist" || el.Name.LocalName == "creator"))
                        artist = (el.Value ?? "").Trim();
                }
            }
            catch { }
        }

        public static string FormatDuration(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            int hours = (int)ts.TotalHours;
            return string.Format("{0:0}:{1:00}:{2:00}", hours, ts.Minutes, ts.Seconds);
        }

        public static bool TryParseDuration(string text, out TimeSpan result)
        {
            result = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Trim().Split(':');
            if (parts.Length == 3)
            {
                int h, m;
                double s;
                if (int.TryParse(parts[0], out h) && int.TryParse(parts[1], out m) && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out s))
                {
                    result = TimeSpan.FromSeconds(h * 3600 + m * 60 + s);
                    return true;
                }
            }
            return TimeSpan.TryParse(text, out result);
        }

        private static string Action(string name, params string[] args)
        {
            return "<action><name>" + name + "</name><argumentList>" + string.Join("", args) + "</argumentList></action>";
        }

        private static string InArg(string name, string relatedVar)
        {
            return "<argument><name>" + name + "</name><direction>in</direction><relatedStateVariable>" + relatedVar + "</relatedStateVariable></argument>";
        }

        private static string OutArg(string name, string relatedVar)
        {
            return "<argument><name>" + name + "</name><direction>out</direction><relatedStateVariable>" + relatedVar + "</relatedStateVariable></argument>";
        }

        private static string Var(string name, string type)
        {
            return "<stateVariable sendEvents=\"no\"><name>" + name + "</name><dataType>" + type + "</dataType></stateVariable>";
        }
    }
}
