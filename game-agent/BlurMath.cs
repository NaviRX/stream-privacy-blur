using System.Globalization;
using System.Text;

namespace StreamPrivacyBlur.Agent;

public readonly record struct PixelRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    public bool IsValid => Width > 1.0 && Height > 1.0;

    public PixelRect Inflate(double pad) => new(Left - pad, Top - pad, Right + pad, Bottom + pad);
}

public readonly record struct CssRect(double Left, double Top, double Right, double Bottom);

public readonly record struct NormRect(double X0, double Y0, double X1, double Y1)
{
    public bool IsValid => X1 > X0 + 0.001 && Y1 > Y0 + 0.001;
}

public static class BlurMath
{
    public static NormRect? ClipAndNormalize(PixelRect rect, PixelRect monitorBounds, double padPx)
    {
        if (!rect.IsValid || !monitorBounds.IsValid)
            return null;

        PixelRect expanded = padPx > 0 ? rect.Inflate(padPx) : rect;

        double left = Math.Max(expanded.Left, monitorBounds.Left);
        double top = Math.Max(expanded.Top, monitorBounds.Top);
        double right = Math.Min(expanded.Right, monitorBounds.Right);
        double bottom = Math.Min(expanded.Bottom, monitorBounds.Bottom);

        if (right <= left + 1.0 || bottom <= top + 1.0)
            return null;

        double x0 = Math.Clamp((left - monitorBounds.Left) / monitorBounds.Width, 0.0, 1.0);
        double y0 = Math.Clamp((top - monitorBounds.Top) / monitorBounds.Height, 0.0, 1.0);
        double x1 = Math.Clamp((right - monitorBounds.Left) / monitorBounds.Width, 0.0, 1.0);
        double y1 = Math.Clamp((bottom - monitorBounds.Top) / monitorBounds.Height, 0.0, 1.0);

        var nr = new NormRect(x0, y0, x1, y1);
        return nr.IsValid ? nr : null;
    }

    public static PixelRect? MapViewportCssRectToPixels(
        CssRect css,
        double viewportWidth,
        double viewportHeight,
        PixelRect renderHostPixels)
    {
        if (viewportWidth <= 1.0 || viewportHeight <= 1.0 || !renderHostPixels.IsValid)
            return null;

        double left = renderHostPixels.Left + (css.Left / viewportWidth) * renderHostPixels.Width;
        double top = renderHostPixels.Top + (css.Top / viewportHeight) * renderHostPixels.Height;
        double right = renderHostPixels.Left + (css.Right / viewportWidth) * renderHostPixels.Width;
        double bottom = renderHostPixels.Top + (css.Bottom / viewportHeight) * renderHostPixels.Height;

        left = Math.Max(left, renderHostPixels.Left);
        top = Math.Max(top, renderHostPixels.Top);
        right = Math.Min(right, renderHostPixels.Right);
        bottom = Math.Min(bottom, renderHostPixels.Bottom);

        var r = new PixelRect(left, top, right, bottom);
        return r.IsValid ? r : null;
    }

    public static List<NormRect> MergeOverlappingRects(IReadOnlyList<NormRect> input, int maxCount = 8, double gapTolerance = 0.008)
    {
        var list = new List<NormRect>(input.Count);
        foreach (var r in input)
        {
            if (r.IsValid)
                list.Add(r);
        }

        bool mergedAny = true;
        while (mergedAny && list.Count > 1)
        {
            mergedAny = false;
            for (int i = 0; i < list.Count && !mergedAny; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    if (IntersectsOrClose(list[i], list[j], gapTolerance))
                    {
                        list[i] = Union(list[i], list[j]);
                        list.RemoveAt(j);
                        mergedAny = true;
                        break;
                    }
                }
            }
        }

        if (list.Count > maxCount)
        {
            list.Sort((a, b) => Area(b).CompareTo(Area(a)));
            list = list.GetRange(0, maxCount);
        }

