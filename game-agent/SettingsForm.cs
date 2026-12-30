using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace StreamPrivacyBlur.Agent;

public static class StartupManager
{
    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "StreamPrivacyBlur";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enabled, bool startMinimizedToTray, string? exePathOverride = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegKey);
            if (key == null) return;

            if (enabled)
            {
                string exe = exePathOverride ?? Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrWhiteSpace(exe)) return;
                string args = startMinimizedToTray ? "--agent --tray" : "--agent";
                key.SetValue(ValueName, $"\"{exe}\" {args}");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}

public sealed class SettingsForm : Form
{
    private readonly AgentConfig _config;
    private readonly IReadOnlyList<MonitorDescriptor> _monitors;
    private readonly Action _onSaved;
    private readonly Func<bool?, bool> _onToggleMaster;
    private readonly Func<bool> _getMasterEnabled;
    private readonly Action<int> _onSendTestBlur;
    private readonly Action<PixelRect?> _onCalibrationRectChanged;

    // Master ON/OFF toggle banner
    private readonly Button _btnMasterToggle;

    // Tab 1: Connection, Timing & Startup/Tray
    private readonly RadioButton _rbSinglePc;
    private readonly RadioButton _rbDualPc;
    private readonly TextBox _txtHost;
    private readonly NumericUpDown _numPort;
    private readonly TextBox _txtToken;
    private readonly ComboBox _cmbMonitor;
    private readonly TrackBar _tbVideoDelay;
    private readonly TrackBar _tbLeadSafety;
    private readonly TrackBar _tbTrailSafety;
    private readonly Label _lblVideoDelay;
    private readonly Label _lblLeadSafety;
    private readonly Label _lblTrailSafety;
    private readonly Label _lblTimingSummary;
    private readonly CheckBox _chkStartWithWindows;
    private readonly CheckBox _chkStartMinimizedToTray;
    private readonly CheckBox _chkOnlyWhenLive;
    private readonly CheckBox _chkIncludeRecording;

    // Tab 2: Protection Rules & Exclusions
    private readonly CheckBox _chkAddrBar;
    private readonly CheckBox _chkWebSearch;
    private readonly CheckBox _chkSensitivePages;
    private readonly CheckBox _chkStudioDashboard;
    private readonly CheckBox _chkWebMail;
    private readonly CheckBox _chkMessengers;
    private readonly CheckBox _chkBlurAllDiscord;
    private readonly CheckBox _chkToastNotifications;
    private readonly CheckBox _chkSensitiveApps;
    private readonly TextBox _txtCustomProcs;
    private readonly TextBox _txtCustomTitles;
    private readonly TextBox _txtExcludedProcs;
    private readonly TextBox _txtExcludedTitles;

    // Tab 3: Auto-Update
    private readonly CheckBox _chkAutoUpdate;
    private readonly TextBox _txtUpdateUrl;
    private readonly Label _lblUpdateStatus;
    private readonly Button _btnCheckUpdate;
    private readonly Button _btnApplyUpdate;
    private UpdateCheckResult? _latestUpdateResult;

    private CalibrationFlashForm? _calForm;

    public SettingsForm(
        AgentConfig config,
        IReadOnlyList<MonitorDescriptor> monitors,
        Action onSaved,
        Func<bool?, bool> onToggleMaster,
        Func<bool> getMasterEnabled,
        Action<int> onSendTestBlur,
        Action<PixelRect?> onCalibrationRectChanged)
    {
        _config = config;
        _monitors = monitors;
        _onSaved = onSaved;
        _onToggleMaster = onToggleMaster;
        _getMasterEnabled = getMasterEnabled;
        _onSendTestBlur = onSendTestBlur;
        _onCalibrationRectChanged = onCalibrationRectChanged;

        Text = $"Stream Privacy Blur v{AutoUpdater.CurrentVersion} — 설정 · 제외 목록 · 타이밍";
        Size = new Size(620, 680);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);

