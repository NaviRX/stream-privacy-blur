using System.Net;
using System.Net.Sockets;
using System.Text;

namespace StreamPrivacyBlur.Agent;

public sealed class ObsLiveStatus
{
    public bool ObsConnected { get; init; }
    public bool IsStreaming { get; init; }
    public bool IsRecording { get; init; }
    public int DetectedGpuDelayMs { get; init; }
}

public sealed class UdpBlurSender : IDisposable
{
    private readonly UdpClient _udp = new();
    private string _host;
    private int _port;
    private string _token;
    private long _seq;
    private string _lastSignature = "";
    private long _lastSentMs;
    private long _lastPingMs;
    private int _clearBurstRemaining;

    private volatile bool _obsStreaming;
    private volatile bool _obsRecording;
    private volatile int _obsDetectedDelayMs;
    private long _lastReplyUtcMs;

    public long Sequence => _seq;
    public long TotalSentPackets { get; private set; }
    public string LastPayload { get; private set; } = "";

    public UdpBlurSender(string host, int port, string token)
    {
        _host = host;
        _port = port;
        _token = token;
        // Bind ephemeral local port so OBS Lua can reply with SPB_STAT|<stream>|<rec>|<gpu_delay>
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        _udp.Client.Blocking = false;
    }

    public void UpdateTarget(string host, int port, string token)
    {
        _host = host;
        _port = port;
        _token = token;
    }

    public ObsLiveStatus GetLiveStatus(long nowMs)
    {
        bool connected = _lastReplyUtcMs > 0 && (nowMs - _lastReplyUtcMs) <= 6000;
        return new ObsLiveStatus
        {
            ObsConnected = connected,
            IsStreaming = connected && _obsStreaming,
            IsRecording = connected && _obsRecording,
            DetectedGpuDelayMs = connected ? _obsDetectedDelayMs : 0
        };
    }

    public void PollReplies(long nowMs)
    {
        try
        {
            while (_udp.Available > 0)
            {
                IPEndPoint remote = new(IPAddress.Any, 0);
                byte[] data = _udp.Receive(ref remote);
                string text = Encoding.UTF8.GetString(data).Trim();
                // Format: SPB_STAT|<streaming:0|1>|<recording:0|1>|<detected_gpu_delay_ms>
                if (text.StartsWith("SPB_STAT|", StringComparison.Ordinal))
                {
                    string[] parts = text.Split('|');
                    if (parts.Length >= 3)
                    {
                        _obsStreaming = parts[1] == "1";
                        _obsRecording = parts[2] == "1";
                        if (parts.Length >= 4 && int.TryParse(parts[3], out int d))
                            _obsDetectedDelayMs = d;
                        _lastReplyUtcMs = nowMs;
                    }
                }
            }
        }
        catch
        {
            // Non-blocking socket would-block / ICMP port unreachable when OBS is closed; safe to ignore
        }
    }

    public void TickPingObs(long nowMs)
    {
        if (nowMs - _lastPingMs < 500) return;
        _lastPingMs = nowMs;
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes($"SPB_PING|{_token}");
            _udp.Send(bytes, bytes.Length, _host, _port);
        }
        catch { }
    }

    public void TickSend(IReadOnlyList<NormRect> rects, int flags, long nowMs)
    {
        PollReplies(nowMs);
        TickPingObs(nowMs);

        string sig = BuildSignature(rects, flags);
        bool changed = !string.Equals(sig, _lastSignature, StringComparison.Ordinal);
        bool isActive = rects.Count > 0;

        bool shouldSend = false;
        int burst = 1;

        if (changed)
        {
            shouldSend = true;
            if (isActive)
            {
                burst = 2;
                _clearBurstRemaining = 0;
            }
            else
            {
                _clearBurstRemaining = 2;
            }
        }
        else if (isActive && (nowMs - _lastSentMs) >= 200)
        {
            shouldSend = true;
        }
        else if (!isActive && _clearBurstRemaining > 0 && (nowMs - _lastSentMs) >= 40)
        {
            shouldSend = true;
            _clearBurstRemaining--;
        }

        if (!shouldSend) return;

        _lastSignature = sig;
        _lastSentMs = nowMs;

        for (int i = 0; i < burst; i++)
        {
            SendNow(rects, flags);
        }
    }

    public void SendClearImmediate()
    {
        SendNow(Array.Empty<NormRect>(), 0);
        SendNow(Array.Empty<NormRect>(), 0);
        _lastSignature = "0:";
    }

    private void SendNow(IReadOnlyList<NormRect> rects, int flags)
    {
        _seq++;
        string payload = BlurMath.SerializePacket(_token, _seq, flags, rects);
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        try
        {
            _udp.Send(bytes, bytes.Length, _host, _port);
            TotalSentPackets++;
            LastPayload = payload;
        }
        catch { }
    }

    private static string BuildSignature(IReadOnlyList<NormRect> rects, int flags)
    {
        if (rects.Count == 0) return $"0:{flags}";
        var sb = new StringBuilder(96);
        sb.Append(flags).Append(':');
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            sb.Append((int)Math.Round(r.X0 * 1000)).Append(',')
              .Append((int)Math.Round(r.Y0 * 1000)).Append(',')
              .Append((int)Math.Round(r.X1 * 1000)).Append(',')
              .Append((int)Math.Round(r.Y1 * 1000)).Append(';');
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        try { SendClearImmediate(); } catch { }
        _udp.Dispose();
    }
}