        return list;
    }

    private static bool IntersectsOrClose(NormRect a, NormRect b, double tol)
    {
        return a.X0 <= b.X1 + tol && a.X1 + tol >= b.X0 &&
               a.Y0 <= b.Y1 + tol && a.Y1 + tol >= b.Y0;
    }

    private static NormRect Union(NormRect a, NormRect b)
    {
        return new NormRect(
            Math.Min(a.X0, b.X0),
            Math.Min(a.Y0, b.Y0),
            Math.Max(a.X1, b.X1),
            Math.Max(a.Y1, b.Y1));
    }

    private static double Area(NormRect r) => (r.X1 - r.X0) * (r.Y1 - r.Y0);

    public static string SerializePacket(string token, long seq, int flags, IReadOnlyList<NormRect> rects)
    {
        var sb = new StringBuilder(160);
        sb.Append("SPB1|");
        sb.Append(token);
        sb.Append('|');
        sb.Append(seq);
        sb.Append('|');
        sb.Append(flags);
        sb.Append('|');
        int count = Math.Min(rects.Count, 8);
        sb.Append(count);
        sb.Append('|');
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(';');
            var r = rects[i];
            sb.Append(r.X0.ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append(',');
            sb.Append(r.Y0.ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append(',');
            sb.Append(r.X1.ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append(',');
            sb.Append(r.Y1.ToString("0.0000", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}

/// <summary>
/// Asymmetric Time-Window Envelope for video pipeline sync.
/// Works seamlessly in 1PC (no render delay), 2PC capture-card (no render delay),
/// and 2PC with OBS Render Delay filter:
///   - Blur turns ON at (VideoDelayMs - LeadSafetyMs) so it leads video by LeadSafetyMs (zero leak).
///   - Blur turns OFF at (VideoDelayMs + TrailSafetyMs) so it clears after delayed video exits.
///   - During window drag/scroll, taking the union over [now - releaseDelay, now - onsetDelay]
///     keeps the moving region covered at the exact delayed frame without premature uncovering.
/// </summary>
public sealed class AsymmetricTimingBuffer
{
    private readonly record struct Sample(long TimestampMs, IReadOnlyList<NormRect> Rects, int Flags);
    private readonly List<Sample> _history = new(64);
    private int _videoDelayMs;
    private int _leadSafetyMs;
    private int _trailSafetyMs;

    public AsymmetricTimingBuffer(int videoDelayMs, int leadSafetyMs, int trailSafetyMs)
    {
        UpdateTiming(videoDelayMs, leadSafetyMs, trailSafetyMs);
    }

    public void UpdateTiming(int videoDelayMs, int leadSafetyMs, int trailSafetyMs)
    {
        _videoDelayMs = Math.Clamp(videoDelayMs, 0, 1500);
        _leadSafetyMs = Math.Clamp(leadSafetyMs, 0, 300);
        _trailSafetyMs = Math.Clamp(trailSafetyMs, 0, 800);
    }

    public int OnsetDelayMs => Math.Max(0, _videoDelayMs - _leadSafetyMs);
    public int ReleaseDelayMs => Math.Max(20, _videoDelayMs + _trailSafetyMs);

    public void Clear() => _history.Clear();

    public (IReadOnlyList<NormRect> Rects, int Flags) Step(
        IReadOnlyList<NormRect> currentRects,
        int currentFlags,
        long nowMs,
        bool bypassDelay = false)
    {
        if (bypassDelay)
        {
            _history.Clear();
            return (currentRects, currentFlags);
        }

        // Record current snapshot
        var copy = currentRects.Count > 0 ? new List<NormRect>(currentRects) : (IReadOnlyList<NormRect>)Array.Empty<NormRect>();
        _history.Add(new Sample(nowMs, copy, currentFlags));

        long windowStart = nowMs - ReleaseDelayMs;
        long windowEnd = nowMs - OnsetDelayMs;

        // Prune snapshots older than windowStart (keep 1 sample just before windowStart for continuity)
        int pruneCount = 0;
        for (int i = 0; i < _history.Count - 1; i++)
        {
            if (_history[i + 1].TimestampMs < windowStart)
                pruneCount = i + 1;
            else
                break;
        }
        if (pruneCount > 0)
            _history.RemoveRange(0, pruneCount);

        var combined = new List<NormRect>();
        int combinedFlags = 0;

        for (int i = 0; i < _history.Count; i++)
        {
            var s = _history[i];
            long sampleEnd = (i + 1 < _history.Count) ? _history[i + 1].TimestampMs : nowMs;
            // Sample covers [s.TimestampMs, sampleEnd]. Check overlap with [windowStart, windowEnd]
            if (sampleEnd >= windowStart && s.TimestampMs <= windowEnd)
            {
                if (s.Rects.Count > 0)
                {
                    combined.AddRange(s.Rects);
                    combinedFlags |= s.Flags;
                }
            }
        }

        if (combined.Count == 0)
            return (Array.Empty<NormRect>(), 0);

        return (BlurMath.MergeOverlappingRects(combined, maxCount: 8), combinedFlags);
    }
}
