using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace AirWaveReceiver
{
    public class BluetoothSinkDevice
    {
        public string Id;
        public string Name;
        public bool IsAllowed;
        public bool IsConnected;
        public string StateText;
    }

    /// <summary>
    /// Strict single-device Windows 10/11 Bluetooth A2DP Sink manager via AudioPlaybackConnection.
    ///
    /// Policy:
    ///   - Strictly ONE device is allowed and able to play at any time.
    ///   - Newly discovered / unapproved paired devices start as BLOCKED until explicitly allowed
    ///     by clicking "Allow &amp; Play" in the AirWave interface.
    ///   - Unallowed devices never have AudioPlaybackConnection started; if one ever opens
    ///     unexpectedly, it is immediately disconnected and disposed.
    ///   - The selected allowed device is persisted in %APPDATA%\AirWaveBluetoothSpeaker\device_policy.json.
    /// </summary>
    public class BluetoothSpeakerManager : IDisposable
    {
        private readonly string _policyPath;
        private readonly Action<string> _log;
        private readonly Action _onChanged;
        private readonly Action _onPolicyChanged;
        private readonly object _lock = new object();

        private readonly Dictionary<string, BluetoothSinkDevice> _devices = new Dictionary<string, BluetoothSinkDevice>();
        private readonly Dictionary<string, AudioPlaybackConnection> _connections = new Dictionary<string, AudioPlaybackConnection>();
        private readonly HashSet<string> _openingIds = new HashSet<string>();

        private DeviceWatcher _watcher;
        private bool _autoConnect = true;
        private bool _supported = true;
        private bool _disposed = false;

        private string _allowedDeviceId = "";
        private string _allowedDeviceName = "";
        private string _activeDeviceId = "";
        private string _activeDeviceName = "";

        public bool IsSupported { get { return _supported; } }
        public bool AutoConnect { get { return _autoConnect; } set { _autoConnect = value; } }
        public string AllowedDeviceId { get { lock (_lock) { return _allowedDeviceId; } } }
        public string AllowedDeviceName { get { lock (_lock) { return _allowedDeviceName; } } }
        public bool HasAllowedDevice { get { lock (_lock) { return !string.IsNullOrEmpty(_allowedDeviceId); } } }
        public string ActiveDeviceId { get { lock (_lock) { return _activeDeviceId; } } }
        public string ActiveDeviceName { get { lock (_lock) { return _activeDeviceName; } } }
        public bool HasActiveConnection { get { lock (_lock) { return !string.IsNullOrEmpty(_activeDeviceId); } } }

        public BluetoothSpeakerManager(Action<string> log, Action onChanged, Action onPolicyChanged = null)
        {
            _log = log;
            _onChanged = onChanged;
            _onPolicyChanged = onPolicyChanged;

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "AirWaveBluetoothSpeaker");
            _policyPath = Path.Combine(dir, "device_policy.json");
            LoadPolicy();
        }

        private void LoadPolicy()
        {
            try
            {
                if (!File.Exists(_policyPath)) return;
                string json = File.ReadAllText(_policyPath);
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    JsonElement root = doc.RootElement;
                    string id = root.TryGetProperty("allowed_id", out JsonElement idEl) ? (idEl.GetString() ?? "") : "";
                    string name = root.TryGetProperty("allowed_name", out JsonElement nEl) ? (nEl.GetString() ?? "") : "";
                    lock (_lock)
                    {
                        _allowedDeviceId = id;
                        _allowedDeviceName = name;
                    }
                    if (!string.IsNullOrEmpty(id))
                    {
                        _log("Loaded strict allowlist: ONLY '" + (string.IsNullOrEmpty(name) ? id : name) + "' is allowed to play.");
                    }
                }
            }
            catch (Exception ex)
            {
                _log("Could not read saved device policy: " + ex.Message);
            }
        }

        private void SavePolicyLocked()
        {
            try
            {
                string dir = Path.GetDirectoryName(_policyPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var obj = new Dictionary<string, object>
                {
                    ["allowed_id"] = _allowedDeviceId ?? "",
                    ["allowed_name"] = _allowedDeviceName ?? "",
                    ["strict_single_device"] = true
                };
                File.WriteAllText(_policyPath, JsonSerializer.Serialize(obj));
            }
            catch (Exception ex)
            {
                _log("Could not save device policy: " + ex.Message);
            }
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
                    else if (string.IsNullOrEmpty(AllowedDeviceId))
                        _log("Strict mode: " + count + " paired device(s) found — ALL blocked until you click 'Allow & Play'.");
                    else
                        _log("Strict mode: " + count + " paired device(s) found — ONLY '" + AllowedDeviceName + "' is allowed.");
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
                return _devices.Values
                    .Select(d => new BluetoothSinkDevice
                    {
                        Id = d.Id,
                        Name = d.Name,
                        IsAllowed = string.Equals(d.Id, _allowedDeviceId, StringComparison.Ordinal),
                        IsConnected = d.IsConnected,
                        StateText = d.StateText
                    })
                    .OrderByDescending(d => d.IsConnected)
                    .ThenByDescending(d => d.IsAllowed)
                    .ThenBy(d => d.Name)
                    .ToList();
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

        /// <summary>
        /// Explicitly authorizes the given device as the ONLY device allowed to play.
        /// Immediately disconnects and blocks every other device.
        /// </summary>
        public async Task AllowAndConnectAsync(string id)
        {
            if (_disposed || string.IsNullOrEmpty(id)) return;

            string allowedName = id;
            List<string> toDrop = new List<string>();
            lock (_lock)
            {
                if (_devices.TryGetValue(id, out BluetoothSinkDevice target))
                    allowedName = target.Name;

                bool changed = !string.Equals(_allowedDeviceId, id, StringComparison.Ordinal);
                _allowedDeviceId = id;
                _allowedDeviceName = allowedName;
                SavePolicyLocked();

                foreach (var kv in _devices)
                {
                    bool isTarget = string.Equals(kv.Key, id, StringComparison.Ordinal);
                    kv.Value.IsAllowed = isTarget;
                    if (!isTarget)
                    {
                        kv.Value.IsConnected = false;
                        kv.Value.StateText = "Blocked";
                        toDrop.Add(kv.Key);
                    }
                    else if (!kv.Value.IsConnected)
                    {
                        kv.Value.StateText = "Allowed (Connecting…)";
                    }
                }
                foreach (string otherId in toDrop)
                {
                    DisposeConnectionLocked(otherId);
                }
                UpdateActiveLocked();

                if (changed)
                {
                    _log("ALLOWED ONLY '" + allowedName + "' — all other devices disconnected and blocked.");
                }
            }

            try { _onPolicyChanged?.Invoke(); } catch { }
            NotifyChanged();
            await ConnectAsync(id, quietIfOffline: false);
        }

        /// <summary>
        /// Explicitly blocks a device and disconnects it immediately.
        /// If it was the allowed device, clears the allowlist so NO device may play until re-allowed.
        /// </summary>
        public void BlockDevice(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            string name = id;
            bool wasAllowed = false;
            lock (_lock)
            {
                if (_devices.TryGetValue(id, out BluetoothSinkDevice dev))
                {
                    name = dev.Name;
                    dev.IsAllowed = false;
                    dev.IsConnected = false;
                    dev.StateText = "Blocked";
                }
                if (string.Equals(_allowedDeviceId, id, StringComparison.Ordinal))
                {
                    _allowedDeviceId = "";
                    _allowedDeviceName = "";
                    wasAllowed = true;
                    SavePolicyLocked();
                }
                DisposeConnectionLocked(id);
                UpdateActiveLocked();
            }

            _log("BLOCKED '" + name + "'" + (wasAllowed ? " — no device is allowed to play until you select one." : "."));
            try { _onPolicyChanged?.Invoke(); } catch { }
            NotifyChanged();
        }

        /// <summary>
        /// Blocks all devices immediately (strict lock-down).
        /// </summary>
        public void BlockAll()
        {
            List<string> ids;
            lock (_lock)
            {
                _allowedDeviceId = "";
                _allowedDeviceName = "";
                SavePolicyLocked();
                ids = _devices.Keys.ToList();
                foreach (string id in ids)
                {
                    _devices[id].IsAllowed = false;
                    _devices[id].IsConnected = false;
                    _devices[id].StateText = "Blocked";
                    DisposeConnectionLocked(id);
                }
                UpdateActiveLocked();
            }
            _log("BLOCKED ALL devices — select a device and click 'Allow & Play' to allow playback.");
            try { _onPolicyChanged?.Invoke(); } catch { }
            NotifyChanged();
        }

        public void TryAutoReconnectAllowed()
        {
            if (!_supported || !_autoConnect || _disposed) return;
            string targetId;
            lock (_lock)
            {
                if (string.IsNullOrEmpty(_allowedDeviceId)) return;
                if (string.Equals(_activeDeviceId, _allowedDeviceId, StringComparison.Ordinal)) return;
                if (!_devices.ContainsKey(_allowedDeviceId)) return;
                if (_openingIds.Contains(_allowedDeviceId)) return;
                targetId = _allowedDeviceId;
            }
            _ = Task.Run(async () => await ConnectAsync(targetId, quietIfOffline: true));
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
                DisposeConnectionLocked(update.Id);
                _devices.Remove(update.Id);
                UpdateActiveLocked();
            }
            NotifyChanged();
        }

        private void RegisterOrUpdateDevice(string id, string name)
        {
            if (string.IsNullOrEmpty(id)) return;
            bool shouldAutoOpen = false;
            bool isAllowed;
            string displayName = string.IsNullOrWhiteSpace(name) ? "Bluetooth Device" : name;

            lock (_lock)
            {
                isAllowed = string.Equals(id, _allowedDeviceId, StringComparison.Ordinal);

                if (!_devices.TryGetValue(id, out BluetoothSinkDevice dev))
                {
                    dev = new BluetoothSinkDevice
                    {
                        Id = id,
                        Name = displayName,
                        IsAllowed = isAllowed,
                        IsConnected = false,
                        StateText = isAllowed ? "Allowed (Waiting…)" : "Blocked"
                    };
                    _devices[id] = dev;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(name)) dev.Name = name;
                    dev.IsAllowed = isAllowed;
                    if (!isAllowed && !dev.IsConnected) dev.StateText = "Blocked";
                }

                // STRICT: Never start AudioPlaybackConnection for unallowed devices!
                if (!isAllowed)
                {
                    DisposeConnectionLocked(id);
                    UpdateActiveLocked();
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(name)) _allowedDeviceName = name;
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
            }

            if (shouldAutoOpen)
            {
                _ = Task.Run(async () => await ConnectAsync(id, quietIfOffline: true));
            }
            NotifyChanged();
        }

        private void OnConnectionStateChanged(AudioPlaybackConnection sender, object args)
        {
            string blockedName = null;
            lock (_lock)
            {
                bool opened = sender.State == AudioPlaybackConnectionState.Opened;
                bool isAllowed = string.Equals(sender.DeviceId, _allowedDeviceId, StringComparison.Ordinal);
                bool anotherActive = !string.IsNullOrEmpty(_activeDeviceId) &&
                                     !string.Equals(_activeDeviceId, sender.DeviceId, StringComparison.Ordinal);

                if (opened && (!isAllowed || anotherActive))
                {
                    // HARD ENFORCEMENT: Immediately disconnect unauthorized or second device!
                    blockedName = _devices.TryGetValue(sender.DeviceId, out BluetoothSinkDevice bDev)
                        ? bDev.Name
                        : sender.DeviceId;
                    if (bDev != null)
                    {
                        bDev.IsConnected = false;
                        bDev.StateText = "Blocked";
                    }
                    DisposeConnectionLocked(sender.DeviceId);
                    UpdateActiveLocked();
                }
                else if (_devices.TryGetValue(sender.DeviceId, out BluetoothSinkDevice dev))
                {
                    dev.IsAllowed = isAllowed;
                    dev.IsConnected = opened && isAllowed;
                    dev.StateText = dev.IsConnected
                        ? "Playing (Active)"
                        : (isAllowed ? "Allowed (Waiting…)" : "Blocked");
                    _log("Bluetooth Speaker [" + dev.Name + "]: " + dev.StateText);
                    UpdateActiveLocked();
                }
            }

            if (blockedName != null)
            {
                _log("BLOCKED unauthorized connection from '" + blockedName + "' (strict single-device lock).");
            }
            NotifyChanged();
        }

        private void DisposeConnectionLocked(string id)
        {
            _openingIds.Remove(id);
            if (_connections.TryGetValue(id, out AudioPlaybackConnection conn))
            {
                try { conn.StateChanged -= OnConnectionStateChanged; } catch { }
                try { conn.Dispose(); } catch { }
                _connections.Remove(id);
            }
        }

        private void UpdateActiveLocked()
        {
            BluetoothSinkDevice active = _devices.Values.FirstOrDefault(
                d => d.IsConnected && string.Equals(d.Id, _allowedDeviceId, StringComparison.Ordinal));
            _activeDeviceId = active != null ? active.Id : "";
            _activeDeviceName = active != null ? active.Name : "";
        }

        public async Task ConnectAsync(string id, bool quietIfOffline = false)
        {
            if (_disposed || string.IsNullOrEmpty(id)) return;

            AudioPlaybackConnection conn = null;
            string devName = id;
            lock (_lock)
            {
                // STRICT: refuse to connect any device that is not the sole allowed device
                if (!string.Equals(id, _allowedDeviceId, StringComparison.Ordinal))
                {
                    if (!quietIfOffline) _log("Blocked connect attempt — click 'Allow & Play' to authorize this device first.");
                    return;
                }

                if (_openingIds.Contains(id)) return;
                _openingIds.Add(id);

                if (_devices.TryGetValue(id, out BluetoothSinkDevice dev)) devName = dev.Name;

                // Ensure NO other device holds an open connection
                List<string> others = _connections.Keys
                    .Where(k => !string.Equals(k, id, StringComparison.Ordinal))
                    .ToList();
                foreach (string otherId in others)
                {
                    DisposeConnectionLocked(otherId);
                    if (_devices.TryGetValue(otherId, out BluetoothSinkDevice oDev))
                    {
                        oDev.IsConnected = false;
                        oDev.StateText = "Blocked";
                    }
                }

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
                    // Re-check policy after await in case user switched/blocked while connecting
                    if (!string.Equals(id, _allowedDeviceId, StringComparison.Ordinal))
                    {
                        DisposeConnectionLocked(id);
                        UpdateActiveLocked();
                        NotifyChanged();
                        return;
                    }

                    if (_devices.TryGetValue(id, out BluetoothSinkDevice dev))
                    {
                        if (res.Status == AudioPlaybackConnectionOpenResultStatus.Success)
                        {
                            dev.IsConnected = true;
                            dev.StateText = "Playing (Active)";
                            _log("PLAYING '" + dev.Name + "' (sole active device — all others blocked).");
                        }
                        else
                        {
                            dev.IsConnected = false;
                            dev.StateText = "Allowed (Waiting…)";
                            if (!quietIfOffline)
                            {
                                _log("Could not connect to '" + dev.Name + "': " + res.Status +
                                     (res.ExtendedError != null ? " (" + res.ExtendedError.Message + ")" : ""));
                            }
                        }
                    }
                    UpdateActiveLocked();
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

        public void DisconnectActive()
        {
            string activeId;
            lock (_lock) { activeId = _activeDeviceId; }
            if (!string.IsNullOrEmpty(activeId)) Disconnect(activeId);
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
                    dev.StateText = string.Equals(id, _allowedDeviceId, StringComparison.Ordinal)
                        ? "Allowed (Disconnected)"
                        : "Blocked";
                }
                DisposeConnectionLocked(id);
                UpdateActiveLocked();
            }
            _log("Disconnected '" + devName + "'.");
            NotifyChanged();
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
                List<string> ids = _connections.Keys.ToList();
                foreach (string id in ids) DisposeConnectionLocked(id);
                _openingIds.Clear();
                _activeDeviceId = "";
                _activeDeviceName = "";
            }
        }
    }
}
