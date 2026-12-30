using System.Runtime.InteropServices;

namespace StreamPrivacyBlur.Agent;

public sealed class MonitorDescriptor
{
    public string GdiDeviceName { get; init; } = "";
    public PixelRect Bounds { get; init; }
    public bool IsPrimary { get; init; }
    public List<string> TargetFriendlyNames { get; } = [];
    public List<string> TargetDevicePaths { get; } = [];
    public double DpiScale { get; init; } = 1.0;

    public string DisplayLabel
    {
        get
        {
            string names = TargetFriendlyNames.Count > 0
                ? string.Join(" + ", TargetFriendlyNames.Distinct())
                : GdiDeviceName;
            string prim = IsPrimary ? " [주 모니터]" : "";
            return $"{names} ({(int)Bounds.Width}x{(int)Bounds.Height} @ {(int)Bounds.Left},{(int)Bounds.Top}){prim}";
        }
    }
}

public static class DisplayTopology
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 2;
    private const uint MONITORINFOF_PRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology;
        public uint rotation; public uint scaling; public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering; [MarshalAs(UnmanagedType.Bool)] public bool targetAvailable; public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_2DREGION { public uint cx; public uint cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_VIDEO_SIGNAL_INFO
    {
        public ulong pixelRate; public DISPLAYCONFIG_RATIONAL hSyncFreq; public DISPLAYCONFIG_RATIONAL vSyncFreq;
        public DISPLAYCONFIG_2DREGION activeSize; public DISPLAYCONFIG_2DREGION totalSize;
        public uint videoStandard; public uint scanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_TARGET_MODE { public DISPLAYCONFIG_VIDEO_SIGNAL_INFO targetVideoSignalInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SOURCE_MODE
    {
        public uint width; public uint height; public uint pixelFormat; public POINTL position;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct DISPLAYCONFIG_MODE_INFO_UNION
    {
        [FieldOffset(0)] public DISPLAYCONFIG_TARGET_MODE targetMode;
        [FieldOffset(0)] public DISPLAYCONFIG_SOURCE_MODE sourceMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType; public uint id; public LUID adapterId; public DISPLAYCONFIG_MODE_INFO_UNION info;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public uint type; public uint size; public LUID adapterId; public uint id;
        public uint flags; public uint outputTechnology; public ushort edidManufactureId;
        public ushort edidProductCodeId; public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public uint type; public uint size; public LUID adapterId; public uint id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    public static List<MonitorDescriptor> EnumerateMonitors()
    {
        var byGdi = new Dictionary<string, MonitorDescriptor>(StringComparer.OrdinalIgnoreCase);

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                double dpiScale = 1.0;
                try
                {
                    if (GetDpiForMonitor(hMon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                        dpiScale = dpiX / 96.0;
                }
                catch { }

                var desc = new MonitorDescriptor
                {
                    GdiDeviceName = mi.szDevice,
                    Bounds = new PixelRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                    IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                    DpiScale = dpiScale
                };
                byGdi[mi.szDevice] = desc;
            }
            return true;
        }, IntPtr.Zero);

        // Enrich with friendly monitor names and clone targets from QueryDisplayConfig
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) == 0 && pathCount > 0)
            {
                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) == 0)
                {
                    for (int i = 0; i < pathCount; i++)
                    {
                        var p = paths[i];
                        var sname = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                        {
                            type = 1,
                            size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = p.sourceInfo.adapterId,
                            id = p.sourceInfo.id
                        };
                        if (DisplayConfigGetDeviceInfo(ref sname) != 0) continue;

                        if (!byGdi.TryGetValue(sname.viewGdiDeviceName, out var mon)) continue;

                        var tname = new DISPLAYCONFIG_TARGET_DEVICE_NAME
                        {
                            type = 2,
                            size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                            adapterId = p.targetInfo.adapterId,
                            id = p.targetInfo.id
                        };
                        if (DisplayConfigGetDeviceInfo(ref tname) == 0)
                        {
                            if (!string.IsNullOrWhiteSpace(tname.monitorFriendlyDeviceName))
                                mon.TargetFriendlyNames.Add(tname.monitorFriendlyDeviceName.Trim());
                            if (!string.IsNullOrWhiteSpace(tname.monitorDevicePath))
                                mon.TargetDevicePaths.Add(tname.monitorDevicePath.Trim());
                        }
                    }
                }
            }
        }
        catch { }

        return byGdi.Values.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.GdiDeviceName).ToList();
    }

    public static MonitorDescriptor? SelectCaptureMonitor(IReadOnlyList<MonitorDescriptor> monitors, string preference)
    {
        if (monitors.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(preference) && !preference.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var exact = monitors.FirstOrDefault(m =>
                m.GdiDeviceName.Equals(preference, StringComparison.OrdinalIgnoreCase) ||
                m.TargetFriendlyNames.Any(n => n.Contains(preference, StringComparison.OrdinalIgnoreCase)));
            if (exact != null) return exact;
        }

        // Priority 1: Cloned / connected to a capture card (Elgato / 4K Pro / GC575 / GC570 / Capture)
        string[] captureHints = ["Elgato", "4K Pro", "4KPro", "GC575", "GC570", "Capture", "AVX"];
        var captureCloned = monitors.FirstOrDefault(m =>
            m.Bounds.Width >= 3800 &&
            (m.TargetFriendlyNames.Any(n => captureHints.Any(h => n.Contains(h, StringComparison.OrdinalIgnoreCase))) ||
             m.TargetDevicePaths.Any(p => captureHints.Any(h => p.Contains(h, StringComparison.OrdinalIgnoreCase)))));
        if (captureCloned != null) return captureCloned;

        // Priority 2: Primary 4K monitor (3840x2160)
        var primary4k = monitors.FirstOrDefault(m => m.IsPrimary && m.Bounds.Width >= 3800 && m.Bounds.Height >= 2100);
        if (primary4k != null) return primary4k;

        // Priority 3: Any 4K monitor (e.g. AW2725Q)
        var any4k = monitors.FirstOrDefault(m => m.Bounds.Width >= 3800 && m.Bounds.Height >= 2100);
        if (any4k != null) return any4k;

        // Priority 4: Primary monitor
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }
}
