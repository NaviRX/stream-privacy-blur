using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace StreamPrivacyBlur.Agent;

public sealed class BrowserStatePayload
{
    public string Site { get; set; } = "";
    public bool SensitivePage { get; set; }
    public double ViewportWidth { get; set; }
    public double ViewportHeight { get; set; }
    public List<BrowserRectDto> Rects { get; set; } = [];
}

public sealed class BrowserRectDto
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Right { get; set; }
    public double Bottom { get; set; }
}

public sealed class LocalBrowserBridge : IDisposable
{
    private readonly int _port;
    private readonly Func<object> _healthProvider;
    private readonly Func<bool?, bool>? _masterToggleHandler;
    private readonly Action<string> _log;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private Task? _acceptTask;
    private BrowserStatePayload _latestState = new();
    private long _lastUpdateUtcMs;
    private long _lastHeartbeatUtcMs;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public LocalBrowserBridge(int port, Func<object> healthProvider, Action<string> log, Func<bool?, bool>? masterToggleHandler = null)
    {
        _port = port;
        _healthProvider = healthProvider;
        _log = log;
        _masterToggleHandler = masterToggleHandler;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _log($"Local browser bridge listening on http://127.0.0.1:{_port}");
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public bool IsExtensionRecentlyActive(long nowUtcMs, int maxAgeMs = 10000)
    {
        lock (_sync)
        {
            return _lastHeartbeatUtcMs > 0 && (nowUtcMs - _lastHeartbeatUtcMs) <= maxAgeMs;
        }
    }

    public (BrowserStatePayload State, bool IsFresh) GetLatestState(long nowUtcMs, int stateTtlMs = 2500)
    {
        lock (_sync)
        {
            bool fresh = _lastUpdateUtcMs > 0 && (nowUtcMs - _lastUpdateUtcMs) <= stateTtlMs;
            return (_latestState, fresh);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"Bridge accept error: {ex.Message}");
                await Task.Delay(200, ct);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.ReceiveTimeout = 2000;
            client.SendTimeout = 2000;
            using NetworkStream ns = client.GetStream();

            var buffer = new byte[16384];
            int totalRead = 0;
            int headerEnd = -1;

            while (totalRead < buffer.Length)
            {
                int n = await ns.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct);
                if (n <= 0) return;
                totalRead += n;
                headerEnd = FindHeaderEnd(buffer, totalRead);
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return;

            string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            string[] reqParts = lines[0].Split(' ');
            string method = reqParts.Length > 0 ? reqParts[0].ToUpperInvariant() : "GET";
            string path = reqParts.Length > 1 ? reqParts[1] : "/";

            int contentLength = 0;
            bool localHost = false;
            bool jsonContent = false;
            foreach (string line in lines.Skip(1))
            {
                if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                    localHost = line[5..].Trim() == $"127.0.0.1:{_port}";
                if (line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))
                    jsonContent = line[13..].Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase);
                if (line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase) &&
                    !line[7..].Trim().StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(ns, 403, "Forbidden", "", ct);
                    return;
                }
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line.Substring(15).Trim(), out contentLength);
                }
            }

            if (!localHost || (method == "POST" && (!jsonContent || contentLength is <= 0 or > 65536)))
            {
                await WriteResponseAsync(ns, 400, "Bad Request", "", ct);
                return;
            }

            int bodyStart = headerEnd + 4;
            int bodyAlreadyRead = totalRead - bodyStart;
            byte[] bodyBytes = Array.Empty<byte>();

            if (contentLength > 0 && contentLength <= 65536)
            {
                bodyBytes = new byte[contentLength];
                int copyLen = Math.Min(bodyAlreadyRead, contentLength);
                if (copyLen > 0)
                    Buffer.BlockCopy(buffer, bodyStart, bodyBytes, 0, copyLen);

                int offset = copyLen;
                while (offset < contentLength)
                {
                    int n = await ns.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), ct);
                    if (n <= 0) return;
                    offset += n;
                }
            }

            if (method == "OPTIONS")
            {
                await WriteResponseAsync(ns, 204, "No Content", "", ct);
                return;
            }

            if (method == "GET" && path.StartsWith("/health", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(_healthProvider());
                await WriteResponseAsync(ns, 200, "OK", json, ct);
                return;
            }

            if (method == "POST" && path == "/toggle")
            {
                bool desired;
                try
                {
                    using var doc = JsonDocument.Parse(bodyBytes);
                    desired = doc.RootElement.GetProperty("enabled").GetBoolean();
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
                {
                    await WriteResponseAsync(ns, 400, "Bad Request", "", ct);
                    return;
                }

                bool newState = _masterToggleHandler != null ? _masterToggleHandler(desired) : true;
                await WriteResponseAsync(ns, 200, "OK", $"{{\"ok\":true,\"enabled\":{(newState ? "true" : "false")}}}", ct);
                return;
            }

            if (method == "POST" && path.StartsWith("/state", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string jsonBody = Encoding.UTF8.GetString(bodyBytes);
                    var payload = JsonSerializer.Deserialize<BrowserStatePayload>(jsonBody, JsonOpts);
                    if (payload != null)
                    {
                        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        lock (_sync)
                        {
                            _latestState = payload;
                            _lastUpdateUtcMs = nowMs;
                            _lastHeartbeatUtcMs = nowMs;
                        }
                    }
                    await WriteResponseAsync(ns, 200, "OK", "{\"ok\":true}", ct);
                }
                catch
                {
                    await WriteResponseAsync(ns, 400, "Bad Request", "{\"ok\":false}", ct);
                }
                return;
            }

            await WriteResponseAsync(ns, 404, "Not Found", "{\"error\":\"not_found\"}", ct);
        }
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream ns, int statusCode, string reason, string body, CancellationToken ct)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await ns.WriteAsync(headerBytes, ct);
        if (bodyBytes.Length > 0)
            await ns.WriteAsync(bodyBytes, ct);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _cts.Dispose();
    }
}
