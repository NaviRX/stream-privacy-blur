using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace StreamPrivacyBlur.Agent;

public sealed class SensitiveWindowMatch
{
    public PixelRect Rect { get; init; }
    public string Category { get; init; } = "";
    public string Reason { get; init; } = "";
}

/// <summary>
/// Enumerates visible top-level windows in Z-order (top to bottom),
/// skipping cloaked UWP/virtual-desktop windows and windows completely occluded
/// by opaque windows above them (e.g., fullscreen games covering KakaoTalk).
/// </summary>
public sealed class SensitiveWindowDetector
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    private readonly Dictionary<uint, string> _pidNameCache = new();
    private DateTime _lastCacheClear = DateTime.UtcNow;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    private string GetProcessNameCached(uint pid)
    {
        if (pid == 0) return "";
        if ((DateTime.UtcNow - _lastCacheClear).TotalMinutes > 5)
        {
            _pidNameCache.Clear();
            _lastCacheClear = DateTime.UtcNow;
        }
        if (_pidNameCache.TryGetValue(pid, out string? name))
            return name;

        string res = "";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            res = p.ProcessName;
        }
        catch { }
        _pidNameCache[pid] = res;
        return res;
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0)
                return cloaked != 0;
        }
        catch { }
        return false;
    }

    private static bool TryGetAccurateBounds(IntPtr hwnd, out PixelRect rect)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
            {
                rect = new PixelRect(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
                if (rect.IsValid) return true;
            }
        }
        catch { }

        if (GetWindowRect(hwnd, out RECT wr))
        {
            rect = new PixelRect(wr.Left, wr.Top, wr.Right, wr.Bottom);
            return rect.IsValid;
        }
        rect = default;
        return false;
    }

    private static string GetTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        int n = GetWindowText(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : "";
    }

    private static string GetClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int n = GetClassName(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : "";
    }

    private static bool Intersects(PixelRect a, PixelRect b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private static PixelRect ClipTo(PixelRect r, PixelRect bounds) =>
        new(Math.Max(r.Left, bounds.Left), Math.Max(r.Top, bounds.Top),
            Math.Min(r.Right, bounds.Right), Math.Min(r.Bottom, bounds.Bottom));

    public static bool IsFullyOccluded(PixelRect target, IReadOnlyList<PixelRect> occluders)
    {
        if (!target.IsValid || occluders.Count == 0) return false;
        // Fast check: single opaque window covers entire target
        foreach (var occ in occluders)
        {
            if (occ.Left <= target.Left + 2 && occ.Top <= target.Top + 2 &&
                occ.Right >= target.Right - 2 && occ.Bottom >= target.Bottom - 2)
                return true;
        }

        // Grid check (5x5 sample points inside target) to handle multi-window occlusion cleanly
        int uncovered = 0;
        for (int gx = 0; gx < 5; gx++)
        {
            double px = target.Left + (gx + 0.5) * target.Width / 5.0;
            for (int gy = 0; gy < 5; gy++)
            {
                double py = target.Top + (gy + 0.5) * target.Height / 5.0;
                bool covered = false;
                for (int k = 0; k < occluders.Count; k++)
                {
                    var o = occluders[k];
                    if (px >= o.Left && px <= o.Right && py >= o.Top && py <= o.Bottom)
                    {
                        covered = true;
                        break;
                    }
                }
                if (!covered) uncovered++;
            }
        }
        return uncovered == 0;
    }

    public static bool IsExcludedWindow(string procName, string title, AgentConfig config)
    {
        if (!string.IsNullOrWhiteSpace(procName) &&
            config.ExcludedProcesses.Any(p => !string.IsNullOrWhiteSpace(p) && procName.Equals(p.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(title) &&
            config.ExcludedTitleKeywords.Any(k => !string.IsNullOrWhiteSpace(k) && title.Contains(k.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    public static (bool Matched, string Category, string Reason) ClassifyWindow(
        string procName,
        string className,
        string title,
        PixelRect rect,
        PixelRect monitorBounds,
        AgentConfig config)
    {
        // 0) Exclusion (whitelist) always wins over every auto-blur rule
        if (IsExcludedWindow(procName, title, config))
        {
            return (false, "", "");
        }

        // 1) Windows Toast Notifications / Notification Center (notification leak protection)
        if (config.ToastNotificationsEnabled)
        {
            bool isToastProc =
                procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase);

            if (isToastProc && className.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
            {
                bool isToastTitle =
                    title.Contains("새 알림", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("New notification", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("알림 센터", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Notification Center", StringComparison.OrdinalIgnoreCase);

                bool isBottomRightToastSize =
                    rect.Width >= 220 && rect.Width <= 650 &&
                    rect.Height >= 60 && rect.Height <= 520 &&
                    rect.Right >= monitorBounds.Right - 140 &&
                    rect.Bottom >= monitorBounds.Bottom - 260;

                if (isToastTitle || (isBottomRightToastSize && !string.IsNullOrEmpty(title)))
                {
                    return (true, "Toast", "Windows 알림 팝업");
                }
            }
        }

        // 2) Messenger apps (KakaoTalk, Discord DM, Telegram, LINE, Slack, NateOn, etc.)
        if (config.MessengerAppsEnabled)
        {
            if (procName.Equals("KakaoTalk", StringComparison.OrdinalIgnoreCase))
            {
                return (true, "Messenger", "카카오톡");
            }

            if (procName.Equals("Discord", StringComparison.OrdinalIgnoreCase))
            {
                bool isDmOrFriends =
                    title.StartsWith("@", StringComparison.Ordinal) ||
                    title.Contains(" - @", StringComparison.Ordinal) ||
                    title.Contains("친구 - Discord", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Friends - Discord", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("다이렉트 메시지", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Direct Messages", StringComparison.OrdinalIgnoreCase);

                if (config.BlurAllDiscord || isDmOrFriends)
                {
                    return (true, "Messenger", isDmOrFriends ? "Discord DM" : "Discord");
                }
            }

            string[] otherMessengers = ["Telegram", "LINE", "Slack", "NateOnMain", "NateOn", "WhatsApp", "Signal"];
            if (otherMessengers.Any(m => procName.Equals(m, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, "Messenger", $"{procName} 메신저");
            }
        }

        // 3) Password managers / Finance / Sensitive apps + User custom process/title rules
        if (config.SensitiveAppsEnabled)
        {
            string[] pwdManagers = ["1Password", "Bitwarden", "KeePass", "KeePassXC", "Enpass", "Dashlane", "LastPass"];
            if (pwdManagers.Any(p => procName.Equals(p, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, "SensitiveApp", $"{procName} 비밀번호 관리자");
            }

            if (config.CustomBlurProcesses.Any(p => !string.IsNullOrWhiteSpace(p) && procName.Equals(p.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return (true, "CustomApp", $"{procName} (사용자 지정)");
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                string[] financeKeywords =
                [
                    "인터넷뱅킹", "공동인증서", "금융인증서", "비밀번호 관리자", "Password Manager",
                    "계좌이체", "카드결제", "신용카드 결제"
                ];
                if (financeKeywords.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase)))
                {
                    return (true, "SensitiveApp", "금융/인증 창");
                }

                if (config.CustomBlurTitleKeywords.Any(k => !string.IsNullOrWhiteSpace(k) && title.Contains(k.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return (true, "CustomTitle", "사용자 지정 민감 창");
                }
            }
        }

        // 4) Background (non-foreground) browser windows still displaying sensitive pages / studio / mail
        if (config.SensitivePagesEnabled &&
            config.SupportedBrowserProcesses.Any(b => b.Equals(procName, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(title))
        {
            if (config.SensitiveTitleKeywords.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, "BrowserSensitive", "브라우저 민감 페이지");
            }
            if (config.StudioDashboardEnabled &&
                config.StudioTitleKeywords.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, "StudioDashboard", "방송 대시보드");
            }
            if (config.WebMailBlurEnabled &&
                config.WebMailTitleKeywords.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, "WebMail", "웹 메일");
            }
        }

        return (false, "", "");
    }

    public List<SensitiveWindowMatch> ScanVisibleSensitiveWindows(AgentConfig config, PixelRect monitorBounds)
    {
        var matches = new List<SensitiveWindowMatch>();
        if (!config.MessengerAppsEnabled && !config.ToastNotificationsEnabled &&
            !config.SensitiveAppsEnabled && !config.SensitivePagesEnabled)
        {
            return matches;
        }

        var occluders = new List<PixelRect>(16);
        int selfPid = Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd))
                return true;

            if (!TryGetAccurateBounds(hwnd, out PixelRect rect))
                return true;

            if (rect.Width < 30 || rect.Height < 20 || !Intersects(rect, monitorBounds))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)selfPid) return true;

            string procName = GetProcessNameCached(pid);
            if (string.IsNullOrEmpty(procName)) return true;

            // Skip desktop shell background windows
            string cls = GetClass(hwnd);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                return true;

            PixelRect clipped = ClipTo(rect, monitorBounds);
            if (!clipped.IsValid) return true;

            string title = GetTitle(hwnd);
            var (matched, cat, reason) = ClassifyWindow(procName, cls, title, clipped, monitorBounds, config);

            if (matched)
            {
                if (!IsFullyOccluded(clipped, occluders))
                {
                    matches.Add(new SensitiveWindowMatch
                    {
                        Rect = clipped,
                        Category = cat,
                        Reason = reason
                    });
                }
            }

            // Treat regular visible non-tool windows as occluders for windows below them in Z-order
            long exStyle = 0;
            try { exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64(); } catch { }
            bool isTool = (exStyle & WS_EX_TOOLWINDOW) != 0;
            if (!isTool && clipped.Width >= 150 && clipped.Height >= 100)
            {
                occluders.Add(clipped);
            }

            return true;
        }, IntPtr.Zero);

        return matches;
    }
}
