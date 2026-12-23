using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace AirWaveReceiver
{
    public class BluetoothSinkDevice
    {
        public string Id;
        public string Name;
        public bool IsConnected;
        public string StateText;
    }

    /// <summary>
    /// Native Windows 10/11 Bluetooth A2DP Sink manager via AudioPlaybackConnection.
    /// Turns this Windows PC into a real Bluetooth speaker visible in your phone's Bluetooth menu.
    /// ALL phone apps (Spotify, YouTube, Netflix, etc.) play here with ZERO phone speaker audio,
    /// ZERO Android APK needed, and ZERO recording prompt.
    ///
    /// Note on codecs: Windows' Bluetooth stack automatically negotiates the highest codec
    /// supported by both the PC's Bluetooth adapter/driver and the phone (typically aptX Classic,
    /// AAC, or SBC). Applications using AudioPlaybackConnection cannot override or inject
    /// aptX Lossless / aptX Adaptive / LDAC.
    /// </summary>
    public class BluetoothSpeakerManager : IDisposable
    {
        private readonly Action<string> _log;
        private readonly Action _onChanged;
        private readonly object _lock = new object();
        private readonly Dictionary<string, BluetoothSinkDevice> _devices = new Dictionary<string, BluetoothSinkDevice>();
        private readonly Dictionary<string, AudioPlaybackConnection> _connections = new Dictionary<string, AudioPlaybackConnection>();
        private readonly HashSet<string> _openingIds = new HashSet<string>();

        private DeviceWatcher _watcher;
        private bool _autoConnect = true;
        private bool _supported = true;
        private bool _disposed = false;
        private string _activeDeviceName = "";

        public bool IsSupported { get { return _supported; } }
        public bool AutoConnect { get { return _autoConnect; } set { _autoConnect = value; } }
        public string ActiveDeviceName { get { lock (_lock) { return _activeDeviceName; } } }
        public bool HasActiveConnection { get { lock (_lock) { return !string.IsNullOrEmpty(_activeDeviceName); } } }

        public BluetoothSpeakerManager(Action<string> log, Action onChanged)
        {
            _log = log;
            _onChanged = onChanged;
        }

        public void Start()
        {
            try
            {
                string selector = AudioPlaybackConnection.GetDeviceSelector();
                _watcher = DeviceInformation.CreateWatcher(selector);
                _watcher.Added += OnDeviceAdded;
                _watcher.Updated += OnDeviceUpdated;
                _watcher.Removed += OnDeviceRemoved;
                _watcher.EnumerationCompleted += (w, o) =>
                {
                    int count = SnapshotDevices().Count;
                    if (count == 0)
                        _log("Bluetooth speaker ready. Pair your phone once in Windows Bluetooth Settings.");
                    else
                        _log("Bluetooth speaker ready (" + count + " paired phone(s) found).");
                    NotifyChanged();
                };
                _watcher.Start();
            }
            catch (Exception ex)
            {
                _supported = false;
                _log("Bluetooth A2DP speaker mode unavailable on this Windows build: " + ex.Message);
                NotifyChanged();
            }
        }

        public List<BluetoothSinkDevice> SnapshotDevices()
        {
            lock (_lock)
            {
                return _devices.Values.OrderByDescending(d => d.IsConnected).ThenBy(d => d.Name).ToList();
            }
        }

        public async Task RefreshAsync()
        {
            if (!_supported || _disposed) return;
            try
            {
                string selector = AudioPlaybackConnection.GetDeviceSelector();
                DeviceInformationCollection found = await DeviceInformation.FindAllAsync(selector);
                foreach (DeviceInformation info in found)
                {
                    RegisterOrUpdateDevice(info.Id, info.Name);
                }
                NotifyChanged();
            }
            catch (Exception ex)
            {
                _log("Bluetooth refresh failed: " + ex.Message);
            }
        }

        public void TryAutoReconnectAll()
        {
            if (!_supported || !_autoConnect || _disposed) return;
            List<string> candidates;
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(_activeDeviceName)) return;
                candidates = _devices.Values
                    .Where(d => !d.IsConnected && !_openingIds.Contains(d.Id))
                    .Select(d => d.Id)
                    .ToList();
            }
            foreach (string id in candidates)
            {
                string captured = id;
                _ = Task.Run(async () => await ConnectAsync(captured, quietIfOffline: true));
            }
        }

        private void OnDeviceAdded(DeviceWatcher sender, DeviceInformation info)
        {
            if (_disposed) return;
            RegisterOrUpdateDevice(info.Id, info.Name);
        }

        private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            NotifyChanged();
        }

        private void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            lock (_lock)
            {
                if (_connections.TryGetValue(update.Id, out AudioPlaybackConnection conn))
                {
                    try { conn.Dispose(); } catch { }
                    _connections.Remove(update.Id);
                }
                _openingIds.Remove(update.Id);
                _devices.Remove(update.Id);
                UpdateActiveNameLocked();
            }
            NotifyChanged();
        }

        private void RegisterOrUpdateDevice(string id, string name)
        {
            if (string.IsNullOrEmpty(id)) return;
            bool shouldAutoOpen = false;
            lock (_lock)
            {
                if (!_devices.TryGetValue(id, out BluetoothSinkDevice dev))
                {
                    dev = new BluetoothSinkDevice
                    {
                        Id = id,
                        Name = string.IsNullOrWhiteSpace(name) ? "Bluetooth Phone" : name,
                        IsConnected = false,
                        StateText = "Paired (Ready)"
                    };
                    _devices[id] = dev;
                }
                else if (!string.IsNullOrWhiteSpace(name))
                {
                    dev.Name = name;
                }

                if (!_connections.ContainsKey(id))
                {
                    try
                    {
                        AudioPlaybackConnection conn = AudioPlaybackConnection.TryCreateFromId(id);
                        if (conn != null)
                        {
                            conn.StateChanged += OnConnectionStateChanged;
                            conn.Start();
                            _connections[id] = conn;
                            shouldAutoOpen = _autoConnect;
                        }
                    }
                    catch (Exception ex)
                    {
                        dev.StateText = "Unavailable";
                        _log("BT init note (" + dev.Name + "): " + ex.Message);
                    }
                }
            }

            if (shouldAutoOpen)
            {
                _ = Task.Run(async () => await ConnectAsync(id, quietIfOffline: true));
            }
            NotifyChanged();
        }

        private void OnConnectionStateChanged(AudioPlaybackConnection sender, object args)
        {
            lock (_lock)
            {
                if (_devices.TryGetValue(sender.DeviceId, out BluetoothSinkDevice dev))
                {
                    bool opened = sender.State == AudioPlaybackConnectionState.Opened;
                    dev.IsConnected = opened;
                    dev.StateText = opened ? "Connected (Playing)" : "Paired (Ready)";
                    _log("Bluetooth Speaker [" + dev.Name + "]: " + dev.StateText);
                }
                UpdateActiveNameLocked();
            }
            NotifyChanged();
        }

        private void UpdateActiveNameLocked()
        {
            BluetoothSinkDevice active = _devices.Values.FirstOrDefault(d => d.IsConnected);
            _activeDeviceName = active != null ? active.Name : "";
        }

        public async Task ConnectAsync(string id, bool quietIfOffline = false)
        {
            if (_disposed || string.IsNullOrEmpty(id)) return;
            AudioPlaybackConnection conn = null;
            string devName = id;
            lock (_lock)
            {
                if (_openingIds.Contains(id)) return;
                _openingIds.Add(id);

                if (_devices.TryGetValue(id, out BluetoothSinkDevice dev)) devName = dev.Name;
                if (!_connections.TryGetValue(id, out conn))
                {
                    try
                    {
                        conn = AudioPlaybackConnection.TryCreateFromId(id);
                        if (conn != null)
                        {
                            conn.StateChanged += OnConnectionStateChanged;
                            conn.Start();
                            _connections[id] = conn;
                        }
                    }
                    catch (Exception ex)
                    {
                        _openingIds.Remove(id);
                        if (!quietIfOffline) _log("Bluetooth connect init failed (" + devName + "): " + ex.Message);
                        return;
                    }
                }
            }

            if (conn == null)
            {
                lock (_lock) { _openingIds.Remove(id); }
                if (!quietIfOffline) _log("Could not create Bluetooth speaker link for " + devName);
                return;
            }

            try
            {
                AudioPlaybackConnectionOpenResult res = await conn.OpenAsync();
                lock (_lock)
                {
                    if (_devices.TryGetValue(id, out BluetoothSinkDevice dev))
                    {
                        if (res.Status == AudioPlaybackConnectionOpenResultStatus.Success)
                        {
                            dev.IsConnected = true;
                            dev.StateText = "Connected (Playing)";
                            _log("CONNECTED to " + dev.Name + " — phone audio now routes to this PC speaker!");
                        }
                        else
                        {
                            dev.IsConnected = false;
                            dev.StateText = "Paired (Ready)";
                            if (!quietIfOffline)
                            {
                                _log("Could not connect to " + dev.Name + ": " + res.Status +
                                     (res.ExtendedError != null ? " (" + res.ExtendedError.Message + ")" : ""));
                            }
                        }
                    }
                    UpdateActiveNameLocked();
                }
                NotifyChanged();
            }
            catch (Exception ex)
            {
                if (!quietIfOffline) _log("Bluetooth connect error (" + devName + "): " + ex.Message);
            }
            finally
            {
                lock (_lock) { _openingIds.Remove(id); }
            }
        }

        public void Disconnect(string id)
        {
            string devName = id;
            lock (_lock)
            {
                if (_devices.TryGetValue(id, out BluetoothSinkDevice dev))
                {
                    devName = dev.Name;
                    dev.IsConnected = false;
                    dev.StateText = "Disconnected";
                }
                if (_connections.TryGetValue(id, out AudioPlaybackConnection conn))
                {
                    try { conn.Dispose(); } catch { }
                    _connections.Remove(id);
                }
                _openingIds.Remove(id);
                UpdateActiveNameLocked();
            }
            _log("Disconnected Bluetooth Speaker from " + devName);
            NotifyChanged();
        }

        public void DisconnectAll()
        {
            List<string> ids;
            lock (_lock)
            {
                ids = _connections.Keys.ToList();
            }
            foreach (string id in ids) Disconnect(id);
        }

        private void NotifyChanged()
        {
            try { _onChanged?.Invoke(); } catch { }
        }

        public void Dispose()
        {
            _disposed = true;
            try { _watcher?.Stop(); } catch { }
            lock (_lock)
            {
                foreach (AudioPlaybackConnection conn in _connections.Values)
                {
                    try { conn.Dispose(); } catch { }
                }
                _connections.Clear();
                _openingIds.Clear();
                _activeDeviceName = "";
            }
        }
    }
}
