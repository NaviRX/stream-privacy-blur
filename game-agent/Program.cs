using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace StreamPrivacyBlur.Agent;

internal static class Program
{
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    private static void Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }

        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            int code = SelfTests.RunAll();
            Environment.Exit(code);
            return;
        }

        int applyIdx = Array.FindIndex(args, a => a.Equals("--apply-update", StringComparison.OrdinalIgnoreCase));
        if (applyIdx >= 0 && applyIdx + 1 < args.Length)
        {
            Environment.Exit(AutoUpdater.ApplySelfUpdate(args[applyIdx + 1]));
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            SetupWizardForm.RunUninstall();
            return;
        }

        bool forceSetup = args.Any(a => a.Equals("--setup", StringComparison.OrdinalIgnoreCase));
        bool forceAgent = args.Any(a => a.Equals("--agent", StringComparison.OrdinalIgnoreCase) ||
                                        a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
        bool hasLocalConfig = File.Exists(Path.Combine(AppContext.BaseDirectory, "config.json"));
        string exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        bool isSetupBinary = exeName.Contains("Setup", StringComparison.OrdinalIgnoreCase);

        if (forceSetup || (!forceAgent && (isSetupBinary || !hasLocalConfig)))
        {
            Application.Run(new SetupWizardForm());
            return;
        }

        using var mutex = new Mutex(true, "Local\\StreamPrivacyBlurAgent_Singleton", out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        bool forceTray = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        bool openSettingsOnStart = args.Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
        Application.Run(new BlurAgentApplicationContext(openSettingsOnStart, forceTray));
    }
}

internal sealed class BlurAgentApplicationContext : ApplicationContext
{
    private readonly string _baseDir;
    private readonly string _configPath;
    private readonly string _logPath;
    private readonly AgentConfig _config;
    private readonly LocalBrowserBridge _bridge;
    private readonly UdpBlurSender _sender;
    private readonly AsymmetricTimingBuffer _timing;
    private readonly EdgeUiaDetector _uia = new();
    private readonly SensitiveWindowDetector _windowDetector = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _wakeSignal = new(false);

    private readonly NotifyIcon _trayIcon;
    private readonly Icon _iconActive;
    private readonly Icon _iconOff;
    private readonly Icon _iconManual;
    private readonly ToolStripMenuItem _statusMenuItem;
    private readonly ToolStripMenuItem _masterToggleMenuItem;
    private readonly ToolStripMenuItem _onlyWhenLiveMenuItem;
    private readonly ToolStripMenuItem _manualBlurMenuItem;
    private readonly ToolStripMenuItem _autoStartMenuItem;
    private readonly ToolStripMenuItem _trayStartMenuItem;
    private readonly ToolStripMenuItem _monitorMenuRoot;
    private readonly HotkeyWindow _hotkeyWindow;
    private readonly FocusWinEventHook _focusHook;

    private SettingsForm? _settingsForm;
    private List<MonitorDescriptor> _monitors = [];
    private MonitorDescriptor? _selectedMonitor;
    private volatile bool _enabled = true;
    private volatile bool _manualFullBlur;
    private volatile int _activeRectCount;
    private volatile bool _lastBrowserForeground;
    private volatile string _lastReason = "대기 중";
    private long _testBlurUntilMs;
    private PixelRect? _calibrationRect;