        var outer = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), RowCount = 3, ColumnCount = 1 };
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Top Master ON/OFF Toggle Button
        _btnMasterToggle = new Button
        {
            Dock = DockStyle.Top,
            Height = 40,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 0, 8)
        };
        _btnMasterToggle.FlatAppearance.BorderSize = 0;
        _btnMasterToggle.Click += (_, _) =>
        {
            _onToggleMaster(null);
            RefreshMasterToggleVisual();
        };
        outer.Controls.Add(_btnMasterToggle, 0, 0);

        var tabs = new TabControl { Dock = DockStyle.Fill };

        // ====================================================================
        // TAB 1: Connection, Timing, Startup & Tray
        // ====================================================================
        var tabConn = new TabPage("연결 · 타이밍 · 시작/트레이") { Padding = new Padding(10), AutoScroll = true };
        var connLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, RowCount = 3, ColumnCount = 1 };

        var grpConn = new GroupBox { Text = "방송 환경 및 OBS 연결", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var connGrid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4 };
        connGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
        connGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        connGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 55));
        connGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));

        _rbSinglePc = new RadioButton { Text = "원컴 (1PC · 127.0.0.1)", AutoSize = true };
        _rbDualPc = new RadioButton { Text = "투컴 (2PC · 송출 PC IP)", AutoSize = true };
        var modeFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        modeFlow.Controls.AddRange(new Control[] { _rbSinglePc, _rbDualPc });
        connGrid.Controls.Add(new Label { Text = "환경 선택:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 0);
        connGrid.Controls.Add(modeFlow, 1, 0);
        connGrid.SetColumnSpan(modeFlow, 3);

        _txtHost = new TextBox { Dock = DockStyle.Fill };
        _numPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Dock = DockStyle.Fill };
        connGrid.Controls.Add(new Label { Text = "송출 PC IP:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 1);
        connGrid.Controls.Add(_txtHost, 1, 1);
        connGrid.Controls.Add(new Label { Text = "UDP:", Anchor = AnchorStyles.Left, AutoSize = true }, 2, 1);
        connGrid.Controls.Add(_numPort, 3, 1);

        _txtToken = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
        var btnCopyTok = new Button { Text = "복사", AutoSize = true };
        btnCopyTok.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_txtToken.Text))
            {
                Clipboard.SetText(_txtToken.Text);
                MessageBox.Show("보안 토큰이 클립보드에 복사되었습니다.", "복사 완료", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        var btnTestBlur = new Button { Text = "2초 테스트 블러", AutoSize = true };
        btnTestBlur.Click += (_, _) => { ApplyUiToConfig(); _onSendTestBlur(2000); };
        var tokBtns = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        tokBtns.Controls.AddRange(new Control[] { btnCopyTok, btnTestBlur });
        connGrid.Controls.Add(new Label { Text = "보안 토큰:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 2);
        connGrid.Controls.Add(_txtToken, 1, 2);
        connGrid.Controls.Add(tokBtns, 2, 2);
        connGrid.SetColumnSpan(tokBtns, 2);

        _cmbMonitor = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        connGrid.Controls.Add(new Label { Text = "캡처 모니터:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 3);
        connGrid.Controls.Add(_cmbMonitor, 1, 3);
        connGrid.SetColumnSpan(_cmbMonitor, 3);

        grpConn.Controls.Add(connGrid);
        connLayout.Controls.Add(grpConn, 0, 0);

        var grpTiming = new GroupBox
        {
            Text = "타이밍 자동 동기화 (OBS 렌더링 지연은 자동 감지 · 없으면 기존 환경 그대로 0ms 작동)",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(10)
        };
        var tGrid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3 };
        tGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
        tGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        tGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));

        var presetFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var btnP1 = new Button { Text = "원컴 자동 (0ms)", AutoSize = true };
        var btnP2 = new Button { Text = "투컴 캡처카드 (45ms)", AutoSize = true };
        var btnP3 = new Button { Text = "수동 고지연 (120ms)", AutoSize = true };
        var btnCal = new Button { Text = "실시간 타이밍 맞추기...", AutoSize = true, BackColor = Color.FromArgb(225, 240, 255) };
        presetFlow.Controls.AddRange(new Control[] { btnP1, btnP2, btnP3, btnCal });
        tGrid.Controls.Add(presetFlow, 0, 0);
        tGrid.SetColumnSpan(presetFlow, 3);

        _tbVideoDelay = new TrackBar { Minimum = 0, Maximum = 500, TickFrequency = 25, SmallChange = 5, LargeChange = 25, Dock = DockStyle.Fill };
        _lblVideoDelay = new Label { Anchor = AnchorStyles.Right, AutoSize = true };
        tGrid.Controls.Add(new Label { Text = "영상 파이프라인 지연:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 1);
        tGrid.Controls.Add(_tbVideoDelay, 1, 1);
        tGrid.Controls.Add(_lblVideoDelay, 2, 1);

        _tbLeadSafety = new TrackBar { Minimum = 0, Maximum = 120, TickFrequency = 10, SmallChange = 5, LargeChange = 10, Dock = DockStyle.Fill };
        _lblLeadSafety = new Label { Anchor = AnchorStyles.Right, AutoSize = true };
        tGrid.Controls.Add(new Label { Text = "켜짐 선제 여유 (유출방지):", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 2);
        tGrid.Controls.Add(_tbLeadSafety, 1, 2);
        tGrid.Controls.Add(_lblLeadSafety, 2, 2);

        _tbTrailSafety = new TrackBar { Minimum = 20, Maximum = 300, TickFrequency = 20, SmallChange = 10, LargeChange = 20, Dock = DockStyle.Fill };
        _lblTrailSafety = new Label { Anchor = AnchorStyles.Right, AutoSize = true };
        tGrid.Controls.Add(new Label { Text = "꺼짐 유지 여유 (잔상방지):", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 3);
        tGrid.Controls.Add(_tbTrailSafety, 1, 3);
        tGrid.Controls.Add(_lblTrailSafety, 2, 3);

        _lblTimingSummary = new Label { Dock = DockStyle.Fill, AutoSize = true, ForeColor = Color.FromArgb(25, 95, 165) };
        tGrid.Controls.Add(_lblTimingSummary, 0, 4);
        tGrid.SetColumnSpan(_lblTimingSummary, 3);

        grpTiming.Controls.Add(tGrid);
        connLayout.Controls.Add(grpTiming, 0, 1);

        var grpStartup = new GroupBox { Text = "방송 중 감시 · 시작 자동 실행 · 트레이 실행", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var startFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        _chkOnlyWhenLive = new CheckBox { Text = "방송 중일 때만 자동 블러 켜기 (비방 시 자동 꺼짐 · 테스트/긴급블러는 비방에도 작동)", AutoSize = true };
        _chkIncludeRecording = new CheckBox { Text = "  └ 녹화 중에도 자동 블러 활성화", AutoSize = true };
        _chkStartWithWindows = new CheckBox { Text = "Windows 시작 시 자동 실행 (로그인 시 자동 기동)", AutoSize = true };
        _chkStartMinimizedToTray = new CheckBox { Text = "시작 시 트레이 아이콘으로 조용히 실행 (설정 창 숨김)", AutoSize = true };
        startFlow.Controls.AddRange(new Control[] { _chkOnlyWhenLive, _chkIncludeRecording, _chkStartWithWindows, _chkStartMinimizedToTray });
        grpStartup.Controls.Add(startFlow);
        connLayout.Controls.Add(grpStartup, 0, 2);

        tabConn.Controls.Add(connLayout);

        // ====================================================================
        // TAB 2: Protection Rules & Exclusion (Whitelist)
        // ====================================================================
        var tabProt = new TabPage("보호 대상 · 제외 목록") { Padding = new Padding(10), AutoScroll = true };
        var protLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 4 };

        var grpBrowser = new GroupBox { Text = "브라우저 보호 (Edge / Chrome / Brave / Whale)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var bFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        _chkAddrBar = new CheckBox { Text = "주소창(Omnibox) 및 URL 자동완성 드롭다운", AutoSize = true };
        _chkWebSearch = new CheckBox { Text = "YouTube · Naver · Google 검색창 및 최근검색어 드롭다운", AutoSize = true };
        _chkSensitivePages = new CheckBox { Text = "방문기록 · 다운로드 · 설정 · 비밀번호 관리자 등 민감 페이지 전체 블러", AutoSize = true };
        _chkStudioDashboard = new CheckBox { Text = "방송 플랫폼 대시보드 보호 (치지직 · SOOP · YouTube Studio · Twitch)", AutoSize = true };
        _chkWebMail = new CheckBox { Text = "웹 메일 수신함 보호 (Gmail · 네이버 메일 · 다음 · Outlook)", AutoSize = true };
        bFlow.Controls.AddRange(new Control[] { _chkAddrBar, _chkWebSearch, _chkSensitivePages, _chkStudioDashboard, _chkWebMail });
        grpBrowser.Controls.Add(bFlow);
        protLayout.Controls.Add(grpBrowser, 0, 0);

        var grpApps = new GroupBox { Text = "메신저 · 알림 팝업 · 민감 앱 자동 블러", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var aFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        _chkMessengers = new CheckBox { Text = "메신저 자동 블러 (카카오톡 본창/알림, Discord DM, Telegram, LINE, Slack, 네이트온)", AutoSize = true };
        _chkBlurAllDiscord = new CheckBox { Text = "  └ Discord는 DM뿐 아니라 서버 채널 포함 전체 창 블러", AutoSize = true };
        _chkToastNotifications = new CheckBox { Text = "Windows 우측 하단 알림 토스트 팝업 자동 블러", AutoSize = true };
        _chkSensitiveApps = new CheckBox { Text = "비밀번호 관리자(1Password/Bitwarden/KeePass) 및 금융·인증·결제 창 자동 블러", AutoSize = true };
        aFlow.Controls.AddRange(new Control[] { _chkMessengers, _chkBlurAllDiscord, _chkToastNotifications, _chkSensitiveApps });
        grpApps.Controls.Add(aFlow);
        protLayout.Controls.Add(grpApps, 0, 1);

        var grpCustom = new GroupBox { Text = "추가 블러 대상 (항상 블러할 프로세스명 / 창 제목 키워드, 쉼표 구분)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var cGrid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        cGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        cGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _txtCustomProcs = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "예: notepad, explorer, BankApp" };
        _txtCustomTitles = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "예: 정산표, 비밀폴더, 세금계산서" };
        cGrid.Controls.Add(new Label { Text = "추가 프로세스명:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 0);
        cGrid.Controls.Add(_txtCustomProcs, 1, 0);
        cGrid.Controls.Add(new Label { Text = "추가 제목 키워드:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 1);
        cGrid.Controls.Add(_txtCustomTitles, 1, 1);
        grpCustom.Controls.Add(cGrid);
        protLayout.Controls.Add(grpCustom, 0, 2);

        var grpExclude = new GroupBox { Text = "블러 제외 목록 (화이트리스트 — 여기에 지정한 앱·창은 절대 블러하지 않음)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var eGrid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        eGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        eGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _txtExcludedProcs = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "예: Discord, KakaoTalk, obs64" };
        _txtExcludedTitles = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "예: 방송용, 공지사항, 시청자 참여" };
        eGrid.Controls.Add(new Label { Text = "제외 프로세스명:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 0);
        eGrid.Controls.Add(_txtExcludedProcs, 1, 0);
        eGrid.Controls.Add(new Label { Text = "제외 제목 키워드:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 1);
        eGrid.Controls.Add(_txtExcludedTitles, 1, 1);
        eGrid.Controls.Add(new Label
        {
            Text = "※ 웹 사이트 제외는 브라우저 확장 아이콘 팝업의 [현재 사이트 블러 제외] 버튼으로 바로 추가/해제할 수 있습니다.",
            AutoSize = true,
            ForeColor = Color.DimGray
        }, 0, 2);
        eGrid.SetColumnSpan(eGrid.Controls[eGrid.Controls.Count - 1], 2);
        grpExclude.Controls.Add(eGrid);
        protLayout.Controls.Add(grpExclude, 0, 3);

        tabProt.Controls.Add(protLayout);

        // ====================================================================
        // TAB 3: Auto-Update
        // ====================================================================
        var tabUpd = new TabPage("자동 업데이트") { Padding = new Padding(12) };
        var updLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 5 };

        updLayout.Controls.Add(new Label
        {
            Text = $"현재 설치 버전: v{AutoUpdater.CurrentVersion}",
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            AutoSize = true,
            Padding = new Padding(0, 0, 0, 8)
        }, 0, 0);

        _chkAutoUpdate = new CheckBox
        {
            Text = "시작 시 및 주기적으로 새 버전 자동 확인 (방송 중 강제 재시작하지 않고 알림만 표시)",
            AutoSize = true
        };
        updLayout.Controls.Add(_chkAutoUpdate, 0, 1);

        var urlBox = new GroupBox { Text = "업데이트 피드 URL (GitHub Releases API 또는 latest.json)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        _txtUpdateUrl = new TextBox
        {
            Dock = DockStyle.Fill,
            PlaceholderText = "예: https://api.github.com/repos/OWNER/stream-privacy-blur/releases/latest"
        };
        urlBox.Controls.Add(_txtUpdateUrl);
        updLayout.Controls.Add(urlBox, 0, 2);

        var updBtns = new FlowLayoutPanel { AutoSize = true, Padding = new Padding(0, 8, 0, 8) };
        _btnCheckUpdate = new Button { Text = "지금 업데이트 확인", AutoSize = true, Height = 30 };
        _btnApplyUpdate = new Button { Text = "새 버전 다운로드 및 적용", AutoSize = true, Height = 30, Enabled = false };
        updBtns.Controls.AddRange(new Control[] { _btnCheckUpdate, _btnApplyUpdate });
        updLayout.Controls.Add(updBtns, 0, 3);

        _lblUpdateStatus = new Label
        {
            Text = "업데이트 확인 버튼을 누르면 최신 버전을 조회하고 SHA-256 무결성 검증 후 안전하게 갱신합니다.",
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.DimGray
        };
        updLayout.Controls.Add(_lblUpdateStatus, 0, 4);

        tabUpd.Controls.Add(updLayout);

        tabs.TabPages.AddRange(new[] { tabConn, tabProt, tabUpd });
        outer.Controls.Add(tabs, 0, 1);

        // Bottom buttons
        var bottomFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        var btnSave = new Button { Text = "저장 및 적용", Width = 110, Height = 32, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var btnTrayHide = new Button { Text = "트레이로 숨기기", Width = 115, Height = 32 };
        var btnOpenExt = new Button { Text = "확장 폴더 열기", Width = 115, Height = 32 };
        bottomFlow.Controls.AddRange(new Control[] { btnSave, btnTrayHide, btnOpenExt });
        outer.Controls.Add(bottomFlow, 0, 2);

        Controls.Add(outer);

        // Wire events
        _rbSinglePc.CheckedChanged += (_, _) => UpdateHostFieldState();
        _rbDualPc.CheckedChanged += (_, _) => UpdateHostFieldState();
        _tbVideoDelay.ValueChanged += (_, _) => UpdateTimingLabels();
        _tbLeadSafety.ValueChanged += (_, _) => UpdateTimingLabels();
        _tbTrailSafety.ValueChanged += (_, _) => UpdateTimingLabels();
        _chkMessengers.CheckedChanged += (_, _) => _chkBlurAllDiscord.Enabled = _chkMessengers.Checked;
        _chkOnlyWhenLive.CheckedChanged += (_, _) => _chkIncludeRecording.Enabled = _chkOnlyWhenLive.Checked;

        btnP1.Click += (_, _) => { _rbSinglePc.Checked = true; _tbVideoDelay.Value = 0; _tbLeadSafety.Value = 35; _tbTrailSafety.Value = 70; UpdateTimingLabels(); };
        btnP2.Click += (_, _) => { _rbDualPc.Checked = true; _tbVideoDelay.Value = 45; _tbLeadSafety.Value = 35; _tbTrailSafety.Value = 80; UpdateTimingLabels(); };
        btnP3.Click += (_, _) => { _rbDualPc.Checked = true; _tbVideoDelay.Value = 120; _tbLeadSafety.Value = 35; _tbTrailSafety.Value = 90; UpdateTimingLabels(); };
        btnCal.Click += (_, _) => ToggleCalibrationWindow();

        _btnCheckUpdate.Click += async (_, _) => await CheckUpdateUiAsync();
        _btnApplyUpdate.Click += async (_, _) => await ApplyUpdateUiAsync();

        btnOpenExt.Click += (_, _) =>
        {
            string extDir = Path.Combine(AppContext.BaseDirectory, "edge-extension");
            if (!Directory.Exists(extDir))
                extDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "edge-extension"));
            if (!Directory.Exists(extDir)) extDir = AppContext.BaseDirectory;
            try { Process.Start(new ProcessStartInfo("explorer.exe", extDir) { UseShellExecute = true }); } catch { }
        };

        btnSave.Click += (_, _) => { ApplyUiToConfig(); _onSaved(); Close(); };
        btnTrayHide.Click += (_, _) => Close();

        LoadConfigToUi();
    }

    public void RefreshMasterToggleVisual()
    {
        if (InvokeRequired)
        {
            try { BeginInvoke(RefreshMasterToggleVisual); } catch { }
            return;
        }
        bool on = _getMasterEnabled();
        _btnMasterToggle.BackColor = on ? Color.FromArgb(22, 163, 74) : Color.FromArgb(100, 116, 139);
        _btnMasterToggle.Text = on
            ? "● 자동 블러 켜짐 (ON) — 클릭하여 일시 끄기  [단축키: Ctrl+Alt+Shift+P]"
            : "○ 자동 블러 꺼짐 (OFF) — 클릭하여 다시 켜기  [단축키: Ctrl+Alt+Shift+P]";
    }

    private void LoadConfigToUi()
    {
        RefreshMasterToggleVisual();

        bool isSingle = _config.Mode.Equals("SinglePc", StringComparison.OrdinalIgnoreCase);
        _rbSinglePc.Checked = isSingle;
        _rbDualPc.Checked = !isSingle;
        _txtHost.Text = _config.StreamPcHost;
        _numPort.Value = Math.Clamp(_config.StreamPcPort, 1024, 65535);
        _txtToken.Text = _config.SecretToken;

        _cmbMonitor.Items.Clear();
        _cmbMonitor.Items.Add(new MonitorOption("auto", "자동 감지 (권장 — 캡처카드/주 모니터 우선)"));
        int selectedIdx = 0;
        for (int i = 0; i < _monitors.Count; i++)
        {
            var m = _monitors[i];
            _cmbMonitor.Items.Add(new MonitorOption(m.GdiDeviceName, m.DisplayLabel));
            if (_config.CaptureMonitor.Equals(m.GdiDeviceName, StringComparison.OrdinalIgnoreCase))
                selectedIdx = i + 1;
        }
        _cmbMonitor.SelectedIndex = selectedIdx;

        _tbVideoDelay.Value = Math.Clamp(_config.VideoDelayMs, 0, 500);
        _tbLeadSafety.Value = Math.Clamp(_config.LeadSafetyMs, 0, 120);
        _tbTrailSafety.Value = Math.Clamp(_config.TrailSafetyMs, 20, 300);

        _chkOnlyWhenLive.Checked = _config.OnlyWhenLive;
        _chkIncludeRecording.Checked = _config.IncludeRecordingInLive;
        _chkIncludeRecording.Enabled = _chkOnlyWhenLive.Checked;
        _chkStartWithWindows.Checked = StartupManager.IsAutoStartEnabled() || _config.StartWithWindows;
        _chkStartMinimizedToTray.Checked = _config.StartMinimizedToTray;

        _chkAddrBar.Checked = _config.AddressBarEnabled;
        _chkWebSearch.Checked = _config.WebSearchEnabled;
        _chkSensitivePages.Checked = _config.SensitivePagesEnabled;
        _chkStudioDashboard.Checked = _config.StudioDashboardEnabled;
        _chkWebMail.Checked = _config.WebMailBlurEnabled;

        _chkMessengers.Checked = _config.MessengerAppsEnabled;
        _chkBlurAllDiscord.Checked = _config.BlurAllDiscord;
        _chkBlurAllDiscord.Enabled = _chkMessengers.Checked;
        _chkToastNotifications.Checked = _config.ToastNotificationsEnabled;
        _chkSensitiveApps.Checked = _config.SensitiveAppsEnabled;

        _txtCustomProcs.Text = string.Join(", ", _config.CustomBlurProcesses);
        _txtCustomTitles.Text = string.Join(", ", _config.CustomBlurTitleKeywords);
        _txtExcludedProcs.Text = string.Join(", ", _config.ExcludedProcesses);
        _txtExcludedTitles.Text = string.Join(", ", _config.ExcludedTitleKeywords);

        _chkAutoUpdate.Checked = _config.AutoUpdateEnabled;
        _txtUpdateUrl.Text = _config.UpdateManifestUrl;

        UpdateHostFieldState();
        UpdateTimingLabels();
    }

    private void UpdateHostFieldState()
    {
        _txtHost.Enabled = _rbDualPc.Checked;
        if (_rbSinglePc.Checked) _txtHost.Text = "127.0.0.1";
    }

    private void UpdateTimingLabels()
    {
        int d = _tbVideoDelay.Value;
        int l = _tbLeadSafety.Value;
        int t = _tbTrailSafety.Value;
        int onDelay = Math.Max(0, d - l);
        int offDelay = d + t;

        _lblVideoDelay.Text = $"{d} ms";
        _lblLeadSafety.Text = $"{l} ms";
        _lblTrailSafety.Text = $"{t} ms";
        _lblTimingSummary.Text = onDelay == 0
            ? $"블러 ON: 즉시(0ms) · 블러 OFF: 닫은 후 +{offDelay}ms (영상 종료 +{t}ms 여유)"
            : $"블러 ON: +{onDelay}ms (영상보다 {l}ms 먼저) · 블러 OFF: +{offDelay}ms (영상보다 {t}ms 뒤)";

        if (_calForm != null && !_calForm.IsDisposed)
        {
            ApplyUiToConfig();
            _onSaved();
        }
    }

    private void ApplyUiToConfig()
    {
        _config.Mode = _rbSinglePc.Checked ? "SinglePc" : "DualPc";
        _config.StreamPcHost = _rbSinglePc.Checked ? "127.0.0.1" : _txtHost.Text.Trim();
        _config.StreamPcPort = (int)_numPort.Value;
        _config.SecretToken = _txtToken.Text.Trim();
        if (_cmbMonitor.SelectedItem is MonitorOption opt)
            _config.CaptureMonitor = opt.Value;

        _config.VideoDelayMs = _tbVideoDelay.Value;
        _config.LeadSafetyMs = _tbLeadSafety.Value;
        _config.TrailSafetyMs = _tbTrailSafety.Value;

        _config.OnlyWhenLive = _chkOnlyWhenLive.Checked;
        _config.IncludeRecordingInLive = _chkIncludeRecording.Checked;
        _config.StartWithWindows = _chkStartWithWindows.Checked;
        _config.StartMinimizedToTray = _chkStartMinimizedToTray.Checked;
        StartupManager.SetAutoStart(_config.StartWithWindows, _config.StartMinimizedToTray);

        _config.AddressBarEnabled = _chkAddrBar.Checked;
        _config.WebSearchEnabled = _chkWebSearch.Checked;
        _config.SensitivePagesEnabled = _chkSensitivePages.Checked;
        _config.StudioDashboardEnabled = _chkStudioDashboard.Checked;
        _config.WebMailBlurEnabled = _chkWebMail.Checked;

        _config.MessengerAppsEnabled = _chkMessengers.Checked;
        _config.BlurAllDiscord = _chkBlurAllDiscord.Checked;
        _config.ToastNotificationsEnabled = _chkToastNotifications.Checked;
        _config.SensitiveAppsEnabled = _chkSensitiveApps.Checked;

        _config.CustomBlurProcesses = SplitCsv(_txtCustomProcs.Text);
        _config.CustomBlurTitleKeywords = SplitCsv(_txtCustomTitles.Text);
        _config.ExcludedProcesses = SplitCsv(_txtExcludedProcs.Text);
        _config.ExcludedTitleKeywords = SplitCsv(_txtExcludedTitles.Text);

        _config.AutoUpdateEnabled = _chkAutoUpdate.Checked;
        _config.UpdateManifestUrl = _txtUpdateUrl.Text.Trim();
    }

    private static string[] SplitCsv(string raw) =>
        raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Distinct(StringComparer.OrdinalIgnoreCase)
           .ToArray();

    private async Task CheckUpdateUiAsync()
    {
        _btnCheckUpdate.Enabled = false;
        _btnApplyUpdate.Enabled = false;
        _lblUpdateStatus.Text = "업데이트 확인 중...";
        try
        {
            var res = await AutoUpdater.CheckForUpdateAsync(_txtUpdateUrl.Text.Trim());
            _latestUpdateResult = res;
            _lblUpdateStatus.Text = res.Message;
            _btnApplyUpdate.Enabled = res.UpdateAvailable;
        }
        finally
        {
            _btnCheckUpdate.Enabled = true;
        }
    }

    private async Task ApplyUpdateUiAsync()
    {
        if (_latestUpdateResult == null || !_latestUpdateResult.UpdateAvailable) return;
        _btnApplyUpdate.Enabled = false;
        _lblUpdateStatus.Text = "업데이트 파일 다운로드 및 SHA-256 검증 중...";
        var (ok, msg) = await AutoUpdater.DownloadAndLaunchUpdateAsync(_latestUpdateResult, AppContext.BaseDirectory);
        _lblUpdateStatus.Text = msg;
        if (!ok) _btnApplyUpdate.Enabled = true;
    }

    private void ToggleCalibrationWindow()
    {
        if (_calForm != null && !_calForm.IsDisposed)
        {
            _calForm.Close();
            _calForm = null;
            return;
        }

        ApplyUiToConfig();
        _onSaved();

        _calForm = new CalibrationFlashForm(_onCalibrationRectChanged);
        _calForm.FormClosed += (_, _) => _onCalibrationRectChanged(null);
        _calForm.Show(this);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_calForm != null && !_calForm.IsDisposed)
            _calForm.Close();
        _onCalibrationRectChanged(null);
        base.OnFormClosed(e);
    }

    private sealed record MonitorOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }
}

internal sealed class CalibrationFlashForm : Form
{
    private readonly Action<PixelRect?> _onRectChanged;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Panel _flashBox;
    private bool _visibleState;

    public CalibrationFlashForm(Action<PixelRect?> onRectChanged)
    {
        _onRectChanged = onRectChanged;
        Text = "타이밍 맞추기 (OBS 미리보기에서 빨간 박스가 안 보이면 완벽!)";
        Size = new Size(460, 260);
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 28, 36);
        ForeColor = Color.White;

        var lblHint = new Label
        {
            Text = "OBS 미리보기를 보면서 설정 창의 [영상 파이프라인 지연] 슬라이더를 조절하세요.\n빨간 박스가 켜지거나 꺼질 때 OBS에 1프레임도 안 비치면 타이밍이 맞은 것입니다.",
            Dock = DockStyle.Top,
            Height = 48,
            TextAlign = ContentAlignment.MiddleCenter
        };

        _flashBox = new Panel
        {
            BackColor = Color.FromArgb(220, 48, 48),
            Size = new Size(340, 120),
            Location = new Point(52, 68),
            Visible = false
        };
        var secretLbl = new Label
        {
            Text = "SECRET TEST 1234",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 18f, FontStyle.Bold),
            ForeColor = Color.White
        };
        _flashBox.Controls.Add(secretLbl);

        Controls.Add(_flashBox);
        Controls.Add(lblHint);

        _timer = new System.Windows.Forms.Timer { Interval = 850 };
        _timer.Tick += (_, _) =>
        {
            _visibleState = !_visibleState;
            _flashBox.Visible = _visibleState;
            if (_visibleState)
            {
                Point tl = _flashBox.PointToScreen(Point.Empty);
                _onRectChanged(new PixelRect(tl.X, tl.Y, tl.X + _flashBox.Width, tl.Y + _flashBox.Height));
            }
            else
            {
                _onRectChanged(null);
            }
        };
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        _onRectChanged(null);
        base.OnFormClosed(e);
    }
}
