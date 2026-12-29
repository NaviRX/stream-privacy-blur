using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace StreamPrivacyBlur.Agent;

public sealed class AgentConfig
{
    public string Mode { get; set; } = "SinglePc"; // "SinglePc" | "DualPc"
    public string StreamPcHost { get; set; } = "127.0.0.1";
    public int StreamPcPort { get; set; } = 19847;
    public string SecretToken { get; set; } = "";
    public int LocalBridgePort { get; set; } = 19848;
    public string CaptureMonitor { get; set; } = "auto";

    // Timing synchronization (works with or without OBS Render Delay filter)
    public int VideoDelayMs { get; set; } = 55;
    public int LeadSafetyMs { get; set; } = 35;
    public int TrailSafetyMs { get; set; } = 80;
    public int PollIntervalMs { get; set; } = 15;
    public int? HoldReleaseMs { get; set; }

    // Master ON/OFF & Tray / Startup preferences
    public bool Enabled { get; set; } = true;
    public bool StartMinimizedToTray { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;

    // Browser protection toggles
    public bool AddressBarEnabled { get; set; } = true;
    public bool WebSearchEnabled { get; set; } = true;
    public bool SensitivePagesEnabled { get; set; } = true;
    public bool StudioDashboardEnabled { get; set; } = true;
    public bool WebMailBlurEnabled { get; set; } = true;

    // Messenger / Windows Toast / Sensitive App auto-blur toggles
    public bool MessengerAppsEnabled { get; set; } = true;
    public bool BlurAllDiscord { get; set; } = false;
    public bool ToastNotificationsEnabled { get; set; } = true;
    public bool SensitiveAppsEnabled { get; set; } = true;
    public string[] CustomBlurProcesses { get; set; } = [];
    public string[] CustomBlurTitleKeywords { get; set; } = [];

    // Exclusion (whitelist) rules - never blur matching apps or windows
    public string[] ExcludedProcesses { get; set; } = [];
    public string[] ExcludedTitleKeywords { get; set; } = [];

    // Auto-update settings
    public bool AutoUpdateEnabled { get; set; } = true;
    public string UpdateManifestUrl { get; set; } = AutoUpdater.ReleaseFeed;

    public int AddressBarPaddingPx { get; set; } = 12;
    public int WebRectPaddingPx { get; set; } = 14;
    public int PredictedDropdownHeightPx { get; set; } = 500;

    public string[] SupportedBrowserProcesses { get; set; } =
    [
        "msedge",
        "chrome",
        "brave",
        "whale"
    ];

    public string[] SensitiveUrlPrefixes { get; set; } =
    [
        "edge://history",
        "edge://downloads",
        "edge://settings",
        "edge://wallet",
        "edge://favorites",
        "edge://password-manager",
        "edge://extensions",
        "edge://sync-internals",
        "chrome://history",
        "chrome://downloads",
        "chrome://settings",
        "chrome://password-manager",
        "chrome://bookmarks",
        "chrome://extensions",
        "whale://history",
        "whale://downloads",
        "whale://settings",
        "brave://history",
        "brave://downloads",
        "brave://settings"
    ];

    public string[] SensitiveTitleKeywords { get; set; } =
    [
        "기록 - Microsoft",
        "History - Microsoft",
        "방문 기록 - Chrome",
        "History - Google Chrome",
        "다운로드 - Microsoft",
        "Downloads - Microsoft",
        "다운로드 - Chrome",
        "Downloads - Google Chrome",
        "설정 - Microsoft",
        "Settings - Microsoft",
        "설정 - Chrome",
        "Settings - Google Chrome",
        "지갑 - Microsoft",
        "Wallet - Microsoft",
        "즐겨찾기 - Microsoft",
        "Favorites - Microsoft",
        "북마크 관리자",
        "Bookmark Manager",
        "암호 - Microsoft",
        "Passwords - Microsoft",
        "비밀번호 관리자",
        "Password Manager",
        "확장 - Microsoft",
        "Extensions - Microsoft"
    ];

    public string[] StudioTitleKeywords { get; set; } =
    [
        "치지직 스튜디오",
        "CHZZK Studio",
        "SOOP 스튜디오",
        "YouTube Studio",
        "크리에이터 대시보드 - Twitch",
        "Creator Dashboard - Twitch"
    ];

    public string[] WebMailTitleKeywords { get; set; } =
    [
        "Gmail",
        "네이버 메일",
        "NAVER Mail",
        "다음 메일",
        "카카오메일",
        "Outlook"
    ];

    public string EffectiveTargetHost =>
        Mode.Equals("SinglePc", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : StreamPcHost;

    public static bool IsPeerAddress(string text) =>
        IPAddress.TryParse(text, out var ip) &&
        ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() == text &&
        !IPAddress.IsLoopback(ip) && ip.GetAddressBytes()[0] is > 0 and < 224;

    public int EffectiveOnsetDelayMs => Math.Max(0, VideoDelayMs - LeadSafetyMs);
    public int EffectiveReleaseDelayMs => Math.Max(40, VideoDelayMs + TrailSafetyMs);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AgentConfig LoadOrCreate(string path)
    {
        AgentConfig? cfg = null;
        if (File.Exists(path))
        {
            try
            {
                string json = File.ReadAllText(path);
                cfg = JsonSerializer.Deserialize<AgentConfig>(json, JsonOpts);
            }
            catch
            {
                cfg = null;
            }
        }

        cfg ??= new AgentConfig();
        if (string.IsNullOrWhiteSpace(cfg.SecretToken))
        {
            cfg.SecretToken = GenerateToken();
            cfg.Save(path);
        }
        else if (!File.Exists(path))
        {
            cfg.Save(path);
        }

        return cfg;
    }

    public static string GenerateToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
