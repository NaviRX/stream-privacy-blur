using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace StreamPrivacyBlur.Agent;

public static class EmbeddedAssets
{
    private static readonly (string ResourceSuffix, string RelativeTargetPath)[] ExtensionFiles =
    [
        ("edge_extension.manifest.json", "edge-extension\\manifest.json"),
        ("edge_extension.background.js", "edge-extension\\background.js"),
        ("edge_extension.content.js", "edge-extension\\content.js"),
        ("edge_extension.geo_spoof.js", "edge-extension\\geo_spoof.js"),
        ("edge_extension.popup.html", "edge-extension\\popup.html"),
        ("edge_extension.popup.js", "edge-extension\\popup.js"),
        ("edge_extension.icons.icon16.png", "edge-extension\\icons\\icon16.png"),
        ("edge_extension.icons.icon32.png", "edge-extension\\icons\\icon32.png"),
        ("edge_extension.icons.icon48.png", "edge-extension\\icons\\icon48.png"),
        ("edge_extension.icons.icon128.png", "edge-extension\\icons\\icon128.png")
    ];

    public static void ExtractExtension(string baseInstallDir)
    {
        foreach (var (suffix, relPath) in ExtensionFiles)
        {
            ExtractResourceBySuffix(suffix, Path.Combine(baseInstallDir, relPath));
        }
        ExtractResourceBySuffix("README.md", Path.Combine(baseInstallDir, "README.md"));
    }

    public static string ExtractObsLuaScript(string obsScriptDir, string secretToken)
    {
        Directory.CreateDirectory(obsScriptDir);
        string luaTarget = Path.Combine(obsScriptDir, "stream_privacy_blur.lua");
        ExtractResourceBySuffix("obs_lua.stream_privacy_blur.lua", luaTarget);

        string secretTarget = Path.Combine(obsScriptDir, "spb-secret.txt");
        File.WriteAllText(secretTarget, secretToken.Trim(), new UTF8Encoding(false));
        return luaTarget;
    }

    private static void ExtractResourceBySuffix(string suffix, string destPath)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

        if (resName == null)
        {
            // Fallback when running unbundled from source directory
            string devFallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", suffix.Replace('.', Path.DirectorySeparatorChar)));
            if (File.Exists(devFallback))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                File.Copy(devFallback, destPath, overwrite: true);
                return;
            }
            throw new FileNotFoundException($"Embedded resource not found: {suffix}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        using Stream? s = asm.GetManifestResourceStream(resName);
        if (s == null) throw new InvalidOperationException($"Cannot open resource stream: {resName}");
        using FileStream fs = File.Create(destPath);
        s.CopyTo(fs);
    }
}

public sealed class SetupWizardForm : Form
{
    private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\StreamPrivacyBlur";
    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppDisplayName = "Stream Privacy Blur (원컴·투컴 방송용 검색기록 블러)";

    private readonly RadioButton _rb1Pc;
    private readonly RadioButton _rb2PcGame;
    private readonly RadioButton _rb2PcStream;

    private readonly TextBox _txtInstallDir;
    private readonly TextBox _txtPeerIp;
    private readonly Label _lblPeerIp;
    private readonly NumericUpDown _numUdpPort;
    private readonly TextBox _txtToken;
    private readonly Button _btnGenToken;
    private readonly Button _btnCopyToken;

    private readonly GroupBox _grpObs;
    private readonly ComboBox _cmbScene;
    private readonly ComboBox _cmbSource;
    private readonly CheckBox _chkPatchObs;
    private readonly Label _lblObsDelayHint;

    private readonly GroupBox _grpTiming;
    private readonly NumericUpDown _numVideoDelay;
    private readonly CheckBox _chkAutoStart;
    private readonly CheckBox _chkStartToTray;
    private readonly CheckBox _chkOnlyWhenLive;
    private readonly CheckBox _chkSinglePcSyncShift;
    private readonly NumericUpDown _numSinglePcShiftMs;
    private readonly CheckBox _chkFirewall;

    private readonly TextBox _txtLog;
    private readonly Button _btnInstall;
    private readonly Button _btnOpenExt;
    private readonly Button _btnOpenSettings;

