using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace AudioProfileSwitcher;

public sealed class MainForm : Form
{
    private const string StartupRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegName = "AudioProfileSwitcher";

    private readonly ConfigStore _store = new();
    private readonly AppConfig _config;
    private readonly AudioService _audio = new();
    private readonly VoiceControlService _voice = new();
    private readonly HotKeyService _hotKeys;
    private readonly OsdBannerForm _osd = new();
    private readonly MuteBannerForm _muteBanner = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly ToolTip _tip = new();
    private readonly SingleFlightCoalescer _refreshCoalescer;
    private readonly System.Windows.Forms.Timer _eventCoalesceTimer = new() { Interval = 120 };
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 45_000 };
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 6000 };
    private readonly System.Windows.Forms.Timer _debounceTimer = new() { Interval = 2000 };
    private readonly System.Windows.Forms.Timer _recoveryTimer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _pushMicTimer = new() { Interval = 25 };
    private readonly PushMicStateMachine _pushMic = new();
    private readonly CaptureMouseMessageFilter _mouseCaptureFilter;
    private readonly bool _startMinimized;
    private readonly string? _updatedToVersion;

    private readonly Panel _titleBar;
    private readonly FlowLayoutPanel _cardsPanel;
    private readonly TableLayoutPanel _emptyPanel;
    private readonly Panel _settingsPanel;
    private readonly LiveNowPanel _liveNow;
    private readonly Label _statusLabel;
    private readonly Panel _statusDot;
    private readonly ModernButton _gearBtn;
    private readonly Dictionary<HotKeyTarget, ModernButton> _hkButtons = new();
    private Label _muteHotKeyLabel = null!;
    private Label _jumpLabel = null!;
    private DarkCombo _fallbackCombo = null!;
    private DarkCombo _micMuteModeCombo = null!;
    private DarkSlider _pushDelaySlider = null!;
    private Label _pushDelayValueLbl = null!;
    private ToggleSwitch _micLockToggle = null!;
    private DarkSlider _micLockSlider = null!;
    private Label _micLockValueLbl = null!;
    private DarkCombo _muteBannerPosCombo = null!;
    private ToggleSwitch _voiceToggle = null!;
    private DarkTextBox _voiceWakeBox = null!;
    private DarkCombo _voiceMicCombo = null!;
    private DarkSlider _voiceConfSlider = null!;
    private Label _voiceConfValueLbl = null!;
    private Label _voiceStatusLbl = null!;
    private Label _voiceHintLbl = null!;
    private ModernButton _checkUpdateBtn = null!;
    private Color _statusDotColor = Theme.Success;

    // Auto-activate debounce & flapping guard
    private readonly HashSet<Guid> _pendingNewDevices = new();
    private readonly Dictionary<Guid, Queue<DateTime>> _connectHistory = new();

    private bool _settingsOpen;
    private bool _updatingFallbackCombo;
    private bool _updatingMicGuardControls;
    private bool _updatingBannerPosCombo;
    private bool _updatingVoiceControls;
    private bool _voiceListening;
    private string _voiceStatusText = "Disabled";
    private bool _mouseFilterActive;
    private bool? _pendingPushMuteTarget;
    private bool _pendingPushMuteChime;
    private bool _pushMuteRunning;
    private ReleaseCheckResult? _availableUpdate;
    private Rectangle _updatePillRect = Rectangle.Empty;
    private bool _updatePillHover;
    private bool _checkingUpdates;
    private bool _resizingHeight;
    private int _resizeStartScreenY;
    private int _resizeStartHeight;
    private HotKeyTarget? _capturing;
    private AudioSnapshot? _snap;
    private bool _micMuted;
    private bool _allowClose;
    private int _dropIndex = -1;
    private int _dropLineY = -1;

    private sealed record FallbackChoice(FallbackMode Mode, Guid? CardId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record MicMuteModeChoice(MicMuteMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record BannerPosChoice(MuteBannerPosition Position, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Captures Mouse 3/4/5 (MButton/XButton1/XButton2) ONLY while rebinding a Push-to-Mute / Push-to-Talk key.</summary>
    private sealed class CaptureMouseMessageFilter(Action<Keys> onMouseKey) : IMessageFilter
    {
        private const int WM_MBUTTONDOWN = 0x0207;
        private const int WM_XBUTTONDOWN = 0x020B;

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg == WM_MBUTTONDOWN)
            {
                onMouseKey(Keys.MButton);
                return true;
            }
            if (m.Msg == WM_XBUTTONDOWN)
            {
                int button = (int)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (button == 1) { onMouseKey(Keys.XButton1); return true; }
                if (button == 2) { onMouseKey(Keys.XButton2); return true; }
            }
            return false;
        }
    }

    public MainForm(bool startMinimized = false, string? updatedToVersion = null)
    {
        _startMinimized = startMinimized;
        _updatedToVersion = updatedToVersion;
        _config = _store.Load();
        _hotKeys = new HotKeyService();
        _refreshCoalescer = new SingleFlightCoalescer(ExecuteRefreshPassAsync);
        _mouseCaptureFilter = new CaptureMouseMessageFilter(OnCaptureMouseButton);

        // ---- window ----
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "AudioSwitcher";
        Icon = TrayIcons.AppWindow;
        MinimumSize = new Size(408, 440);
        MaximumSize = new Size(408, 1400);
        Size = new Size(408, ProfileLogic.ClampWindowHeight(_config.WindowHeight, 440, 1400, 648));
        FormBorderStyle = FormBorderStyle.None;
        RestoreWindowLocation();
        BackColor = Theme.Paper;
        ForeColor = Theme.Ink;
        Padding = new Padding(1);
        DoubleBuffered = true;

        // ---- editorial paper title bar with 1px bottom rule, Georgia title & monospace tags ----
        var titleBar = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = Theme.Paper };
        _titleBar = titleBar;
        titleBar.Paint += (_, e) =>
        {
            var g = e.Graphics;
            Theme.ConfigureGraphics(g);
            float k = Math.Max(1f, titleBar.DeviceDpi / 96f);
            int P(int v) => (int)Math.Round(v * k);

            // Hairline rule separating title bar from ledger content
            g.DrawLine(Theme.PenRule, 0, titleBar.Height - 1, titleBar.Width, titleBar.Height - 1);

            var emblem = new RectangleF(P(14), (titleBar.Height - P(20)) / 2f, P(20), P(20));
            Gfx.DrawAppEmblem(g, emblem);

            int titleX = P(42);
            var titleRect = new Rectangle(titleX, 0, P(130), titleBar.Height - 1);
            TextRenderer.DrawText(g, "AudioSwitcher", Theme.Title, titleRect, Theme.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            var measured = TextRenderer.MeasureText(g, "AudioSwitcher", Theme.Title);
            int tagX = titleX + measured.Width + P(4);
            int tagH = P(18);
            int tagY = (titleBar.Height - 1 - tagH) / 2;
            Rectangle badgeRect;

            if (_availableUpdate is { UpdateAvailable: true } upd)
            {
                string updLabel = $"↑ {upd.LatestVersion.ToUpperInvariant()}";
                int badgeW = Math.Clamp(TextRenderer.MeasureText(g, updLabel, Theme.MonoSmallBold).Width + P(10), P(56), P(78));
                badgeRect = new Rectangle(tagX, tagY, badgeW, tagH);
                _updatePillRect = badgeRect;

                Gfx.FillAndStrokeRect(
                    g,
                    badgeRect,
                    1,
                    _updatePillHover ? Theme.BrushPressedPaper : Theme.BrushSheet,
                    Theme.PenFountainGreen);
                TextRenderer.DrawText(g, updLabel, Theme.MonoSmallBold, badgeRect, Theme.FountainGreen,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else
            {
                _updatePillRect = Rectangle.Empty;
                string verLabel = $"V{AppInfo.Version}";
                int verW = Math.Max(P(44), TextRenderer.MeasureText(g, verLabel, Theme.MonoSmall).Width + P(8));
                badgeRect = new Rectangle(tagX, tagY, verW, tagH);
                Gfx.FillAndStrokeRect(g, badgeRect, 1, Theme.BrushSheet, Theme.PenRule);
                TextRenderer.DrawText(g, verLabel, Theme.MonoSmall, badgeRect, Theme.Graphite,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            if (_voiceListening)
            {
                var voiceRect = new Rectangle(badgeRect.Right + P(5), tagY, P(52), tagH);
                int rightLimit = (_gearBtn?.Left ?? (titleBar.Width - P(108))) - P(6);
                if (voiceRect.Right < rightLimit)
                {
                    Gfx.FillAndStrokeRect(g, voiceRect, 1, Theme.BrushSheet, Theme.PenFountainGreen);
                    int sq = Math.Max(4, P(4));
                    g.FillRectangle(Theme.BrushFountainGreen, voiceRect.X + P(5), voiceRect.Y + (voiceRect.Height - sq) / 2, sq, sq);
                    var vTextR = new Rectangle(voiceRect.X + P(10), voiceRect.Y, voiceRect.Width - P(11), voiceRect.Height);
                    TextRenderer.DrawText(g, "VOICE", Theme.MonoSmallBold, vTextR, Theme.FountainGreen,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
            }
        };
        titleBar.MouseMove += (_, e) =>
        {
            bool hit = !_updatePillRect.IsEmpty && _updatePillRect.Contains(e.Location);
            if (hit != _updatePillHover)
            {
                _updatePillHover = hit;
                titleBar.Cursor = hit ? Cursors.Hand : Cursors.Default;
                titleBar.Invalidate();
            }
        };
        titleBar.MouseLeave += (_, _) =>
        {
            if (_updatePillHover)
            {
                _updatePillHover = false;
                titleBar.Cursor = Cursors.Default;
                titleBar.Invalidate();
            }
        };
        titleBar.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (!_updatePillRect.IsEmpty && _updatePillRect.Contains(e.Location))
            {
                ShowUpdateDialog();
                return;
            }
            Native.DragWindow(Handle);
            CaptureWindowBounds(persist: true);
        };

        _gearBtn = MakeIconButton(Theme.Glyph("\uE713", "⚙"), "Settings & hotkeys", (_, _) => ToggleSettings(), ModernButtonKind.Ghost);
        var minBtn = MakeIconButton(Theme.Glyph("\uE921", "—"), "Minimize", (_, _) => WindowState = FormWindowState.Minimized, ModernButtonKind.Ghost);
        var closeBtn = MakeIconButton(Theme.Glyph("\uE8BB", "×"), "Hide to tray (keeps running)", (_, _) => HideToTray(), ModernButtonKind.DangerGhost);
        titleBar.Controls.Add(_gearBtn);
        titleBar.Controls.Add(minBtn);
        titleBar.Controls.Add(closeBtn);

        // ---- printed ledger live "now" card (clickable mic mute row) ----
        _liveNow = new LiveNowPanel { Dock = DockStyle.Top, Height = 76 };
        _liveNow.MicMuteToggleRequested += () => _ = ToggleMicMuteAsync();
        _tip.SetToolTip(_liveNow, "Active audio devices · click the mic row to toggle mute");

        // ---- action bar ----
        var actionBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 44,
            BackColor = Theme.Paper,
            Padding = new Padding(14, 6, 14, 6)
        };
        var addBtn = new ModernButton(ModernButtonKind.Primary)
        {
            Text = "+  New Card",
            Size = new Size(108, 30),
            Location = new Point(14, 7),
            CornerRadius = 2
        };
        addBtn.Click += (_, _) => _ = OpenCardEditorAsync(NewCardFromCurrentDevices(), true);
        var hintLbl = new Label
        {
            Text = "CLICK TO SWITCH · RIGHT-CLICK MENU",
            Font = Theme.MonoSmall,
            ForeColor = Theme.Graphite,
            AutoSize = true,
            Location = new Point(132, 16)
        };
        actionBar.Controls.Add(addBtn);
        actionBar.Controls.Add(hintLbl);

        // ---- cards list (with drag-to-reorder) ----
        _cardsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = Theme.Paper,
            Padding = new Padding(14, 2, 14, 10),
            AllowDrop = true,
            Visible = false
        };
        _cardsPanel.ClientSizeChanged += (_, _) => ResizeCards();
        _cardsPanel.DragEnter += OnCardsDragEnter;
        _cardsPanel.DragOver += OnCardsDragOver;
        _cardsPanel.DragLeave += (_, _) =>
        {
            if (_dropLineY >= 0 || _dropIndex >= 0)
            {
                _dropLineY = -1;
                _dropIndex = -1;
                _cardsPanel.Invalidate();
            }
        };
        _cardsPanel.DragDrop += OnCardsDragDrop;
        _cardsPanel.Paint += (_, e) =>
        {
            if (_dropLineY < 0) return;
            Theme.ConfigureGraphics(e.Graphics);
            int x1 = _cardsPanel.Padding.Left;
            int x2 = _cardsPanel.ClientSize.Width - _cardsPanel.Padding.Right;
            using var pen = new Pen(Theme.Vermilion, 2f);
            e.Graphics.DrawLine(pen, x1, _dropLineY, x2, _dropLineY);
        };

        _emptyPanel = BuildEmptyPanel();
        _settingsPanel = BuildSettingsPanel();

        var content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Paper };
        content.Controls.Add(_cardsPanel);
        content.Controls.Add(_emptyPanel);
        content.Controls.Add(_settingsPanel);

        // ---- Editorial E-Ink colophon footer strip (1px top rule, status left, CRAFTED BY CHRYOW + 5×5px vermilion square right) ----
        var footerBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 30,
            BackColor = Theme.Paper
        };
        footerBar.Paint += (_, e) =>
        {
            e.Graphics.DrawLine(Theme.PenRule, 0, 0, footerBar.Width, 0);
        };

        _statusDot = new Panel
        {
            Dock = DockStyle.Left,
            Width = 20,
            BackColor = Theme.Paper
        };
        _statusDot.Paint += (_, e) =>
        {
            Theme.ConfigureGraphics(e.Graphics);
            int sq = 5;
            using var b = new SolidBrush(_statusDotColor);
            e.Graphics.FillRectangle(b, 12, (_statusDot.Height - sq) / 2, sq, sq);
        };

        var colophon = new Panel
        {
            Dock = DockStyle.Right,
            Width = 148,
            BackColor = Theme.Paper,
            Cursor = Cursors.SizeNS
        };
        colophon.Paint += (_, e) =>
        {
            var g = e.Graphics;
            Theme.ConfigureGraphics(g);
            int sq = 5;
            int sqX = colophon.Width - 12 - sq;
            int sqY = (colophon.Height - sq) / 2;
            g.FillRectangle(Theme.BrushVermilion, sqX, sqY, sq, sq);

            var textRect = new Rectangle(0, 0, sqX - 6, colophon.Height);
            TextRenderer.DrawText(g, "CRAFTED BY CHRYOW", Theme.MonoSmall, textRect, Theme.Graphite,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        };
        _tip.SetToolTip(colophon, "Drag up or down to resize window height");
        AttachVerticalResize(colophon);

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            Font = Theme.MonoSmall,
            ForeColor = Theme.Graphite,
            BackColor = Theme.Paper,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(2, 0, 4, 0),
            AutoEllipsis = true,
            Text = $"V{AppInfo.Version} · READY"
        };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            _statusLabel.Text = $"V{AppInfo.Version} · READY";
            _statusLabel.ForeColor = Theme.Graphite;
            _statusDotColor = Theme.FountainGreen;
            _statusDot.Invalidate();
        };

        var bottomResizeStrip = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 3,
            BackColor = Theme.Paper,
            Cursor = Cursors.SizeNS
        };
        AttachVerticalResize(bottomResizeStrip);

        footerBar.Controls.Add(_statusLabel);
        footerBar.Controls.Add(_statusDot);
        footerBar.Controls.Add(colophon);
        footerBar.Controls.Add(bottomResizeStrip);

        Controls.Add(content);
        Controls.Add(footerBar);
        Controls.Add(actionBar);
        Controls.Add(_liveNow);
        Controls.Add(titleBar);

        // ---- mute banner interactive wiring ----
        _muteBanner.Interactive = _config.MuteBannerInteractive;
        _muteBanner.BannerMoved += pt =>
        {
            _config.MuteBannerPosition = MuteBannerPosition.Custom;
            _config.MuteBannerX = pt.X;
            _config.MuteBannerY = pt.Y;
            Save();
            RefreshMuteBannerPosCombo();
            SetStatus("Saved custom mute banner position", false);
        };
        _muteBanner.UnmuteRequested += () => _ = ToggleMicMuteAsync();

        // ---- Editorial E-Ink tray menu ----
        _trayMenu.Renderer = new DarkMenuRenderer();
        _trayMenu.BackColor = Theme.Paper;
        _trayMenu.ForeColor = Theme.Ink;
        _trayMenu.Font = Theme.Body;
        _trayMenu.Opening += (_, _) => RebuildTrayMenu();

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.Normal,
            Text = "AudioSwitcher",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleWindowVisibility(); };

        // ---- timers, CoreAudio events & system events ----
        _eventCoalesceTimer.Tick += (_, _) =>
        {
            _eventCoalesceTimer.Stop();
            _ = RefreshStateAsync(allowAutoEvents: true);
        };
        _audio.StateChanged += OnCoreAudioStateChanged;
        _audio.MicVolumeLockRestored += OnMicVolumeLockRestored;
        _voice.CommandRecognized += OnVoiceCommandRecognized;
        _voice.StatusChanged += OnVoiceStatusChanged;

        _debounceTimer.Tick += (_, _) => { _debounceTimer.Stop(); ProcessDebouncedAutoActivate(); };
        _recoveryTimer.Tick += (_, _) =>
        {
            _recoveryTimer.Stop();
            AppLog.Info("Recovering hotkeys and audio state after power/session event.");
            RegisterAllHotKeys(force: true);
            _ = ForceRefreshAsync();
            SyncVoiceControl();
            SyncMicVolumeLock(applyImmediately: true);
        };
        _pushMicTimer.Tick += (_, _) => TickPushMic();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        // ---- go ----
        _pushMic.ReleaseDelayMs = Math.Clamp(_config.PushReleaseDelayMs, 0, 500);
        SyncMicVolumeLock(applyImmediately: true);
        RenderCards();
        InitializePushMicModeOnStartup();
        _ = RefreshStateAsync(allowAutoEvents: false, force: true);
        _pollTimer.Tick += (_, _) => _ = RefreshStateAsync(allowAutoEvents: true);
        _pollTimer.Start();
        SyncVoiceControl();

        if (_store.LoadWarning != null) SetStatus(_store.LoadWarning, true);
        if (!string.IsNullOrEmpty(_updatedToVersion)) _ = ShowUpdatedConfirmationAsync(_updatedToVersion);
        if (_config.AutoCheckUpdates) _ = CheckForUpdatesSilentlyAsync();
    }

    // =========================================================================================
    // Window plumbing, vertical resize, saved bounds & power/session recovery
    // =========================================================================================

    private void AttachVerticalResize(Control handle)
    {
        handle.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _resizingHeight = true;
            _resizeStartScreenY = Cursor.Position.Y;
            _resizeStartHeight = Height;
            handle.Capture = true;
        };
        handle.MouseMove += (_, _) =>
        {
            if (!_resizingHeight) return;
            int dy = Cursor.Position.Y - _resizeStartScreenY;
            int maxH = 1400;
            try
            {
                var scr = Screen.FromControl(this);
                maxH = Math.Max(MinimumSize.Height, scr.WorkingArea.Bottom - Top);
            }
            catch { }

            int nextH = Math.Clamp(_resizeStartHeight + dy, MinimumSize.Height, Math.Min(MaximumSize.Height, maxH));
            if (Height != nextH) Height = nextH;
        };
        handle.MouseUp += (_, e) =>
        {
            if (!_resizingHeight || e.Button != MouseButtons.Left) return;
            _resizingHeight = false;
            handle.Capture = false;
            CaptureWindowBounds(persist: true);
        };
    }

    private void RestoreWindowLocation()
    {
        if (!_config.WindowX.HasValue || !_config.WindowY.HasValue)
        {
            StartPosition = FormStartPosition.CenterScreen;
            return;
        }

        try
        {
            var areas = Screen.AllScreens.Select(s => s.WorkingArea).ToList();
            if (areas.Count == 0)
            {
                StartPosition = FormStartPosition.CenterScreen;
                return;
            }

            StartPosition = FormStartPosition.Manual;
            Location = ProfileLogic.ClampWindowLocation(
                new Point(_config.WindowX.Value, _config.WindowY.Value),
                Size,
                areas);
        }
        catch
        {
            StartPosition = FormStartPosition.CenterScreen;
        }
    }

    private void CaptureWindowBounds(bool persist)
    {
        if (WindowState != FormWindowState.Normal || !IsHandleCreated) return;
        bool changed = _config.WindowX != Location.X ||
                       _config.WindowY != Location.Y ||
                       _config.WindowHeight != Height;
        if (!changed) return;

        _config.WindowX = Location.X;
        _config.WindowY = Location.Y;
        _config.WindowHeight = Height;
        if (persist) Save();
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        CaptureWindowBounds(persist: true);
    }

    private void OnCoreAudioStateChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _eventCoalesceTimer.Stop();
                _eventCoalesceTimer.Start();
            }));
        }
        catch { /* closing */ }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        ScheduleRecovery();
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            ScheduleRecovery();
    }

    private void ScheduleRecovery()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _recoveryTimer.Stop();
                _recoveryTimer.Start();
            }));
        }
        catch { }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (_startMinimized && !IsHandleCreated)
        {
            CreateHandle();
            base.SetVisibleCore(false);
            return;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.CrispCorners(Handle);
        Native.SetBorderColor(Handle, Theme.StrongBorder);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.DrawRectangle(Theme.PenInk, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        CaptureWindowBounds(persist: true);

        _audio.StateChanged -= OnCoreAudioStateChanged;
        _audio.MicVolumeLockRestored -= OnMicVolumeLockRestored;
        _voice.CommandRecognized -= OnVoiceCommandRecognized;
        _voice.StatusChanged -= OnVoiceStatusChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        if (_mouseFilterActive)
        {
            Application.RemoveMessageFilter(_mouseCaptureFilter);
            _mouseFilterActive = false;
        }

        _eventCoalesceTimer.Stop();
        _pollTimer.Stop();
        _statusTimer.Stop();
        _debounceTimer.Stop();
        _recoveryTimer.Stop();
        _pushMicTimer.Stop();
        _eventCoalesceTimer.Dispose();
        _pollTimer.Dispose();
        _statusTimer.Dispose();
        _debounceTimer.Dispose();
        _recoveryTimer.Dispose();
        _pushMicTimer.Dispose();
        _voice.Dispose();
        _hotKeys.Dispose();
        _osd.Close();
        _muteBanner.Close();
        _tray.Visible = false;
        _tray.Dispose();
        _trayMenu.Dispose();
        _tip.Dispose();

        var restoreMute = _pushMic.GetShutdownRestoreMute();
        if (restoreMute.HasValue)
            _audio.TrySetMuteBestEffortOnShutdown(restoreMute.Value);

        _audio.Dispose();
        base.OnFormClosing(e);
    }

    private void ToggleWindowVisibility()
    {
        if (Visible && WindowState != FormWindowState.Minimized && ContainsFocus)
            HideToTray();
        else
            ShowFromTray();
    }

    private void HideToTray()
    {
        CaptureWindowBounds(persist: true);
        Hide();
        if (!_config.TrayHintShown)
        {
            _config.TrayHintShown = true;
            Save();
            _tray.ShowBalloonTip(3000, "AudioSwitcher",
                "Still running in the tray. Right-click the icon to switch cards or exit.", ToolTipIcon.Info);
        }
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        if (IsHandleCreated) Native.BringToFrontNative(Handle);
        Activate();
    }

    private void Save()
    {
        var error = _store.Save(_config);
        if (error != null) SetStatus("Couldn't save settings: " + error, true);
    }

    private void SetStatus(string text, bool warning)
    {
        _statusLabel.Text = text.ToUpperInvariant();
        _statusLabel.ForeColor = warning ? Theme.Vermilion : Theme.Ink;
        _statusDotColor = warning ? Theme.Vermilion : Theme.FountainGreen;
        _statusDot.Invalidate();
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    // =========================================================================================
    // UI builders
    // =========================================================================================

    private ModernButton MakeIconButton(string glyph, string tip, EventHandler onClick, ModernButtonKind kind)
    {
        var btn = new ModernButton(kind)
        {
            Text = glyph,
            Dock = DockStyle.Right,
            Width = 36,
            BackColor = Theme.Paper
        };
        btn.Click += onClick;
        _tip.SetToolTip(btn, tip);
        return btn;
    }

    private TableLayoutPanel BuildEmptyPanel()
    {
        var t = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Theme.Paper,
            Visible = false
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 26));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 74));

        var emblem = new Panel { Size = new Size(48, 48), BackColor = Theme.Paper, Anchor = AnchorStyles.None, Margin = new Padding(0, 0, 0, 12) };
        emblem.Paint += (_, e) =>
        {
            Theme.ConfigureGraphics(e.Graphics);
            Gfx.DrawAppEmblem(e.Graphics, new RectangleF(2, 2, 44, 44));
        };

        var heading = new Label
        {
            Text = "No profile cards yet",
            Font = Theme.Header,
            ForeColor = Theme.Ink,
            AutoSize = true,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 0, 0, 4)
        };

        var lbl = new Label
        {
            Text = "Pair an output, microphone & volume so one click or global hotkey switches everything.",
            Font = Theme.Body,
            ForeColor = Theme.Graphite,
            AutoSize = false,
            Size = new Size(310, 44),
            TextAlign = ContentAlignment.MiddleCenter,
            Anchor = AnchorStyles.None
        };
        var btn = new ModernButton(ModernButtonKind.AccentPrimary)
        {
            Text = "Create card from current devices",
            Size = new Size(256, 36),
            Anchor = AnchorStyles.None,
            CornerRadius = 2,
            Margin = new Padding(0, 10, 0, 0)
        };
        btn.Click += (_, _) => _ = OpenCardEditorAsync(NewCardFromCurrentDevices(), true);

        t.Controls.Add(emblem, 0, 1);
        t.Controls.Add(heading, 0, 2);
        t.Controls.Add(lbl, 0, 3);
        t.Controls.Add(btn, 0, 4);
        return t;
    }

    private Panel BuildSettingsPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.BgMain,
            Padding = new Padding(16, 4, 16, 12),
            AutoScroll = true,
            Visible = false
        };

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            BackColor = Theme.BgMain
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // ---- Section 1: Global Hotkeys ----
        var hkGrid = MakeSectionGrid();
        AddSectionTitle(hkGrid, "GLOBAL HOTKEYS  ·  CLICK TO REBIND");
        AddHotKeyRow(hkGrid, "Cycle Cards", HotKeyTarget.Card);
        AddHotKeyRow(hkGrid, "Cycle Output", HotKeyTarget.Output);
        AddHotKeyRow(hkGrid, "Cycle Input", HotKeyTarget.Input);
        _muteHotKeyLabel = AddHotKeyRow(hkGrid, TargetName(HotKeyTarget.Mute), HotKeyTarget.Mute);
        AddHotKeyRow(hkGrid, "Show / Hide Window", HotKeyTarget.ToggleWindow);

        _jumpLabel = MakeRowLabel("", 36);
        hkGrid.Controls.Add(_jumpLabel);
        hkGrid.Controls.Add(NewToggle(_config.JumpHotKeysEnabled, on =>
        {
            _config.JumpHotKeysEnabled = on;
            Save();
            RegisterAllHotKeys();
            RefreshCardSlots();
        }));
        stack.Controls.Add(WrapSectionCard(hkGrid));

        // ---- Section 2: Microphone Guard (Push-to-Mute / Push-to-Talk & Anti-AGC Volume Lock) ----
        var micGuardGrid = MakeSectionGrid();
        AddSectionTitle(micGuardGrid, "MICROPHONE GUARD  ·  PUSH MODE & VOLUME LOCK");

        micGuardGrid.Controls.Add(MakeRowLabel("Mic key mode", 34));
        _micMuteModeCombo = new DarkCombo { Size = new Size(146, 26), Anchor = AnchorStyles.Right };
        _micMuteModeCombo.Items.Add(new MicMuteModeChoice(MicMuteMode.Toggle, "Toggle (press)"));
        _micMuteModeCombo.Items.Add(new MicMuteModeChoice(MicMuteMode.PushToMute, "Push-to-Mute"));
        _micMuteModeCombo.Items.Add(new MicMuteModeChoice(MicMuteMode.PushToTalk, "Push-to-Talk"));
        _micMuteModeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingMicGuardControls || _micMuteModeCombo.SelectedItem is not MicMuteModeChoice choice) return;
            SetMicMuteMode(choice.Mode, saveAndAnnounce: true);
        };
        micGuardGrid.Controls.Add(_micMuteModeCombo);

        micGuardGrid.Controls.Add(MakeRowLabel("Push release delay", 30));
        var delayPanel = new Panel { Size = new Size(146, 26), Anchor = AnchorStyles.Right, BackColor = Theme.Sheet };
        _pushDelaySlider = new DarkSlider
        {
            Minimum = 0,
            Maximum = 500,
            Value = Math.Clamp(_config.PushReleaseDelayMs, 0, 500),
            Location = new Point(0, 1),
            Size = new Size(94, 24)
        };
        _pushDelayValueLbl = new Label
        {
            Text = $"{_pushDelaySlider.Value} ms",
            Font = Theme.MonoBold,
            ForeColor = Theme.Ink,
            BackColor = Theme.Sheet,
            Location = new Point(96, 3),
            Size = new Size(50, 20),
            TextAlign = ContentAlignment.MiddleRight
        };
        _pushDelaySlider.ValueChanged += (_, _) =>
        {
            _pushDelayValueLbl.Text = $"{_pushDelaySlider.Value} ms";
            if (_updatingMicGuardControls) return;
            _config.PushReleaseDelayMs = _pushDelaySlider.Value;
            _pushMic.ReleaseDelayMs = _config.PushReleaseDelayMs;
            Save();
        };
        delayPanel.Controls.Add(_pushDelaySlider);
        delayPanel.Controls.Add(_pushDelayValueLbl);
        micGuardGrid.Controls.Add(delayPanel);

        micGuardGrid.Controls.Add(MakeRowLabel("Lock mic volume (anti-AGC)", 32));
        _micLockToggle = NewToggle(_config.MicVolumeLockEnabled, on =>
        {
            if (_updatingMicGuardControls) return;
            _config.MicVolumeLockEnabled = on;
            Save();
            RefreshMicGuardControls();
            SyncMicVolumeLock(applyImmediately: true);
            UpdateNow();
            int targetPct = GetEffectiveMicLockTarget() ?? _config.MicVolumeLockPercent;
            SetStatus(on ? $"Mic volume locked at {targetPct}%" : "Mic volume lock disabled", false);
        });
        micGuardGrid.Controls.Add(_micLockToggle);

        micGuardGrid.Controls.Add(MakeRowLabel("Locked mic level", 30));
        var lockPanel = new Panel { Size = new Size(146, 26), Anchor = AnchorStyles.Right, BackColor = Theme.Sheet };
        _micLockSlider = new DarkSlider
        {
            Minimum = 0,
            Maximum = 100,
            Value = Math.Clamp(_config.MicVolumeLockPercent, 0, 100),
            Location = new Point(0, 1),
            Size = new Size(106, 24)
        };
        _micLockValueLbl = new Label
        {
            Text = $"{_micLockSlider.Value}%",
            Font = Theme.MonoBold,
            ForeColor = Theme.Ink,
            BackColor = Theme.Sheet,
            Location = new Point(108, 3),
            Size = new Size(38, 20),
            TextAlign = ContentAlignment.MiddleRight
        };
        _micLockSlider.ValueChanged += (_, _) =>
        {
            _micLockValueLbl.Text = $"{_micLockSlider.Value}%";
            if (_updatingMicGuardControls) return;
            _config.MicVolumeLockPercent = _micLockSlider.Value;
            Save();
            SyncMicVolumeLock(applyImmediately: true);
            UpdateNow();
        };
        lockPanel.Controls.Add(_micLockSlider);
        lockPanel.Controls.Add(_micLockValueLbl);
        micGuardGrid.Controls.Add(lockPanel);

        var micGuardHintLbl = new Label
        {
            Text = "Push mode accepts single keys (e.g. V, CapsLock) or Mouse 3/4/5.\nVolume lock blocks Discord, Zoom & games from hijacking mic gain; active card mic presets take priority.",
            Font = Theme.MonoSmall,
            ForeColor = Theme.Graphite,
            BackColor = Theme.Sheet,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 46,
            Margin = new Padding(0, 4, 0, 2)
        };
        micGuardGrid.Controls.Add(micGuardHintLbl);
        micGuardGrid.SetColumnSpan(micGuardHintLbl, 2);
        stack.Controls.Add(WrapSectionCard(micGuardGrid));

        // ---- Section 2: Behavior & Audio Cues ----
        var behGrid = MakeSectionGrid();
        AddSectionTitle(behGrid, "BEHAVIOR & AUDIO CUES");
        behGrid.Controls.Add(MakeRowLabel("Fallback on disconnect", 34));
        _fallbackCombo = new DarkCombo { Size = new Size(146, 26), Anchor = AnchorStyles.Right };
        _fallbackCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingFallbackCombo || _fallbackCombo.SelectedItem is not FallbackChoice choice) return;
            _config.FallbackMode = choice.Mode;
            _config.FallbackCardId = choice.Mode == FallbackMode.SpecificCard ? choice.CardId : null;
            Save();
            RefreshCardStates();
        };
        behGrid.Controls.Add(_fallbackCombo);

        behGrid.Controls.Add(MakeRowLabel("Play chime on profile / device switch", 32));
        behGrid.Controls.Add(NewToggle(_config.ChimeEnabled, on => { _config.ChimeEnabled = on; Save(); }));

        behGrid.Controls.Add(MakeRowLabel("Play chime on mic mute / unmute", 32));
        behGrid.Controls.Add(NewToggle(_config.MuteChimeEnabled, on => { _config.MuteChimeEnabled = on; Save(); }));
        stack.Controls.Add(WrapSectionCard(behGrid));

        // ---- Section 3: Mic Mute Overlay ----
        var muteGrid = MakeSectionGrid();
        AddSectionTitle(muteGrid, "MIC MUTE OVERLAY");
        muteGrid.Controls.Add(MakeRowLabel("Show persistent MIC MUTED banner", 32));
        muteGrid.Controls.Add(NewToggle(_config.MuteBannerEnabled, on =>
        {
            _config.MuteBannerEnabled = on;
            Save();
            ApplyMuteUi(_micMuted);
        }));

        muteGrid.Controls.Add(MakeRowLabel("Interactive banner (drag / click to unmute)", 32));
        muteGrid.Controls.Add(NewToggle(_config.MuteBannerInteractive, on =>
        {
            _config.MuteBannerInteractive = on;
            _muteBanner.Interactive = on;
            Save();
            ApplyMuteUi(_micMuted);
        }));

        muteGrid.Controls.Add(MakeRowLabel("Mute banner position", 34));
        _muteBannerPosCombo = new DarkCombo { Size = new Size(146, 26), Anchor = AnchorStyles.Right };
        _muteBannerPosCombo.Items.Add(new BannerPosChoice(MuteBannerPosition.TopCenter, "Top center"));
        _muteBannerPosCombo.Items.Add(new BannerPosChoice(MuteBannerPosition.TopRight, "Top right"));
        _muteBannerPosCombo.Items.Add(new BannerPosChoice(MuteBannerPosition.BottomRight, "Bottom right"));
        _muteBannerPosCombo.Items.Add(new BannerPosChoice(MuteBannerPosition.ActiveScreenTop, "Active monitor top"));
        _muteBannerPosCombo.Items.Add(new BannerPosChoice(MuteBannerPosition.Custom, "Custom (dragged)"));
        _muteBannerPosCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingBannerPosCombo || _muteBannerPosCombo.SelectedItem is not BannerPosChoice pos) return;
            _config.MuteBannerPosition = pos.Position;
            Save();
            ApplyMuteUi(_micMuted);
        };
        muteGrid.Controls.Add(_muteBannerPosCombo);
        stack.Controls.Add(WrapSectionCard(muteGrid));

        // ---- Section 4: Offline Voice Control ----
        var voiceGrid = MakeSectionGrid();
        AddSectionTitle(voiceGrid, "VOICE CONTROL  ·  OFFLINE");
        voiceGrid.Controls.Add(MakeRowLabel("Enable voice commands", 32));
        _voiceToggle = NewToggle(_config.VoiceControlEnabled, on =>
        {
            if (_updatingVoiceControls) return;
            _config.VoiceControlEnabled = on;
            Save();
            SyncVoiceControl();
        });
        voiceGrid.Controls.Add(_voiceToggle);

        voiceGrid.Controls.Add(MakeRowLabel("Wake phrase", 34));
        _voiceWakeBox = new DarkTextBox
        {
            Text = _config.VoiceWakePhrase,
            Size = new Size(146, 28),
            Anchor = AnchorStyles.Right,
            Padding = new Padding(8, 5, 8, 5)
        };
        _voiceWakeBox.Leave += (_, _) => CommitVoiceWakePhrase();
        voiceGrid.Controls.Add(_voiceWakeBox);

        voiceGrid.Controls.Add(MakeRowLabel("Listening microphone", 34));
        _voiceMicCombo = new DarkCombo { Size = new Size(146, 26), Anchor = AnchorStyles.Right };
        _tip.SetToolTip(_voiceMicCombo, "Pin a USB/desk mic so Bluetooth headsets never drop to Hands-Free mono mode");
        _voiceMicCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingVoiceControls || _voiceMicCombo.SelectedItem is not DeviceItem item) return;
            _config.VoiceInputDeviceId = item.Id;
            _config.VoiceInputDeviceName = item.Id.HasValue ? item.Name : "Default";
            Save();
            SyncVoiceControl();
        };
        voiceGrid.Controls.Add(_voiceMicCombo);

        voiceGrid.Controls.Add(MakeRowLabel("Confidence threshold", 30));
        var confPanel = new Panel { Size = new Size(146, 26), Anchor = AnchorStyles.Right, BackColor = Theme.BgSurface };
        _voiceConfSlider = new DarkSlider
        {
            Minimum = 50,
            Maximum = 95,
            Value = Math.Clamp(_config.VoiceConfidencePercent, 50, 95),
            Location = new Point(0, 1),
            Size = new Size(106, 24)
        };
        _voiceConfValueLbl = new Label
        {
            Text = $"{_voiceConfSlider.Value}%",
            Font = Theme.MonoBold,
            ForeColor = Theme.Ink,
            BackColor = Theme.Sheet,
            Location = new Point(108, 3),
            Size = new Size(38, 20),
            TextAlign = ContentAlignment.MiddleRight
        };
        _voiceConfSlider.ValueChanged += (_, _) =>
        {
            _voiceConfValueLbl.Text = $"{_voiceConfSlider.Value}%";
            if (_updatingVoiceControls) return;
            _config.VoiceConfidencePercent = _voiceConfSlider.Value;
            Save();
            SyncVoiceControl();
        };
        confPanel.Controls.Add(_voiceConfSlider);
        confPanel.Controls.Add(_voiceConfValueLbl);
        voiceGrid.Controls.Add(confPanel);

        _voiceStatusLbl = new Label
        {
            Text = "STATUS: DISABLED",
            Font = Theme.MonoSmallBold,
            ForeColor = Theme.Graphite,
            BackColor = Theme.Sheet,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 20,
            Margin = new Padding(0, 6, 0, 2)
        };
        voiceGrid.Controls.Add(_voiceStatusLbl);
        voiceGrid.SetColumnSpan(_voiceStatusLbl, 2);

        _voiceHintLbl = new Label
        {
            Font = Theme.MonoSmall,
            ForeColor = Theme.Graphite,
            BackColor = Theme.Sheet,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 46,
            Margin = new Padding(0, 0, 0, 2)
        };
        voiceGrid.Controls.Add(_voiceHintLbl);
        voiceGrid.SetColumnSpan(_voiceHintLbl, 2);
        stack.Controls.Add(WrapSectionCard(voiceGrid));

        // ---- Section 5: Profiles, System & Updates ----
        var sysGrid = MakeSectionGrid();
        AddSectionTitle(sysGrid, "PROFILES, SYSTEM & UPDATES");
        sysGrid.Controls.Add(MakeRowLabel("Start with Windows (minimized to tray)", 32));
        sysGrid.Controls.Add(NewToggle(IsStartupEnabled(), SetStartupSafe));

        sysGrid.Controls.Add(MakeRowLabel("Check for updates automatically on startup", 32));
        sysGrid.Controls.Add(NewToggle(_config.AutoCheckUpdates, on =>
        {
            _config.AutoCheckUpdates = on;
            Save();
            if (on && _availableUpdate == null) _ = CheckForUpdatesSilentlyAsync(delayMs: 250);
        }));

        var filterBtn = MakeActionButton("Choose devices for cycling…", (_, _) => _ = OpenDeviceFilterDialogAsync());
        filterBtn.Margin = new Padding(0, 6, 0, 0);
        sysGrid.Controls.Add(filterBtn);
        sysGrid.SetColumnSpan(filterBtn, 2);

        var profileIoRow = MakeTwoButtonRow(
            ("Export Profiles…", (_, _) => ExportProfiles()),
            ("Import Profiles…", (_, _) => ImportProfiles()));
        sysGrid.Controls.Add(profileIoRow);
        sysGrid.SetColumnSpan(profileIoRow, 2);

        var dataRow = MakeTwoButtonRow(
            ("Open Data Folder", (_, _) => OpenPathInShell(AppLog.DataDir, isDirectory: true)),
            ("Open Log File", (_, _) => OpenPathInShell(AppLog.FilePath, isDirectory: false)));
        sysGrid.Controls.Add(dataRow);
        sysGrid.SetColumnSpan(dataRow, 2);

        _checkUpdateBtn = MakeActionButton($"Check for Updates  (v{AppInfo.Version})", (_, _) =>
        {
            if (_availableUpdate is { UpdateAvailable: true })
                ShowUpdateDialog();
            else
                _ = CheckForUpdatesAsync();
        });
        _checkUpdateBtn.Margin = new Padding(0, 6, 0, 0);
        sysGrid.Controls.Add(_checkUpdateBtn);
        sysGrid.SetColumnSpan(_checkUpdateBtn, 2);

        var pathLbl = new Label
        {
            Text = $"Build: v{AppInfo.Version} ({AppInfo.BuildFlavorLabel})\nSettings: {_store.FilePath}\nLog: {AppLog.FilePath}",
            Font = Theme.MonoSmall,
            ForeColor = Theme.Graphite,
            BackColor = Theme.Sheet,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 60,
            Margin = new Padding(0, 8, 0, 0)
        };
        sysGrid.Controls.Add(pathLbl);
        sysGrid.SetColumnSpan(pathLbl, 2);
        stack.Controls.Add(WrapSectionCard(sysGrid));

        panel.Controls.Add(stack);
        UpdateHotKeyButtons();
        RefreshMicGuardControls();
        RefreshFallbackCombo();
        RefreshMuteBannerPosCombo();
        RefreshVoiceMicCombo();
        RefreshVoiceHints();
        return panel;
    }

    private static TableLayoutPanel MakeSectionGrid()
    {
        var t = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = Theme.Sheet
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 152));
        return t;
    }

    private static SectionCard WrapSectionCard(Control content)
    {
        var card = new SectionCard
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        card.Controls.Add(content);
        return card;
    }

    private static TableLayoutPanel MakeTwoButtonRow(
        (string Text, EventHandler OnClick) left,
        (string Text, EventHandler OnClick) right)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Height = 36,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 6, 0, 0),
            BackColor = Theme.Sheet
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        var leftBtn = MakeActionButton(left.Text, left.OnClick);
        leftBtn.Margin = new Padding(0, 0, 4, 0);
        var rightBtn = MakeActionButton(right.Text, right.OnClick);
        rightBtn.Margin = new Padding(4, 0, 0, 0);
        row.Controls.Add(leftBtn, 0, 0);
        row.Controls.Add(rightBtn, 1, 0);
        return row;
    }

    private static ModernButton MakeActionButton(string text, EventHandler onClick)
    {
        var b = new ModernButton(ModernButtonKind.Secondary)
        {
            Text = text,
            Dock = DockStyle.Fill,
            Height = 30,
            CornerRadius = 2
        };
        b.Click += onClick;
        return b;
    }

    private void ExportProfiles()
    {
        using var sfd = new SaveFileDialog
        {
            Title = "Export Audio Profiles",
            Filter = "JSON Profile Bundle (*.json)|*.json|All Files (*.*)|*.*",
            FileName = "AudioProfileSwitcher-profiles.json",
            DefaultExt = "json"
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            File.WriteAllText(sfd.FileName, ProfileLogic.ExportProfilesJson(_config));
            SetStatus($"Exported {_config.Cards.Count} card(s) to {Path.GetFileName(sfd.FileName)}", false);
        }
        catch (Exception ex)
        {
            AppLog.Error("Failed to export profiles", ex);
            SetStatus("Export failed: " + ex.Message, true);
        }
    }

    private void ImportProfiles()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Import Audio Profiles",
            Filter = "JSON Profile Bundle (*.json)|*.json|All Files (*.*)|*.*"
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var info = new FileInfo(ofd.FileName);
            if (info.Length > ProfileLogic.MaxProfileJsonBytes)
            {
                SetStatus($"Import failed: file exceeds {ProfileLogic.MaxProfileJsonBytes / 1024} KB limit", true);
                return;
            }

            var json = File.ReadAllText(ofd.FileName);
            var (addedCards, addedFilters) = ProfileLogic.ImportProfilesJson(json, _config, _snap);
            Save();
            RenderCards();
            SetStatus($"Imported {addedCards} new card(s) and {addedFilters} filter item(s)", false);
        }
        catch (Exception ex)
        {
            AppLog.Error("Failed to import profiles", ex);
            SetStatus("Import failed: " + ex.Message, true);
        }
    }

    private async Task ShowUpdatedConfirmationAsync(string version)
    {
        try
        {
            await Task.Delay(350);
            if (IsDisposed) return;
            ShowFeedback("UPDATED", $"Now running {version}", Theme.Success, playSwitchChime: false);
            AppLog.Info($"Post-update startup confirmed on {version}.");
        }
        catch { }
    }

    private async Task CheckForUpdatesSilentlyAsync(int delayMs = 4000)
    {
        try
        {
            await Task.Delay(delayMs);
            if (IsDisposed || _checkingUpdates || _availableUpdate is { UpdateAvailable: true }) return;

            _checkingUpdates = true;
            var res = await UpdateService.CheckForUpdatesAsync();
            if (IsDisposed) return;

            if (res.UpdateAvailable)
            {
                ApplyAvailableUpdateState(res);
                AppLog.Info($"Background update check found {res.LatestVersion} (verified asset: {res.HasVerifiedDownload}).");
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Silent startup update check skipped: " + ex.Message);
        }
        finally
        {
            _checkingUpdates = false;
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        _checkUpdateBtn.Enabled = false;
        _checkUpdateBtn.Text = "Checking GitHub Releases…";
        try
        {
            var res = await UpdateService.CheckForUpdatesAsync();
            if (IsDisposed) return;

            if (!res.UpdateAvailable)
            {
                _availableUpdate = null;
                _titleBar.Invalidate();
                SetStatus($"You're on the latest version (v{AppInfo.Version})", false);
                return;
            }

            ApplyAvailableUpdateState(res);
            SetStatus($"Update available: {res.LatestVersion}", false);
            ShowUpdateDialog();
        }
        catch (Exception ex)
        {
            AppLog.Error("Update check failed", ex);
            if (!IsDisposed) SetStatus("Couldn't check for updates: " + ex.Message, true);
        }
        finally
        {
            _checkingUpdates = false;
            if (!IsDisposed)
            {
                _checkUpdateBtn.Enabled = true;
                RefreshUpdateButton();
            }
        }
    }

    private void ApplyAvailableUpdateState(ReleaseCheckResult release)
    {
        _availableUpdate = release;
        RefreshUpdateButton();
        _titleBar.Invalidate();
    }

    private void RefreshUpdateButton()
    {
        if (_availableUpdate is { UpdateAvailable: true } upd)
        {
            _checkUpdateBtn.Kind = ModernButtonKind.AccentPrimary;
            _checkUpdateBtn.Text = $"Install Update  ({upd.LatestVersion})";
        }
        else
        {
            _checkUpdateBtn.Kind = ModernButtonKind.Secondary;
            _checkUpdateBtn.Text = $"Check for Updates  (v{AppInfo.Version})";
        }
    }

    private void ShowUpdateDialog()
    {
        if (_availableUpdate is not { UpdateAvailable: true } upd || IsDisposed) return;

        bool wasHidden = !Visible || WindowState == FormWindowState.Minimized;
        if (wasHidden) ShowFromTray();

        using var dlg = new UpdateDialog(upd, relaunchMinimized: wasHidden);
        dlg.ShowDialog(this);
        if (dlg.UpdateLaunched)
        {
            _allowClose = true;
            Close();
        }
    }

    private void OpenPathInShell(string path, bool isDirectory)
    {
        try
        {
            Directory.CreateDirectory(AppLog.DataDir);
            if (!isDirectory && !File.Exists(path))
            {
                File.WriteAllText(path, "");
            }
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error($"Failed to open '{path}'", ex);
            SetStatus("Couldn't open path: " + ex.Message, true);
        }
    }

    private void RefreshMuteBannerPosCombo()
    {
        if (_muteBannerPosCombo == null) return;
        _updatingBannerPosCombo = true;
        try
        {
            int idx = _muteBannerPosCombo.Items.Cast<BannerPosChoice>()
                .ToList()
                .FindIndex(c => c.Position == _config.MuteBannerPosition);
            _muteBannerPosCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _updatingBannerPosCombo = false;
        }
    }

    private void RefreshFallbackCombo()
    {
        if (_fallbackCombo == null) return;
        _updatingFallbackCombo = true;
        try
        {
            _fallbackCombo.Items.Clear();
            _fallbackCombo.Items.Add(new FallbackChoice(FallbackMode.None, null, "(None)"));
            _fallbackCombo.Items.Add(new FallbackChoice(FallbackMode.PreviousCard, null, "(Previous card)"));
            foreach (var c in _config.Cards)
                _fallbackCombo.Items.Add(new FallbackChoice(FallbackMode.SpecificCard, c.Id, c.Name));

            int idx = _config.FallbackMode switch
            {
                FallbackMode.PreviousCard => 1,
                FallbackMode.SpecificCard when _config.FallbackCardId.HasValue =>
                    _config.Cards.FindIndex(c => c.Id == _config.FallbackCardId.Value) is int ci && ci >= 0 ? ci + 2 : 0,
                _ => 0
            };
            _fallbackCombo.SelectedIndex = idx;
        }
        finally
        {
            _updatingFallbackCombo = false;
        }
    }

    private static Label MakeRowLabel(string text, int height = 34) => new()
    {
        Text = text,
        Font = Theme.Body,
        ForeColor = Theme.Ink,
        BackColor = Theme.Sheet,
        AutoSize = false,
        Dock = DockStyle.Fill,
        Height = height,
        TextAlign = ContentAlignment.MiddleLeft
    };

    private static void AddSectionTitle(TableLayoutPanel t, string text)
    {
        var h = new Label
        {
            Text = text.ToUpperInvariant(),
            Font = Theme.MonoSmallBold,
            ForeColor = Theme.Graphite,
            BackColor = Theme.Sheet,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 22,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 0, 0, 6)
        };
        h.Paint += (_, e) => e.Graphics.DrawLine(Theme.PenRule, 0, h.Height - 1, h.Width, h.Height - 1);
        t.Controls.Add(h);
        t.SetColumnSpan(h, 2);
    }

    private Label AddHotKeyRow(TableLayoutPanel t, string text, HotKeyTarget target)
    {
        var btn = new ModernButton(ModernButtonKind.Keycap)
        {
            Size = new Size(146, 26),
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 2, 0, 2)
        };
        btn.Click += (_, _) => BeginCapture(target);
        btn.LostFocus += (_, _) => { if (_capturing == target) CancelCapture(); };
        _hkButtons[target] = btn;

        var lbl = MakeRowLabel(text, 30);
        t.Controls.Add(lbl);
        t.Controls.Add(btn);
        return lbl;
    }

    private static ToggleSwitch NewToggle(bool value, Action<bool> onChange)
    {
        var sw = new ToggleSwitch { Checked = value, Anchor = AnchorStyles.Right };
        sw.CheckedChanged += (_, _) => onChange(sw.Checked);
        return sw;
    }

    // =========================================================================================
    // Views & diffed CardControl rendering
    // =========================================================================================

    private void ToggleSettings()
    {
        if (_capturing != null) CancelCapture();
        if (_settingsOpen) CommitVoiceWakePhrase();
        _settingsOpen = !_settingsOpen;
        UpdateViews();
    }

    private void UpdateViews()
    {
        bool hasCards = _config.Cards.Count > 0;
        _settingsPanel.Visible = _settingsOpen;
        _cardsPanel.Visible = !_settingsOpen && hasCards;
        _emptyPanel.Visible = !_settingsOpen && !hasCards;
        _gearBtn.Active = _settingsOpen;
    }

    private string? SlotFor(int index) =>
        _config.JumpHotKeysEnabled && _config.CardHotKey.IsEnabled && index < 9 ? (index + 1).ToString() : null;

    private string? CardHotKeyBadgeFor(int index)
    {
        if (SlotFor(index) is not string slot) return null;
        string mods = _config.CardHotKey.FormatModifiers().Replace(" + ", "+");
        return string.IsNullOrEmpty(mods) ? slot : $"{mods}+{slot}";
    }

    private void RenderCards()
    {
        _cardsPanel.SuspendLayout();

        var existingById = _cardsPanel.Controls.OfType<CardControl>()
            .ToDictionary(cc => cc.Card.Id);

        for (int i = 0; i < _config.Cards.Count; i++)
        {
            var card = _config.Cards[i];
            var badge = CardHotKeyBadgeFor(i);
            if (existingById.Remove(card.Id, out var cc))
            {
                cc.BindCard(card);
                cc.SlotText = badge;
            }
            else
            {
                cc = CreateCardControl(card, badge);
                _cardsPanel.Controls.Add(cc);
            }

            if (_cardsPanel.Controls.GetChildIndex(cc, false) != i)
            {
                _cardsPanel.Controls.SetChildIndex(cc, i);
            }
        }

        foreach (var stale in existingById.Values)
        {
            _cardsPanel.Controls.Remove(stale);
            stale.Dispose();
        }

        ResizeCards();
        RefreshCardStates();
        RefreshFallbackCombo();
        RefreshVoiceHints();
        _cardsPanel.ResumeLayout(true);
        UpdateViews();
        RegisterAllHotKeys();
        SyncVoiceControl();
    }

    private CardControl CreateCardControl(AudioCard card, string? slot)
    {
        var cc = new CardControl(card) { SlotText = slot };
        cc.ActivateRequested += c => _ = ActivateCardAsync(c);
        cc.EditRequested += c => _ = OpenCardEditorAsync(c, false);
        cc.DuplicateRequested += DuplicateCard;
        cc.SetFallbackRequested += ToggleCardAsFallback;
        cc.DeleteRequested += DeleteCard;
        return cc;
    }

    private void DuplicateCard(AudioCard card)
    {
        int idx = _config.Cards.IndexOf(card);
        var copy = card.CloneAsDuplicate();
        if (idx >= 0 && idx + 1 <= _config.Cards.Count)
            _config.Cards.Insert(idx + 1, copy);
        else
            _config.Cards.Add(copy);

        Save();
        RenderCards();
        SetStatus($"Duplicated '{card.Name}'", false);
    }

    private void ToggleCardAsFallback(AudioCard card)
    {
        if (_config.FallbackMode == FallbackMode.SpecificCard && _config.FallbackCardId == card.Id)
        {
            _config.FallbackMode = FallbackMode.None;
            _config.FallbackCardId = null;
            SetStatus($"Cleared '{card.Name}' as fallback", false);
        }
        else
        {
            _config.FallbackMode = FallbackMode.SpecificCard;
            _config.FallbackCardId = card.Id;
            SetStatus($"Fallback set to '{card.Name}'", false);
        }

        Save();
        RefreshFallbackCombo();
        RefreshCardStates();
    }

    private void DeleteCard(AudioCard card)
    {
        _config.Cards.Remove(card);
        ProfileLogic.HandleCardDeleted(_config, card.Id);
        Save();
        QueueRender();
    }

    private void QueueRender()
    {
        if (IsHandleCreated) BeginInvoke(new Action(RenderCards));
        else RenderCards();
    }

    private void ResizeCards()
    {
        float k = _cardsPanel.DeviceDpi / 96f;
        int width = Math.Max((int)Math.Round(220 * k), _cardsPanel.ClientSize.Width - _cardsPanel.Padding.Horizontal);
        int marginBottom = (int)Math.Round(8 * k);
        foreach (var cc in _cardsPanel.Controls.OfType<CardControl>())
        {
            cc.Scale = k;
            cc.Margin = new Padding(0, 0, 0, marginBottom);
            cc.Size = new Size(width, cc.PreferredHeight(k));
        }
    }

    private void RefreshCardSlots()
    {
        int i = 0;
        foreach (var cc in _cardsPanel.Controls.OfType<CardControl>())
            cc.SlotText = CardHotKeyBadgeFor(i++);
        ResizeCards();
    }

    private void RefreshCardStates()
    {
        var snap = _snap;
        bool heightChanged = false;
        float k = _cardsPanel.DeviceDpi / 96f;
        foreach (var cc in _cardsPanel.Controls.OfType<CardControl>())
        {
            var c = cc.Card;
            cc.IsActive = snap != null && ProfileLogic.CardIsActive(c, snap);
            cc.IsFallback = _config.FallbackMode == FallbackMode.SpecificCard && _config.FallbackCardId == c.Id;
            cc.OutMissing = snap != null && c.OutputId.HasValue && !snap.OutputIds.Contains(c.OutputId.Value);
            cc.CommMissing = snap != null && c.CommOutputId.HasValue && !snap.OutputIds.Contains(c.CommOutputId.Value);
            cc.InMissing = snap != null && c.InputId.HasValue && !snap.InputIds.Contains(c.InputId.Value);
            if (cc.Height != cc.PreferredHeight(k)) heightChanged = true;
        }
        if (heightChanged) ResizeCards();
    }

    private void UpdateNow()
    {
        string outText = _snap?.OutName ?? "No output device";
        string? commShort = null;
        if (_snap?.DefaultCommOut is Guid commId && commId != _snap.DefaultOut && !string.IsNullOrEmpty(_snap.CommOutName))
        {
            commShort = ProfileLogic.ExtractShortDeviceName(_snap.CommOutName) ?? _snap.CommOutName;
        }
        string inText = _snap?.InName ?? "No input device";
        int? micLock = GetEffectiveMicLockTarget();
        string? micModeTag = _config.MicMuteMode switch
        {
            MicMuteMode.PushToMute => "PTM",
            MicMuteMode.PushToTalk => "PTT",
            _ => null
        };
        _liveNow.UpdateLiveState(outText, commShort, inText, _micMuted, micLock, micModeTag);
        UpdateTrayTooltip();
    }

    private void UpdateTrayTooltip()
    {
        var lines = new List<string>();
        var activeCard = _snap != null ? _config.Cards.FirstOrDefault(c => ProfileLogic.CardIsActive(c, _snap)) : null;
        lines.Add(activeCard != null ? $"Card: {Shorten(activeCard.Name, 30)}" : "AudioSwitcher");

        if (!string.IsNullOrEmpty(_snap?.OutName))
            lines.Add("Out: " + Shorten(_snap.OutName, 34));
        if (!string.IsNullOrEmpty(_snap?.InName))
        {
            var tags = new List<string>(3);
            if (_config.MicMuteMode == MicMuteMode.PushToMute) tags.Add("PTM");
            else if (_config.MicMuteMode == MicMuteMode.PushToTalk) tags.Add("PTT");
            if (GetEffectiveMicLockTarget() is int lockedPct) tags.Add($"LOCK {lockedPct}%");
            if (_micMuted) tags.Add("MUTED");
            string suffix = tags.Count > 0 ? " [" + string.Join(" · ", tags) + "]" : "";
            lines.Add("In: " + Shorten(_snap.InName, 24) + suffix);
        }

        var full = string.Join("\n", lines);
        try { _tray.Text = Shorten(full, 127); }
        catch
        {
            try { _tray.Text = Shorten(full, 63); } catch { }
        }
    }

    private static string Shorten(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    // =========================================================================================
    // Drag to reorder
    // =========================================================================================

    private void OnCardsDragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = e.Data?.GetDataPresent(typeof(AudioCard)) == true ? DragDropEffects.Move : DragDropEffects.None;
    }

    private void OnCardsDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(typeof(AudioCard)) != true) { e.Effect = DragDropEffects.None; return; }
        e.Effect = DragDropEffects.Move;

        var pt = _cardsPanel.PointToClient(new Point(e.X, e.Y));
        var cards = _cardsPanel.Controls.OfType<CardControl>().ToList();
        if (cards.Count == 0) return;

        int gap = (int)Math.Round(_cardsPanel.DeviceDpi / 96f * 5f);
        int newDropIndex = cards.Count;
        int newDropLineY = cards[^1].Bottom + gap;
        for (int i = 0; i < cards.Count; i++)
        {
            if (pt.Y < cards[i].Top + cards[i].Height / 2)
            {
                newDropIndex = i;
                newDropLineY = cards[i].Top - gap;
                break;
            }
        }

        if (newDropIndex != _dropIndex || newDropLineY != _dropLineY)
        {
            _dropIndex = newDropIndex;
            _dropLineY = newDropLineY;
            _cardsPanel.Invalidate();
        }
    }

    private void OnCardsDragDrop(object? sender, DragEventArgs e)
    {
        int idx = _dropIndex;
        _dropIndex = -1;
        _dropLineY = -1;
        _cardsPanel.Invalidate();

        if (e.Data?.GetData(typeof(AudioCard)) is not AudioCard moved || idx < 0) return;
        int old = _config.Cards.IndexOf(moved);
        if (old < 0) return;

        _config.Cards.RemoveAt(old);
        if (old < idx) idx--;
        idx = Math.Clamp(idx, 0, _config.Cards.Count);
        _config.Cards.Insert(idx, moved);

        Save();
        QueueRender();
    }

    // =========================================================================================
    // Dialogs
    // =========================================================================================

    private AudioCard NewCardFromCurrentDevices()
    {
        var snap = _snap;
        var card = new AudioCard
        {
            Name = ProfileLogic.SuggestCardName(snap?.OutName, snap?.InName)
        };
        if (snap?.DefaultOut is Guid o) { card.OutputId = o; card.OutputName = snap.OutName ?? "None"; }
        if (snap?.DefaultCommOut is Guid co && co != snap.DefaultOut)
        {
            card.CommOutputId = co;
            card.CommOutputName = snap.CommOutName ?? "None";
        }
        if (snap?.DefaultIn is Guid i) { card.InputId = i; card.InputName = snap.InName ?? "None"; }
        return card;
    }

    private async Task OpenCardEditorAsync(AudioCard card, bool isNew)
    {
        List<DeviceItem> outputs, inputs;
        try
        {
            (outputs, inputs) = await _audio.GetDeviceItemsAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Failed to list audio devices for card editor", ex);
            SetStatus("Couldn't list audio devices: " + ex.Message, true);
            return;
        }

        if (IsDisposed) return;

        using var dlg = new CardEditorDialog(card, isNew, outputs, inputs);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        card.Name = dlg.CardName;
        var o = dlg.SelectedOutput;
        card.OutputId = o?.Id;
        card.OutputName = o?.Id == null ? "None" : o.Name;

        var co = dlg.SelectedCommOutput;
        card.CommOutputId = co?.Id;
        card.CommOutputName = co?.Id == null ? "None" : co.Name;

        var i = dlg.SelectedInput;
        card.InputId = i?.Id;
        card.InputName = i?.Id == null ? "None" : i.Name;

        card.OutputVolume = dlg.OutputVolume;
        card.InputVolume = dlg.InputVolume;
        card.AutoActivate = dlg.AutoActivate;

        if (isNew) _config.Cards.Add(card);
        Save();
        QueueRender();
        SyncMicVolumeLock(applyImmediately: true);
        UpdateNow();
    }

    private async Task OpenDeviceFilterDialogAsync()
    {
        List<DeviceItem> outputs, inputs;
        try
        {
            (outputs, inputs) = await _audio.GetDeviceItemsAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Failed to list audio devices for filter dialog", ex);
            SetStatus("Couldn't list audio devices: " + ex.Message, true);
            return;
        }

        if (IsDisposed) return;

        using var dlg = new DeviceFilterDialog(outputs, inputs, _config.CycleOutputs, _config.CycleInputs);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        _config.CycleOutputs = dlg.SelectedOutputs;
        _config.CycleInputs = dlg.SelectedInputs;
        Save();
        SetStatus("Cycle filter saved", false);
    }

    // =========================================================================================
    // Hotkeys & Esc navigation
    // =========================================================================================

    private HotKeyBinding GetBinding(HotKeyTarget t) => t switch
    {
        HotKeyTarget.Card => _config.CardHotKey,
        HotKeyTarget.Output => _config.OutputHotKey,
        HotKeyTarget.Input => _config.InputHotKey,
        HotKeyTarget.ToggleWindow => _config.ToggleWindowHotKey,
        _ => _config.MuteHotKey
    };

    private void SetBinding(HotKeyTarget t, HotKeyBinding b)
    {
        switch (t)
        {
            case HotKeyTarget.Card: _config.CardHotKey = b; break;
            case HotKeyTarget.Output: _config.OutputHotKey = b; break;
            case HotKeyTarget.Input: _config.InputHotKey = b; break;
            case HotKeyTarget.ToggleWindow: _config.ToggleWindowHotKey = b; break;
            default: _config.MuteHotKey = b; break;
        }
    }

    private bool IsMutePushMode => _config.MicMuteMode != MicMuteMode.Toggle;

    private string TargetName(HotKeyTarget t) => t switch
    {
        HotKeyTarget.Card => "Cycle Cards",
        HotKeyTarget.Output => "Cycle Output",
        HotKeyTarget.Input => "Cycle Input",
        HotKeyTarget.ToggleWindow => "Show / Hide Window",
        _ => _config.MicMuteMode switch
        {
            MicMuteMode.PushToMute => "Push-to-Mute Key",
            MicMuteMode.PushToTalk => "Push-to-Talk Key",
            _ => "Toggle Mic Mute"
        }
    };

    private bool RegisterAllHotKeys(bool force = false)
    {
        if (_capturing != null) return true;

        var items = new List<(string Name, HotKeyBinding Binding, Action Action)>
        {
            ("Cycle Cards", _config.CardHotKey, () => _ = CycleCardAsync()),
            ("Cycle Output", _config.OutputHotKey, () => _ = CycleOutputAsync()),
            ("Cycle Input", _config.InputHotKey, () => _ = CycleInputAsync()),
            ("Show / Hide Window", _config.ToggleWindowHotKey, ToggleWindowVisibility)
        };

        // In Push-to-Mute / Push-to-Talk mode, the mute binding is monitored via live GetAsyncKeyState polling
        // instead of Win32 RegisterHotKey so modifier-free keys, Mouse 3/4/5, and press+release hold detection work everywhere.
        if (!IsMutePushMode)
        {
            items.Add(("Toggle Mic Mute", _config.MuteHotKey, () => _ = ToggleMicMuteAsync()));
        }

        if (_config.JumpHotKeysEnabled && _config.CardHotKey.IsEnabled)
        {
            int count = Math.Min(9, _config.Cards.Count);
            for (int i = 0; i < count; i++)
            {
                int slot = i;
                items.Add(($"Card {i + 1}",
                    new HotKeyBinding { Modifiers = _config.CardHotKey.Modifiers, Key = Keys.D1 + i },
                    () => _ = JumpToCardAsync(slot)));
            }
        }

        var failed = _hotKeys.RegisterAll(items, force);
        if (failed.Count == 0) return true;

        var msg = "Hotkey already used by another app: " + string.Join(", ", failed.Take(2)) +
                  (failed.Count > 2 ? "…" : "");
        AppLog.Warn(msg);
        SetStatus(msg, true);
        return false;
    }

    private void UpdateHotKeyButtons()
    {
        if (_muteHotKeyLabel != null)
            _muteHotKeyLabel.Text = TargetName(HotKeyTarget.Mute);

        foreach (var (target, btn) in _hkButtons)
        {
            bool allowNoMod = target == HotKeyTarget.Mute && IsMutePushMode;
            var b = GetBinding(target);
            bool active = allowNoMod ? b.IsPushKeyEnabled : b.IsEnabled;
            btn.Active = false;
            btn.Text = b.Format(allowNoMod);
            btn.ForeColor = active ? Theme.TextPrimary : Theme.TextMuted;
        }
        _jumpLabel.Text = _config.CardHotKey.IsEnabled
            ? $"Jump straight to card N with {_config.CardHotKey.FormatModifiers()} + 1-9"
            : "Jump straight to card N (requires Cycle Cards hotkey)";
    }

    private void BeginCapture(HotKeyTarget target)
    {
        _capturing = target;
        _pushMicTimer.Stop();
        _hotKeys.UnregisterAll();
        UpdateHotKeyButtons();

        bool allowPush = target == HotKeyTarget.Mute && IsMutePushMode;
        if (allowPush && !_mouseFilterActive)
        {
            Application.AddMessageFilter(_mouseCaptureFilter);
            _mouseFilterActive = true;
        }

        var btn = _hkButtons[target];
        btn.Active = true;
        btn.Text = allowPush ? "Key / Mouse 3-5…" : "Press keys…";
        btn.ForeColor = Theme.AccentEnd;
        SetStatus(allowPush
            ? "Press any key or Mouse 3/4/5 (Backspace/Del to disable, Esc to cancel)"
            : "Press shortcut (Backspace/Del to disable, Esc to cancel)", false);
    }

    private bool EndCapture()
    {
        if (_mouseFilterActive)
        {
            Application.RemoveMessageFilter(_mouseCaptureFilter);
            _mouseFilterActive = false;
        }

        _capturing = null;
        UpdateHotKeyButtons();
        RefreshCardSlots();
        bool ok = RegisterAllHotKeys(force: true);
        UpdatePushMicTimerState();
        return ok;
    }

    private void CancelCapture()
    {
        if (_capturing == null) return;
        EndCapture();
        SetStatus("Rebind cancelled", false);
    }

    private void OnCaptureMouseButton(Keys mouseKey)
    {
        if (_capturing != HotKeyTarget.Mute || !IsMutePushMode) return;

        var mods = HotKeyModifiers.None;
        if (Native.ControlKeyDown()) mods |= HotKeyModifiers.Control;
        if (Native.ShiftKeyDown()) mods |= HotKeyModifiers.Shift;
        if (Native.AltKeyDown()) mods |= HotKeyModifiers.Alt;
        if (Native.WinKeyDown()) mods |= HotKeyModifiers.Win;

        var binding = new HotKeyBinding { Modifiers = mods, Key = mouseKey };
        var clash = ProfileLogic.FindHotKeyConflict(_config, HotKeyTarget.Mute, binding);
        if (clash != null)
        {
            SetStatus($"{binding.Format(allowNoModifiers: true)} is already used for \"{clash}\"", true);
            return;
        }

        SetBinding(HotKeyTarget.Mute, binding);
        Save();
        if (EndCapture()) SetStatus($"{TargetName(HotKeyTarget.Mute)} → {binding.Format(allowNoModifiers: true)}", false);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_capturing is not HotKeyTarget target)
        {
            if (keyData == Keys.Escape)
            {
                if (_settingsOpen) ToggleSettings();
                else HideToTray();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        var key = keyData & Keys.KeyCode;
        if (key is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin)
            return true;

        if (key == Keys.Escape)
        {
            CancelCapture();
            return true;
        }

        var mods = HotKeyModifiers.None;
        if ((keyData & Keys.Control) != 0) mods |= HotKeyModifiers.Control;
        if ((keyData & Keys.Shift) != 0) mods |= HotKeyModifiers.Shift;
        if ((keyData & Keys.Alt) != 0) mods |= HotKeyModifiers.Alt;
        if (Native.WinKeyDown()) mods |= HotKeyModifiers.Win;

        if (mods == HotKeyModifiers.None && key is Keys.Back or Keys.Delete)
        {
            SetBinding(target, new HotKeyBinding { Modifiers = HotKeyModifiers.None, Key = Keys.None });
            Save();
            EndCapture();
            SetStatus($"{TargetName(target)} disabled", false);
            return true;
        }

        bool allowNoMod = target == HotKeyTarget.Mute && IsMutePushMode;
        if (mods == HotKeyModifiers.None && !allowNoMod)
        {
            SetStatus("Add at least one modifier (Ctrl, Shift, Alt or Win)", true);
            return true;
        }

        var binding = new HotKeyBinding { Modifiers = mods, Key = key };
        var clash = ProfileLogic.FindHotKeyConflict(_config, target, binding);
        if (clash != null)
        {
            SetStatus($"{binding.Format(allowNoMod)} is already used for \"{clash}\"", true);
            return true;
        }

        SetBinding(target, binding);
        Save();
        if (EndCapture()) SetStatus($"{TargetName(target)} → {binding.Format(allowNoMod)}", false);
        return true;
    }

    // =========================================================================================
    // Microphone Guard: Anti-AGC Volume Lock & Global Push-to-Mute / Push-to-Talk
    // =========================================================================================

    private void RefreshMicGuardControls()
    {
        if (_micMuteModeCombo == null) return;
        _updatingMicGuardControls = true;
        try
        {
            int idx = _micMuteModeCombo.Items.Cast<MicMuteModeChoice>()
                .ToList()
                .FindIndex(c => c.Mode == _config.MicMuteMode);
            _micMuteModeCombo.SelectedIndex = idx >= 0 ? idx : 0;

            int delay = Math.Clamp(_config.PushReleaseDelayMs, 0, 500);
            _pushDelaySlider.Value = delay;
            _pushDelaySlider.Enabled = IsMutePushMode;
            _pushDelayValueLbl.Text = $"{delay} ms";
            _pushDelayValueLbl.ForeColor = IsMutePushMode ? Theme.Ink : Theme.Graphite;

            _micLockToggle.Checked = _config.MicVolumeLockEnabled;

            int lockPct = Math.Clamp(_config.MicVolumeLockPercent, 0, 100);
            _micLockSlider.Value = lockPct;
            _micLockSlider.Enabled = _config.MicVolumeLockEnabled;
            _micLockValueLbl.Text = $"{lockPct}%";
            _micLockValueLbl.ForeColor = _config.MicVolumeLockEnabled ? Theme.Ink : Theme.Graphite;
        }
        finally
        {
            _updatingMicGuardControls = false;
        }
    }

    private int? GetEffectiveMicLockTarget()
    {
        var activeCard = _snap != null
            ? _config.Cards.FirstOrDefault(c => ProfileLogic.CardIsActive(c, _snap))
            : null;
        return ProfileLogic.ResolveEffectiveMicLockTarget(
            _config.MicVolumeLockEnabled,
            _config.MicVolumeLockPercent,
            activeCard);
    }

    private void SyncMicVolumeLock(bool applyImmediately)
    {
        _audio.SetMicVolumeLock(GetEffectiveMicLockTarget(), applyImmediately);
    }

    private void OnMicVolumeLockRestored(int oldPercent, int lockedPercent)
    {
        AppLog.Info($"Mic Volume Lock restored capture level from {oldPercent}% back to {lockedPercent}%.");
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                SetStatus($"Mic lock blocked change ({oldPercent}% → {lockedPercent}%)", false);
            }));
        }
        catch { }
    }

    private void InitializePushMicModeOnStartup()
    {
        _pushMic.ReleaseDelayMs = Math.Clamp(_config.PushReleaseDelayMs, 0, 500);
        var initialMute = _pushMic.SetMode(_config.MicMuteMode);
        UpdatePushMicTimerState();
        if (initialMute.HasValue)
        {
            EnqueuePushMuteTarget(initialMute.Value, playChime: false);
        }
    }

    private void SetMicMuteMode(MicMuteMode nextMode, bool saveAndAnnounce)
    {
        if (_capturing == HotKeyTarget.Mute) CancelCapture();

        bool changed = _config.MicMuteMode != nextMode;
        _config.MicMuteMode = nextMode;
        _pushMic.ReleaseDelayMs = Math.Clamp(_config.PushReleaseDelayMs, 0, 500);
        var desiredMute = _pushMic.SetMode(nextMode);

        if (saveAndAnnounce && changed) Save();

        RefreshMicGuardControls();
        UpdateHotKeyButtons();
        RegisterAllHotKeys(force: true);
        UpdatePushMicTimerState();
        UpdateNow();

        if (desiredMute.HasValue)
        {
            EnqueuePushMuteTarget(desiredMute.Value, playChime: false);
        }

        if (!saveAndAnnounce) return;

        if (nextMode == MicMuteMode.Toggle && !_config.MuteHotKey.IsEnabled && _config.MuteHotKey.IsPushKeyEnabled)
        {
            SetStatus("Toggle mode needs a modifier hotkey (e.g. Ctrl+Shift+M) — click to rebind", true);
        }
        else if (nextMode != MicMuteMode.Toggle && !_config.MuteHotKey.IsPushKeyEnabled)
        {
            SetStatus($"Bind a key or Mouse 3/4/5 under Global Hotkeys for {TargetName(HotKeyTarget.Mute)}", true);
        }
        else
        {
            string modeLabel = nextMode switch
            {
                MicMuteMode.PushToMute => $"Push-to-Mute active ({_config.MuteHotKey.Format(allowNoModifiers: true)})",
                MicMuteMode.PushToTalk => $"Push-to-Talk active — hold {_config.MuteHotKey.Format(allowNoModifiers: true)} to speak",
                _ => "Mic mode: Toggle"
            };
            SetStatus(modeLabel, false);
            AppLog.Info($"Mic mute mode changed -> {nextMode}.");
        }
    }

    private void UpdatePushMicTimerState()
    {
        bool shouldRun = IsMutePushMode && _capturing == null && _config.MuteHotKey.IsPushKeyEnabled;
        if (shouldRun)
        {
            if (!_pushMicTimer.Enabled) _pushMicTimer.Start();
        }
        else
        {
            if (_pushMicTimer.Enabled) _pushMicTimer.Stop();
        }
    }

    private void TickPushMic()
    {
        if (IsDisposed || _capturing != null || !IsMutePushMode || !_config.MuteHotKey.IsPushKeyEnabled)
            return;

        bool pressed = Native.IsBindingPressed(_config.MuteHotKey);
        var transition = _pushMic.Update(pressed, Environment.TickCount64, _micMuted);
        if (transition.HasValue)
        {
            EnqueuePushMuteTarget(transition.Value, playChime: true);
        }
    }

    private void EnqueuePushMuteTarget(bool mute, bool playChime)
    {
        _pendingPushMuteTarget = mute;
        _pendingPushMuteChime |= playChime;
        if (!_pushMuteRunning)
        {
            _ = DrainPushMuteQueueAsync();
        }
    }

    private async Task DrainPushMuteQueueAsync()
    {
        _pushMuteRunning = true;
        try
        {
            while (_pendingPushMuteTarget.HasValue && !IsDisposed)
            {
                bool target = _pendingPushMuteTarget.Value;
                bool playChime = _pendingPushMuteChime;
                _pendingPushMuteTarget = null;
                _pendingPushMuteChime = false;

                try
                {
                    var res = await _audio.SetMuteAsync(target);
                    if (IsDisposed) return;

                    if (res.Muted.HasValue)
                    {
                        bool muted = res.Muted.Value;
                        bool changed = muted != _micMuted;
                        if (res.Snapshot != null)
                            ApplySnapshot(res.Snapshot, allowAutoEvents: false, force: true);
                        else
                            ApplyMuteUi(muted);

                        if (playChime && changed && _config.MuteChimeEnabled)
                        {
                            ChimePlayer.Play(muted ? ChimeCue.Muted : ChimeCue.Unmuted, waitForDeviceRouting: false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Error("Push mic mute transition failed", ex);
                }
            }
        }
        finally
        {
            _pushMuteRunning = false;
            if (_pendingPushMuteTarget.HasValue && !IsDisposed)
            {
                _ = DrainPushMuteQueueAsync();
            }
        }
    }

    // =========================================================================================
    // Audio actions (off UI thread, directly consuming returned AudioSnapshot)
    // =========================================================================================

    private async Task ActivateCardAsync(AudioCard card, string? categoryOverride = null)
    {
        ApplyResult result;
        try
        {
            int? effectiveMicLock = ProfileLogic.ResolveEffectiveMicLockTarget(
                _config.MicVolumeLockEnabled,
                _config.MicVolumeLockPercent,
                card);
            result = await _audio.ApplyAsync(
                card.OutputId,
                card.OutputName,
                card.InputId,
                card.InputName,
                card.CommOutputId,
                card.CommOutputName,
                card.OutputVolume,
                card.InputVolume,
                effectiveMicLock);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Failed to activate card '{card.Name}'", ex);
            if (!IsDisposed) ShowFeedback("SWITCH FAILED", ex.Message, Theme.Danger, playSwitchChime: false);
            return;
        }

        if (IsDisposed) return;

        bool relinked = false;
        if (result.ResolvedOutputId.HasValue)
        {
            card.OutputId = result.ResolvedOutputId.Value;
            relinked = true;
            AppLog.Info($"Re-linked output for card '{card.Name}' by name to {card.OutputId}.");
        }
        if (result.ResolvedCommOutputId.HasValue)
        {
            card.CommOutputId = result.ResolvedCommOutputId.Value;
            relinked = true;
            AppLog.Info($"Re-linked comm output for card '{card.Name}' by name to {card.CommOutputId}.");
        }
        if (result.ResolvedInputId.HasValue)
        {
            card.InputId = result.ResolvedInputId.Value;
            relinked = true;
            AppLog.Info($"Re-linked input for card '{card.Name}' by name to {card.InputId}.");
        }

        if (!result.AnyApplied)
        {
            AppLog.Warn($"Card '{card.Name}' unavailable: {result.Problem}");
            ShowFeedback("CARD UNAVAILABLE", $"{card.Name}: {result.Problem ?? "nothing to apply"}", Theme.Warning, playSwitchChime: false);
            return;
        }

        ProfileLogic.RecordCardSwitch(_config, card, _snap);
        Save();

        if (result.Snapshot != null)
            ApplySnapshot(result.Snapshot, allowAutoEvents: false, force: true);
        else if (relinked)
            RefreshCardStates();

        string? summary = FormatCardOsdSummary(card, _snap);
        if (result.Problem != null)
            ShowFeedback("CARD PARTLY ACTIVE", card.Name, Theme.Vermilion, playSwitchChime: false, summary: result.Problem, isWarning: true);
        else
            ShowFeedback(categoryOverride ?? "CARD ACTIVE", card.Name, Theme.Vermilion, playSwitchChime: true, summary: summary);

        AppLog.Info($"Activated card '{card.Name}' ({categoryOverride ?? "manual"}).");
    }

    private static string? FormatCardOsdSummary(AudioCard card, AudioSnapshot? snap)
    {
        var parts = new List<string>(2);
        string? outName = card.OutputId.HasValue ? card.OutputName : snap?.OutName;
        string? inName = card.InputId.HasValue ? card.InputName : snap?.InName;
        string? shortOut = ProfileLogic.ExtractShortDeviceName(outName);
        string? shortIn = ProfileLogic.ExtractShortDeviceName(inName);
        if (!string.IsNullOrEmpty(shortOut)) parts.Add($"OUT {shortOut}");
        if (!string.IsNullOrEmpty(shortIn)) parts.Add($"IN {shortIn}");
        return parts.Count > 0 ? string.Join("  ·  ", parts) : null;
    }

    private Task JumpToCardAsync(int slot) =>
        slot < _config.Cards.Count ? ActivateCardAsync(_config.Cards[slot]) : Task.CompletedTask;

    private async Task CycleCardAsync()
    {
        if (_config.Cards.Count == 0)
        {
            ShowFeedback("CARDS", "No cards yet", Theme.Warning, playSwitchChime: false);
            return;
        }

        var next = ProfileLogic.FindNextAvailableCard(_config.Cards, _snap, _config.ActiveCardId);
        if (next == null)
        {
            ShowFeedback("CARDS", "No card has all its devices connected", Theme.Warning, playSwitchChime: false);
            return;
        }

        await ActivateCardAsync(next);
    }

    private async Task CycleOutputAsync()
    {
        try
        {
            var res = await _audio.CycleOutputAsync(_config.CycleOutputs);
            if (IsDisposed) return;
            if (res.Device == null)
            {
                ShowFeedback("OUTPUT", "Fewer than two devices to cycle through", Theme.Warning, playSwitchChime: false);
                return;
            }
            if (res.Snapshot != null) ApplySnapshot(res.Snapshot, allowAutoEvents: false, force: true);
            ShowFeedback("OUTPUT", res.Device.Name, Theme.Accent, playSwitchChime: true);
            AppLog.Info($"Cycled output to '{res.Device.Name}'.");
        }
        catch (Exception ex)
        {
            AppLog.Error("CycleOutput failed", ex);
            if (!IsDisposed) ShowFeedback("SWITCH FAILED", ex.Message, Theme.Danger, playSwitchChime: false);
        }
    }

    private async Task CycleInputAsync()
    {
        try
        {
            var res = await _audio.CycleInputAsync(_config.CycleInputs);
            if (IsDisposed) return;
            if (res.Device == null)
            {
                ShowFeedback("INPUT", "Fewer than two devices to cycle through", Theme.Warning, playSwitchChime: false);
                return;
            }
            if (res.Snapshot != null) ApplySnapshot(res.Snapshot, allowAutoEvents: false, force: true);
            ShowFeedback("INPUT", res.Device.Name, Theme.Accent, playSwitchChime: true);
            AppLog.Info($"Cycled input to '{res.Device.Name}'.");
        }
        catch (Exception ex)
        {
            AppLog.Error("CycleInput failed", ex);
            if (!IsDisposed) ShowFeedback("SWITCH FAILED", ex.Message, Theme.Danger, playSwitchChime: false);
        }
    }

    private async Task SwitchSingleDeviceAsync(bool isOutput, Guid deviceId, string deviceName)
    {
        try
        {
            var res = isOutput
                ? await _audio.ApplyAsync(deviceId, deviceName, null, null)
                : await _audio.ApplyAsync(null, null, deviceId, deviceName);
            if (IsDisposed) return;
            if (!res.AnyApplied)
            {
                ShowFeedback(isOutput ? "OUTPUT" : "INPUT", res.Problem ?? "Device unavailable", Theme.Warning, playSwitchChime: false);
                return;
            }
            if (res.Snapshot != null) ApplySnapshot(res.Snapshot, allowAutoEvents: false, force: true);
            ShowFeedback(isOutput ? "OUTPUT" : "INPUT", deviceName, Theme.Accent, playSwitchChime: isOutput);
            AppLog.Info($"Switched {(isOutput ? "output" : "input")} via tray menu to '{deviceName}'.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Tray quick device switch failed", ex);
            if (!IsDisposed) ShowFeedback("SWITCH FAILED", ex.Message, Theme.Danger, playSwitchChime: false);
        }
    }

    private async Task ToggleMicMuteAsync()
    {
        MuteToggleResult res;
        try
        {
            res = await _audio.ToggleMuteAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("ToggleMicMute failed", ex);
            if (!IsDisposed) ShowFeedback("MICROPHONE", ex.Message, Theme.Danger, playSwitchChime: false);
            return;
        }

        if (IsDisposed) return;

        if (res.Muted == null)
        {
            ShowFeedback("MICROPHONE", "No input device", Theme.Warning, playSwitchChime: false);
            return;
        }

        bool muted = res.Muted.Value;
        if (res.Snapshot != null)
            ApplySnapshot(res.Snapshot, allowAutoEvents: false, force: true);
        else
            ApplyMuteUi(muted);

        ShowFeedback("MICROPHONE", muted ? "Muted" : "Live (Unmuted)",
            muted ? Theme.Danger : Theme.Success, playSwitchChime: false);

        if (_config.MuteChimeEnabled)
        {
            ChimePlayer.Play(muted ? ChimeCue.Muted : ChimeCue.Unmuted, waitForDeviceRouting: false);
        }

        AppLog.Info($"Mic mute toggled -> {(muted ? "Muted" : "Live")}.");
    }

    private async Task SetMicMuteAsync(bool mute)
    {
        MuteToggleResult res;
        try
        {
            res = await _audio.SetMuteAsync(mute);
        }
        catch (Exception ex)
        {
            AppLog.Error("SetMicMute failed", ex);
            if (!IsDisposed) ShowFeedback("MICROPHONE", ex.Message, Theme.Danger, playSwitchChime: false);
            return;
        }

        if (IsDisposed) return;

        if (res.Muted == null)
        {
            ShowFeedback("MICROPHONE", "No input device", Theme.Warning, playSwitchChime: false);
            return;
        }

        bool muted = res.Muted.Value;
        if (res.Snapshot != null)
            ApplySnapshot(res.Snapshot, allowAutoEvents: false, force: true);
        else
            ApplyMuteUi(muted);

        ShowFeedback("MICROPHONE", muted ? "Muted" : "Live (Unmuted)",
            muted ? Theme.Danger : Theme.Success, playSwitchChime: false);

        if (_config.MuteChimeEnabled)
        {
            ChimePlayer.Play(muted ? ChimeCue.Muted : ChimeCue.Unmuted, waitForDeviceRouting: false);
        }

        AppLog.Info($"Mic mute set -> {(muted ? "Muted" : "Live")}.");
    }

    // =========================================================================================
    // Offline Voice Control
    // =========================================================================================

    private void CommitVoiceWakePhrase()
    {
        if (_voiceWakeBox == null) return;
        string clean = ProfileLogic.SanitizeWakePhrase(_voiceWakeBox.Text);
        if (!string.Equals(_voiceWakeBox.Text, clean, StringComparison.Ordinal))
            _voiceWakeBox.Text = clean;

        if (string.Equals(_config.VoiceWakePhrase, clean, StringComparison.Ordinal)) return;
        _config.VoiceWakePhrase = clean;
        Save();
        RefreshVoiceHints();
        SyncVoiceControl();
    }

    private void RefreshVoiceMicCombo()
    {
        if (_voiceMicCombo == null) return;
        _updatingVoiceControls = true;
        try
        {
            _voiceMicCombo.Items.Clear();
            _voiceMicCombo.Items.Add(new DeviceItem(null, "(Default microphone)"));

            var inputs = _snap?.InputNames
                .OrderBy(kv => kv.Value, StringComparer.CurrentCultureIgnoreCase)
                .ToList() ?? new List<KeyValuePair<Guid, string>>();

            int selected = 0;
            foreach (var kv in inputs)
            {
                _voiceMicCombo.Items.Add(new DeviceItem(kv.Key, kv.Value, Connected: true));
                if (_config.VoiceInputDeviceId == kv.Key)
                    selected = _voiceMicCombo.Items.Count - 1;
            }

            if (_config.VoiceInputDeviceId.HasValue && selected == 0)
            {
                string label = ProfileLogic.IsMeaningfulDeviceName(_config.VoiceInputDeviceName)
                    ? _config.VoiceInputDeviceName
                    : "Pinned microphone";
                _voiceMicCombo.Items.Add(new DeviceItem(_config.VoiceInputDeviceId, label, Connected: false));
                selected = _voiceMicCombo.Items.Count - 1;
            }

            _voiceMicCombo.SelectedIndex = selected;
        }
        finally
        {
            _updatingVoiceControls = false;
        }
    }

    private void RefreshVoiceHints()
    {
        if (_voiceHintLbl == null) return;
        string wake = ProfileLogic.SanitizeWakePhrase(_config.VoiceWakePhrase);
        string sampleCard = _config.Cards.Count > 0
            ? ProfileLogic.SanitizeSpokenCardName(_config.Cards[0].Name)
            : "Headset";
        if (string.IsNullOrEmpty(sampleCard)) sampleCard = "card 1";

        _voiceHintLbl.Text =
            $"Try: \"{wake} switch to {sampleCard}\" · \"{wake} card 1\"\n" +
            $"\"{wake} next card\" · \"{wake} mute mic\" · \"{wake} show window\"";
    }

    private void SyncVoiceControl()
    {
        _voice.Configure(
            _config.VoiceControlEnabled,
            _config.VoiceWakePhrase,
            _config.VoiceConfidencePercent,
            _config.VoiceInputDeviceId,
            _config.VoiceInputDeviceName,
            _config.Cards);
    }

    private void OnVoiceStatusChanged(bool listening, string statusText)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _voiceListening = listening;
                _voiceStatusText = statusText;
                _titleBar.Invalidate();
                if (_voiceStatusLbl != null)
                {
                    _voiceStatusLbl.Text = $"STATUS: {statusText.ToUpperInvariant()}";
                    _voiceStatusLbl.ForeColor = listening
                        ? Theme.FountainGreen
                        : (_config.VoiceControlEnabled ? Theme.Vermilion : Theme.Graphite);
                }
                if (_config.VoiceControlEnabled && !listening && statusText.StartsWith("Voice unavailable", StringComparison.Ordinal))
                {
                    SetStatus(statusText, true);
                }
            }));
        }
        catch { }
    }

    private void OnVoiceCommandRecognized(VoiceCommand cmd)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() => _ = HandleVoiceCommandAsync(cmd)));
        }
        catch { }
    }

    private async Task HandleVoiceCommandAsync(VoiceCommand cmd)
    {
        if (IsDisposed) return;

        switch (cmd.Kind)
        {
            case VoiceCommandKind.ActivateCard when cmd.CardId.HasValue:
                var card = _config.Cards.FirstOrDefault(c => c.Id == cmd.CardId.Value);
                if (card != null) await ActivateCardAsync(card, "VOICE SWITCH");
                break;
            case VoiceCommandKind.CycleCard:
                await CycleCardAsync();
                break;
            case VoiceCommandKind.CycleOutput:
                await CycleOutputAsync();
                break;
            case VoiceCommandKind.CycleInput:
                await CycleInputAsync();
                break;
            case VoiceCommandKind.MuteMic:
                await SetMicMuteAsync(true);
                break;
            case VoiceCommandKind.UnmuteMic:
                await SetMicMuteAsync(false);
                break;
            case VoiceCommandKind.ToggleMute:
                await ToggleMicMuteAsync();
                break;
            case VoiceCommandKind.ShowWindow:
                ShowFromTray();
                ShowFeedback("VOICE", "Showing AudioSwitcher", Theme.Accent, playSwitchChime: false);
                break;
            case VoiceCommandKind.HideWindow:
                HideToTray();
                ShowFeedback("VOICE", "Hidden to tray", Theme.Accent, playSwitchChime: false);
                break;
        }
    }

    private void ShowFeedback(
        string category,
        string title,
        Color accent,
        bool playSwitchChime,
        string? summary = null,
        bool isWarning = false)
    {
        bool warn = isWarning || category.Contains("FAILED", StringComparison.OrdinalIgnoreCase) ||
                    category.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase);
        SetStatus($"{category}: {title}", warn);
        _osd.ShowMessage(category, title, accent, summary);
        if (playSwitchChime && _config.ChimeEnabled)
        {
            ChimePlayer.Play(ChimeCue.Switch, waitForDeviceRouting: true);
        }
    }

    // =========================================================================================
    // Live state (single-flight coalesced), name re-linking, auto-activate & fallback modes
    // =========================================================================================

    private Task ForceRefreshAsync() => RefreshStateAsync(allowAutoEvents: false, force: true);

    private Task RefreshStateAsync(bool allowAutoEvents, bool force = false) =>
        _refreshCoalescer.RunAsync(allowAutoEvents, force);

    private async Task ExecuteRefreshPassAsync(bool allowAutoEvents, bool force)
    {
        try
        {
            var snap = await _audio.SnapshotAsync();
            if (IsDisposed || snap == null) return;
            ApplySnapshot(snap, allowAutoEvents, force);
        }
        catch (Exception ex)
        {
            AppLog.Error("Snapshot refresh failed", ex);
        }
    }

    private void ApplySnapshot(AudioSnapshot snap, bool allowAutoEvents, bool force)
    {
        if (!force && snap.EqualsState(_snap))
            return;

        var previous = _snap;
        _snap = snap;

        if (ProfileLogic.RelinkByName(_config, snap, AppLog.Info))
        {
            Save();
        }

        ApplyMuteUi(snap.MicMuted);
        RefreshCardStates();
        SyncMicVolumeLock(applyImmediately: true);
        RefreshVoiceMicCombo();
        SyncVoiceControl();

        if (previous != null &&
            previous.DefaultIn != snap.DefaultIn &&
            _config.MicMuteMode == MicMuteMode.PushToTalk &&
            !_pushMic.IsEngaged &&
            !_pushMuteRunning &&
            !snap.MicMuted)
        {
            EnqueuePushMuteTarget(true, playChime: false);
        }

        if (allowAutoEvents && previous != null)
        {
            HandleDeviceChanges(previous, snap);
        }
    }

    private void HandleDeviceChanges(AudioSnapshot previous, AudioSnapshot now)
    {
        var newIds = new HashSet<Guid>(now.OutputIds.Except(previous.OutputIds));
        newIds.UnionWith(now.InputIds.Except(previous.InputIds));

        var removedIds = new HashSet<Guid>(previous.OutputIds.Except(now.OutputIds));
        removedIds.UnionWith(previous.InputIds.Except(now.InputIds));

        if (newIds.Count > 0)
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-30);
            foreach (var id in newIds)
            {
                if (!_connectHistory.TryGetValue(id, out var q))
                    _connectHistory[id] = q = new Queue<DateTime>();

                while (q.Count > 0 && q.Peek() < cutoff) q.Dequeue();
                q.Enqueue(DateTime.UtcNow);

                if (q.Count >= 3)
                {
                    AppLog.Warn($"Ignoring flapping device {id} ({q.Count} connects in 30s).");
                    continue;
                }
                _pendingNewDevices.Add(id);
            }

            if (_pendingNewDevices.Count > 0)
            {
                _debounceTimer.Stop();
                _debounceTimer.Start();
            }
        }

        var fallback = ProfileLogic.ResolveFallbackCard(_config, previous, now, removedIds);
        if (fallback != null)
        {
            AppLog.Info($"Active card lost a device; switching to fallback '{fallback.Name}' ({_config.FallbackMode}).");
            _ = ActivateCardAsync(fallback, "FALLBACK ACTIVE");
        }
    }

    private void ProcessDebouncedAutoActivate()
    {
        if (_snap == null || _pendingNewDevices.Count == 0) return;

        var stillConnected = _pendingNewDevices
            .Where(id => _snap.OutputIds.Contains(id) || _snap.InputIds.Contains(id))
            .ToHashSet();
        _pendingNewDevices.Clear();

        if (stillConnected.Count == 0) return;

        foreach (var c in _config.Cards)
        {
            if (!c.AutoActivate || !ProfileLogic.CardIsAvailable(c, _snap) || ProfileLogic.CardIsActive(c, _snap)) continue;
            bool touchesNew =
                (c.OutputId.HasValue && stillConnected.Contains(c.OutputId.Value)) ||
                (c.CommOutputId.HasValue && stillConnected.Contains(c.CommOutputId.Value)) ||
                (c.InputId.HasValue && stillConnected.Contains(c.InputId.Value));
            if (!touchesNew) continue;

            _ = ActivateCardAsync(c, "AUTO-SWITCHED");
            break;
        }
    }

    private void ApplyMuteUi(bool muted)
    {
        _micMuted = muted;
        _muteBanner.Interactive = _config.MuteBannerInteractive;
        if (muted && _config.MuteBannerEnabled)
        {
            _muteBanner.ShowBanner(_config.MuteBannerPosition, _config.MuteBannerX, _config.MuteBannerY);
        }
        else
        {
            _muteBanner.Hide();
        }
        _tray.Icon = muted ? TrayIcons.Muted : TrayIcons.Normal;
        UpdateNow();
    }

    // =========================================================================================
    // Tray menu (cards, quick output/input submenus, and shortcut hints)
    // =========================================================================================

    private void RebuildTrayMenu()
    {
        var items = _trayMenu.Items;
        foreach (var item in items.Cast<ToolStripItem>().ToList())
        {
            items.Remove(item);
            item.Dispose();
        }

        var openItem = new ToolStripMenuItem("Open AudioSwitcher")
        {
            ShortcutKeyDisplayString = _config.ToggleWindowHotKey.IsEnabled ? _config.ToggleWindowHotKey.Format() : ""
        };
        openItem.Click += (_, _) => ShowFromTray();
        items.Add(openItem);

        if (_availableUpdate is { UpdateAvailable: true } upd)
        {
            var updateItem = new ToolStripMenuItem($"Update Available ({upd.LatestVersion})…")
            {
                ForeColor = Theme.Success
            };
            updateItem.Click += (_, _) => ShowUpdateDialog();
            items.Add(updateItem);
        }

        if (_config.Cards.Count > 0)
        {
            items.Add(new ToolStripSeparator());
            for (int i = 0; i < _config.Cards.Count; i++)
            {
                var c = _config.Cards[i];
                var mi = new ToolStripMenuItem(c.Name)
                {
                    Checked = _snap != null && ProfileLogic.CardIsActive(c, _snap),
                    Enabled = ProfileLogic.CardIsAvailable(c, _snap),
                    ShortcutKeyDisplayString = SlotFor(i) is string slot
                        ? $"{_config.CardHotKey.FormatModifiers()} + {slot}"
                        : ""
                };
                mi.Click += (_, _) => _ = ActivateCardAsync(c);
                items.Add(mi);
            }

            var cycleCardsItem = new ToolStripMenuItem("Cycle Cards")
            {
                ShortcutKeyDisplayString = _config.CardHotKey.IsEnabled ? _config.CardHotKey.Format() : ""
            };
            cycleCardsItem.Click += (_, _) => _ = CycleCardAsync();
            items.Add(cycleCardsItem);
        }

        items.Add(new ToolStripSeparator());
        items.Add(BuildDeviceSubMenu("Output Device", isOutput: true));
        items.Add(BuildDeviceSubMenu("Input Device", isOutput: false));

        items.Add(new ToolStripSeparator());
        var muteItem = new ToolStripMenuItem("Toggle Mic Mute")
        {
            Checked = _micMuted,
            ShortcutKeyDisplayString = IsMutePushMode
                ? (_config.MuteHotKey.IsPushKeyEnabled
                    ? $"{_config.MuteHotKey.Format(allowNoModifiers: true)} ({(_config.MicMuteMode == MicMuteMode.PushToTalk ? "PTT" : "PTM")})"
                    : "")
                : (_config.MuteHotKey.IsEnabled ? _config.MuteHotKey.Format() : "")
        };
        muteItem.Click += (_, _) => _ = ToggleMicMuteAsync();
        items.Add(muteItem);

        items.Add(BuildMicModeSubMenu());

        int effectiveLock = GetEffectiveMicLockTarget() ?? Math.Clamp(_config.MicVolumeLockPercent, 0, 100);
        var lockItem = new ToolStripMenuItem($"Lock Mic Volume ({effectiveLock}%)")
        {
            Checked = _config.MicVolumeLockEnabled
        };
        lockItem.Click += (_, _) =>
        {
            _config.MicVolumeLockEnabled = !_config.MicVolumeLockEnabled;
            Save();
            RefreshMicGuardControls();
            SyncMicVolumeLock(applyImmediately: true);
            UpdateNow();
            int nextPct = GetEffectiveMicLockTarget() ?? Math.Clamp(_config.MicVolumeLockPercent, 0, 100);
            SetStatus(_config.MicVolumeLockEnabled ? $"Mic volume locked at {nextPct}%" : "Mic volume lock disabled", false);
        };
        items.Add(lockItem);

        var voiceItem = new ToolStripMenuItem($"Voice Control ({_voiceStatusText})")
        {
            Checked = _config.VoiceControlEnabled
        };
        voiceItem.Click += (_, _) =>
        {
            _config.VoiceControlEnabled = !_config.VoiceControlEnabled;
            _updatingVoiceControls = true;
            if (_voiceToggle != null) _voiceToggle.Checked = _config.VoiceControlEnabled;
            _updatingVoiceControls = false;
            Save();
            SyncVoiceControl();
        };
        items.Add(voiceItem);

        items.Add("Exit", null, (_, _) => { _allowClose = true; Close(); });
    }

    private ToolStripMenuItem BuildMicModeSubMenu()
    {
        string currentLabel = _config.MicMuteMode switch
        {
            MicMuteMode.PushToMute => "Push-to-Mute",
            MicMuteMode.PushToTalk => "Push-to-Talk",
            _ => "Toggle"
        };
        var root = new ToolStripMenuItem($"Mic Mode ({currentLabel})");
        root.DropDown.Renderer = new DarkMenuRenderer();
        root.DropDown.BackColor = Theme.Paper;
        root.DropDown.ForeColor = Theme.Ink;
        root.DropDown.Font = Theme.Body;

        void AddMode(string text, MicMuteMode mode)
        {
            var item = new ToolStripMenuItem(text) { Checked = _config.MicMuteMode == mode };
            item.Click += (_, _) => SetMicMuteMode(mode, saveAndAnnounce: true);
            root.DropDownItems.Add(item);
        }

        AddMode("Toggle (press)", MicMuteMode.Toggle);
        AddMode("Push-to-Mute (hold to mute)", MicMuteMode.PushToMute);
        AddMode("Push-to-Talk (hold to speak)", MicMuteMode.PushToTalk);
        return root;
    }

    private ToolStripMenuItem BuildDeviceSubMenu(string label, bool isOutput)
    {
        var root = new ToolStripMenuItem(label);
        root.DropDown.Renderer = new DarkMenuRenderer();
        root.DropDown.BackColor = Theme.Paper;
        root.DropDown.ForeColor = Theme.Ink;
        root.DropDown.Font = Theme.Body;

        var names = isOutput ? _snap?.OutputNames : _snap?.InputNames;
        var currentDefault = isOutput ? _snap?.DefaultOut : _snap?.DefaultIn;

        if (names is { Count: > 0 })
        {
            foreach (var kv in names.OrderBy(kv => kv.Value, StringComparer.CurrentCultureIgnoreCase))
            {
                var id = kv.Key;
                var devName = kv.Value;
                var item = new ToolStripMenuItem(devName)
                {
                    Checked = currentDefault == id
                };
                item.Click += (_, _) => _ = SwitchSingleDeviceAsync(isOutput, id, devName);
                root.DropDownItems.Add(item);
            }

            root.DropDownItems.Add(new ToolStripSeparator());
            var hk = isOutput ? _config.OutputHotKey : _config.InputHotKey;
            var cycleItem = new ToolStripMenuItem(isOutput ? "Cycle Output" : "Cycle Input")
            {
                ShortcutKeyDisplayString = hk.IsEnabled ? hk.Format() : ""
            };
            cycleItem.Click += (_, _) =>
            {
                if (isOutput) _ = CycleOutputAsync();
                else _ = CycleInputAsync();
            };
            root.DropDownItems.Add(cycleItem);
        }
        else
        {
            root.DropDownItems.Add(new ToolStripMenuItem("No devices connected") { Enabled = false });
        }

        return root;
    }

    // =========================================================================================
    // Start with Windows
    // =========================================================================================

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegKey, false);
        return key?.GetValue(AppRegName) != null;
    }

    private void SetStartupSafe(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegKey, true);
            if (key == null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    key.SetValue(AppRegName, $"\"{exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(AppRegName, false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Failed to update Windows startup registry key", ex);
            SetStatus("Couldn't change the startup setting: " + ex.Message, true);
        }
    }
}