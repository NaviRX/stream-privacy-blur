using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace StreamPrivacyBlur.Agent;

public sealed class UpdateCheckResult
{
    public bool UpdateAvailable { get; init; }
    public string CurrentVersion { get; init; } = "";
    public string LatestVersion { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string ExpectedSha256 { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string Message { get; init; } = "";
}

public static class AutoUpdater
{
    public const string CurrentVersion = "2.2.0";
    public const string ReleaseFeed = "https://api.github.com/repos/NaviRX/stream-privacy-blur/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"StreamPrivacyBlur/{CurrentVersion}");
        return c;
    }

    public static bool IsNewerVersion(string candidate, string current)
    {
        if (!TryParseSemVer(candidate, out var cVer) || !TryParseSemVer(current, out var curVer))
            return false;
        return cVer > curVer;
    }

    private static bool TryParseSemVer(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string cleaned = raw.Trim().TrimStart('v', 'V');
        int dash = cleaned.IndexOf('-');
        if (dash >= 0) cleaned = cleaned[..dash];
        return Version.TryParse(cleaned, out version!);
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(string manifestUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl))
        {
            return new UpdateCheckResult
            {
                UpdateAvailable = false,
                CurrentVersion = CurrentVersion,
                Message = "업데이트 URL이 설정되어 있지 않습니다 (설정 창에서 GitHub Releases 또는 매니페스트 URL을 입력할 수 있습니다)."
            };
        }

        if (!Uri.TryCreate(manifestUrl.Trim(), UriKind.Absolute, out var feed) || feed.Scheme != Uri.UriSchemeHttps)
            return new UpdateCheckResult { Message = "HTTPS 업데이트 주소를 입력해 주세요." };

        try
        {
            using var resp = await Http.GetAsync(feed, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    UpdateAvailable = false,
                    CurrentVersion = CurrentVersion,
                    Message = $"업데이트 서버 응답 오류 (HTTP {(int)resp.StatusCode})"
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            return ParseManifestJson(json, CurrentVersion);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                UpdateAvailable = false,
                CurrentVersion = CurrentVersion,
                Message = $"업데이트 확인 실패: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Supports both GitHub Releases API JSON (tag_name + assets[]) and simple custom manifest JSON
    /// ({ "version": "2.2.0", "downloadUrl": "...", "sha256": "...", "notes": "..." }).
    /// </summary>
    public static UpdateCheckResult ParseManifestJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string latestVer = "";
        string downloadUrl = "";
        string sha256 = "";
        string notes = "";

        if (root.TryGetProperty("version", out var verEl))
        {
            // Custom manifest format
            latestVer = verEl.GetString() ?? "";
            if (root.TryGetProperty("downloadUrl", out var urlEl)) downloadUrl = urlEl.GetString() ?? "";
            if (root.TryGetProperty("sha256", out var hashEl)) sha256 = hashEl.GetString() ?? "";
            if (root.TryGetProperty("notes", out var notesEl)) notes = notesEl.GetString() ?? "";
        }
        else if (root.TryGetProperty("tag_name", out var tagEl))
        {
            // GitHub Releases API format
            latestVer = tagEl.GetString() ?? "";
            if (root.TryGetProperty("body", out var bodyEl)) notes = bodyEl.GetString() ?? "";
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string dl = a.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    if (!name.Equals("StreamPrivacyBlur-Setup.exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    downloadUrl = dl;
                    string digest = a.TryGetProperty("digest", out var value) ? value.GetString() ?? "" : "";
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        sha256 = digest[7..];
                    break;
                }
            }
        }

        bool newer = IsNewerVersion(latestVer, currentVersion);
        sha256 = sha256.Trim().ToLowerInvariant();
        bool canApply = Uri.TryCreate(downloadUrl, UriKind.Absolute, out var download) &&
            download.Scheme == Uri.UriSchemeHttps && IsSha256(sha256);
        return new UpdateCheckResult
        {
            UpdateAvailable = newer && canApply,
            CurrentVersion = currentVersion,
            LatestVersion = latestVer,
            DownloadUrl = downloadUrl,
            ExpectedSha256 = sha256,
            ReleaseNotes = notes,
            Message = !newer ? $"현재 최신 버전({currentVersion})을 사용 중입니다."
                : canApply ? $"새 버전 {latestVer}을(를) 사용할 수 있습니다 (현재 {currentVersion})."
                : "새 버전의 HTTPS 설치 파일 주소 또는 SHA-256 검증값이 없어 업데이트를 중단했습니다."
        };
    }

    private static bool IsSha256(string hash) => hash.Length == 64 && hash.All(Uri.IsHexDigit);

    public static async Task<(bool Ok, string Message)> DownloadAndLaunchUpdateAsync(
        UpdateCheckResult info,
        string installDir,
        CancellationToken ct = default)
    {
        if (!info.UpdateAvailable || string.IsNullOrWhiteSpace(info.DownloadUrl))
            return (false, "적용할 업데이트 정보가 없습니다.");

        if (!Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !IsSha256(info.ExpectedSha256))
            return (false, "HTTPS 주소와 SHA-256 검증값이 모두 필요합니다.");

        string stagePath = Path.Combine(Path.GetTempPath(), $"StreamPrivacyBlur-Update-{Guid.NewGuid():N}.exe");
        try
        {
            using (var resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = File.Create(stagePath);
                await netStream.CopyToAsync(fs, ct);
            }

            if (!VerifyDownload(stagePath, info.ExpectedSha256))
            {
                try { File.Delete(stagePath); } catch { }
                return (false, "업데이트 파일의 SHA-256 무결성 검증에 실패해 설치를 중단했습니다.");
            }

            Process.Start(new ProcessStartInfo(stagePath, $"--apply-update \"{installDir}\"")
            {
                UseShellExecute = true
            });
            return (true, $"업데이트({info.LatestVersion}) 적용을 시작합니다.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(stagePath)) File.Delete(stagePath); } catch { }
            return (false, $"업데이트 다운로드 오류: {ex.Message}");
        }
    }

    internal static bool VerifyDownload(string filePath, string expectedSha256)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Invoked by downloaded new executable with: --apply-update "<installDir>"
    /// Safely stops the running agent, replaces executable + embedded extension/Lua files, and restarts agent.
    /// </summary>
    public static int ApplySelfUpdate(string targetInstallDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetInstallDir) || !Directory.Exists(targetInstallDir))
                return 1;

            int myPid = Environment.ProcessId;
            foreach (string name in new[] { "StreamPrivacyBlur", "StreamPrivacyBlurAgent" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    if (p.Id == myPid) continue;
                    try { p.Kill(); p.WaitForExit(4000); } catch { }
                }
            }
            Thread.Sleep(500);

            string currentExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            string destExe = Path.Combine(targetInstallDir, "StreamPrivacyBlur.exe");
            if (!string.IsNullOrEmpty(currentExe) &&
                !Path.GetFullPath(currentExe).Equals(Path.GetFullPath(destExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, destExe, overwrite: true);
            }

            // Refresh browser extension files in place
            EmbeddedAssets.ExtractExtension(targetInstallDir);

            // Refresh OBS Lua script if installed on this PC and OBS is not currently running
            string obsScriptDir = ObsScenePatcher.GetObsScriptsInstallDir();
            string existingLua = Path.Combine(obsScriptDir, "stream_privacy_blur.lua");
            string secretPath = Path.Combine(obsScriptDir, "spb-secret.txt");
            if (File.Exists(existingLua) && !ObsScenePatcher.IsObsRunning())
            {
                string existingSecret = File.Exists(secretPath) ? File.ReadAllText(secretPath).Trim() : "";
                EmbeddedAssets.ExtractObsLuaScript(obsScriptDir, existingSecret);
            }

            Process.Start(new ProcessStartInfo(destExe, "--agent")
            {
                WorkingDirectory = targetInstallDir,
                UseShellExecute = true
            });
            return 0;
        }
        catch
        {
            return 1;
        }
    }
}
