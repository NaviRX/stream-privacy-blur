using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StreamPrivacyBlur.Agent;

public sealed class ObsSceneInfo
{
    public string FilePath { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsActiveCollection { get; init; }
    public List<ObsVideoSourceInfo> VideoSources { get; } = [];

    public override string ToString() => IsActiveCollection ? $"{DisplayName} (현재 활성 씬 컬렉션)" : DisplayName;
}

public sealed class ObsVideoSourceInfo
{
    public string Name { get; init; } = "";
    public string SourceId { get; init; } = "";
    public int? ExistingGpuDelayMs { get; init; }
    public bool AlreadyHasSpbFilter { get; init; }

    public override string ToString()
    {
        string kind = SourceId switch
        {
            "dshow_input" or "avt_dshow_input" => "캡처보드/비디오",
            "monitor_capture" => "디스플레이 캡처",
            "window_capture" => "윈도우 캡처",
            "game_capture" => "게임 캡처",
            "ndi_source" => "NDI",
            _ => SourceId
        };
        string delay = ExistingGpuDelayMs.HasValue ? $" · 렌더링 지연 {ExistingGpuDelayMs}ms 감지됨" : " · 지연 필터 없음";
        string tag = AlreadyHasSpbFilter ? " [설치됨]" : "";
        return $"{Name} ({kind}{delay}){tag}";
    }
}

public sealed class SyncDeltaRecord
{
    public string ScenePath { get; set; } = "";
    public int AppliedDelayMs { get; set; }
    public List<AudioSyncEntry> AudioEntries { get; set; } = [];
}

public sealed class AudioSyncEntry
{
    public string TargetKey { get; set; } = ""; // "global:DesktopAudioDevice1" or "source:마이크"
    public long AddedSyncNs { get; set; }
}

public static class ObsScenePatcher
{
    public const string SpbDelayFilterUuid = "7a1d8c3e-2f4b-4a90-8c12-198470000001";
    public const string SpbDelayFilterName = "SPB 원컴 0프레임 지연";
    public const string SpbBlurFilterUuid = "5b8c9d4e-7a1f-4c2e-9f31-8b4e2a198470";

    private static readonly string[] GlobalAudioDeviceKeys =
    [
        "DesktopAudioDevice1",
        "DesktopAudioDevice2",
        "AuxAudioDevice1",
        "AuxAudioDevice2",
        "AuxAudioDevice3",
        "AuxAudioDevice4"
    ];

    private static readonly HashSet<string> VideoSourceIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "dshow_input",
        "avt_dshow_input",
        "monitor_capture",
        "window_capture",
        "game_capture",
        "ndi_source",
        "decklink-input",
        "aja_source"
    };

