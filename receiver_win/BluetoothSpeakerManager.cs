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
    /// Turns this Windows window into a real Bluetooth speaker for ALL phone apps
    /// (Spotify, YouTube, Netflix, etc.) with ZERO phone speaker audio, ZERO recording prompt,
    /// and ZERO Wireless Debugging.
    /// </summary>
    public class BluetoothSpeakerManager : IDisposable
    {
        private readonly Action<string> _log;
        private readonly Action _onChanged;
        private readonly object _lock = new object();
        private readonly Dictionary<string, BluetoothSinkDevice> _devices = new Dictionary<string, BluetoothSinkDevice>();
        private readonly Dictionary<string, AudioPlaybackConnection> _connections = new Dictionary<string, AudioPlaybackConnection>();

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
                    _log("Bluetooth A2DP speaker mode ready (" + SnapshotDevices().Count + " paired source(s) found).");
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
            if (!_supported) return;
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

        private void OnDeviceAdded(DeviceWatcher sender, DeviceInformation info)
        {
            if (_disposed) return;
            RegisterOrUpdateDevice(info.Id, info.Name);
        }

        private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            // Keep existing record; connection state changes are driven by AudioPlaybackConnection.StateChanged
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
                        _log("BT sink init note (" + dev.Name + "): " + ex.Message);
                    }
                }
            }

            if (shouldAutoOpen)
            {
                _ = Task.Run(async () =>
                {
                    await ConnectAsync(id, quietIfOffline: true);
                });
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
            AudioPlaybackConnection conn = null;
            string devName = id;
            lock (_lock)
            {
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
                        if (!quietIfOffline) _log("Bluetooth connect init failed (" + devName + "): " + ex.Message);
                        return;
                    }
                }
            }

            if (conn == null)
            {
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
                            _log("Bluetooth Speaker CONNECTED to " + dev.Name + " — phone audio now routes directly here!");
                        }
                        else
                        {
                            dev.IsConnected = false;
                            dev.StateText = "Ready (" + res.Status + ")";
                            if (!quietIfOffline)
                            {
                                _log("Bluetooth Speaker could not connect to " + dev.Name + ": " + res.Status +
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
                _activeDeviceName = "";
            }
        }
    }
}