    private List<ObsSceneInfo> _scenes = [];
    private string _installedExePath = "";
    private string _installedExtDir = "";

    public SetupWizardForm()
    {
        Text = $"Stream Privacy Blur v{AutoUpdater.CurrentVersion} — 통합 설치 마법사 (원컴 · 투컴 공용)";
        Size = new Size(650, 720);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 1,
            RowCount = 6
        };
        for (int i = 0; i < 5; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Header
        var header = new Label
        {
            Text = "내 화면은 원본으로 보이고, OBS 방송 화면에만 주소창·검색기록·메신저·알림 팝업·방송 대시보드·결제 폼을 GPU 가우시안 블러 처리합니다.\nOBS 렌더링 지연 필터가 없어도 원컴·투컴 환경에 맞춰 자동으로 타이밍을 동기화하며 자동 업데이트를 지원합니다.",
            Dock = DockStyle.Top,
            AutoSize = true,
            ForeColor = Color.FromArgb(40, 60, 90),
            Padding = new Padding(0, 0, 0, 8)
        };
        root.Controls.Add(header, 0, 0);

        // 1) Mode selection
        var grpMode = new GroupBox { Text = "1. 설치 역할 선택", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var modeFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        _rb1Pc = new RadioButton { Text = "원컴 방송 (1PC 올인원) — 이 PC에 에이전트 + 확장 + OBS 필터 모두 설치 (방화벽 불필요)", AutoSize = true, Checked = true };
        _rb2PcGame = new RadioButton { Text = "투컴 방송 · 게임 PC (송신 측) — 에이전트 + 확장 설치 후 송출 PC로 블러 좌표 전송", AutoSize = true };
        _rb2PcStream = new RadioButton { Text = "투컴 방송 · 송출 PC (OBS 수신 측) — OBS GPU 블러 필터 설치 + 게임 PC 전용 방화벽 허용", AutoSize = true };
        modeFlow.Controls.AddRange(new Control[] { _rb1Pc, _rb2PcGame, _rb2PcStream });
        grpMode.Controls.Add(modeFlow);
        root.Controls.Add(grpMode, 0, 1);

        // 2) Connection & Path
        var grpNet = new GroupBox { Text = "2. 설치 경로 및 연결·보안 설정", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var netGrid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4 };
        netGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        netGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        netGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        netGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));