    public BlurAgentApplicationContext(bool openSettingsOnStart, bool forceTray)
    {
        _baseDir = AppContext.BaseDirectory;
        _configPath = Path.Combine(_baseDir, "config.json");
        _logPath = Path.Combine(_baseDir, "agent.log");

        _config = AgentConfig.LoadOrCreate(_configPath);
        _enabled = _config.Enabled;
        _timing = new AsymmetricTimingBuffer(_config.VideoDelayMs, _config.LeadSafetyMs, _config.TrailSafetyMs);
        _sender = new UdpBlurSender(_config.EffectiveTargetHost, _config.StreamPcPort, _config.SecretToken);

        RefreshMonitors();

        _bridge = new LocalBrowserBridge(_config.LocalBridgePort, BuildHealthSnapshot, Log, SetMasterEnabled);
        _bridge.Start();

        _iconActive = CreateShieldIcon(Color.FromArgb(46, 160, 240));
        _iconOff = CreateShieldIcon(Color.FromArgb(120, 130, 145));
        _iconManual = CreateShieldIcon(Color.FromArgb(220, 38, 38));

        _statusMenuItem = new ToolStripMenuItem("상태: 초기화 중...") { Enabled = false };
        _masterToggleMenuItem = new ToolStripMenuItem("자동 블러 끄기 (현재 켜짐)  [Ctrl+Alt+Shift+P]", null, (_, _) => SetMasterEnabled(null)) { Checked = _enabled };
        _onlyWhenLiveMenuItem = new ToolStripMenuItem("방송 중일 때만 활성화 (비방 시 자동 꺼짐)", null, (_, _) => ToggleOnlyWhenLiveFromTray())
        {
            Checked = _config.OnlyWhenLive
        };
        _manualBlurMenuItem = new ToolStripMenuItem("긴급 전체 블러 토글  [Ctrl+Alt+Shift+B]", null, (_, _) => ToggleManualBlur());
        _autoStartMenuItem = new ToolStripMenuItem("Windows 시작 시 자동 실행", null, (_, _) => ToggleAutoStartFromTray())
        {
            Checked = StartupManager.IsAutoStartEnabled()
        };
        _trayStartMenuItem = new ToolStripMenuItem("시작 시 트레이로 조용히 실행", null, (_, _) => ToggleTrayStartFromTray())
        {
            Checked = _config.StartMinimizedToTray
        };
        _monitorMenuRoot = new ToolStripMenuItem("캡처 대상 모니터");

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_masterToggleMenuItem);
        menu.Items.Add(_onlyWhenLiveMenuItem);
        menu.Items.Add(new ToolStripMenuItem("설정 · 제외 목록 · 타이밍...", null, (_, _) => OpenSettings()));
        menu.Items.Add(_manualBlurMenuItem);
        menu.Items.Add(_monitorMenuRoot);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoStartMenuItem);
        menu.Items.Add(_trayStartMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("2초 테스트 블러 전송", null, (_, _) => TriggerTestBlur(2000)));
        menu.Items.Add(new ToolStripMenuItem($"업데이트 확인 (v{AutoUpdater.CurrentVersion})...", null, (_, _) => _ = CheckUpdateFromTrayAsync(interactive: true)));
        menu.Items.Add(new ToolStripMenuItem("모니터 목록 새로고침", null, (_, _) => RefreshMonitors()));
        menu.Items.Add(new ToolStripMenuItem("로그 파일 열기 (agent.log)", null, (_, _) => OpenFile(_logPath)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("완전 종료", null, (_, _) => ExitThread()));

        _trayIcon = new NotifyIcon
        {
            Icon = _enabled ? _iconActive : _iconOff,
            Text = "Stream Privacy Blur - 대기 중",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => OpenSettings();

        RebuildMonitorMenu();

        _hotkeyWindow = new HotkeyWindow(ToggleManualBlur, () => SetMasterEnabled(null));
        _hotkeyWindow.Register();

        // Low-latency WinEventHook wakes detection loop immediately (<2ms) on focus/foreground shifts
        _focusHook = new FocusWinEventHook(() => _wakeSignal.Set());
        _focusHook.Start();

        Log($"Agent v{AutoUpdater.CurrentVersion} started. Enabled={_enabled}, Mode={_config.Mode}, Target={_config.EffectiveTargetHost}:{_config.StreamPcPort}, " +
            $"Timing(D={_config.VideoDelayMs}ms, L={_config.LeadSafetyMs}ms, T={_config.TrailSafetyMs}ms), LocalBridge=127.0.0.1:{_config.LocalBridgePort}");
        foreach (var m in _monitors)
        {
            Log($"  Monitor: {m.GdiDeviceName} -> {m.DisplayLabel} (DPI={m.DpiScale:0.00})");
        }
        Log($"Selected capture monitor: {_selectedMonitor?.DisplayLabel ?? "NONE"}");

        var worker = new Thread(DetectionLoop)
        {
            IsBackground = true,
            Name = "SPB-DetectionLoop"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        _ = StartAutoUpdateLoopAsync(_cts.Token);

        if (openSettingsOnStart || (!forceTray && !_config.StartMinimizedToTray))
        {
            OpenSettings();
        }
    }

    private async Task StartAutoUpdateLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            while (!ct.IsCancellationRequested)
            {
                if (_config.AutoUpdateEnabled && !string.IsNullOrWhiteSpace(_config.UpdateManifestUrl))
                {
                    await CheckUpdateFromTrayAsync(interactive: false);
                }
                await Task.Delay(TimeSpan.FromHours(6), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task CheckUpdateFromTrayAsync(bool interactive)
    {
        var res = await AutoUpdater.CheckForUpdateAsync(_config.UpdateManifestUrl);
        if (res.UpdateAvailable)
        {
            Log($"Update available: {res.LatestVersion} (current {res.CurrentVersion})");
            if (interactive)
            {
                var ans = MessageBox.Show(
                    $"{res.Message}\n\n지금 다운로드하고 업데이트를 적용할까요?\n(방송 중이라면 종료 후 설정 창에서 적용하는 것을 권장합니다.)",
                    "새 버전 업데이트",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);
                if (ans == DialogResult.Yes)
                {
                    var (ok, msg) = await AutoUpdater.DownloadAndLaunchUpdateAsync(res, _baseDir);
                    if (!ok) MessageBox.Show(msg, "업데이트 오류", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else
            {
                _trayIcon.ShowBalloonTip(5000, "Stream Privacy Blur 업데이트", $"{res.Message}\n트레이 → 설정 → 자동 업데이트에서 적용할 수 있습니다.", ToolTipIcon.Info);
            }
        }
        else if (interactive)
        {
            MessageBox.Show(res.Message, "업데이트 확인", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void OpenSettings()
    {
        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            _settingsForm.Activate();
            return;
        }

        RefreshMonitors();
        _settingsForm = new SettingsForm(
            _config,
            _monitors,
            onSaved: ApplyConfigChanges,
            onToggleMaster: SetMasterEnabled,
            getMasterEnabled: () => _enabled,
            onSendTestBlur: TriggerTestBlur,
            onCalibrationRectChanged: r =>
            {
                _calibrationRect = r;
                _wakeSignal.Set();
            });
        _settingsForm.Show();
    }

    private void ApplyConfigChanges()
    {
        _config.Save(_configPath);
        _sender.UpdateTarget(_config.EffectiveTargetHost, _config.StreamPcPort, _config.SecretToken);
        _timing.UpdateTiming(_config.VideoDelayMs, _config.LeadSafetyMs, _config.TrailSafetyMs);
        RefreshMonitors();
        Log($"Config updated: Mode={_config.Mode}, Target={_config.EffectiveTargetHost}:{_config.StreamPcPort}, " +
            $"Timing(D={_config.VideoDelayMs}ms, L={_config.LeadSafetyMs}ms, T={_config.TrailSafetyMs}ms)");
        UpdateTrayUi();
    }

    private void TriggerTestBlur(int durationMs)
    {
        _testBlurUntilMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + durationMs;
        _wakeSignal.Set();
    }

    private void RefreshMonitors()
    {
        _monitors = DisplayTopology.EnumerateMonitors();
        _selectedMonitor = DisplayTopology.SelectCaptureMonitor(_monitors, _config.CaptureMonitor);
        if (_monitorMenuRoot != null)
        {
            if (_monitorMenuRoot.Owner?.InvokeRequired == true)
                _monitorMenuRoot.Owner.BeginInvoke(RebuildMonitorMenu);
            else
                RebuildMonitorMenu();
        }
    }

    private void RebuildMonitorMenu()
    {
        _monitorMenuRoot.DropDownItems.Clear();

        var autoItem = new ToolStripMenuItem("자동 감지 (권장)")
        {
            Checked = _config.CaptureMonitor.Equals("auto", StringComparison.OrdinalIgnoreCase)
        };
        autoItem.Click += (_, _) =>
        {
            _config.CaptureMonitor = "auto";
            ApplyConfigChanges();
        };
        _monitorMenuRoot.DropDownItems.Add(autoItem);
        _monitorMenuRoot.DropDownItems.Add(new ToolStripSeparator());

        foreach (var m in _monitors)
        {
            string gdi = m.GdiDeviceName;
            var item = new ToolStripMenuItem(m.DisplayLabel)
            {
                Checked = !_config.CaptureMonitor.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
                          _selectedMonitor?.GdiDeviceName.Equals(gdi, StringComparison.OrdinalIgnoreCase) == true
            };
            item.Click += (_, _) =>
            {
                _config.CaptureMonitor = gdi;
                ApplyConfigChanges();
            };
            _monitorMenuRoot.DropDownItems.Add(item);
        }
    }

    private bool SetMasterEnabled(bool? desired)
    {
        bool next = desired ?? !_enabled;
        _enabled = next;
        _config.Enabled = next;
        _config.Save(_configPath);
        if (!next)
        {
            _timing.Clear();
            _sender.SendClearImmediate();
            Log("Auto blur turned OFF.");
        }
        else
        {
            _wakeSignal.Set();
            Log("Auto blur turned ON.");
        }
        UpdateTrayUi();
        _settingsForm?.RefreshMasterToggleVisual();
        return next;
    }

    private void ToggleOnlyWhenLiveFromTray()
    {
        bool next = !_onlyWhenLiveMenuItem.Checked;
        _config.OnlyWhenLive = next;
        _config.Save(_configPath);
        _onlyWhenLiveMenuItem.Checked = next;
        _wakeSignal.Set();
        Log($"Only-when-live mode toggled: {next}");
        UpdateTrayUi();
    }

    private void ToggleAutoStartFromTray()
    {
        bool next = !_autoStartMenuItem.Checked;
        _config.StartWithWindows = next;
        StartupManager.SetAutoStart(next, _config.StartMinimizedToTray);
        _config.Save(_configPath);
        _autoStartMenuItem.Checked = next;
        Log($"Start with Windows toggled: {next}");
    }

    private void ToggleTrayStartFromTray()
    {
        bool next = !_trayStartMenuItem.Checked;
        _config.StartMinimizedToTray = next;
        if (_config.StartWithWindows || StartupManager.IsAutoStartEnabled())
            StartupManager.SetAutoStart(true, next);
        _config.Save(_configPath);
        _trayStartMenuItem.Checked = next;
        Log($"Start minimized to tray toggled: {next}");
    }

    private void ToggleManualBlur()
    {
        _manualFullBlur = !_manualFullBlur;
        _manualBlurMenuItem.Checked = _manualFullBlur;
        _wakeSignal.Set();
        Log($"Manual full blur toggled: {_manualFullBlur}");
        UpdateTrayUi();
    }

    private void DetectionLoop()
    {
        long lastMonitorCheckMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long lastWindowScanMs = 0;
        long lastUiUpdateMs = 0;
        List<SensitiveWindowMatch> cachedWindowMatches = [];

        while (!_cts.IsCancellationRequested)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            try
            {
                if (nowMs - lastMonitorCheckMs > 15000)
                {
                    lastMonitorCheckMs = nowMs;
                    var latestMons = DisplayTopology.EnumerateMonitors();
                    if (latestMons.Count > 0)
                    {
                        _monitors = latestMons;
                        _selectedMonitor = DisplayTopology.SelectCaptureMonitor(_monitors, _config.CaptureMonitor);
                    }
                }

                var obsLive = _sender.GetLiveStatus(nowMs);
                bool isLiveActive = obsLive.IsStreaming || (_config.IncludeRecordingInLive && obsLive.IsRecording);
                bool suppressedByOffline = _config.OnlyWhenLive && (!obsLive.ObsConnected || !isLiveActive);

                int policyFlags = 8 | (_config.OnlyWhenLive ? 16 : 0) | (_config.IncludeRecordingInLive ? 32 : 0);

                var rawNormRects = new List<NormRect>();
                int flags = policyFlags;
                bool bypassDelay = false;
                string reason = suppressedByOffline
                    ? (obsLive.ObsConnected ? "비방 중 (자동 꺼짐)" : "OBS 대기 중 (비방)")
                    : "대기 중";

                if (_manualFullBlur)
                {
                    rawNormRects.Add(new NormRect(0.0, 0.0, 1.0, 1.0));
                    flags = policyFlags | 1 | 2; // strong blur + force offline
                    bypassDelay = true;
                    reason = "수동 전체 블러";
                }
                else if (nowMs < _testBlurUntilMs)
                {
                    rawNormRects.Add(new NormRect(0.08, 0.03, 0.68, 0.34));
                    flags = policyFlags | 2; // force offline for testing
                    bypassDelay = true;
                    reason = "테스트 블러 전송 중";
                }
                else if (_calibrationRect.HasValue && _selectedMonitor != null)
                {
                    var nr = BlurMath.ClipAndNormalize(_calibrationRect.Value, _selectedMonitor.Bounds, 6);
                    if (nr.HasValue)
                    {
                        rawNormRects.Add(nr.Value);
                        flags = policyFlags | 2; // force offline for timing calibration
                        reason = "타이밍 캘리브레이션";
                    }
                }
                else if (_enabled && !suppressedByOffline && _selectedMonitor != null)
                {
                    PixelRect monBounds = _selectedMonitor.Bounds;

                    // 1) Visible sensitive windows in Z-order (KakaoTalk, Discord DM, Toasts, Password Managers, background Studio/Mail)
                    if (nowMs - lastWindowScanMs >= 40)
                    {
                        lastWindowScanMs = nowMs;
                        cachedWindowMatches = _windowDetector.ScanVisibleSensitiveWindows(_config, monBounds);
                    }
                    foreach (var m in cachedWindowMatches)
                    {
                        var nr = BlurMath.ClipAndNormalize(m.Rect, monBounds, 4 * _selectedMonitor.DpiScale);
                        if (nr.HasValue)
                        {
                            rawNormRects.Add(nr.Value);
                            flags |= 1;
                            if (reason == "대기 중") reason = m.Reason;
                        }
                    }

                    // 2) Foreground browser address bar, search dropdowns, studio controls, payment forms
                    bool extActive = _bridge.IsExtensionRecentlyActive(nowMs);
                    var uia = _uia.Detect(_config, extActive);
                    _lastBrowserForeground = uia.IsBrowserForeground;

                    if (uia.IsBrowserForeground && !SensitiveWindowDetector.IsExcludedWindow(uia.BrowserProcessName, uia.WindowTitle, _config))
                    {
                        var (extState, extFresh) = _bridge.GetLatestState(nowMs);

                        bool isSensitive = uia.SensitivePageDetected ||
                            (_config.SensitivePagesEnabled && extFresh && extState.SensitivePage);

                        if (isSensitive)
                        {
                            var nr = BlurMath.ClipAndNormalize(uia.BrowserWindowRect, monBounds, 4);
                            if (nr.HasValue)
                            {
                                rawNormRects.Add(nr.Value);
                                flags |= 1;
                                reason = !string.IsNullOrEmpty(extState.Site) ? extState.Site : "브라우저 민감 페이지";
                            }
                        }
                        else
                        {
                            if (uia.AddressBarFocused && uia.AddressBarRects.Count > 0)
                            {
                                foreach (var r in uia.AddressBarRects)
                                {
                                    var nr = BlurMath.ClipAndNormalize(r, monBounds, _config.AddressBarPaddingPx * _selectedMonitor.DpiScale);
                                    if (nr.HasValue) rawNormRects.Add(nr.Value);
                                }
                                if (rawNormRects.Count > 0)
                                    reason = "주소창/URL 기록";
                            }

                            if (_config.WebSearchEnabled && extFresh && extState.Rects.Count > 0 && uia.RenderViewportRect.IsValid)
                            {
                                int before = rawNormRects.Count;
                                foreach (var dto in extState.Rects)
                                {
                                    var css = new CssRect(dto.Left, dto.Top, dto.Right, dto.Bottom);
                                    var px = BlurMath.MapViewportCssRectToPixels(css, extState.ViewportWidth, extState.ViewportHeight, uia.RenderViewportRect);
                                    if (px.HasValue)
                                    {
                                        var nr = BlurMath.ClipAndNormalize(px.Value, monBounds, _config.WebRectPaddingPx * _selectedMonitor.DpiScale);
                                        if (nr.HasValue) rawNormRects.Add(nr.Value);
                                    }
                                }
                                if (rawNormRects.Count > before)
                                {
                                    reason = string.IsNullOrEmpty(extState.Site) ? "웹 검색기록" : extState.Site;
                                }
                            }
                            else if (_config.WebSearchEnabled && !extActive && uia.FallbackWebSearchFocused)
                            {
                                foreach (var r in uia.FallbackWebRects)
                                {
                                    var nr = BlurMath.ClipAndNormalize(r, monBounds, _config.WebRectPaddingPx * _selectedMonitor.DpiScale);
                                    if (nr.HasValue) rawNormRects.Add(nr.Value);
                                }
                                if (rawNormRects.Count > 0)
                                    reason = "웹 검색창 (기본 감지)";
                            }
                        }
                    }
                }

                var merged = BlurMath.MergeOverlappingRects(rawNormRects, maxCount: 8);
                var (effectiveRects, effectiveFlags) = _timing.Step(merged, flags, nowMs, bypassDelay);

                _sender.TickSend(effectiveRects, effectiveFlags, nowMs);
                _activeRectCount = effectiveRects.Count;
                _lastReason = effectiveRects.Count > 0 ? reason : (!_enabled ? "꺼짐 (OFF)" : reason);

                if (nowMs - lastUiUpdateMs > 350)
                {
                    lastUiUpdateMs = nowMs;
                    UpdateTrayUi();
                }
            }
            catch (Exception ex)
            {
                Log($"Loop error: {ex.Message}");
            }

            _wakeSignal.WaitOne(Math.Clamp(_config.PollIntervalMs, 10, 80));
        }
    }

    private void UpdateTrayUi()
    {
        if (_trayIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            try { _trayIcon.ContextMenuStrip.BeginInvoke(UpdateTrayUi); } catch { }
            return;
        }

        string modeTag = _config.Mode.Equals("SinglePc", StringComparison.OrdinalIgnoreCase) ? "원컴" : "투컴";
        string extTag = _bridge.IsExtensionRecentlyActive(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            ? "확장 연결됨"
            : "확장 대기중";

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var obsLive = _sender.GetLiveStatus(nowMs);
        bool isLiveActive = obsLive.IsStreaming || (_config.IncludeRecordingInLive && obsLive.IsRecording);
        string liveTag = !obsLive.ObsConnected ? "OBS 미연결"
            : (obsLive.IsStreaming ? "LIVE" : (obsLive.IsRecording ? "REC" : "비방 대기"));

        _masterToggleMenuItem.Checked = _enabled;
        _masterToggleMenuItem.Text = _enabled
            ? "자동 블러 끄기 (현재 켜짐)  [Ctrl+Alt+Shift+P]"
            : "자동 블러 켜기 (현재 꺼짐)  [Ctrl+Alt+Shift+P]";
        _onlyWhenLiveMenuItem.Checked = _config.OnlyWhenLive;
        _autoStartMenuItem.Checked = StartupManager.IsAutoStartEnabled();
        _trayStartMenuItem.Checked = _config.StartMinimizedToTray;

        bool standbyOffline = _config.OnlyWhenLive && (!obsLive.ObsConnected || !isLiveActive);
        _trayIcon.Icon = _manualFullBlur ? _iconManual : ((_enabled && !standbyOffline) ? _iconActive : _iconOff);

        _statusMenuItem.Text = $"[{modeTag}·{liveTag}] {_lastReason} | 블러 {_activeRectCount}개 | {extTag}";
        string tip = $"Stream Privacy Blur ({liveTag}) - {_lastReason}";
        _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private object BuildHealthSnapshot()
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var obsLive = _sender.GetLiveStatus(nowMs);
        return new
        {
            ok = true,
            version = AutoUpdater.CurrentVersion,
            mode = _config.Mode,
            enabled = _enabled,
            paused = !_enabled,
            onlyWhenLive = _config.OnlyWhenLive,
            obsConnected = obsLive.ObsConnected,
            obsStreaming = obsLive.IsStreaming,
            obsRecording = obsLive.IsRecording,
            obsDetectedGpuDelayMs = obsLive.DetectedGpuDelayMs,
            manualFullBlur = _manualFullBlur,
            browserForeground = _lastBrowserForeground,
            extensionConnected = _bridge.IsExtensionRecentlyActive(nowMs),
            activeRectCount = _activeRectCount,
            reason = _lastReason,
            streamTarget = $"{_config.EffectiveTargetHost}:{_config.StreamPcPort}",
            timing = new
            {
                videoDelayMs = _config.VideoDelayMs,
                leadSafetyMs = _config.LeadSafetyMs,
                trailSafetyMs = _config.TrailSafetyMs,
                onsetDelayMs = _timing.OnsetDelayMs,
                releaseDelayMs = _timing.ReleaseDelayMs
            },
            udpPacketsSent = _sender.TotalSentPackets,
            captureMonitor = _selectedMonitor?.DisplayLabel ?? "none",
            monitors = _monitors.Select(m => new
            {
                gdi = m.GdiDeviceName,
                label = m.DisplayLabel,
                primary = m.IsPrimary,
                dpi = m.DpiScale,
                bounds = new { m.Bounds.Left, m.Bounds.Top, m.Bounds.Right, m.Bounds.Bottom }
            })
        };
    }

    private void Log(string msg)
    {
        try
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}{Environment.NewLine}";
            File.AppendAllText(_logPath, line);
        }
        catch { }
    }

    private static void OpenFile(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    private static Icon CreateShieldIcon(Color fill)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var path = new GraphicsPath();
            path.AddPolygon(new[]
            {
                new Point(16, 2),
                new Point(28, 7),
                new Point(26, 20),
                new Point(16, 30),
                new Point(6, 20),
                new Point(4, 7)
            });
            using var brush = new SolidBrush(fill);
            using var pen = new Pen(Color.White, 2f);
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void ExitThreadCore()
    {
        _cts.Cancel();
        _wakeSignal.Set();
        _focusHook.Dispose();
        _hotkeyWindow.Dispose();
        _bridge.Dispose();
        _sender.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _iconActive.Dispose();
        _iconOff.Dispose();
        _iconManual.Dispose();
        Log("Agent exited cleanly.");
        base.ExitThreadCore();
    }
}

internal sealed class FocusWinEventHook : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_OBJECT_FOCUS = 0x8005;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private readonly Action _onEvent;
    private readonly WinEventDelegate _proc;
    private IntPtr _hookFg;
    private IntPtr _hookFocus;

    public FocusWinEventHook(Action onEvent)
    {
        _onEvent = onEvent;
        _proc = (_, _, _, _, _, _, _) => _onEvent();
    }

    public void Start()
    {
        _hookFg = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _hookFocus = SetWinEventHook(EVENT_OBJECT_FOCUS, EVENT_OBJECT_FOCUS, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    public void Dispose()
    {
        if (_hookFg != IntPtr.Zero) { UnhookWinEvent(_hookFg); _hookFg = IntPtr.Zero; }
        if (_hookFocus != IntPtr.Zero) { UnhookWinEvent(_hookFocus); _hookFocus = IntPtr.Zero; }
    }
}

internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const int HOTKEY_MANUAL_BLUR = 0x5350;
    private const int HOTKEY_MASTER_TOGGLE = 0x5351;
    private readonly Action _onManualBlur;
    private readonly Action _onMasterToggle;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public HotkeyWindow(Action onManualBlur, Action onMasterToggle)
    {
        _onManualBlur = onManualBlur;
        _onMasterToggle = onMasterToggle;
        CreateHandle(new CreateParams());
    }

    public void Register()
    {
        RegisterHotKey(Handle, HOTKEY_MANUAL_BLUR, MOD_CONTROL | MOD_ALT | MOD_SHIFT, (uint)Keys.B);
        RegisterHotKey(Handle, HOTKEY_MASTER_TOGGLE, MOD_CONTROL | MOD_ALT | MOD_SHIFT, (uint)Keys.P);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HOTKEY_MANUAL_BLUR) _onManualBlur();
            else if (id == HOTKEY_MASTER_TOGGLE) _onMasterToggle();
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        try { UnregisterHotKey(Handle, HOTKEY_MANUAL_BLUR); } catch { }
        try { UnregisterHotKey(Handle, HOTKEY_MASTER_TOGGLE); } catch { }
        DestroyHandle();
    }
}

internal static class SelfTests
{
    public static int RunAll()
    {
        var mon = new PixelRect(0, 0, 3840, 2160);

        if (BlurMath.ClipAndNormalize(new PixelRect(-1920, 0, -100, 500), mon, 10) != null)
            return Fail("Off-monitor rect should be clipped out");

        var partial = BlurMath.ClipAndNormalize(new PixelRect(-50, 100, 384, 316), mon, 0);
        if (partial == null || Math.Abs(partial.Value.X0 - 0.0) > 1e-6 || Math.Abs(partial.Value.X1 - 0.1) > 1e-6)
            return Fail("Partial clipping math mismatch");

        var renderHost = new PixelRect(100, 120, 2020, 1200);
        var mapped = BlurMath.MapViewportCssRectToPixels(new CssRect(100, 50, 500, 250), 1000, 500, renderHost);
        if (mapped == null || Math.Abs(mapped.Value.Left - 292) > 0.1 || Math.Abs(mapped.Value.Top - 228) > 0.1)
            return Fail("Viewport CSS mapping mismatch");

        var merged = BlurMath.MergeOverlappingRects(new[]
        {
            new NormRect(0.10, 0.05, 0.50, 0.09),
            new NormRect(0.10, 0.092, 0.50, 0.35)
        });
        if (merged.Count != 1 || Math.Abs(merged[0].Y0 - 0.05) > 1e-6 || Math.Abs(merged[0].Y1 - 0.35) > 1e-6)
            return Fail("Adjacent rects should merge");

        // Timing Test A: 1PC (no render delay: D=20, L=35, T=70 -> onset=0ms, release=90ms)
        var t1pc = new AsymmetricTimingBuffer(20, 35, 70);
        var rA = new[] { new NormRect(0.1, 0.1, 0.4, 0.3) };
        if (t1pc.Step(rA, 0, 1000).Rects.Count != 1) return Fail("1PC should turn ON immediately (0ms)");
        // Close at t=1010 -> should stay active through 1095ms and release after 1100ms
        if (t1pc.Step(Array.Empty<NormRect>(), 0, 1010).Rects.Count != 1) return Fail("1PC should hold immediately on close");
        if (t1pc.Step(Array.Empty<NormRect>(), 0, 1095).Rects.Count != 1) return Fail("1PC should hold at close+85ms");
        if (t1pc.Step(Array.Empty<NormRect>(), 0, 1105).Rects.Count != 0) return Fail("1PC should release at close+95ms");

        // Timing Test B: 2PC with Render Delay (D=220, L=35, T=90 -> onset=185ms, release=310ms)
        var t2pc = new AsymmetricTimingBuffer(220, 35, 90);
        t2pc.Step(Array.Empty<NormRect>(), 0, 900);
        if (t2pc.Step(rA, 0, 1000).Rects.Count != 0) return Fail("2PC delayed should wait until onset (185ms)");
        if (t2pc.Step(rA, 0, 1180).Rects.Count != 0) return Fail("2PC delayed should still wait at 180ms");
        if (t2pc.Step(rA, 0, 1186).Rects.Count != 1) return Fail("2PC delayed should turn ON at 186ms (34ms before 220ms video)");
        // Close at t=1500 -> should stay active through 1805ms and release after 1810ms
        if (t2pc.Step(Array.Empty<NormRect>(), 0, 1500).Rects.Count != 1) return Fail("2PC should stay ON at close time");
        if (t2pc.Step(Array.Empty<NormRect>(), 0, 1800).Rects.Count != 1) return Fail("2PC should stay ON at close+300ms");
        if (t2pc.Step(Array.Empty<NormRect>(), 0, 1815).Rects.Count != 0) return Fail("2PC should release at close+315ms");

        string pkt = BlurMath.SerializePacket("tok123", 42, 1, new[] { new NormRect(0.1, 0.2, 0.3, 0.4) });
        if (pkt != "SPB1|tok123|42|1|1|0.1000,0.2000,0.3000,0.4000")
            return Fail("Packet serialization mismatch: " + pkt);

        // Installer & OBS Scene Patcher end-to-end test in temp directory (no real OBS touched)
        string tmpDir = Path.Combine(Path.GetTempPath(), "spb_selftest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpDir, "obs", "basic", "scenes"));
            File.WriteAllText(Path.Combine(tmpDir, "obs", "user.ini"), "SceneCollectionFile=test_scene.json\n");
            string sampleScene = """
            {
              "DesktopAudioDevice1": { "name": "데스크톱 오디오", "id": "wasapi_output_capture", "sync": 50000000 },
              "AuxAudioDevice1": { "name": "마이크/보조", "id": "wasapi_input_capture", "sync": -20000000 },
              "modules": { "scripts-tool": [] },
              "sources": [
                {
                  "name": "DisplayCapture",
                  "id": "monitor_capture",
                  "filters": []
                },
                {
                  "name": "SceneMic",
                  "id": "wasapi_input_capture",
                  "mixers": 255,
                  "sync": 10000000
                },
                {
                  "name": "CaptureCard4K",
                  "id": "dshow_input",
                  "mixers": 197,
                  "sync": 133000000,
                  "filters": [
                    { "name": "렌더링 지연", "id": "gpu_delay", "enabled": true, "settings": { "delay_ms": 185 } }
                  ]
                }
              ]
            }
            """;
            string obsTmpRoot = Path.Combine(tmpDir, "obs");
            string scenePath = Path.Combine(obsTmpRoot, "basic", "scenes", "test_scene.json");
            File.WriteAllText(scenePath, sampleScene);

            var scenes = ObsScenePatcher.DiscoverSceneCollections(obsTmpRoot);
            if (scenes.Count != 1 || !scenes[0].IsActiveCollection || scenes[0].VideoSources.Count != 2)
                return Fail("OBS scene discovery failed");
            var cap4k = scenes[0].VideoSources.First(s => s.Name == "CaptureCard4K");
            if (cap4k.ExistingGpuDelayMs != 185)
                return Fail("OBS gpu_delay auto-detection failed");

            // Extract embedded assets (Lua + browser extension + icons + geo_spoof)
            EmbeddedAssets.ExtractExtension(Path.Combine(tmpDir, "install"));
            string luaOut = EmbeddedAssets.ExtractObsLuaScript(Path.Combine(obsTmpRoot, "scripts", "stream-privacy-blur"), "testtoken123");
            if (!File.Exists(luaOut) ||
                !File.Exists(Path.Combine(tmpDir, "install", "edge-extension", "manifest.json")) ||
                !File.Exists(Path.Combine(tmpDir, "install", "edge-extension", "geo_spoof.js")) ||
                !File.Exists(Path.Combine(tmpDir, "install", "edge-extension", "icons", "icon128.png")))
                return Fail("Embedded asset extraction failed");

            // Patch 1PC scene with +80ms Render Delay + Audio Sync delta
            var (ok, msg, bak) = ObsScenePatcher.PatchSceneCollection(scenePath, "DisplayCapture", luaOut, 19847, singlePcSyncDeltaMs: 80, obsRootOverride: obsTmpRoot);
            if (!ok || !File.Exists(bak))
                return Fail("OBS 1PC scene patch failed: " + msg);

            using (var doc1 = System.Text.Json.JsonDocument.Parse(File.ReadAllText(scenePath)))
            {
                if (doc1.RootElement.GetProperty("DesktopAudioDevice1").GetProperty("sync").GetInt64() != 130_000_000L)
                    return Fail("1PC +80ms global DesktopAudioDevice1 sync delta mismatch");
                if (doc1.RootElement.GetProperty("AuxAudioDevice1").GetProperty("sync").GetInt64() != 60_000_000L)
                    return Fail("1PC +80ms global AuxAudioDevice1 sync delta mismatch");
                var mic1 = doc1.RootElement.GetProperty("sources").EnumerateArray().First(e => e.GetProperty("name").GetString() == "SceneMic");
                if (mic1.GetProperty("sync").GetInt64() != 90_000_000L)
                    return Fail("1PC +80ms scene audio sync delta mismatch");
                var disp1 = doc1.RootElement.GetProperty("sources").EnumerateArray().First(e => e.GetProperty("name").GetString() == "DisplayCapture");
                var fIds = disp1.GetProperty("filters").EnumerateArray().Select(f => f.GetProperty("id").GetString()).ToArray();
                if (fIds.Length != 2 || fIds[0] != "gpu_delay" || fIds[1] != "stream_privacy_blur_filter")
                    return Fail("1PC filter order should be gpu_delay -> stream_privacy_blur_filter");
            }

            // Re-run patch with +100ms -> must NOT double-shift (50+100=150ms, -20+100=80ms, 10+100=110ms)
            var (ok2, msg2, _) = ObsScenePatcher.PatchSceneCollection(scenePath, "DisplayCapture", luaOut, 19847, singlePcSyncDeltaMs: 100, obsRootOverride: obsTmpRoot);
            if (!ok2) return Fail("OBS 1PC re-patch failed: " + msg2);
            using (var doc2 = System.Text.Json.JsonDocument.Parse(File.ReadAllText(scenePath)))
            {
                if (doc2.RootElement.GetProperty("DesktopAudioDevice1").GetProperty("sync").GetInt64() != 150_000_000L)
                    return Fail("Re-patch caused double audio sync shift!");
                if (doc2.RootElement.GetProperty("AuxAudioDevice1").GetProperty("sync").GetInt64() != 80_000_000L)
                    return Fail("Re-patch AuxAudioDevice1 sync mismatch");
            }

            // Remove via uninstaller routine -> must revert audio sync back to exact original values!
            int removed = ObsScenePatcher.RemoveFromAllScenes(obsTmpRoot);
            if (removed != 1) return Fail("Uninstall scene cleanup failed");
            using (var doc3 = System.Text.Json.JsonDocument.Parse(File.ReadAllText(scenePath)))
            {
                if (doc3.RootElement.GetProperty("DesktopAudioDevice1").GetProperty("sync").GetInt64() != 50_000_000L)
                    return Fail("Uninstall did not restore original DesktopAudioDevice1 sync!");
                if (doc3.RootElement.GetProperty("AuxAudioDevice1").GetProperty("sync").GetInt64() != -20_000_000L)
                    return Fail("Uninstall did not restore original AuxAudioDevice1 sync!");
                var mic3 = doc3.RootElement.GetProperty("sources").EnumerateArray().First(e => e.GetProperty("name").GetString() == "SceneMic");
                if (mic3.GetProperty("sync").GetInt64() != 10_000_000L)
                    return Fail("Uninstall did not restore original SceneMic sync!");
                var disp3 = doc3.RootElement.GetProperty("sources").EnumerateArray().First(e => e.GetProperty("name").GetString() == "DisplayCapture");
                if (disp3.GetProperty("filters").GetArrayLength() != 0)
                    return Fail("Uninstall did not remove SPB delay and blur filters!");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // Sensitive Window Detector tests (KakaoTalk, Discord DM vs Server, Toast, Occlusion)
        var testCfg = new AgentConfig { CustomBlurProcesses = ["MyBankApp"], CustomBlurTitleKeywords = ["정산표"] };
        var kakaoRect = new PixelRect(2800, 100, 3500, 900);
        if (!SensitiveWindowDetector.ClassifyWindow("KakaoTalk", "EVA_Window_Dblclk", "카카오톡", kakaoRect, mon, testCfg).Matched)
            return Fail("KakaoTalk should be classified as sensitive");
        if (!SensitiveWindowDetector.ClassifyWindow("Discord", "Chrome_WidgetWin_1", "@친구 - Discord", kakaoRect, mon, testCfg).Matched)
            return Fail("Discord DM should be classified as sensitive");
        if (SensitiveWindowDetector.ClassifyWindow("Discord", "Chrome_WidgetWin_1", "#일반 - 게임서버 - Discord", kakaoRect, mon, testCfg).Matched)
            return Fail("Discord public server channel should NOT be blurred when BlurAllDiscord=false");
        var toastRect = new PixelRect(3440, 1880, 3820, 2080);
        if (!SensitiveWindowDetector.ClassifyWindow("ShellExperienceHost", "Windows.UI.Core.CoreWindow", "새 알림", toastRect, mon, testCfg).Matched)
            return Fail("Windows toast notification should be classified as sensitive");
        if (!SensitiveWindowDetector.ClassifyWindow("msedge", "Chrome_WidgetWin_1", "치지직 스튜디오 - Microsoft Edge", kakaoRect, mon, testCfg).Matched)
            return Fail("Background Chzzk Studio browser window should be classified as sensitive");
        if (!SensitiveWindowDetector.ClassifyWindow("MyBankApp", "Main", "홈", kakaoRect, mon, testCfg).Matched)
            return Fail("Custom process rule should match");
        if (!SensitiveWindowDetector.ClassifyWindow("EXCEL", "XLMAIN", "2026 정산표.xlsx", kakaoRect, mon, testCfg).Matched)
            return Fail("Custom title keyword rule should match");

        // Exclusion (whitelist) tests - must override built-in rules
        var exclCfg = new AgentConfig
        {
            ExcludedProcesses = ["KakaoTalk"],
            ExcludedTitleKeywords = ["방송용"]
        };
        if (SensitiveWindowDetector.ClassifyWindow("KakaoTalk", "EVA_Window_Dblclk", "카카오톡", kakaoRect, mon, exclCfg).Matched)
            return Fail("Excluded process KakaoTalk should NOT be blurred");
        if (SensitiveWindowDetector.ClassifyWindow("Discord", "Chrome_WidgetWin_1", "@방송용 공지 - Discord", kakaoRect, mon, exclCfg).Matched)
            return Fail("Excluded title keyword should override Discord DM blur");

        // Occlusion check: fullscreen game covering KakaoTalk -> occluded=true; partial cover -> occluded=false
        if (!SensitiveWindowDetector.IsFullyOccluded(kakaoRect, [new PixelRect(0, 0, 3840, 2160)]))
            return Fail("Fullscreen occluder should hide KakaoTalk");
        if (SensitiveWindowDetector.IsFullyOccluded(kakaoRect, [new PixelRect(0, 0, 3100, 2160)]))
            return Fail("Partially visible KakaoTalk should NOT be treated as occluded");

        // AutoUpdater parser & SemVer comparison tests
        if (!AutoUpdater.IsNewerVersion("v2.2.0", "2.1.0") || AutoUpdater.IsNewerVersion("2.1.0", "2.1.0"))
            return Fail("SemVer comparison failed");
        var ghRes = AutoUpdater.ParseManifestJson("""
            {
              "tag_name": "v2.2.0",
              "body": "New features",
              "assets": [
                { "name": "StreamPrivacyBlur-Setup.exe", "browser_download_url": "https://example.com/StreamPrivacyBlur-Setup.exe" }
              ]
            }
            """, "2.1.0");
        if (!ghRes.UpdateAvailable || ghRes.LatestVersion != "v2.2.0")
            return Fail("GitHub release manifest parse failed");
        var customRes = AutoUpdater.ParseManifestJson("""
            { "version": "2.3.0", "downloadUrl": "https://example.com/setup.exe", "sha256": "abcd" }
            """, "2.1.0");
        if (!customRes.UpdateAvailable || customRes.ExpectedSha256 != "abcd")
            return Fail("Custom update manifest parse failed");

        Console.WriteLine("ALL_SELF_TESTS_PASSED");
        return 0;
    }

    private static int Fail(string msg)
    {
        Console.Error.WriteLine("SELF_TEST_FAILED: " + msg);
        return 1;
    }
}
