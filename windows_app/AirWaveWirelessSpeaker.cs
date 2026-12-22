// AirWave Wireless Speaker — Portable Single-File Native Windows GUI App
// Compatible with C# 5.0 (built-in Windows csc.exe in .NET Framework 4.x — zero external dependencies).
// Streams lossless uncompressed PCM / FLAC audio from any Android app over Wi-Fi to Windows speakers.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AirWaveSpeaker
{
    public class AppConfig
    {
        public string PhoneAddr = "";
        public string Codec = "raw";
        public string AudioSource = "output";
        public int BufferMs = 200;
        public bool KeepPhoneAudio = false;
        public bool RecordAudio = false;
        public bool AutoReconnect = true;
    }

    public class MainForm : Form
    {
        // Dark audiophile palette
        private static readonly Color ColBg = Color.FromArgb(12, 16, 23);
        private static readonly Color ColCard = Color.FromArgb(20, 27, 38);
        private static readonly Color ColCardAlt = Color.FromArgb(26, 35, 50);
        private static readonly Color ColBorder = Color.FromArgb(36, 48, 68);
        private static readonly Color ColText = Color.FromArgb(241, 245, 249);
        private static readonly Color ColDim = Color.FromArgb(148, 163, 184);
        private static readonly Color ColFaint = Color.FromArgb(100, 116, 139);
        private static readonly Color ColEmerald = Color.FromArgb(16, 185, 129);
        private static readonly Color ColEmeraldDark = Color.FromArgb(6, 78, 59);
        private static readonly Color ColCyan = Color.FromArgb(56, 189, 248);
        private static readonly Color ColAmber = Color.FromArgb(245, 158, 11);
        private static readonly Color ColAmberBg = Color.FromArgb(59, 38, 8);
        private static readonly Color ColRose = Color.FromArgb(244, 63, 94);

        private readonly string _appDir;
        private readonly string _configPath;
        private readonly string _portableBinDir;
        private readonly string _recordingsDir;

        private AppConfig _cfg = new AppConfig();
        private string _adbBin = null;
        private string _scrcpyBin = null;

        private volatile bool _running = false;
        private volatile bool _userStopped = false;
        private volatile bool _downloading = false;
        private Process _streamProc = null;
        private readonly object _procLock = new object();

        // Controls
        private Label _statusBadge;
        private Panel _toolBanner;
        private Label _toolLabel;
        private Button _downloadBtn;

        private Label _heroTitle;
        private Label _heroSub;
        private Label _codecPill;
        private Button _powerBtn;

        private ComboBox _phoneCombo;
        private Label _discoveredLabel;

        private TextBox _pairAddrBox;
        private TextBox _pairCodeBox;

        private ComboBox _codecCombo;
        private ComboBox _sourceCombo;
        private TrackBar _bufferBar;
        private Label _bufferValLabel;
        private CheckBox _dupCheck;
        private CheckBox _recCheck;
        private CheckBox _reconnCheck;

        private TextBox _logBox;

        public MainForm()
        {
            _appDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(_appDir)) _appDir = Directory.GetCurrentDirectory();
            _configPath = Path.Combine(_appDir, "config.json");
            _portableBinDir = Path.Combine(_appDir, "scrcpy_bin");
            _recordingsDir = Path.Combine(_appDir, "recordings");

            LoadConfig();
            InitializeUi();
            RefreshTools();

            // Auto-scan Wi-Fi once window appears
            this.Shown += delegate
            {
                if (_adbBin != null) ScanDevices();
            };
            this.FormClosing += OnClosing;
        }

        private void InitializeUi()
        {
            this.Text = "AirWave Wireless Speaker — Portable Lossless Wi-Fi Receiver";
            this.Size = new Size(700, 770);
            this.MinimumSize = new Size(660, 700);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ColBg;
            this.ForeColor = ColText;
            this.Font = new Font("Segoe UI", 9.0f);

            int padX = 18;
            int contentW = 648;
            int y = 14;

            // Header
            Label title = new Label();
            title.Text = "AirWave Wireless Speaker";
            title.Font = new Font("Segoe UI", 16.0f, FontStyle.Bold);
            title.ForeColor = ColText;
            title.AutoSize = true;
            title.Location = new Point(padX, y);
            this.Controls.Add(title);

            Label sub = new Label();
            sub.Text = "Stream any Android app losslessly over Wi-Fi straight to this Windows laptop";
            sub.Font = new Font("Segoe UI", 9.0f);
            sub.ForeColor = ColDim;
            sub.AutoSize = true;
            sub.Location = new Point(padX + 2, y + 32);
            this.Controls.Add(sub);

            _statusBadge = new Label();
            _statusBadge.Text = "IDLE";
            _statusBadge.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _statusBadge.ForeColor = ColDim;
            _statusBadge.BackColor = ColCardAlt;
            _statusBadge.TextAlign = ContentAlignment.MiddleCenter;
            _statusBadge.Size = new Size(102, 28);
            _statusBadge.Location = new Point(padX + contentW - 102, y + 8);
            _statusBadge.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            this.Controls.Add(_statusBadge);
            y += 62;

            // Tool banner (shown only if scrcpy/adb missing)
            _toolBanner = CreateBorderedPanel(padX, y, contentW, 44, ColAmberBg);
            _toolBanner.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _toolLabel = new Label();
            _toolLabel.Text = "Portable scrcpy/adb not found yet — download once (~8 MB, no admin needed).";
            _toolLabel.ForeColor = Color.FromArgb(253, 230, 138);
            _toolLabel.AutoSize = true;
            _toolLabel.Location = new Point(12, 13);
            _toolBanner.Controls.Add(_toolLabel);

            _downloadBtn = MakeButton("Download Portable scrcpy", ColAmber, Color.FromArgb(28, 18, 2), 186, 28);
            _downloadBtn.Location = new Point(contentW - 196, 8);
            _downloadBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _downloadBtn.Click += delegate { DownloadPortableScrcpy(); };
            _toolBanner.Controls.Add(_downloadBtn);
            this.Controls.Add(_toolBanner);
            y += 54;

            // Hero Action Card
            Panel hero = CreateBorderedPanel(padX, y, contentW, 96, ColCard);
            hero.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _heroTitle = new Label();
            _heroTitle.Text = "Ready to Connect";
            _heroTitle.Font = new Font("Segoe UI", 13.0f, FontStyle.Bold);
            _heroTitle.ForeColor = ColText;
            _heroTitle.AutoSize = true;
            _heroTitle.Location = new Point(16, 14);
            hero.Controls.Add(_heroTitle);

            _heroSub = new Label();
            _heroSub.Text = "Turn on Wireless Debugging on your Android phone, then click Start Speaker";
            _heroSub.Font = new Font("Segoe UI", 8.5f);
            _heroSub.ForeColor = ColDim;
            _heroSub.AutoSize = true;
            _heroSub.Location = new Point(18, 41);
            hero.Controls.Add(_heroSub);

            _codecPill = new Label();
            _codecPill.Text = "LOSSLESS RAW 16-BIT PCM  ·  200 ms BUFFER";
            _codecPill.Font = new Font("Consolas", 8.0f, FontStyle.Bold);
            _codecPill.ForeColor = Color.FromArgb(110, 231, 183);
            _codecPill.BackColor = ColEmeraldDark;
            _codecPill.AutoSize = true;
            _codecPill.Padding = new Padding(6, 3, 6, 3);
            _codecPill.Location = new Point(18, 63);
            hero.Controls.Add(_codecPill);

            _powerBtn = MakeButton("▶  Start Speaker", ColEmerald, Color.FromArgb(3, 26, 18), 168, 48);
            _powerBtn.Font = new Font("Segoe UI", 11.0f, FontStyle.Bold);
            _powerBtn.Location = new Point(contentW - 184, 24);
            _powerBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _powerBtn.Click += delegate { ToggleSpeaker(); };
            hero.Controls.Add(_powerBtn);
            this.Controls.Add(hero);
            y += 108;

            // Card 1: Connect Phone
            Panel c1 = CreateCard(padX, y, contentW, 102, "1. Connect Android Phone over Wi-Fi");
            Button scanBtn = MakeButton("Auto-Detect Phone", ColCardAlt, ColText, 140, 24);
            scanBtn.Location = new Point(contentW - 154, 6);
            scanBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            scanBtn.Click += delegate { ScanDevices(); };
            c1.Controls.Add(scanBtn);

            Label lAddr = MakeDimLabel("Connect IP:Port", 14, 46);
            c1.Controls.Add(lAddr);

            _phoneCombo = new ComboBox();
            _phoneCombo.Location = new Point(116, 43);
            _phoneCombo.Size = new Size(contentW - 252, 26);
            _phoneCombo.BackColor = ColCardAlt;
            _phoneCombo.ForeColor = ColText;
            _phoneCombo.Font = new Font("Consolas", 10.0f);
            _phoneCombo.Text = _cfg.PhoneAddr;
            _phoneCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            c1.Controls.Add(_phoneCombo);

            Button connBtn = MakeButton("Connect ADB", Color.FromArgb(12, 45, 66), ColCyan, 114, 27);
            connBtn.Location = new Point(contentW - 128, 42);
            connBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            connBtn.Click += delegate { ConnectPhone(); };
            c1.Controls.Add(connBtn);

            _discoveredLabel = new Label();
            _discoveredLabel.Text = "Make sure your Android phone and Windows laptop are on the same Wi-Fi.";
            _discoveredLabel.Font = new Font("Segoe UI", 8.0f);
            _discoveredLabel.ForeColor = ColFaint;
            _discoveredLabel.AutoSize = true;
            _discoveredLabel.Location = new Point(14, 74);
            c1.Controls.Add(_discoveredLabel);
            this.Controls.Add(c1);
            y += 114;

            // Card 2: First-Time Pairing
            Panel c2 = CreateCard(padX, y, contentW, 98, "2. First-Time Pairing (Done Once)");
            c2.Controls.Add(MakeDimLabel("Pairing IP:Port", 14, 44));

            _pairAddrBox = new TextBox();
            _pairAddrBox.Location = new Point(110, 42);
            _pairAddrBox.Size = new Size(206, 24);
            _pairAddrBox.BackColor = ColCardAlt;
            _pairAddrBox.ForeColor = ColText;
            _pairAddrBox.Font = new Font("Consolas", 10.0f);
            _pairAddrBox.BorderStyle = BorderStyle.FixedSingle;
            c2.Controls.Add(_pairAddrBox);

            c2.Controls.Add(MakeDimLabel("6-Digit Code", 330, 44));
            _pairCodeBox = new TextBox();
            _pairCodeBox.Location = new Point(416, 42);
            _pairCodeBox.Size = new Size(92, 24);
            _pairCodeBox.BackColor = ColCardAlt;
            _pairCodeBox.ForeColor = ColText;
            _pairCodeBox.Font = new Font("Consolas", 10.0f, FontStyle.Bold);
            _pairCodeBox.BorderStyle = BorderStyle.FixedSingle;
            c2.Controls.Add(_pairCodeBox);

            Button pairBtn = MakeButton("Pair Phone", ColEmeraldDark, Color.FromArgb(110, 231, 183), 114, 27);
            pairBtn.Location = new Point(contentW - 128, 41);
            pairBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            pairBtn.Click += delegate { PairPhone(); };
            c2.Controls.Add(pairBtn);

            Label pairHint = new Label();
            pairHint.Text = "Phone: Settings → Developer options → Wireless debugging → Pair device with pairing code";
            pairHint.Font = new Font("Segoe UI", 8.0f);
            pairHint.ForeColor = ColFaint;
            pairHint.AutoSize = true;
            pairHint.Location = new Point(14, 72);
            c2.Controls.Add(pairHint);
            this.Controls.Add(c2);
            y += 110;

            // Card 3: Audio Settings
            Panel c3 = CreateCard(padX, y, contentW, 166, "3. Lossless Audio Settings");
            c3.Controls.Add(MakeDimLabel("Audio Codec", 14, 44));
            _codecCombo = new ComboBox();
            _codecCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _codecCombo.Location = new Point(116, 41);
            _codecCombo.Size = new Size(contentW - 130, 25);
            _codecCombo.BackColor = ColCardAlt;
            _codecCombo.ForeColor = ColText;
            _codecCombo.Items.Add("RAW PCM — Uncompressed Lossless (16-bit LE)");
            _codecCombo.Items.Add("FLAC — Compressed Lossless");
            _codecCombo.Items.Add("Opus — Low-Latency (Lossy Fallback)");
            _codecCombo.SelectedIndex = _cfg.Codec == "flac" ? 1 : (_cfg.Codec == "opus" ? 2 : 0);
            _codecCombo.SelectedIndexChanged += delegate { OnSettingsChanged(); };
            _codecCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            c3.Controls.Add(_codecCombo);

            c3.Controls.Add(MakeDimLabel("Audio Source", 14, 74));
            _sourceCombo = new ComboBox();
            _sourceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _sourceCombo.Location = new Point(116, 71);
            _sourceCombo.Size = new Size(contentW - 130, 25);
            _sourceCombo.BackColor = ColCardAlt;
            _sourceCombo.ForeColor = ColText;
            _sourceCombo.Items.Add("All Phone Audio (mutes phone)");
            _sourceCombo.Items.Add("Media Playback (Android 13+)");
            _sourceCombo.Items.Add("Microphone");
            _sourceCombo.SelectedIndex = _cfg.AudioSource == "playback" ? 1 : (_cfg.AudioSource == "mic" ? 2 : 0);
            _sourceCombo.SelectedIndexChanged += delegate { OnSettingsChanged(); };
            _sourceCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            c3.Controls.Add(_sourceCombo);

            c3.Controls.Add(MakeDimLabel("Wi-Fi Buffer", 14, 108));
            _bufferBar = new TrackBar();
            _bufferBar.Minimum = 50;
            _bufferBar.Maximum = 500;
            _bufferBar.TickFrequency = 50;
            _bufferBar.SmallChange = 10;
            _bufferBar.LargeChange = 50;
            _bufferBar.Value = Math.Max(50, Math.Min(500, _cfg.BufferMs));
            _bufferBar.Location = new Point(112, 101);
            _bufferBar.Size = new Size(contentW - 196, 32);
            _bufferBar.BackColor = ColCard;
            _bufferBar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _bufferBar.Scroll += delegate
            {
                _bufferValLabel.Text = _bufferBar.Value + " ms";
                UpdatePill();
            };
            _bufferBar.MouseUp += delegate { SaveConfig(); };
            c3.Controls.Add(_bufferBar);

            _bufferValLabel = new Label();
            _bufferValLabel.Text = _bufferBar.Value + " ms";
            _bufferValLabel.Font = new Font("Consolas", 9.0f, FontStyle.Bold);
            _bufferValLabel.ForeColor = ColText;
            _bufferValLabel.TextAlign = ContentAlignment.MiddleRight;
            _bufferValLabel.Size = new Size(64, 24);
            _bufferValLabel.Location = new Point(contentW - 78, 106);
            _bufferValLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            c3.Controls.Add(_bufferValLabel);

            _dupCheck = MakeCheck("Keep phone speaker on (Android 13+)", 14, 136, _cfg.KeepPhoneAudio);
            _recCheck = MakeCheck("Record to file", 272, 136, _cfg.RecordAudio);
            _reconnCheck = MakeCheck("Auto-reconnect on drop", 390, 136, _cfg.AutoReconnect);
            c3.Controls.Add(_dupCheck);
            c3.Controls.Add(_recCheck);
            c3.Controls.Add(_reconnCheck);
            this.Controls.Add(c3);
            y += 178;

            // Card 4: Activity Log
            Panel c4 = CreateCard(padX, y, contentW, 138, "Activity Log");
            c4.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Button clearBtn = MakeButton("Clear", ColCardAlt, ColDim, 64, 23);
            clearBtn.Location = new Point(contentW - 78, 6);
            clearBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            clearBtn.Click += delegate { _logBox.Clear(); };
            c4.Controls.Add(clearBtn);

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.BackColor = Color.FromArgb(9, 13, 19);
            _logBox.ForeColor = Color.FromArgb(203, 213, 225);
            _logBox.Font = new Font("Consolas", 8.2f);
            _logBox.BorderStyle = BorderStyle.FixedSingle;
            _logBox.Location = new Point(12, 38);
            _logBox.Size = new Size(contentW - 24, 90);
            _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            c4.Controls.Add(_logBox);
            this.Controls.Add(c4);

            UpdatePill();
        }

        private Panel CreateBorderedPanel(int x, int y, int w, int h, Color bg)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = bg;
            p.Paint += delegate(object sender, PaintEventArgs e)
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

        private Label MakeDimLabel(string text, int x, int y)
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
            b.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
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
            cb.CheckedChanged += delegate { OnSettingsChanged(); };
            return cb;
        }

        // ---- Config & UI Updates ----

        private string SelectedCodec()
        {
            if (_codecCombo.SelectedIndex == 1) return "flac";
            if (_codecCombo.SelectedIndex == 2) return "opus";
            return "raw";
        }

        private string SelectedSource()
        {
            if (_sourceCombo.SelectedIndex == 1) return "playback";
            if (_sourceCombo.SelectedIndex == 2) return "mic";
            return "output";
        }

        private void OnSettingsChanged()
        {
            UpdatePill();
            SaveConfig();
        }

        private void UpdatePill()
        {
            string c = SelectedCodec();
            int buf = _bufferBar.Value;
            if (c == "raw")
            {
                _codecPill.Text = "LOSSLESS RAW 16-BIT PCM  ·  " + buf + " ms BUFFER";
                _codecPill.BackColor = ColEmeraldDark;
                _codecPill.ForeColor = Color.FromArgb(110, 231, 183);
            }
            else if (c == "flac")
            {
                _codecPill.Text = "LOSSLESS FLAC  ·  " + buf + " ms BUFFER";
                _codecPill.BackColor = ColEmeraldDark;
                _codecPill.ForeColor = Color.FromArgb(110, 231, 183);
            }
            else
            {
                _codecPill.Text = "OPUS LOW-LATENCY  ·  " + buf + " ms BUFFER";
                _codecPill.BackColor = ColAmberBg;
                _codecPill.ForeColor = Color.FromArgb(252, 211, 77);
            }
        }

        private void LoadConfig()
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    string raw = File.ReadAllText(_configPath);
                    AppConfig loaded = js.Deserialize<AppConfig>(raw);
                    if (loaded != null) _cfg = loaded;
                }
            }
            catch { }
        }

        private void SaveConfig()
        {
            try
            {
                _cfg.PhoneAddr = _phoneCombo.Text.Trim();
                _cfg.Codec = SelectedCodec();
                _cfg.AudioSource = SelectedSource();
                _cfg.BufferMs = _bufferBar.Value;
                _cfg.KeepPhoneAudio = _dupCheck.Checked;
                _cfg.RecordAudio = _recCheck.Checked;
                _cfg.AutoReconnect = _reconnCheck.Checked;

                JavaScriptSerializer js = new JavaScriptSerializer();
                File.WriteAllText(_configPath, js.Serialize(_cfg));
            }
            catch { }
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
            UiInvoke(delegate
            {
                if (_logBox != null && !_logBox.IsDisposed)
                {
                    _logBox.AppendText(line);
                }
            });
        }

        private void SetStatus(string state, string subtitle)
        {
            UiInvoke(delegate
            {
                if (state == "STREAMING")
                {
                    _statusBadge.Text = "LIVE";
                    _statusBadge.BackColor = ColEmeraldDark;
                    _statusBadge.ForeColor = Color.FromArgb(110, 231, 183);
                    _heroTitle.Text = "Wireless Speaker Active";
                    _heroTitle.ForeColor = Color.FromArgb(110, 231, 183);
                    _powerBtn.Text = "■  Stop Speaker";
                    _powerBtn.BackColor = ColRose;
                    _powerBtn.ForeColor = Color.White;
                }
                else if (state == "CONNECTING")
                {
                    _statusBadge.Text = "CONNECTING";
                    _statusBadge.BackColor = Color.FromArgb(12, 45, 66);
                    _statusBadge.ForeColor = ColCyan;
                    _heroTitle.Text = "Connecting to Phone…";
                    _heroTitle.ForeColor = ColCyan;
                    _powerBtn.Text = "■  Cancel";
                    _powerBtn.BackColor = ColAmber;
                    _powerBtn.ForeColor = Color.FromArgb(28, 18, 2);
                }
                else if (state == "ERROR")
                {
                    _statusBadge.Text = "ERROR";
                    _statusBadge.BackColor = Color.FromArgb(69, 10, 24);
                    _statusBadge.ForeColor = Color.FromArgb(253, 164, 175);
                    _heroTitle.Text = "Connection Issue";
                    _heroTitle.ForeColor = Color.FromArgb(253, 164, 175);
                    _powerBtn.Text = "▶  Start Speaker";
                    _powerBtn.BackColor = ColEmerald;
                    _powerBtn.ForeColor = Color.FromArgb(3, 26, 18);
                }
                else
                {
                    _statusBadge.Text = "IDLE";
                    _statusBadge.BackColor = ColCardAlt;
                    _statusBadge.ForeColor = ColDim;
                    _heroTitle.Text = "Ready to Connect";
                    _heroTitle.ForeColor = ColText;
                    _powerBtn.Text = "▶  Start Speaker";
                    _powerBtn.BackColor = ColEmerald;
                    _powerBtn.ForeColor = Color.FromArgb(3, 26, 18);
                }
                if (!string.IsNullOrEmpty(subtitle)) _heroSub.Text = subtitle;
            });
        }

        // ---- Tool discovery & portable scrcpy auto-download ----

        private string FindExe(string exeName)
        {
            // 1. Check portable folder right next to our .exe
            if (Directory.Exists(_portableBinDir))
            {
                string[] hits = Directory.GetFiles(_portableBinDir, exeName, SearchOption.AllDirectories);
                if (hits.Length > 0) return hits[0];
            }

            // 2. Check PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                string trimmed = dir.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    string candidate = Path.Combine(trimmed, exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }

            // 3. Check WinGet install directory
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wingetPkgs = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                foreach (string d in Directory.GetDirectories(wingetPkgs, "Genymobile.scrcpy*"))
                {
                    string[] hits = Directory.GetFiles(d, exeName, SearchOption.AllDirectories);
                    if (hits.Length > 0) return hits[0];
                }
            }
            return null;
        }

        private void RefreshTools()
        {
            _adbBin = FindExe("adb.exe");
            _scrcpyBin = FindExe("scrcpy.exe");
            UiInvoke(delegate
            {
                if (_adbBin != null && _scrcpyBin != null)
                {
                    _toolBanner.Visible = false;
                    Log("Ready — scrcpy: " + _scrcpyBin);
                    Log("Ready — adb: " + _adbBin);
                }
                else
                {
                    _toolBanner.Visible = true;
                    Log("scrcpy/adb not found. Click 'Download Portable scrcpy' above to auto-setup.");
                }
            });
        }

        private void DownloadPortableScrcpy()
        {
            if (_downloading) return;
            _downloading = true;
            _downloadBtn.Enabled = false;
            _downloadBtn.Text = "Downloading…";

            Thread t = new Thread(delegate()
            {
                string zipPath = Path.Combine(Path.GetTempPath(), "airwave_scrcpy_win64.zip");
                try
                {
                    ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
                    Log("Querying latest official scrcpy release on GitHub…");

                    string apiJson;
                    using (WebClient wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "AirWaveWirelessSpeaker");
                        apiJson = wc.DownloadString("https://api.github.com/repos/Genymobile/scrcpy/releases/latest");
                    }

                    Match m = Regex.Match(apiJson, "\"browser_download_url\"\\s*:\\s*\"(https://[^\"]*scrcpy-win64-[^\"]*\\.zip)\"");
                    if (!m.Success)
                    {
                        throw new Exception("Could not find scrcpy-win64 zip URL in GitHub release metadata.");
                    }
                    string dlUrl = m.Groups[1].Value;
                    Log("Downloading: " + dlUrl);

                    if (File.Exists(zipPath)) File.Delete(zipPath);
                    using (WebClient wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "AirWaveWirelessSpeaker");
                        wc.DownloadFile(dlUrl, zipPath);
                    }

                    Log("Extracting portable scrcpy next to app…");
                    if (Directory.Exists(_portableBinDir)) Directory.Delete(_portableBinDir, true);
                    Directory.CreateDirectory(_portableBinDir);
                    ZipFile.ExtractToDirectory(zipPath, _portableBinDir);
                    File.Delete(zipPath);

                    Log("Portable scrcpy + adb ready!");
                    RefreshTools();
                    if (_adbBin != null) ScanDevices();
                }
                catch (Exception ex)
                {
                    Log("Download failed: " + ex.Message);
                    Log("Tip: Install manually with: winget install Genymobile.scrcpy");
                }
                finally
                {
                    _downloading = false;
                    UiInvoke(delegate
                    {
                        _downloadBtn.Enabled = true;
                        _downloadBtn.Text = "Download Portable scrcpy";
                    });
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---- ADB helpers ----

        private string RunTool(string exe, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return "Command timed out";
                    }
                    return (stdout + "\n" + stderr).Trim();
                }
            }
            catch (Exception ex)
            {
                return "Error: " + ex.Message;
            }
        }

        private List<string> ParseMdns(string output, string serviceKind)
        {
            List<string> addrs = new List<string>();
            string pattern = serviceKind == "pairing"
                ? @"_adb-tls-pairing\._tcp\.?\s+(\d+\.\d+\.\d+\.\d+:\d+)"
                : @"_adb-tls-connect\._tcp\.?\s+(\d+\.\d+\.\d+\.\d+:\d+)";
            foreach (Match m in Regex.Matches(output ?? "", pattern))
            {
                string addr = m.Groups[1].Value;
                if (!addrs.Contains(addr)) addrs.Add(addr);
            }
            return addrs;
        }

        private List<string> ParseOnlineDevices(string output)
        {
            List<string> devs = new List<string>();
            string[] lines = (output ?? "").Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("*") || line.StartsWith("List of")) continue;
                string[] parts = Regex.Split(line, @"\s+");
                if (parts.Length >= 2 && parts[1] == "device")
                {
                    devs.Add(parts[0]);
                }
            }
            return devs;
        }

        private bool IsEndpoint(string s)
        {
            return Regex.IsMatch((s ?? "").Trim(), @"^\d{1,3}(\.\d{1,3}){3}:\d{1,5}$");
        }

        private void ScanDevices()
        {
            if (_adbBin == null) return;
            Log("Scanning Wi-Fi for Android phones (adb mdns + devices)…");

            Thread t = new Thread(delegate()
            {
                string mdns = RunTool(_adbBin, "mdns services", 8000);
                string devOut = RunTool(_adbBin, "devices", 8000);

                List<string> connectList = ParseMdns(mdns, "connect");
                List<string> pairingList = ParseMdns(mdns, "pairing");
                List<string> onlineList = ParseOnlineDevices(devOut);

                UiInvoke(delegate
                {
                    string cur = _phoneCombo.Text.Trim();
                    _phoneCombo.Items.Clear();
                    foreach (string s in onlineList) if (!_phoneCombo.Items.Contains(s)) _phoneCombo.Items.Add(s);
                    foreach (string s in connectList) if (!_phoneCombo.Items.Contains(s)) _phoneCombo.Items.Add(s);
                    if (cur.Length > 0 && !_phoneCombo.Items.Contains(cur)) _phoneCombo.Items.Insert(0, cur);

                    if (cur.Length == 0)
                    {
                        if (onlineList.Count > 0) _phoneCombo.Text = onlineList[0];
                        else if (connectList.Count > 0) _phoneCombo.Text = connectList[0];
                    }
                    if (pairingList.Count > 0 && _pairAddrBox.Text.Trim().Length == 0)
                    {
                        _pairAddrBox.Text = pairingList[0];
                    }

                    List<string> parts = new List<string>();
                    if (onlineList.Count > 0) parts.Add("Connected: " + string.Join(", ", onlineList.ToArray()));
                    if (connectList.Count > 0) parts.Add("Found on Wi-Fi: " + string.Join(", ", connectList.ToArray()));
                    if (pairingList.Count > 0) parts.Add("Pairing ready: " + string.Join(", ", pairingList.ToArray()));

                    if (parts.Count > 0)
                    {
                        _discoveredLabel.Text = string.Join("   |   ", parts.ToArray());
                        _discoveredLabel.ForeColor = Color.FromArgb(110, 231, 183);
                    }
                    else
                    {
                        _discoveredLabel.Text = "No phone auto-detected yet — enable Wireless Debugging on your phone.";
                        _discoveredLabel.ForeColor = ColFaint;
                    }
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        private void PairPhone()
        {
            if (_adbBin == null)
            {
                MessageBox.Show("Click 'Download Portable scrcpy' first.", "Tools Missing");
                return;
            }
            string addr = _pairAddrBox.Text.Trim();
            string code = _pairCodeBox.Text.Trim();
            if (!IsEndpoint(addr))
            {
                MessageBox.Show("Enter the Pairing IP:Port shown on your phone (e.g. 192.168.29.50:37123).", "Invalid Pairing Address");
                return;
            }
            if (!Regex.IsMatch(code, @"^\d{6}$"))
            {
                MessageBox.Show("Enter the 6-digit pairing code shown on your phone.", "Invalid Pairing Code");
                return;
            }

            Log("Pairing with " + addr + "…");
            Thread t = new Thread(delegate()
            {
                string outTxt = RunTool(_adbBin, "pair " + addr + " " + code, 20000);
                Log(outTxt);
                if (outTxt.ToLower().Contains("successfully paired"))
                {
                    Thread.Sleep(500);
                    ScanDevices();
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void ConnectPhone()
        {
            if (_adbBin == null)
            {
                MessageBox.Show("Click 'Download Portable scrcpy' first.", "Tools Missing");
                return;
            }
            string addr = _phoneCombo.Text.Trim();
            if (addr.Length == 0)
            {
                MessageBox.Show("Enter your phone's Connect IP:Port or click Auto-Detect Phone.", "No Phone Address");
                return;
            }
            SaveConfig();
            Log("Connecting ADB to " + addr + "…");
            Thread t = new Thread(delegate()
            {
                string outTxt = RunTool(_adbBin, "connect " + addr, 12000);
                Log(outTxt);
                ScanDevices();
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---- Streaming ----

        private void ToggleSpeaker()
        {
            if (_running) StopSpeaker();
            else StartSpeaker();
        }

        private void StartSpeaker()
        {
            if (_adbBin == null || _scrcpyBin == null)
            {
                MessageBox.Show("Click 'Download Portable scrcpy' at the top first.", "Tools Missing");
                return;
            }
            SaveConfig();

            string target = _phoneCombo.Text.Trim();
            string codec = SelectedCodec();
            string source = SelectedSource();
            int bufferMs = _bufferBar.Value;
            bool keepPhone = _dupCheck.Checked;
            bool recordOn = _recCheck.Checked;
            bool autoReconn = _reconnCheck.Checked;

            _running = true;
            _userStopped = false;
            SetStatus("CONNECTING", "Preparing lossless Wi-Fi audio stream…");

            Thread t = new Thread(delegate()
            {
                while (_running && !_userStopped)
                {
                    string serial = target;
                    if (serial.Length == 0)
                    {
                        List<string> online = ParseOnlineDevices(RunTool(_adbBin, "devices", 6000));
                        if (online.Count > 0) serial = online[0];
                        else
                        {
                            List<string> cList = ParseMdns(RunTool(_adbBin, "mdns services", 6000), "connect");
                            if (cList.Count > 0) serial = cList[0];
                        }
                    }

                    if (serial.Length == 0)
                    {
                        Log("No phone found. Enable Wireless Debugging and pair once first.");
                        SetStatus("ERROR", "No phone found — pair or enter Connect IP:Port");
                        _running = false;
                        return;
                    }

                    if (IsEndpoint(serial))
                    {
                        Log("Ensuring ADB connection to " + serial + "…");
                        string connOut = RunTool(_adbBin, "connect " + serial, 10000);
                        if (connOut.Length > 0) Log(connOut);
                        string lower = connOut.ToLower();
                        if (lower.Contains("failed") || lower.Contains("refused"))
                        {
                            // Auto-refresh port via mDNS if phone picked a new Wireless Debugging port
                            List<string> cList = ParseMdns(RunTool(_adbBin, "mdns services", 6000), "connect");
                            if (cList.Count > 0 && cList[0] != serial)
                            {
                                string fresh = cList[0];
                                Log("Found updated phone port via mDNS: " + fresh);
                                target = fresh;
                                UiInvoke(delegate { _phoneCombo.Text = fresh; });
                                continue;
                            }
                            if (!autoReconn || _userStopped)
                            {
                                SetStatus("ERROR", "Could not connect — check phone Wireless Debugging");
                                _running = false;
                                return;
                            }
                            Log("Retrying in 3s…");
                            SleepCancelable(3000);
                            continue;
                        }
                    }

                    string args = "--no-video --require-audio --audio-codec=" + codec + " --audio-buffer=" + bufferMs + " -s " + serial;
                    if (keepPhone) args += " --audio-dup";
                    else args += " --audio-source=" + source;

                    if (recordOn)
                    {
                        if (!Directory.Exists(_recordingsDir)) Directory.CreateDirectory(_recordingsDir);
                        string ext = codec == "raw" ? ".wav" : (codec == "flac" ? ".flac" : ".opus");
                        string recPath = Path.Combine(_recordingsDir, "airwave_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ext);
                        args += " --record=\"" + recPath + "\"";
                        Log("Recording to: " + recPath);
                    }

                    Log("Starting scrcpy " + args);
                    SetStatus("STREAMING", "Connected to " + serial + " · playing through laptop speakers");

                    int exitCode = 0;
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo();
                        psi.FileName = _scrcpyBin;
                        psi.Arguments = args;
                        psi.UseShellExecute = false;
                        psi.RedirectStandardOutput = true;
                        psi.RedirectStandardError = true;
                        psi.CreateNoWindow = true;

                        Process proc = Process.Start(psi);
                        lock (_procLock) { _streamProc = proc; }
                        proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                        {
                            if (!string.IsNullOrEmpty(e.Data)) Log(e.Data);
                        };
                        proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                        {
                            if (!string.IsNullOrEmpty(e.Data)) Log(e.Data);
                        };
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        proc.WaitForExit();
                        exitCode = proc.ExitCode;
                    }
                    catch (Exception ex)
                    {
                        Log("scrcpy launch error: " + ex.Message);
                        exitCode = 1;
                    }
                    finally
                    {
                        lock (_procLock) { _streamProc = null; }
                    }

                    if (_userStopped || !_running) break;

                    Log("Stream ended (exit code " + exitCode + ").");
                    if (!autoReconn)
                    {
                        SetStatus(exitCode == 0 ? "IDLE" : "ERROR", "Stream ended");
                        _running = false;
                        return;
                    }

                    SetStatus("CONNECTING", "Connection dropped — reconnecting in 3s…");
                    SleepCancelable(3000);
                }

                _running = false;
                SetStatus("IDLE", "Speaker stopped — click Start Speaker to resume");
            });
            t.IsBackground = true;
            t.Start();
        }

        private void SleepCancelable(int totalMs)
        {
            int waited = 0;
            while (waited < totalMs && _running && !_userStopped)
            {
                Thread.Sleep(100);
                waited += 100;
            }
        }

        private void StopSpeaker()
        {
            _userStopped = true;
            _running = false;
            lock (_procLock)
            {
                if (_streamProc != null)
                {
                    try
                    {
                        if (!_streamProc.HasExited) _streamProc.Kill();
                    }
                    catch { }
                    _streamProc = null;
                }
            }
            SetStatus("IDLE", "Speaker stopped");
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            StopSpeaker();
            SaveConfig();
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
