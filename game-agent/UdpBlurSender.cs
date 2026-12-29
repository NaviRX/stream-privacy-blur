using System.Net.Sockets;
using System.Text;

namespace StreamPrivacyBlur.Agent;

public sealed class UdpBlurSender : IDisposable
{
    private readonly UdpClient _udp = new();
    private string _host;
    private int _port;
    private string _token;
    private long _seq;
    private string _lastSignature = "";
    private long _lastSentMs;
    private int _clearBurstRemaining;

    public long Sequence => _seq;
    public long TotalSentPackets { get; private set; }
    public string LastPayload { get; private set; } = "";

    public UdpBlurSender(string host, int port, string token)
    {
        _host = host;
        _port = port;
        _token = token;
    }

    public void UpdateTarget(string host, int port, string token)
    {
        _host = host;
        _port = port;
        _token = token;
    }

    public void TickSend(IReadOnlyList<NormRect> rects, int flags, long nowMs)
    {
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
                // Send twice immediately on activation for zero-loss LAN delivery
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
            // Keepalive heartbeat while blur is active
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
        catch
        {
            // Transient network error; next tick will retry
        }
    }

    private static string BuildSignature(IReadOnlyList<NormRect> rects, int flags)
    {
        if (rects.Count == 0) return "0:";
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