    private static readonly HashSet<string> AudioCapableSourceIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "wasapi_input_capture",
        "wasapi_output_capture",
        "wasapi_process_output_capture",
        "audio_capture",
        "dshow_input",
        "avt_dshow_input",
        "ffmpeg_source",
        "vlc_source",
        "browser_source",
        "ndi_source",
        "decklink-input",
        "aja_source"
    };

    public static string GetObsConfigRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio");

    public static string GetObsScriptsInstallDir(string? obsRootOverride = null) =>
        Path.Combine(obsRootOverride ?? GetObsConfigRoot(), "scripts", "stream-privacy-blur");

    private static string GetSyncStatePath(string? obsRootOverride = null) =>
        Path.Combine(GetObsScriptsInstallDir(obsRootOverride), "spb-sync-state.json");

    public static bool IsObsRunning() =>
        Process.GetProcessesByName("obs64").Length > 0 || Process.GetProcessesByName("obs32").Length > 0;

    public static List<ObsSceneInfo> DiscoverSceneCollections(string? obsRootOverride = null)
    {
        var results = new List<ObsSceneInfo>();
        string obsRoot = obsRootOverride ?? GetObsConfigRoot();
        string scenesDir = Path.Combine(obsRoot, "basic", "scenes");
        if (!Directory.Exists(scenesDir))
            return results;

        string activeFileName = ReadActiveSceneCollectionFile(obsRoot);

        foreach (string file in Directory.GetFiles(scenesDir, "*.json"))
        {
            string fname = Path.GetFileName(file);
            if (fname.Contains(".bak", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                string raw = File.ReadAllText(file, Encoding.UTF8);
                using var doc = JsonDocument.Parse(raw);
                var info = new ObsSceneInfo
                {
                    FilePath = file,
                    DisplayName = Path.GetFileNameWithoutExtension(file),
                    IsActiveCollection = fname.Equals(activeFileName, StringComparison.OrdinalIgnoreCase)
                };

                if (doc.RootElement.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var src in sourcesEl.EnumerateArray())
                    {
                        string id = src.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                        string name = src.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? "") : "";
                        if (string.IsNullOrEmpty(name) || !VideoSourceIds.Contains(id))
                            continue;

                        int gpuDelaySum = 0;
                        bool hasGpuDelay = false;
                        bool hasSpb = false;
                        if (src.TryGetProperty("filters", out var filtersEl) && filtersEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var f in filtersEl.EnumerateArray())
                            {
                                string fid = f.TryGetProperty("id", out var fidEl) ? (fidEl.GetString() ?? "") : "";
                                string fuuid = f.TryGetProperty("uuid", out var fuEl) ? (fuEl.GetString() ?? "") : "";
                                bool enabled = !f.TryGetProperty("enabled", out var enEl) || enEl.GetBoolean();
                                if (fid.Equals("gpu_delay", StringComparison.OrdinalIgnoreCase) && enabled &&
                                    !fuuid.Equals(SpbDelayFilterUuid, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (f.TryGetProperty("settings", out var fset) && fset.TryGetProperty("delay_ms", out var dms))
                                    {
                                        gpuDelaySum += dms.GetInt32();
                                        hasGpuDelay = true;
                                    }
                                }
                                else if (fid.Equals("stream_privacy_blur_filter", StringComparison.OrdinalIgnoreCase))
                                {
                                    hasSpb = true;
                                }
                            }
                        }

                        info.VideoSources.Add(new ObsVideoSourceInfo
                        {
                            Name = name,
                            SourceId = id,
                            ExistingGpuDelayMs = hasGpuDelay ? gpuDelaySum : null,
                            AlreadyHasSpbFilter = hasSpb
                        });
                    }
                }

                results.Add(info);
            }
            catch { }
        }

        return results.OrderByDescending(s => s.IsActiveCollection).ThenBy(s => s.DisplayName).ToList();
    }

    private static string ReadActiveSceneCollectionFile(string obsRoot)
    {
        foreach (string iniName in new[] { "user.ini", "global.ini" })
        {
            string iniPath = Path.Combine(obsRoot, iniName);
            if (!File.Exists(iniPath)) continue;
            try
            {
                foreach (string line in File.ReadLines(iniPath))
                {
                    if (line.StartsWith("SceneCollectionFile=", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = line.Substring("SceneCollectionFile=".Length).Trim();
                        if (!string.IsNullOrEmpty(val))
                            return val.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? val : val + ".json";
                    }
                }
            }
            catch { }
        }
        return "";
    }

    /// <summary>
    /// Patches OBS scene JSON:
    ///   1. Registers stream_privacy_blur.lua
    ///   2. Optionally (1PC only, singlePcSyncDeltaMs > 0): adds an SPB-owned gpu_delay filter (+delta ms)
    ///      BEFORE the blur filter AND shifts every audio source's 'sync' offset by +(delta * 1,000,000 ns)
    ///      relative to its existing sync value, tracking the exact applied delta for idempotent re-runs and clean uninstall.
    ///   3. Attaches Stream Privacy Blur filter AFTER any gpu_delay filters.
    /// </summary>
    public static (bool Ok, string Message, string BackupPath) PatchSceneCollection(
        string sceneJsonPath,
        string targetSourceName,
        string luaScriptPath,
        int udpPort,
        int singlePcSyncDeltaMs = 0,
        string? obsRootOverride = null)
    {
        if (!File.Exists(sceneJsonPath))
            return (false, "선택한 OBS 씬 파일이 존재하지 않습니다.", "");

        singlePcSyncDeltaMs = Math.Clamp(singlePcSyncDeltaMs, 0, 500);
        string backupPath = $"{sceneJsonPath}.bak-spb-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(sceneJsonPath, backupPath, overwrite: true);

        string normalizedLuaPath = luaScriptPath.Replace('\\', '/');
        string raw = File.ReadAllText(sceneJsonPath, Encoding.UTF8);

        JsonNode? rootNode = JsonNode.Parse(raw);
        if (rootNode is not JsonObject rootObj)
            return (false, "OBS 씬 JSON 형식을 해석할 수 없습니다.", backupPath);

        // 0) Revert any previously applied SPB audio sync delta on this scene to guarantee zero double-shifting
        var syncRecords = LoadSyncRecords(obsRootOverride);
        RevertAudioSyncDeltaInMemory(rootObj, sceneJsonPath, syncRecords);

        // 1) Register Lua script under modules["scripts-tool"]
        if (rootObj["modules"] is not JsonObject modulesObj)
        {
            modulesObj = new JsonObject();
            rootObj["modules"] = modulesObj;
        }
        if (modulesObj["scripts-tool"] is not JsonArray scriptsArr)
        {
            scriptsArr = new JsonArray();
            modulesObj["scripts-tool"] = scriptsArr;
        }

        JsonObject? existingScript = null;
        foreach (var item in scriptsArr)
        {
            if (item is JsonObject obj &&
                obj["path"]?.GetValue<string>() is string p &&
                p.EndsWith("stream_privacy_blur.lua", StringComparison.OrdinalIgnoreCase))
            {
                existingScript = obj;
                break;
            }
        }
        if (existingScript != null)
        {
            existingScript["path"] = normalizedLuaPath;
        }
        else
        {
            scriptsArr.Add(new JsonObject
            {
                ["path"] = normalizedLuaPath,
                ["settings"] = new JsonObject()
            });
        }

        // 2) Find target video source
        if (rootObj["sources"] is not JsonArray sourcesArr)
            return (false, "OBS 씬에 sources 목록이 없습니다.", backupPath);

        JsonObject? targetSource = null;
        foreach (var s in sourcesArr)
        {
            if (s is JsonObject sObj &&
                string.Equals(sObj["name"]?.GetValue<string>(), targetSourceName, StringComparison.Ordinal))
            {
                targetSource = sObj;
                break;
            }
        }
        if (targetSource == null)
            return (false, $"소스 '{targetSourceName}'를 씬 파일에서 찾을 수 없습니다.", backupPath);

        if (targetSource["filters"] is not JsonArray filtersArr)
        {
            filtersArr = new JsonArray();
            targetSource["filters"] = filtersArr;
        }

        // Remove any previous SPB-managed delay filter and blur filter to preserve exact ordering:
        // [existing user filters...] -> [SPB 1PC gpu_delay (if > 0)] -> [Stream Privacy Blur]
        for (int i = filtersArr.Count - 1; i >= 0; i--)
        {
            if (filtersArr[i] is JsonObject fObj)
            {
                string fid = fObj["id"]?.GetValue<string>() ?? "";
                string fuuid = fObj["uuid"]?.GetValue<string>() ?? "";
                if (fuuid.Equals(SpbDelayFilterUuid, StringComparison.OrdinalIgnoreCase) ||
                    fid.Equals("stream_privacy_blur_filter", StringComparison.OrdinalIgnoreCase))
                {
                    filtersArr.RemoveAt(i);
                }
            }
        }

        // 3) If 1PC zero-leak sync delta > 0: add SPB gpu_delay filter (+delta) AND shift all audio sources by +delta
        int shiftedAudioCount = 0;
        if (singlePcSyncDeltaMs > 0)
        {
            filtersArr.Add(new JsonObject
            {
                ["prev_ver"] = 536936450,
                ["name"] = SpbDelayFilterName,
                ["uuid"] = SpbDelayFilterUuid,
                ["id"] = "gpu_delay",
                ["versioned_id"] = "gpu_delay",
                ["settings"] = new JsonObject
                {
                    ["delay_ms"] = singlePcSyncDeltaMs
                },
                ["mixers"] = 0,
                ["sync"] = 0,
                ["flags"] = 0,
                ["volume"] = 1.0,
                ["balance"] = 0.5,
                ["enabled"] = true,
                ["muted"] = false,
                ["push-to-mute"] = false,
                ["push-to-mute-delay"] = 0,
                ["push-to-talk"] = false,
                ["push-to-talk-delay"] = 0,
                ["hotkeys"] = new JsonObject(),
                ["deinterlace_mode"] = 0,
                ["deinterlace_field_order"] = 0,
                ["monitoring_type"] = 0,
                ["private_settings"] = new JsonObject()
            });

            var record = ApplyAudioSyncDeltaInMemory(rootObj, sceneJsonPath, singlePcSyncDeltaMs);
            shiftedAudioCount = record.AudioEntries.Count;
            syncRecords.RemoveAll(r => r.ScenePath.Equals(sceneJsonPath, StringComparison.OrdinalIgnoreCase));
            syncRecords.Add(record);
        }
        else
        {
            syncRecords.RemoveAll(r => r.ScenePath.Equals(sceneJsonPath, StringComparison.OrdinalIgnoreCase));
        }

        // 4) Attach Stream Privacy Blur filter right AFTER any gpu_delay filters
        filtersArr.Add(new JsonObject
        {
            ["prev_ver"] = 536936450,
            ["name"] = "Stream Privacy Blur",
            ["uuid"] = SpbBlurFilterUuid,
            ["id"] = "stream_privacy_blur_filter",
            ["versioned_id"] = "stream_privacy_blur_filter",
            ["settings"] = new JsonObject
            {
                ["udp_port"] = udpPort,
                ["only_when_live"] = true,
                ["include_recording"] = true,
                ["auto_sync_gpu_delay"] = true,
                ["lead_safety_ms"] = 35,
                ["trail_safety_ms"] = 60,
                ["blur_radius"] = 36.0,
                ["corner_radius"] = 16.0,
                ["frost_tint"] = 0.14,
                ["fade_out_ms"] = 110,
                ["timeout_ms"] = 1500,
                ["test_preview"] = false,
                ["bypass"] = false
            },
            ["mixers"] = 0,
            ["sync"] = 0,
            ["flags"] = 0,
            ["volume"] = 1.0,
            ["balance"] = 0.5,
            ["enabled"] = true,
            ["muted"] = false,
            ["push-to-mute"] = false,
            ["push-to-mute-delay"] = 0,
            ["push-to-talk"] = false,
            ["push-to-talk-delay"] = 0,
            ["hotkeys"] = new JsonObject(),
            ["deinterlace_mode"] = 0,
            ["deinterlace_field_order"] = 0,
            ["monitoring_type"] = 0,
            ["private_settings"] = new JsonObject()
        });

        string updated = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        using (JsonDocument.Parse(updated)) { }

        File.WriteAllText(sceneJsonPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        SaveSyncRecords(syncRecords, obsRootOverride);

        string syncSummary = singlePcSyncDeltaMs > 0
            ? $" (원컴 0프레임 보정: 영상 +{singlePcSyncDeltaMs}ms, 오디오 {shiftedAudioCount}개 소스 기존 싱크 +{singlePcSyncDeltaMs}ms)"
            : "";
        return (true, $"'{targetSourceName}' 소스에 Stream Privacy Blur 필터를 등록했습니다.{syncSummary}", backupPath);
    }

    private static SyncDeltaRecord ApplyAudioSyncDeltaInMemory(JsonObject rootObj, string scenePath, int deltaMs)
    {
        long deltaNs = (long)deltaMs * 1_000_000L;
        var record = new SyncDeltaRecord
        {
            ScenePath = scenePath,
            AppliedDelayMs = deltaMs
        };

        // 1) Global audio devices (DesktopAudioDevice1..2, AuxAudioDevice1..4)
        foreach (string key in GlobalAudioDeviceKeys)
        {
            if (rootObj[key] is JsonObject devObj)
            {
                long curSync = GetSyncNs(devObj);
                devObj["sync"] = curSync + deltaNs;
                record.AudioEntries.Add(new AudioSyncEntry { TargetKey = "global:" + key, AddedSyncNs = deltaNs });
            }
        }

        // 2) Scene audio-capable sources
        if (rootObj["sources"] is JsonArray sourcesArr)
        {
            foreach (var item in sourcesArr)
            {
                if (item is not JsonObject sObj) continue;
                string id = sObj["id"]?.GetValue<string>() ?? "";
                string name = sObj["name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(name)) continue;

                long mixers = 0;
                try { if (sObj["mixers"] != null) mixers = sObj["mixers"]!.GetValue<long>(); } catch { }

                bool isAudioSource = AudioCapableSourceIds.Contains(id) ||
                                     id.Contains("audio", StringComparison.OrdinalIgnoreCase) ||
                                     id.Contains("wasapi", StringComparison.OrdinalIgnoreCase) ||
                                     mixers > 0;
                if (!isAudioSource || id.Equals("scene", StringComparison.OrdinalIgnoreCase))
                    continue;

                long curSync = GetSyncNs(sObj);
                sObj["sync"] = curSync + deltaNs;
                record.AudioEntries.Add(new AudioSyncEntry { TargetKey = "source:" + name, AddedSyncNs = deltaNs });
            }
        }

        return record;
    }

    private static bool RevertAudioSyncDeltaInMemory(JsonObject rootObj, string scenePath, List<SyncDeltaRecord> records)
    {
        var rec = records.FirstOrDefault(r => r.ScenePath.Equals(scenePath, StringComparison.OrdinalIgnoreCase));
        if (rec == null || rec.AudioEntries.Count == 0)
            return false;

        bool changed = false;
        foreach (var entry in rec.AudioEntries)
        {
            if (entry.TargetKey.StartsWith("global:", StringComparison.Ordinal))
            {
                string key = entry.TargetKey.Substring("global:".Length);
                if (rootObj[key] is JsonObject devObj)
                {
                    devObj["sync"] = GetSyncNs(devObj) - entry.AddedSyncNs;
                    changed = true;
                }
            }
            else if (entry.TargetKey.StartsWith("source:", StringComparison.Ordinal) &&
                     rootObj["sources"] is JsonArray sourcesArr)
            {
                string name = entry.TargetKey.Substring("source:".Length);
                foreach (var s in sourcesArr)
                {
                    if (s is JsonObject sObj && string.Equals(sObj["name"]?.GetValue<string>(), name, StringComparison.Ordinal))
                    {
                        sObj["sync"] = GetSyncNs(sObj) - entry.AddedSyncNs;
                        changed = true;
                        break;
                    }
                }
            }
        }
        return changed;
    }

    private static long GetSyncNs(JsonObject obj)
    {
        try
        {
            if (obj["sync"] != null) return obj["sync"]!.GetValue<long>();
        }
        catch { }
        return 0;
    }

    private static List<SyncDeltaRecord> LoadSyncRecords(string? obsRootOverride)
    {
        string path = GetSyncStatePath(obsRootOverride);
        if (!File.Exists(path)) return [];
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<SyncDeltaRecord>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveSyncRecords(List<SyncDeltaRecord> records, string? obsRootOverride)
    {
        string path = GetSyncStatePath(obsRootOverride);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (records.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        File.WriteAllText(path, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    public static int RemoveFromAllScenes(string? obsRootOverride = null)
    {
        int modifiedCount = 0;
        string obsRoot = obsRootOverride ?? GetObsConfigRoot();
        string scenesDir = Path.Combine(obsRoot, "basic", "scenes");
        if (!Directory.Exists(scenesDir)) return 0;

        var syncRecords = LoadSyncRecords(obsRootOverride);

        foreach (string file in Directory.GetFiles(scenesDir, "*.json"))
        {
            if (file.Contains(".bak", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                string raw = File.ReadAllText(file, Encoding.UTF8);
                bool hasSyncRec = syncRecords.Any(r => r.ScenePath.Equals(file, StringComparison.OrdinalIgnoreCase));
                if (!raw.Contains("stream_privacy_blur", StringComparison.OrdinalIgnoreCase) &&
                    !raw.Contains(SpbDelayFilterUuid, StringComparison.OrdinalIgnoreCase) &&
                    !hasSyncRec)
                    continue;

                JsonNode? root = JsonNode.Parse(raw);
                if (root is not JsonObject rootObj) continue;

                bool changed = RevertAudioSyncDeltaInMemory(rootObj, file, syncRecords);

                if (rootObj["modules"] is JsonObject mods && mods["scripts-tool"] is JsonArray scripts)
                {
                    for (int i = scripts.Count - 1; i >= 0; i--)
                    {
                        if (scripts[i] is JsonObject sObj &&
                            (sObj["path"]?.GetValue<string>() ?? "").EndsWith("stream_privacy_blur.lua", StringComparison.OrdinalIgnoreCase))
                        {
                            scripts.RemoveAt(i);
                            changed = true;
                        }
                    }
                }

                if (rootObj["sources"] is JsonArray sources)
                {
                    foreach (var s in sources)
                    {
                        if (s is JsonObject sObj && sObj["filters"] is JsonArray filters)
                        {
                            for (int i = filters.Count - 1; i >= 0; i--)
                            {
                                if (filters[i] is JsonObject fObj)
                                {
                                    string fid = fObj["id"]?.GetValue<string>() ?? "";
                                    string fuuid = fObj["uuid"]?.GetValue<string>() ?? "";
                                    if (fid.Equals("stream_privacy_blur_filter", StringComparison.OrdinalIgnoreCase) ||
                                        fuuid.Equals(SpbDelayFilterUuid, StringComparison.OrdinalIgnoreCase))
                                    {
                                        filters.RemoveAt(i);
                                        changed = true;
                                    }
                                }
                            }
                        }
                    }
                }

                if (changed)
                {
                    File.Copy(file, $"{file}.bak-spb-uninstall-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
                    string outJson = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(file, outJson, new UTF8Encoding(false));
                    modifiedCount++;
                }
            }
            catch { }
        }

        SaveSyncRecords([], obsRootOverride);
        return modifiedCount;
    }
}
