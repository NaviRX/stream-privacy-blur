using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;

namespace StreamPrivacyBlur.Agent;

public sealed class EdgeDetectionResult
{
    public bool IsBrowserForeground { get; init; }
    public string BrowserProcessName { get; init; } = "";
    public string WindowTitle { get; init; } = "";
    public PixelRect BrowserWindowRect { get; init; }
    public PixelRect RenderViewportRect { get; init; }
    public bool AddressBarFocused { get; init; }
    public bool SensitivePageDetected { get; init; }
    public bool FallbackWebSearchFocused { get; init; }
    public List<PixelRect> AddressBarRects { get; } = [];
    public List<PixelRect> FallbackWebRects { get; } = [];
}

public sealed class EdgeUiaDetector
{
    private readonly Dictionary<uint, string> _pidNameCache = new();
    private DateTime _lastPidCacheCleanup = DateTime.UtcNow;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private string GetProcessNameCached(uint pid)
    {
        if (pid == 0) return "";
        if ((DateTime.UtcNow - _lastPidCacheCleanup).TotalMinutes > 5)
        {
            _pidNameCache.Clear();
            _lastPidCacheCleanup = DateTime.UtcNow;
        }

        if (_pidNameCache.TryGetValue(pid, out string? name))
            return name;

        string result = "";
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            result = proc.ProcessName;
        }
        catch
        {
            result = "";
        }
        _pidNameCache[pid] = result;
        return result;
    }

    private static string GetWindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        int len = GetWindowText(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : "";
    }

    private static string GetWindowClass(IntPtr hWnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : "";
    }

    private static PixelRect ToPixelRect(RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);

    private static PixelRect FindRenderViewportRect(IntPtr browserHwnd, PixelRect winRect, double dpiScale)
    {
        PixelRect bestRender = default;
        double bestRenderArea = 0;
        PixelRect bestD3d = default;
        double bestD3dArea = 0;

        EnumChildWindows(browserHwnd, (child, _) =>
        {
            if (!IsWindowVisible(child)) return true;
            string cls = GetWindowClass(child);
            if (cls == "Chrome_RenderWidgetHostHWND" || cls == "Intermediate D3D Window")
            {
                if (GetWindowRect(child, out RECT cr))
                {
                    var pr = ToPixelRect(cr);
                    double area = pr.Width * pr.Height;
                    if (cls == "Chrome_RenderWidgetHostHWND" && area > bestRenderArea)
                    {
                        bestRender = pr;
                        bestRenderArea = area;
                    }
                    else if (cls == "Intermediate D3D Window" && area > bestD3dArea)
                    {
                        bestD3d = pr;
                        bestD3dArea = area;
                    }
                }
            }
            return true;
        }, IntPtr.Zero);

        if (bestRender.IsValid)
            return bestRender;

        if (bestD3d.IsValid && bestD3d.Height > 120 * dpiScale)
        {
            return new PixelRect(
                bestD3d.Left,
                bestD3d.Top + 86.0 * dpiScale,
                bestD3d.Right,
                bestD3d.Bottom);
        }

        return new PixelRect(
            winRect.Left + 8.0 * dpiScale,
            winRect.Top + 88.0 * dpiScale,
            winRect.Right - 8.0 * dpiScale,
            winRect.Bottom - 8.0 * dpiScale);
    }

    private static List<PixelRect> FindBrowserDropdownPopups(uint browserPid, IntPtr mainHwnd, PixelRect anchorRect, double dpiScale)
    {
        var popups = new List<PixelRect>();
        EnumWindows((hwnd, _) =>
        {
            if (hwnd == mainHwnd || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != browserPid) return true;

            string cls = GetWindowClass(hwnd);
            if (!cls.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal))
                return true;

            if (!GetWindowRect(hwnd, out RECT r)) return true;
            var pr = ToPixelRect(r);
            if (pr.Width < 180 * dpiScale || pr.Height < 40 * dpiScale)
                return true;

            bool horizOverlap = pr.Left < anchorRect.Right + 60 * dpiScale && pr.Right > anchorRect.Left - 60 * dpiScale;
            bool belowAnchor = pr.Top >= anchorRect.Top - 24 * dpiScale && pr.Top <= anchorRect.Bottom + 90 * dpiScale;
            if (horizOverlap && belowAnchor)
            {
                popups.Add(pr);
            }
            return true;
        }, IntPtr.Zero);

        return popups;
    }

    public EdgeDetectionResult Detect(AgentConfig config, bool extensionConnected)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || IsIconic(fg))
            return new EdgeDetectionResult { IsBrowserForeground = false };

        GetWindowThreadProcessId(fg, out uint pid);
        string procName = GetProcessNameCached(pid);
        bool isSupported = !string.IsNullOrEmpty(procName) &&
            config.SupportedBrowserProcesses.Any(b => b.Equals(procName, StringComparison.OrdinalIgnoreCase));
        if (!isSupported)
            return new EdgeDetectionResult { IsBrowserForeground = false };

        if (!GetWindowRect(fg, out RECT rawWinRect))
            return new EdgeDetectionResult { IsBrowserForeground = false };

        var winRect = ToPixelRect(rawWinRect);
        if (!winRect.IsValid)
            return new EdgeDetectionResult { IsBrowserForeground = false };

        double dpiScale = 1.0;
        try
        {
            uint dpi = GetDpiForWindow(fg);
            if (dpi >= 96) dpiScale = dpi / 96.0;
        }
        catch { }

        string title = GetWindowTitle(fg);
        var renderRect = FindRenderViewportRect(fg, winRect, dpiScale);

        bool sensitiveByTitle = config.SensitivePagesEnabled &&
            config.SensitiveTitleKeywords.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase));

        bool addressFocused = false;
        bool sensitiveByUrl = false;
        bool fallbackWebFocused = false;
        var addrRects = new List<PixelRect>();
        var webFallbackRects = new List<PixelRect>();

        if (config.AddressBarEnabled || config.SensitivePagesEnabled || (!extensionConnected && config.WebSearchEnabled))
        {
            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused != null && focused.Current.ProcessId == (int)pid)
                {
                    var ctrlType = focused.Current.ControlType;
                    string clsName = focused.Current.ClassName ?? "";
                    string autoId = focused.Current.AutomationId ?? "";
                    string name = focused.Current.Name ?? "";
                    Rect br = focused.Current.BoundingRectangle;

                    bool hasRect = !br.IsEmpty && !double.IsInfinity(br.Width) && br.Width > 20 && br.Height > 10;
                    var focusRect = hasRect ? new PixelRect(br.Left, br.Top, br.Right, br.Bottom) : default;

                    bool isEditLike = ctrlType == ControlType.Edit || ctrlType == ControlType.ComboBox;
                    bool isTopChromeBand = hasRect && focusRect.Top <= winRect.Top + 190 * dpiScale;

                    bool isOmnibox = isEditLike && (
                        clsName.Contains("Omnibox", StringComparison.OrdinalIgnoreCase) ||
                        autoId.Equals("view_1022", StringComparison.OrdinalIgnoreCase) ||
                        (isTopChromeBand && (
                            name.Contains("주소", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Address", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("검색 창", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("검색창", StringComparison.OrdinalIgnoreCase))));

                    if (isOmnibox && hasRect)
                    {
                        if (config.SensitivePagesEnabled && focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
                        {
                            string urlVal = vp.Current.Value ?? "";
                            if (config.SensitiveUrlPrefixes.Any(p => urlVal.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                            {
                                sensitiveByUrl = true;
                            }
                        }

                        if (config.AddressBarEnabled)
                        {
                            addressFocused = true;
                            addrRects.Add(focusRect);

                            double predictedH = Math.Max(220, config.PredictedDropdownHeightPx) * dpiScale;
                            double dropBottom = Math.Min(winRect.Bottom, focusRect.Bottom + predictedH);
                            addrRects.Add(new PixelRect(
                                focusRect.Left - 24 * dpiScale,
                                focusRect.Bottom - 2,
                                focusRect.Right + 24 * dpiScale,
                                dropBottom));

                            var popups = FindBrowserDropdownPopups(pid, fg, focusRect, dpiScale);
                            addrRects.AddRange(popups);
                        }
                    }
                    else if (!extensionConnected && config.WebSearchEnabled && isEditLike && hasRect && !isTopChromeBand)
                    {
                        bool isSearchInput =
                            name.Contains("검색", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("query", StringComparison.OrdinalIgnoreCase);

                        if (isSearchInput)
                        {
                            fallbackWebFocused = true;
                            webFallbackRects.Add(focusRect);
                            double dropBottom = Math.Min(renderRect.Bottom, focusRect.Bottom + 380 * dpiScale);
                            webFallbackRects.Add(new PixelRect(
                                focusRect.Left - 12 * dpiScale,
                                focusRect.Bottom - 2,
                                focusRect.Right + 12 * dpiScale,
                                dropBottom));
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient UIA exceptions during rapid focus shifts
            }
        }

        var result = new EdgeDetectionResult
        {
            IsBrowserForeground = true,
            BrowserProcessName = procName,
            WindowTitle = title,
            BrowserWindowRect = winRect,
            RenderViewportRect = renderRect,
            AddressBarFocused = addressFocused,
            SensitivePageDetected = sensitiveByTitle || sensitiveByUrl,
            FallbackWebSearchFocused = fallbackWebFocused
        };
        result.AddressBarRects.AddRange(addrRects);
        result.FallbackWebRects.AddRange(webFallbackRects);
        return result;
    }
}
