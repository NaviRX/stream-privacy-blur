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

public static class ObsScenePatcher
{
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

    public static string GetObsConfigRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio");

    public static string GetObsScriptsInstallDir() =>
        Path.Combine(GetObsConfigRoot(), "scripts", "stream-privacy-blur");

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

                        int? gpuDelay = null;
                        bool hasSpb = false;
                        if (src.TryGetProperty("filters", out var filtersEl) && filtersEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var f in filtersEl.EnumerateArray())
                            {
                                string fid = f.TryGetProperty("id", out var fidEl) ? (fidEl.GetString() ?? "") : "";
                                bool enabled = !f.TryGetProperty("enabled", out var enEl) || enEl.GetBoolean();
                                if (fid.Equals("gpu_delay", StringComparison.OrdinalIgnoreCase) && enabled)
                                {
                                    if (f.TryGetProperty("settings", out var fset) && fset.TryGetProperty("delay_ms", out var dms))
                                    {
                                        gpuDelay = dms.GetInt32();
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
                            ExistingGpuDelayMs = gpuDelay,
                            AlreadyHasSpbFilter = hasSpb
                        });
                    }
                }

                results.Add(info);
            }
            catch
            {
                // Skip unreadable json files
            }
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

    public static (bool Ok, string Message, string BackupPath) PatchSceneCollection(
        string sceneJsonPath,
        string targetSourceName,
        string luaScriptPath,
        int udpPort)
    {
        if (!File.Exists(sceneJsonPath))
            return (false, "선택한 OBS 씬 파일이 존재하지 않습니다.", "");

        string backupPath = $"{sceneJsonPath}.bak-spb-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(sceneJsonPath, backupPath, overwrite: true);

        string normalizedLuaPath = luaScriptPath.Replace('\\', '/');
        string raw = File.ReadAllText(sceneJsonPath, Encoding.UTF8);

        JsonNode? rootNode = JsonNode.Parse(raw);
        if (rootNode is not JsonObject rootObj)
            return (false, "OBS 씬 JSON 형식을 해석할 수 없습니다.", backupPath);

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

        // 2) Attach or update Stream Privacy Blur filter on selected source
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

        JsonObject? existingFilter = null;
        foreach (var f in filtersArr)
        {
            if (f is JsonObject fObj &&
                string.Equals(fObj["id"]?.GetValue<string>(), "stream_privacy_blur_filter", StringComparison.OrdinalIgnoreCase))
            {
                existingFilter = fObj;
                break;
            }
        }

        if (existingFilter != null)
        {
            existingFilter["enabled"] = true;
            if (existingFilter["settings"] is not JsonObject fset)
            {
                fset = new JsonObject();
                existingFilter["settings"] = fset;
            }
            fset["udp_port"] = udpPort;
        }
        else
        {
            filtersArr.Add(new JsonObject
            {
                ["prev_ver"] = 536936450,
                ["name"] = "Stream Privacy Blur",
                ["uuid"] = "5b8c9d4e-7a1f-4c2e-9f31-8b4e2a198470",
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
        }

        string updated = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        // Verify valid JSON round-trip before overwriting
        using (JsonDocument.Parse(updated)) { }

        File.WriteAllText(sceneJsonPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return (true, $"'{targetSourceName}' 소스에 Stream Privacy Blur 필터를 등록했습니다.", backupPath);
    }

    public static int RemoveFromAllScenes(string? obsRootOverride = null)
    {
        int modifiedCount = 0;
        string obsRoot = obsRootOverride ?? GetObsConfigRoot();
        string scenesDir = Path.Combine(obsRoot, "basic", "scenes");
        if (!Directory.Exists(scenesDir)) return 0;

        foreach (string file in Directory.GetFiles(scenesDir, "*.json"))
        {
            if (file.Contains(".bak", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                string raw = File.ReadAllText(file, Encoding.UTF8);
                if (!raw.Contains("stream_privacy_blur", StringComparison.OrdinalIgnoreCase))
                    continue;

                JsonNode? root = JsonNode.Parse(raw);
                if (root is not JsonObject rootObj) continue;

                bool changed = false;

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
                                if (filters[i] is JsonObject fObj &&
                                    string.Equals(fObj["id"]?.GetValue<string>(), "stream_privacy_blur_filter", StringComparison.OrdinalIgnoreCase))
                                {
                                    filters.RemoveAt(i);
                                    changed = true;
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
        return modifiedCount;
    }
}
