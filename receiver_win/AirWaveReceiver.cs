// AirWave Bluetooth Speaker — Standalone Portable Windows EXE (.NET 8 + WinRT)
// Turns Windows 10 (2004+) / Windows 11 into a native Bluetooth A2DP Speaker.
// - No Android APK required.
// - Appears in your phone's Bluetooth menu once paired with Windows.
// - ALL phone apps play here with ZERO phone speaker audio and ZERO recording prompts.
// - Windows' Bluetooth driver negotiates the highest supported codec automatically
//   (aptX Classic / AAC / SBC; aptX Lossless is not natively supported by Windows' BT stack).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AirWaveReceiver
{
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
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, [In] ref Guid pguidEventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, [In] ref Guid pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, [In] ref Guid pguidEventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, [In] ref Guid pguidEventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, [In] ref Guid pguidEventContext);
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

    // =========================================================================
    // Main Dark-Theme Windows Bluetooth Speaker GUI + System Tray
    // =========================================================================
    public class MainForm : Form
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "AirWaveBluetoothSpeaker";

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

        private readonly string _pcName;
        private BluetoothSpeakerManager _btSpeaker;
        private BluetoothVolumeSyncServer _volSyncServer;
        private NotifyIcon _trayIcon;
        private bool _forceExit = false;

        private Label _statusPill;
        private Label _heroTitle;
        private Label _heroSub;
        private Label _codecPill;
        private Label _volSyncLabel;
        private ListView _btList;
        private Button _connectBtn;
        private Button _disconnectBtn;
        private CheckBox _autoConnectChk;
        private CheckBox _startWithWinChk;
        private TrackBar _volBar;
        private Label _volVal;
        private Button _muteBtn;
        private TextBox _logBox;

        private System.Windows.Forms.Timer _volTimer;
        private System.Windows.Forms.Timer _reconnectTimer;
        private int _lastVol = -1;
        private bool _lastMuted = false;
        private DateTime _suppressVolEchoUntil = DateTime.MinValue;

        public MainForm()
        {
            _pcName = Environment.MachineName;
            BuildUi();
            SetupTray();
            StartBluetoothSpeaker();
        }

        private void BuildUi()
        {
            this.Text = "AirWave — Windows Bluetooth Speaker";
            this.Size = new Size(700, 640);
            this.MinimumSize = new Size(640, 580);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ColBg;
            this.ForeColor = ColText;
            this.Font = new Font("Segoe UI", 9.0f);

            int pad = 18;
            int w = 648;
            int y = 14;

            Label title = new Label
            {
                Text = "AirWave Bluetooth Speaker",
                Font = new Font("Segoe UI", 16.5f, FontStyle.Bold),
                ForeColor = ColText,
                AutoSize = true,
                Location = new Point(pad, y)
            };
            this.Controls.Add(title);

            Label sub = new Label
            {
                Text = "Standalone Windows EXE  ·  No phone app needed  ·  Phone speaker silent",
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
            Panel hero = CreateBorderedPanel(pad, y, w, 118, ColCard);
            hero.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _heroTitle = new Label
            {
                Text = "Waiting for Paired Phone…",
                Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
                ForeColor = ColText,
                AutoSize = true,
                Location = new Point(16, 14)
            };
            hero.Controls.Add(_heroTitle);

            _heroSub = new Label
            {
                Text = "Pair your phone once in Windows Bluetooth Settings — then \"" + _pcName + "\" works as a Bluetooth speaker.",
                ForeColor = ColDim,
                AutoSize = true,
                Location = new Point(18, 43)
            };
            hero.Controls.Add(_heroSub);

            _codecPill = new Label
            {
                Text = "CODEC: OS-NEGOTIATED BEST (aptX Classic / AAC / SBC)",
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                ForeColor = Color.FromArgb(110, 231, 183),
                BackColor = ColEmeraldDark,
                AutoSize = true,
                Padding = new Padding(6, 3, 6, 3),
                Location = new Point(18, 70)
            };
            hero.Controls.Add(_codecPill);

            Label codecNote = new Label
            {
                Text = "Note: aptX Lossless is not natively supported by Windows' built-in Bluetooth stack.",
                ForeColor = ColFaint,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = true,
                Location = new Point(18, 96)
            };
            hero.Controls.Add(codecNote);

            Button btSettingsBtn = MakeButton("Bluetooth Settings", Color.FromArgb(12, 45, 66), ColCyan, 138, 32);
            btSettingsBtn.Location = new Point(w - 152, 16);
            btSettingsBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btSettingsBtn.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
                catch (Exception ex) { Log("Could not open Bluetooth Settings: " + ex.Message); }
            };
            hero.Controls.Add(btSettingsBtn);

            this.Controls.Add(hero);
            y += 128;

            // Paired Phones Card (Strict Single-Device Control)
            Panel btCard = CreateCard(pad, y, w, 166, "Device Control — Strictly ONE Device Allowed at a Time");
            Button blockAllBtn = MakeButton("Block All", Color.FromArgb(69, 10, 24), Color.FromArgb(253, 164, 175), 78, 23);
            blockAllBtn.Location = new Point(w - 176, 6);
            blockAllBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            blockAllBtn.Click += delegate { _btSpeaker?.BlockAll(); };
            btCard.Controls.Add(blockAllBtn);

            Button refreshBtn = MakeButton("Refresh", ColCardAlt, ColText, 78, 23);
            refreshBtn.Location = new Point(w - 92, 6);
            refreshBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            refreshBtn.Click += delegate { _ = _btSpeaker?.RefreshAsync(); };
            btCard.Controls.Add(refreshBtn);

            _btList = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BackColor = Color.FromArgb(11, 16, 24),
                ForeColor = ColText,
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(12, 42),
                Size = new Size(w - 158, 92),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _btList.Columns.Add("Device", 200);
            _btList.Columns.Add("Access", 85);
            _btList.Columns.Add("Status", 185);
            btCard.Controls.Add(_btList);

            _connectBtn = MakeButton("Allow & Play", ColEmerald, Color.FromArgb(3, 26, 18), 122, 36);
            _connectBtn.Location = new Point(w - 134, 44);
            _connectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _connectBtn.Click += async delegate
            {
                if (_btList.SelectedItems.Count == 0)
                {
                    Log("Select a device in the list first, then click 'Allow & Play'.");
                    return;
                }
                string id = _btList.SelectedItems[0].Tag as string;
                if (!string.IsNullOrEmpty(id)) await _btSpeaker.AllowAndConnectAsync(id);
            };
            btCard.Controls.Add(_connectBtn);

            _disconnectBtn = MakeButton("Block Device", Color.FromArgb(69, 10, 24), Color.FromArgb(253, 164, 175), 122, 36);
            _disconnectBtn.Location = new Point(w - 134, 90);
            _disconnectBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _disconnectBtn.Click += delegate
            {
                if (_btList.SelectedItems.Count > 0)
                {
                    string id = _btList.SelectedItems[0].Tag as string;
                    if (!string.IsNullOrEmpty(id)) _btSpeaker.BlockDevice(id);
                }
                else
                {
                    _btSpeaker?.DisconnectActive();
                }
            };
            btCard.Controls.Add(_disconnectBtn);

            _autoConnectChk = MakeCheck("Auto-reconnect allowed device", 14, 140, true);
            _autoConnectChk.CheckedChanged += delegate { if (_btSpeaker != null) _btSpeaker.AutoConnect = _autoConnectChk.Checked; };
            btCard.Controls.Add(_autoConnectChk);

            _startWithWinChk = MakeCheck("Start with Windows", 240, 140, IsStartupEnabled());
            _startWithWinChk.CheckedChanged += delegate { SetStartupEnabled(_startWithWinChk.Checked); };
            btCard.Controls.Add(_startWithWinChk);

            this.Controls.Add(btCard);
            y += 176;

            // Windows Master Volume Card
            Panel volCard = CreateCard(pad, y, w, 98, "Synced Volume (Phone Hardware Buttons ↔ AirWave Slider ↔ Windows)");
            volCard.Controls.Add(new Label { Text = "Volume", ForeColor = ColDim, AutoSize = true, Location = new Point(14, 46) });

            _volBar = new TrackBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 100,
                TickFrequency = 10,
                BackColor = ColCard,
                Location = new Point(78, 38),
                Size = new Size(w - 242, 30),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _volBar.Scroll += delegate
            {
                int v = _volBar.Value;
                _suppressVolEchoUntil = DateTime.UtcNow.AddMilliseconds(500);
                _lastVol = v;
                _volVal.Text = v + "%";
                WindowsMasterVolume.TrySet(v, _lastMuted);
                _volSyncServer?.SendVolume(v, _lastMuted);
            };
            volCard.Controls.Add(_volBar);

            _volVal = new Label
            {
                Text = "100%",
                Font = new Font("Consolas", 9.0f, FontStyle.Bold),
                ForeColor = ColText,
                TextAlign = ContentAlignment.MiddleRight,
                Size = new Size(50, 24),
                Location = new Point(w - 156, 44),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            volCard.Controls.Add(_volVal);

            _muteBtn = MakeButton("Mute", ColCardAlt, ColText, 86, 28);
            _muteBtn.Location = new Point(w - 100, 41);
            _muteBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _muteBtn.Click += delegate
            {
                _suppressVolEchoUntil = DateTime.UtcNow.AddMilliseconds(500);
                _lastMuted = !_lastMuted;
                UpdateMuteUi();
                WindowsMasterVolume.TrySet(_volBar.Value, _lastMuted);
                _volSyncServer?.SendVolume(_volBar.Value, _lastMuted);
            };
            volCard.Controls.Add(_muteBtn);

            bool absVolDisabled = IsWindowsAbsoluteVolumeDisabled();
            _volSyncLabel = new Label
            {
                Text = "Volume Sync (BT): Waiting for AirWaveVolumeSync.apk on phone…",
                ForeColor = ColFaint,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = true,
                Location = new Point(14, 74)
            };
            volCard.Controls.Add(_volSyncLabel);

            if (absVolDisabled)
            {
                Button fixAbsBtn = MakeButton("Enable Abs Vol", Color.FromArgb(69, 26, 3), ColAmber, 114, 22);
                fixAbsBtn.Location = new Point(w - 128, 71);
                fixAbsBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                fixAbsBtn.Click += delegate { EnableWindowsAbsoluteVolume(); };
                volCard.Controls.Add(fixAbsBtn);
            }

            this.Controls.Add(volCard);
            y += 108;

            // Activity Log Card
            Panel logCard = CreateCard(pad, y, w, 120, "Activity Log");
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
                Size = new Size(w - 24, 72),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            logCard.Controls.Add(_logBox);
            this.Controls.Add(logCard);

            _volTimer = new System.Windows.Forms.Timer { Interval = 300 };
            _volTimer.Tick += OnVolumeTick;
            _volTimer.Start();

            _reconnectTimer = new System.Windows.Forms.Timer { Interval = 8000 };
            _reconnectTimer.Tick += delegate { _btSpeaker?.TryAutoReconnectAllowed(); };
            _reconnectTimer.Start();

            this.FormClosing += OnClosing;
        }

        private void SetupTray()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Open AirWave Speaker", null, delegate { ShowFromTray(); });
            menu.Items.Add("Reconnect Allowed Device", null, delegate { _btSpeaker?.TryAutoReconnectAllowed(); });
            menu.Items.Add("Disconnect Active", null, delegate { _btSpeaker?.DisconnectActive(); });
            menu.Items.Add("Block All Devices", null, delegate { _btSpeaker?.BlockAll(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate
            {
                _forceExit = true;
                this.Close();
            });

            _trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "AirWave Bluetooth Speaker",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += delegate { ShowFromTray(); };
        }

        private void ShowFromTray()
        {
            this.Show();
            this.WindowState = FormWindowState.Normal;
            this.Activate();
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

        private void StartBluetoothSpeaker()
        {
            Log("AirWave Bluetooth Speaker started on " + _pcName + " (standalone EXE — no phone app needed).");
            Log("Codec: Windows Bluetooth stack auto-negotiates best available (aptX Classic / AAC / SBC).");
            Log("Note: aptX Lossless is not natively supported by Windows' built-in Bluetooth A2DP Sink stack.");
            if (IsWindowsAbsoluteVolumeDisabled())
            {
                Log("WARNING: DisableAbsoluteVolume=1 in Windows Registry — click 'Enable Abs Vol' and restart Windows.");
            }
            _btSpeaker = new BluetoothSpeakerManager(
                Log,
                () => UiInvoke(RefreshUi),
                onPolicyChanged: () => _volSyncServer?.DisconnectClients());
            _btSpeaker.Start();
            _volSyncServer = new BluetoothVolumeSyncServer(
                _pcName,
                ApplyRemoteVolume,
                () => UiInvoke(RefreshUi),
                Log,
                hasAllowedDevice: () => _btSpeaker != null && _btSpeaker.HasAllowedDevice);
            _volSyncServer.Start();
            OnVolumeTick(null, EventArgs.Empty);
        }

        private void ApplyRemoteVolume(int vol, bool muted)
        {
            int clamped = Math.Max(0, Math.Min(100, vol));
            _suppressVolEchoUntil = DateTime.UtcNow.AddMilliseconds(500);
            _lastVol = clamped;
            _lastMuted = muted;
            WindowsMasterVolume.TrySet(clamped, muted);
            UiInvoke(delegate
            {
                if (this.IsDisposed) return;
                _volBar.Value = Math.Max(_volBar.Minimum, Math.Min(_volBar.Maximum, clamped));
                _volVal.Text = clamped + "%";
                UpdateMuteUi();
            });
        }

        private bool IsWindowsAbsoluteVolumeDisabled()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Bluetooth\Audio\AVRCP\CT", false))
                {
                    if (key == null) return false;
                    object val = key.GetValue("DisableAbsoluteVolume");
                    if (val is int i) return i != 0;
                }
            }
            catch { }
            return false;
        }

        private void EnableWindowsAbsoluteVolume()
        {
            try
            {
                string cmd = "reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Bluetooth\\Audio\\AVRCP\\CT\" " +
                             "/v DisableAbsoluteVolume /t REG_DWORD /d 0 /f";
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c " + cmd,
                    Verb = "runas",
                    UseShellExecute = true
                });
                Log("Requested DisableAbsoluteVolume=0. Restart Windows (or Bluetooth Support Service) and reconnect phone.");
            }
            catch (Exception ex) { Log("Absolute Volume update canceled: " + ex.Message); }
        }

        private void UpdateMuteUi()
        {
            _muteBtn.Text = _lastMuted ? "Muted" : "Mute";
            _muteBtn.BackColor = _lastMuted ? Color.FromArgb(69, 10, 24) : ColCardAlt;
            _muteBtn.ForeColor = _lastMuted ? Color.FromArgb(253, 164, 175) : ColText;
        }

        private void OnVolumeTick(object sender, EventArgs e)
        {
            if (this.IsDisposed) return;
            if (DateTime.UtcNow < _suppressVolEchoUntil) return;
            if (!WindowsMasterVolume.TryGet(out int vol, out bool muted)) return;
            if (vol != _lastVol || muted != _lastMuted)
            {
                _lastVol = vol;
                _lastMuted = muted;
                _volBar.Value = Math.Max(_volBar.Minimum, Math.Min(_volBar.Maximum, vol));
                _volVal.Text = vol + "%";
                UpdateMuteUi();
                _volSyncServer?.SendVolume(vol, muted);
            }
        }

        private void RefreshUi()
        {
            if (this.IsDisposed || _btSpeaker == null) return;

            bool live = _btSpeaker.HasActiveConnection;
            bool hasAllowed = _btSpeaker.HasAllowedDevice;
            if (!_btSpeaker.IsSupported)
            {
                _statusPill.Text = "UNAVAILABLE";
                _statusPill.BackColor = Color.FromArgb(69, 26, 3);
                _statusPill.ForeColor = ColAmber;
                _heroTitle.Text = "Bluetooth Speaker Unavailable";
                _heroTitle.ForeColor = ColAmber;
                _heroSub.Text = "Requires Windows 10 (version 2004+) or Windows 11 with Bluetooth hardware.";
            }
            else if (live)
            {
                _statusPill.Text = "PLAYING (1/1)";
                _statusPill.BackColor = ColEmeraldDark;
                _statusPill.ForeColor = Color.FromArgb(110, 231, 183);
                _heroTitle.Text = "Playing: " + _btSpeaker.ActiveDeviceName;
                _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                _heroSub.Text = "Strict single-device mode active — all other devices are blocked.";
                if (_trayIcon != null) _trayIcon.Text = "AirWave — Playing: " + _btSpeaker.ActiveDeviceName;
            }
            else if (hasAllowed)
            {
                _statusPill.Text = "ALLOWED (WAIT)";
                _statusPill.BackColor = Color.FromArgb(12, 45, 66);
                _statusPill.ForeColor = ColCyan;
                _heroTitle.Text = "Waiting for " + _btSpeaker.AllowedDeviceName;
                _heroTitle.ForeColor = ColText;
                _heroSub.Text = "Only this device is allowed to play. All other paired devices are blocked.";
                if (_trayIcon != null) _trayIcon.Text = "AirWave — Waiting: " + _btSpeaker.AllowedDeviceName;
            }
            else
            {
                _statusPill.Text = "LOCKED (0/1)";
                _statusPill.BackColor = Color.FromArgb(69, 26, 3);
                _statusPill.ForeColor = ColAmber;
                _heroTitle.Text = "No Device Allowed";
                _heroTitle.ForeColor = ColAmber;
                _heroSub.Text = "Strict mode: select a phone below and click 'Allow & Play' to allow it.";
                if (_trayIcon != null) _trayIcon.Text = "AirWave — Locked (No Device Allowed)";
            }

            if (_volSyncLabel != null && _volSyncServer != null)
            {
                if (_volSyncServer.IsConnected)
                {
                    _volSyncLabel.Text = "Volume Sync (BT): SYNCED with " + _volSyncServer.ConnectedPhoneName;
                    _volSyncLabel.ForeColor = Color.FromArgb(110, 231, 183);
                }
                else
                {
                    _volSyncLabel.Text = "Volume Sync (BT): Waiting for AirWaveVolumeSync.apk on phone…";
                    _volSyncLabel.ForeColor = ColFaint;
                }
            }

            List<BluetoothSinkDevice> devs = _btSpeaker.SnapshotDevices();
            StringBuilder sig = new StringBuilder();
            foreach (BluetoothSinkDevice d in devs)
                sig.Append(d.Id).Append('|').Append(d.Name).Append('|').Append(d.IsAllowed).Append('|').Append(d.StateText).Append('\n');
            string newSig = sig.ToString();
            if (!string.Equals(_btList.Tag as string, newSig, StringComparison.Ordinal))
            {
                string selectedId = _btList.SelectedItems.Count > 0 ? (_btList.SelectedItems[0].Tag as string) : null;
                _btList.BeginUpdate();
                _btList.Items.Clear();
                foreach (BluetoothSinkDevice d in devs)
                {
                    ListViewItem item = new ListViewItem(d.Name) { Tag = d.Id };
                    item.SubItems.Add(d.IsAllowed ? "ALLOWED" : "BLOCKED");
                    item.SubItems.Add(d.StateText);
                    item.ForeColor = d.IsAllowed ? Color.FromArgb(110, 231, 183) : ColDim;
                    if (d.Id == selectedId) item.Selected = true;
                    _btList.Items.Add(item);
                }
                _btList.Tag = newSig;
                _btList.EndUpdate();
            }
        }

        private bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    return key != null && key.GetValue(RunValueName) != null;
                }
            }
            catch { return false; }
        }

        private void SetStartupEnabled(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    if (enable)
                        key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                    else
                        key.DeleteValue(RunValueName, false);
                }
            }
            catch (Exception ex) { Log("Startup option failed: " + ex.Message); }
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (!_forceExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
                try
                {
                    _trayIcon?.ShowBalloonTip(1500, "AirWave Bluetooth Speaker",
                        "Still running in the system tray. Right-click to Exit.", ToolTipIcon.Info);
                }
                catch { }
                return;
            }

            try { _volTimer?.Stop(); } catch { }
            try { _reconnectTimer?.Stop(); } catch { }
            try { _volSyncServer?.Dispose(); } catch { }
            try { _btSpeaker?.Dispose(); } catch { }
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }

        [STAThread]
        public static void Main()
        {
            bool createdNew;
            using (Mutex mutex = new Mutex(true, "AirWaveBluetoothSpeaker_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("AirWave Bluetooth Speaker is already running (check your system tray).",
                        "AirWave Bluetooth Speaker", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}