        _txtInstallDir = new TextBox
        {
            Dock = DockStyle.Fill,
            Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamPrivacyBlur")
        };
        netGrid.Controls.Add(new Label { Text = "설치 폴더:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 0);
        netGrid.Controls.Add(_txtInstallDir, 1, 0);
        netGrid.SetColumnSpan(_txtInstallDir, 3);

        _lblPeerIp = new Label { Text = "연결 IP:", Anchor = AnchorStyles.Left, AutoSize = true };
        _txtPeerIp = new TextBox { Dock = DockStyle.Fill, Text = "127.0.0.1" };
        _numUdpPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = 19847, Dock = DockStyle.Fill };
        netGrid.Controls.Add(_lblPeerIp, 0, 1);
        netGrid.Controls.Add(_txtPeerIp, 1, 1);
        netGrid.Controls.Add(new Label { Text = "UDP 포트:", Anchor = AnchorStyles.Left, AutoSize = true }, 2, 1);
        netGrid.Controls.Add(_numUdpPort, 3, 1);

        _txtToken = new TextBox { Dock = DockStyle.Fill, Text = AgentConfig.GenerateToken() };
        _btnGenToken = new Button { Text = "새 생성", AutoSize = true };
        _btnCopyToken = new Button { Text = "복사", AutoSize = true };
        var tokFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        tokFlow.Controls.AddRange(new Control[] { _btnGenToken, _btnCopyToken });
        netGrid.Controls.Add(new Label { Text = "보안 페어링 토큰:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 2);
        netGrid.Controls.Add(_txtToken, 1, 2);
        netGrid.Controls.Add(tokFlow, 2, 2);
        netGrid.SetColumnSpan(tokFlow, 2);

        grpNet.Controls.Add(netGrid);
        root.Controls.Add(grpNet, 0, 2);

        // 3) OBS integration
        _grpObs = new GroupBox { Text = "3. OBS Studio 자동 연결 (자동 백업 후 필터 등록)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var obsGrid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        obsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        obsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _chkPatchObs = new CheckBox { Text = "OBS 씬 컬렉션에 Lua 스크립트 및 GPU 블러 필터 자동 추가 (권장)", Checked = true, AutoSize = true };
        obsGrid.Controls.Add(_chkPatchObs, 0, 0);
        obsGrid.SetColumnSpan(_chkPatchObs, 2);

        _cmbScene = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        _cmbSource = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        _lblObsDelayHint = new Label { AutoSize = true, ForeColor = Color.FromArgb(25, 95, 165) };

        obsGrid.Controls.Add(new Label { Text = "OBS 씬 컬렉션:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 1);
        obsGrid.Controls.Add(_cmbScene, 1, 1);
        obsGrid.Controls.Add(new Label { Text = "블러 적용 소스:", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 2);
        obsGrid.Controls.Add(_cmbSource, 1, 2);
        obsGrid.Controls.Add(_lblObsDelayHint, 1, 3);

        _grpObs.Controls.Add(obsGrid);
        root.Controls.Add(_grpObs, 0, 3);

        // 4) Timing & system options
        _grpTiming = new GroupBox { Text = "4. 타이밍 및 시작 옵션", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var optFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };

        var delayRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        delayRow.Controls.Add(new Label { Text = "캡처 지연 보정 (ms):", AutoSize = true, Padding = new Padding(0, 5, 4, 0) });
        _numVideoDelay = new NumericUpDown { Minimum = 0, Maximum = 1000, Value = 0, Width = 75 };
        delayRow.Controls.Add(_numVideoDelay);
        delayRow.Controls.Add(new Label { Text = "(원컴 0ms · 투컴 캡처카드 45ms / OBS 렌더링 지연은 필터가 자동 감지!)", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(4, 5, 0, 0) });

        var singleSyncRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        _chkSinglePcSyncShift = new CheckBox
        {
            Text = "원컴 0프레임 보호: 영상(렌더링 지연) + 모든 오디오 싱크를 기존 값에서 동일하게 +",
            Checked = true,
            AutoSize = true,
            Padding = new Padding(0, 3, 0, 0)
        };
        _numSinglePcShiftMs = new NumericUpDown { Minimum = 40, Maximum = 250, Value = 80, Increment = 10, Width = 58 };
        var lblSyncTail = new Label { Text = "ms 같이 밀기 (권장 · 제거 시 자동 원복)", AutoSize = true, ForeColor = Color.FromArgb(25, 95, 165), Padding = new Padding(2, 5, 0, 0) };
        singleSyncRow.Controls.AddRange(new Control[] { _chkSinglePcSyncShift, _numSinglePcShiftMs, lblSyncTail });

        _chkOnlyWhenLive = new CheckBox { Text = "방송(또는 녹화) 중일 때만 자동 블러 켜기 (비방 시 자동 꺼짐)", Checked = true, AutoSize = true };
        _chkAutoStart = new CheckBox { Text = "Windows 시작 시 자동 실행 (로그인 시 자동 기동)", Checked = true, AutoSize = true };
        _chkStartToTray = new CheckBox { Text = "시작 시 트레이 아이콘으로 조용히 실행 (창 숨김)", Checked = true, AutoSize = true };
        _chkFirewall = new CheckBox { Text = "송출 PC 방화벽에 게임 PC IP 전용 UDP 인바운드 규칙 자동 추가 (관리자 권한 1회 요청)", Checked = true, AutoSize = true };

        optFlow.Controls.AddRange(new Control[] { delayRow, singleSyncRow, _chkOnlyWhenLive, _chkAutoStart, _chkStartToTray, _chkFirewall });
        _grpTiming.Controls.Add(optFlow);
        root.Controls.Add(_grpTiming, 0, 4);

        // 5) Log + buttons
        var bottomPanel = new Panel { Dock = DockStyle.Fill };
        _txtLog = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 8.5f),
            BackColor = Color.FromArgb(248, 249, 252)
        };
        var btnBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 42,
            Padding = new Padding(0, 8, 0, 0)
        };
        _btnInstall = new Button { Text = "설치 시작", Width = 115, Height = 32, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        var btnClose = new Button { Text = "닫기", Width = 75, Height = 32 };
        _btnOpenExt = new Button { Text = "확장 폴더 열기", Width = 115, Height = 32, Visible = false };
        _btnOpenSettings = new Button { Text = "설정/타이밍 창 열기", Width = 140, Height = 32, Visible = false };
        btnBar.Controls.AddRange(new Control[] { _btnInstall, btnClose, _btnOpenSettings, _btnOpenExt });

        bottomPanel.Controls.Add(_txtLog);
        bottomPanel.Controls.Add(btnBar);
        root.Controls.Add(bottomPanel, 0, 5);

        Controls.Add(root);

        // Events
        _rb1Pc.CheckedChanged += (_, _) => UpdateModeUi();
        _rb2PcGame.CheckedChanged += (_, _) => UpdateModeUi();
        _rb2PcStream.CheckedChanged += (_, _) => UpdateModeUi();
        _chkSinglePcSyncShift.CheckedChanged += (_, _) => _numSinglePcShiftMs.Enabled = _rb1Pc.Checked && _chkSinglePcSyncShift.Checked;
        _cmbScene.SelectedIndexChanged += (_, _) => PopulateSources();
        _cmbSource.SelectedIndexChanged += (_, _) => UpdateDelaySuggestionFromSource();
        _btnGenToken.Click += (_, _) => _txtToken.Text = AgentConfig.GenerateToken();
        _btnCopyToken.Click += (_, _) =>
        {
            Clipboard.SetText(_txtToken.Text);
            AppendLog("보안 토큰이 클립보드에 복사되었습니다. 투컴 구성 시 게임 PC와 송출 PC에 동일한 토큰을 입력하세요.");
        };
        _btnInstall.Click += (_, _) => RunInstall();
        btnClose.Click += (_, _) => Close();
        _btnOpenExt.Click += (_, _) => OpenFolder(_installedExtDir);
        _btnOpenSettings.Click += (_, _) =>
        {
            if (File.Exists(_installedExePath))
                Process.Start(new ProcessStartInfo(_installedExePath, "--settings") { UseShellExecute = true });
        };

        LoadObsScenes();
        UpdateModeUi();
    }

    private void LoadObsScenes()
    {
        _scenes = ObsScenePatcher.DiscoverSceneCollections();
        _cmbScene.Items.Clear();
        foreach (var s in _scenes)
            _cmbScene.Items.Add(s);
        if (_cmbScene.Items.Count > 0)
        {
            _cmbScene.SelectedIndex = 0;
        }
        else
        {
            _lblObsDelayHint.Text = "이 PC에서 OBS 씬 컬렉션을 찾지 못했습니다 (수동 스크립트 등록 가능).";
            _chkPatchObs.Checked = false;
        }
    }

    private void PopulateSources()
    {
        _cmbSource.Items.Clear();
        if (_cmbScene.SelectedItem is ObsSceneInfo scene)
        {
            foreach (var src in scene.VideoSources)
                _cmbSource.Items.Add(src);
            if (_cmbSource.Items.Count > 0)
                _cmbSource.SelectedIndex = 0;
        }
        UpdateDelaySuggestionFromSource();
    }

    private void UpdateDelaySuggestionFromSource()
    {
        if (_cmbSource.SelectedItem is ObsVideoSourceInfo src)
        {
            int baseCap = _rb1Pc.Checked ? 0 : 45;
            if (src.ExistingGpuDelayMs.HasValue)
            {
                _lblObsDelayHint.Text = $"감지됨: '{src.Name}'에 기존 렌더링 지연 {src.ExistingGpuDelayMs}ms 있음 → OBS 필터가 자동 동기화 (추가 지연 0ms)";
            }
            else
            {
                _lblObsDelayHint.Text = $"감지됨: '{src.Name}'에 렌더링 지연 필터 없음 → 기존 환경 변경 없이 즉시 작동 (캡처 보정 {baseCap}ms)";
            }
            if (_rb1Pc.Checked)
                _numVideoDelay.Value = 0;
        }
    }

    private void UpdateModeUi()
    {
        if (_rb1Pc.Checked)
        {
            _lblPeerIp.Text = "OBS 수신 IP:";
            _txtPeerIp.Text = "127.0.0.1";
            _txtPeerIp.Enabled = false;
            _grpObs.Enabled = true;
            _chkAutoStart.Enabled = true;
            _chkStartToTray.Enabled = true;
            _chkSinglePcSyncShift.Enabled = true;
            _numSinglePcShiftMs.Enabled = _chkSinglePcSyncShift.Checked;
            _chkFirewall.Enabled = false;
            _chkFirewall.Checked = false;
            _numVideoDelay.Enabled = true;
            _numVideoDelay.Value = 0;
            UpdateDelaySuggestionFromSource();
        }
        else if (_rb2PcGame.Checked)
        {
            _lblPeerIp.Text = "송출 PC IP:";
            if (_txtPeerIp.Text == "127.0.0.1") _txtPeerIp.Text = "192.168.0.33";
            _txtPeerIp.Enabled = true;
            _grpObs.Enabled = false;
            _chkAutoStart.Enabled = true;
            _chkStartToTray.Enabled = true;
            _chkSinglePcSyncShift.Enabled = false;
            _numSinglePcShiftMs.Enabled = false;
            _chkFirewall.Enabled = false;
            _chkFirewall.Checked = false;
            _numVideoDelay.Enabled = true;
            _numVideoDelay.Value = 45;
        }
        else if (_rb2PcStream.Checked)
        {
            _lblPeerIp.Text = "허용할 게임 PC IP:";
            if (_txtPeerIp.Text == "127.0.0.1") _txtPeerIp.Text = "192.168.0.45";
            _txtPeerIp.Enabled = true;
            _grpObs.Enabled = true;
            _chkAutoStart.Enabled = false;
            _chkAutoStart.Checked = false;
            _chkStartToTray.Enabled = false;
            _chkSinglePcSyncShift.Enabled = false;
            _numSinglePcShiftMs.Enabled = false;
            _chkFirewall.Enabled = true;
            _chkFirewall.Checked = true;
            _numVideoDelay.Enabled = false;
            UpdateDelaySuggestionFromSource();
        }
    }

    private void AppendLog(string msg)
    {
        _txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
    }

    private void RunInstall()
    {
        _txtLog.Clear();
        string installDir = _txtInstallDir.Text.Trim();
        string peerIp = _txtPeerIp.Text.Trim();
        int port = (int)_numUdpPort.Value;
        string token = _txtToken.Text.Trim();

        if (string.IsNullOrWhiteSpace(installDir))
        {
            MessageBox.Show("설치 폴더를 입력해 주세요.", "입력 확인", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(token))
        {
            token = AgentConfig.GenerateToken();
            _txtToken.Text = token;
        }

        bool installObs = _rb1Pc.Checked || _rb2PcStream.Checked;
        bool installAgent = _rb1Pc.Checked || _rb2PcGame.Checked;

        if (installObs && _chkPatchObs.Checked && ObsScenePatcher.IsObsRunning())
        {
            MessageBox.Show(
                "현재 OBS Studio가 실행 중입니다.\n안전한 씬 백업 및 필터 등록을 위해 OBS를 먼저 종료한 뒤 다시 [설치 시작]을 눌러 주세요.",
                "OBS 종료 필요",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        try
        {
            Directory.CreateDirectory(installDir);
            AppendLog($"설치 폴더 준비 완료: {installDir}");

            // Copy self as installed executable (agent + settings + uninstaller)
            string currentExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            _installedExePath = Path.Combine(installDir, "StreamPrivacyBlur.exe");

            if (installAgent)
            {
                StopExistingAgent();
            }

            if (!string.IsNullOrEmpty(currentExe) &&
                !Path.GetFullPath(currentExe).Equals(Path.GetFullPath(_installedExePath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, _installedExePath, overwrite: true);
                AppendLog($"실행 파일 설치 완료: {_installedExePath}");
            }

            if (installAgent)
            {
                EmbeddedAssets.ExtractExtension(installDir);
                _installedExtDir = Path.Combine(installDir, "edge-extension");
                AppendLog($"브라우저 확장 파일 추출 완료: {_installedExtDir}");

                var cfg = new AgentConfig
                {
                    Mode = _rb1Pc.Checked ? "SinglePc" : "DualPc",
                    StreamPcHost = _rb1Pc.Checked ? "127.0.0.1" : peerIp,
                    StreamPcPort = port,
                    SecretToken = token,
                    VideoDelayMs = (int)_numVideoDelay.Value,
                    LeadSafetyMs = 35,
                    TrailSafetyMs = _rb1Pc.Checked ? 70 : 85,
                    OnlyWhenLive = _chkOnlyWhenLive.Checked,
                    IncludeRecordingInLive = true,
                    StartWithWindows = _chkAutoStart.Checked,
                    StartMinimizedToTray = _chkStartToTray.Checked
                };
                string cfgPath = Path.Combine(installDir, "config.json");
                cfg.Save(cfgPath);
                AppendLog($"에이전트 설정 저장 완료 (모드={cfg.Mode}, 대상={cfg.EffectiveTargetHost}:{cfg.StreamPcPort}, 지연={cfg.VideoDelayMs}ms)");

                StartupManager.SetAutoStart(_chkAutoStart.Checked, _chkStartToTray.Checked, _installedExePath);
                AppendLog(_chkAutoStart.Checked
                    ? $"Windows 시작 시 자동 실행 등록 완료 ({(_chkStartToTray.Checked ? "트레이 모드" : "창 표시 모드")})"
                    : "Windows 시작 시 자동 실행 미등록");
            }

            if (installObs)
            {
                string obsScriptsDir = ObsScenePatcher.GetObsScriptsInstallDir();
                string luaPath = EmbeddedAssets.ExtractObsLuaScript(obsScriptsDir, token);
                AppendLog($"OBS Lua GPU 블러 필터 및 보안 토큰 설치 완료: {luaPath}");

                if (_chkPatchObs.Checked && _cmbScene.SelectedItem is ObsSceneInfo scene && _cmbSource.SelectedItem is ObsVideoSourceInfo src)
                {
                    int singlePcDeltaMs = (_rb1Pc.Checked && _chkSinglePcSyncShift.Checked) ? (int)_numSinglePcShiftMs.Value : 0;
                    var (ok, msg, bak) = ObsScenePatcher.PatchSceneCollection(scene.FilePath, src.Name, luaPath, port, singlePcDeltaMs);
                    AppendLog(ok ? $"OBS 자동 패치 성공: {msg}" : $"OBS 자동 패치 실패: {msg}");
                    if (!string.IsNullOrEmpty(bak))
                        AppendLog($"원본 OBS 씬 백업 경로: {bak}");
                }
                else
                {
                    AppendLog("OBS 수동 등록 안내: OBS → 도구 → 스크립트에서 stream_privacy_blur.lua 추가 후 원하는 소스 필터에 'Stream Privacy Blur (GPU)'를 추가하세요.");
                }
            }

            if (_rb2PcStream.Checked && _chkFirewall.Checked)
            {
                ConfigureStreamPcFirewall(peerIp, port);
            }

            RegisterUninstaller(installDir, _installedExePath);
            AppendLog("Windows '앱 및 기능' 제거 항목 등록 완료");

            if (installAgent && File.Exists(_installedExePath))
            {
                string launchArgs = _chkStartToTray.Checked ? "--agent --tray" : "--agent";
                Process.Start(new ProcessStartInfo(_installedExePath, launchArgs)
                {
                    WorkingDirectory = installDir,
                    UseShellExecute = true
                });
                AppendLog("Stream Privacy Blur 에이전트를 트레이로 시작했습니다 (작업표시줄 트레이 아이콘 확인).");
                _btnOpenExt.Visible = true;
                _btnOpenSettings.Visible = true;
            }

            AppendLog("=== 설치 완료! ===");
            if (installAgent)
            {
                AppendLog("마지막 1단계: 브라우저(Edge/Chrome) 주소창에 edge://extensions 또는 chrome://extensions 입력 → 개발자 모드 켜기 → [압축 풀린 확장 로드] → [확장 폴더 열기] 경로 선택!");
            }
            if (_rb2PcGame.Checked)
            {
                AppendLog("투컴 안내: 송출 PC에서도 이 설치 파일을 실행해 [투컴 방송 · 송출 PC]를 선택하고, 위의 [보안 페어링 토큰]을 동일하게 입력해 주세요.");
            }

            MessageBox.Show("설치가 완료되었습니다!", "설치 완료", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"오류 발생: {ex.Message}");
            MessageBox.Show($"설치 중 오류가 발생했습니다:\n{ex.Message}", "설치 오류", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ConfigureStreamPcFirewall(string gamePcIp, int udpPort)
    {
        try
        {
            var ips = gamePcIp.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Append("127.0.0.1")
                .Distinct()
                .ToArray();
            string ipArrayExpr = "@(" + string.Join(",", ips.Select(ip => $"'{ip.Replace("'", "")}'")) + ")";
            string ipList = string.Join(", ", ips);
            string psCmd =
                $"$n='StreamPrivacyBlur - GamePC UDP'; " +
                $"Get-NetFirewallRule -DisplayName $n -ErrorAction SilentlyContinue | Remove-NetFirewallRule; " +
                $"New-NetFirewallRule -DisplayName $n -Direction Inbound -Action Allow -Protocol UDP -LocalPort {udpPort} -RemoteAddress {ipArrayExpr} -Profile Private,Domain | Out-Null";

            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(15000);
            AppendLog(proc?.ExitCode == 0
                ? $"방화벽 인바운드 규칙 등록 완료 (UDP {udpPort}, 허용 IP: {ipList})"
                : "방화벽 규칙 추가가 취소되었거나 실패했습니다 (수동으로 UDP 19847 인바운드 허용 필요).");
        }
        catch (Exception ex)
        {
            AppendLog($"방화벽 규칙 등록 건너뜀: {ex.Message}");
        }
    }

    private static void RegisterUninstaller(string installDir, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegKey);
        key.SetValue("DisplayName", AppDisplayName);
        key.SetValue("DisplayVersion", AutoUpdater.CurrentVersion);
        key.SetValue("Publisher", "Stream Privacy Blur");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("UninstallString", $"\"{exePath}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void StopExistingAgent()
    {
        int myPid = Environment.ProcessId;
        foreach (string name in new[] { "StreamPrivacyBlur", "StreamPrivacyBlurAgent" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                if (p.Id == myPid) continue;
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
        }
    }

    private static void OpenFolder(string path)
    {
        if (Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    }

    public static void RunUninstall()
    {
        var confirm = MessageBox.Show(
            "Stream Privacy Blur를 제거하시겠습니까?\n\n- 자동 실행 및 백그라운드 에이전트 종료\n- OBS 씬에서 Stream Privacy Blur 필터 및 스크립트 제거\n- 설치된 파일 정리",
            "Stream Privacy Blur 제거",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        StopExistingAgent();

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: true);
            runKey?.DeleteValue("StreamPrivacyBlur", throwOnMissingValue: false);
        }
        catch { }

        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false); } catch { }

        int removedScenes = 0;
        if (!ObsScenePatcher.IsObsRunning())
        {
            removedScenes = ObsScenePatcher.RemoveFromAllScenes();
        }

        string obsScriptsDir = ObsScenePatcher.GetObsScriptsInstallDir();
        try { if (Directory.Exists(obsScriptsDir)) Directory.Delete(obsScriptsDir, recursive: true); } catch { }

        MessageBox.Show(
            $"제거가 완료되었습니다.\n(OBS 씬 정리: {removedScenes}개)\n\n브라우저에 로드한 확장은 edge://extensions 또는 chrome://extensions에서 제거해 주세요.",
            "제거 완료",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
}
