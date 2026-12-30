--[[
  Stream Privacy Blur (SPB) v2.3 - OBS Lua Custom GPU Gaussian Blur Filter
  - Renders smooth rounded-rectangle Gaussian blur on selected regions of a source
    without altering the user's monitor.
  - Live Broadcast Monitor: automatically turns OFF when not streaming (and optionally
    recording), and turns ON the instant streaming starts (OBS_FRONTEND_EVENT_STREAMING_STARTING).
    Test previews & manual emergency blur still work offline for easy setup/calibration.
  - Auto-detects any enabled upstream 'gpu_delay' (Render Delay) filter on the same source:
      * If Render Delay exists: automatically syncs blur onset/release to that delay so
        existing delay does NOT break blur timing, while adding 0ms extra video delay.
      * If Render Delay does NOT exist: runs with 0ms delay so existing setup stays unchanged.
  - Zero GPU overhead when inactive (skips filter completely).
]]

local obs = obslua
local bit = require("bit")
local ffi_ok, ffi = pcall(require, "ffi")

local FILTER_ID = "stream_privacy_blur_filter"
local FILTER_NAME = "Stream Privacy Blur (GPU)"
local MAX_RECTS = 8
local DEFAULT_PORT = 19847
local PROTOCOL_PREFIX = "SPB1"

-- Packet flags bitmask (from Agent):
--   bit 0 (1): strong blur (sensitive page / messenger / fullscreen)
--   bit 1 (2): force active even when offline (test blur, calibration, manual emergency blur)
--   bit 2 (4): agent requests live-only mode override (when bit 3 is also considered)
--   bit 3 (8): agent policy present flag (bits 4,5 carry agent's only_when_live & include_recording)
--   bit 4 (16): agent's only_when_live setting
--   bit 5 (32): agent's include_recording setting
local FLAG_STRONG_BLUR     = 1
local FLAG_FORCE_OFFLINE   = 2
local FLAG_HAS_LIVE_POLICY = 8
local FLAG_LIVE_ONLY       = 16
local FLAG_INCLUDE_REC     = 32

-- ============================================================================
-- Shared Live Status & UDP Receiver State
-- ============================================================================
local live_state = {
    streaming = false,
    recording = false,
}

local udp_state = {
    initialized = false,
    ffi_available = false,
    ws2 = nil,
    sock = nil,
    bound_port = 0,
    last_error = nil,
    last_rx_time = 0,
    last_seq = 0,
    flags = 0,
    rects = {},
    packet_count = 0,
    invalid_token_count = 0,
    secret_token = "",
    history = {},
}

local function now_sec()
    if obs.os_gettime_ns then
        return obs.os_gettime_ns() / 1e9
    end
    return os.clock()
end

local function log_info(msg)
    obs.script_log(obs.LOG_INFO, "[StreamPrivacyBlur] " .. tostring(msg))
end

local function log_warn(msg)
    obs.script_log(obs.LOG_WARNING, "[StreamPrivacyBlur] " .. tostring(msg))
end

local function refresh_obs_live_state()
    local ok_s, st = pcall(obs.obs_frontend_streaming_active)
    if ok_s and type(st) == "boolean" then
        live_state.streaming = st
    end
    local ok_r, rc = pcall(obs.obs_frontend_recording_active)
    if ok_r and type(rc) == "boolean" then
        live_state.recording = rc
    end
end

local function on_frontend_event(event)
    if event == obs.OBS_FRONTEND_EVENT_STREAMING_STARTING or event == obs.OBS_FRONTEND_EVENT_STREAMING_STARTED then
        live_state.streaming = true
        log_info("Broadcast LIVE detected -> Privacy blur armed")
    elseif event == obs.OBS_FRONTEND_EVENT_STREAMING_STOPPING or event == obs.OBS_FRONTEND_EVENT_STREAMING_STOPPED then
        live_state.streaming = false
        log_info("Broadcast OFFLINE detected -> Privacy blur auto-standby")
    elseif event == obs.OBS_FRONTEND_EVENT_RECORDING_STARTING or event == obs.OBS_FRONTEND_EVENT_RECORDING_STARTED then
        live_state.recording = true
    elseif event == obs.OBS_FRONTEND_EVENT_RECORDING_STOPPING or event == obs.OBS_FRONTEND_EVENT_RECORDING_STOPPED then
        live_state.recording = false
    elseif event == obs.OBS_FRONTEND_EVENT_FINISHED_LOADING then
        refresh_obs_live_state()
    end
end

-- ============================================================================
-- LuaJIT FFI Winsock2 (ws2_32.dll) Non-blocking UDP Receiver + Live Status Reply
-- ============================================================================
local INVALID_SOCKET_VAL = nil
local AF_INET = 2
local SOCK_DGRAM = 2
local IPPROTO_UDP = 17
local SOL_SOCKET = 0xFFFF
local SO_REUSEADDR = 0x0004
local FIONBIO = 0x8004667E

local function init_winsock_ffi()
    if udp_state.initialized then
        return udp_state.ffi_available
    end
    udp_state.initialized = true

    if not ffi_ok or not ffi then
        udp_state.last_error = "LuaJIT FFI unavailable"
        log_warn(udp_state.last_error)
        return false
    end

    local ok, err = pcall(function()
        ffi.cdef[[
            typedef uintptr_t SOCKET;
            typedef struct {
                uint16_t wVersion;
                uint16_t wHighVersion;
                uint16_t iMaxSockets;
                uint16_t iMaxUdpDg;
                char*    lpVendorInfo;
                char     szDescription[257];
                char     szSystemStatus[129];
            } SPB_WSADATA;

            typedef struct {
                int16_t  sin_family;
                uint16_t sin_port;
                uint32_t sin_addr;
                char     sin_zero[8];
            } SPB_SOCKADDR_IN;

            int      WSAStartup(uint16_t wVersionRequested, SPB_WSADATA* lpWSAData);
            int      WSAGetLastError(void);
            SOCKET   socket(int af, int type, int protocol);
            int      setsockopt(SOCKET s, int level, int optname, const char* optval, int optlen);
            int      ioctlsocket(SOCKET s, uint32_t cmd, uint32_t* argp);
            int      bind(SOCKET s, const SPB_SOCKADDR_IN* name, int namelen);
            int      recvfrom(SOCKET s, char* buf, int len, int flags, SPB_SOCKADDR_IN* from, int* fromlen);
            int      sendto(SOCKET s, const char* buf, int len, int flags, const SPB_SOCKADDR_IN* to, int tolen);
            int      closesocket(SOCKET s);
            uint16_t htons(uint16_t hostshort);
        ]]
        udp_state.ws2 = ffi.load("ws2_32")
        INVALID_SOCKET_VAL = ffi.cast("SOCKET", -1)

        local wsa = ffi.new("SPB_WSADATA")
        local r = udp_state.ws2.WSAStartup(0x0202, wsa)
        if r ~= 0 then
            error("WSAStartup failed: " .. tostring(r))
        end
    end)

    if not ok then
        udp_state.last_error = "Winsock FFI init error: " .. tostring(err)
        log_warn(udp_state.last_error)
        return false
    end

    udp_state.ffi_available = true
    return true
end

local function close_udp_socket()
    if udp_state.sock ~= nil and udp_state.ws2 ~= nil then
        pcall(function()
            udp_state.ws2.closesocket(udp_state.sock)
        end)
    end
    udp_state.sock = nil
    udp_state.bound_port = 0
end

local function ensure_udp_socket(port)
    port = math.floor(tonumber(port) or DEFAULT_PORT)
    if port < 1024 or port > 65535 then
        port = DEFAULT_PORT
    end

    if udp_state.sock ~= nil and udp_state.bound_port == port then
        return true
    end

    if not init_winsock_ffi() then
        return false
    end

    close_udp_socket()

    local ok, err = pcall(function()
        local ws2 = udp_state.ws2
        local s = ws2.socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        if s == INVALID_SOCKET_VAL then
            error("socket() failed, wsa=" .. tostring(ws2.WSAGetLastError()))
        end

        local reuse = ffi.new("int[1]", 1)
        ws2.setsockopt(s, SOL_SOCKET, SO_REUSEADDR, ffi.cast("const char*", reuse), 4)

        local nonblock = ffi.new("uint32_t[1]", 1)
        if ws2.ioctlsocket(s, FIONBIO, nonblock) ~= 0 then
            local e = ws2.WSAGetLastError()
            ws2.closesocket(s)
            error("ioctlsocket(FIONBIO) failed, wsa=" .. tostring(e))
        end

        local addr = ffi.new("SPB_SOCKADDR_IN")
        addr.sin_family = AF_INET
        addr.sin_port = ws2.htons(port)
        addr.sin_addr = 0

        if ws2.bind(s, addr, ffi.sizeof(addr)) ~= 0 then
            local e = ws2.WSAGetLastError()
            ws2.closesocket(s)
            error("bind(port=" .. tostring(port) .. ") failed, wsa=" .. tostring(e))
        end

        udp_state.sock = s
        udp_state.bound_port = port
        udp_state.last_error = nil
        log_info("Listening on UDP port " .. tostring(port))
    end)

    if not ok then
        udp_state.last_error = tostring(err)
        log_warn("UDP bind error: " .. udp_state.last_error)
        return false
    end
    return true
end

local function load_secret_from_sidecar()
    local script_dir = script_path()
    if not script_dir or script_dir == "" then return "" end
    local sep = script_dir:sub(-1)
    if sep ~= "/" and sep ~= "\\" then
        script_dir = script_dir .. "/"
    end
    local path = script_dir .. "spb-secret.txt"
    local f = io.open(path, "r")
    if not f then return "" end
    local content = f:read("*a") or ""
    f:close()
    content = content:gsub("%s+", "")
    return content
end

local function clamp01(v)
    if v < 0.0 then return 0.0 end
    if v > 1.0 then return 1.0 end
    return v
end

local function record_history(t, rects, flags)
    local hist = udp_state.history
    hist[#hist + 1] = { t = t, rects = rects, flags = flags }
    local cutoff = t - 2.0
    while #hist > 2 and hist[2].t < cutoff do
        table.remove(hist, 1)
    end
end

local function merge_rects(input)
    local list = {}
    for i = 1, #input do
        local r = input[i]
        list[#list + 1] = { r[1], r[2], r[3], r[4] }
    end
    local tol = 0.008
    local changed = true
    while changed and #list > 1 do
        changed = false
        for i = 1, #list do
            local a = list[i]
            for j = i + 1, #list do
                local b = list[j]
                if a[1] <= b[3] + tol and a[3] + tol >= b[1] and
                   a[2] <= b[4] + tol and a[4] + tol >= b[2] then
                    a[1] = math.min(a[1], b[1])
                    a[2] = math.min(a[2], b[2])
                    a[3] = math.max(a[3], b[3])
                    a[4] = math.max(a[4], b[4])
                    table.remove(list, j)
                    changed = true
                    break
                end
            end
            if changed then break end
        end
    end
    if #list > MAX_RECTS then
        local trimmed = {}
        for i = 1, MAX_RECTS do trimmed[i] = list[i] end
        return trimmed
    end
    return list
end

local function evaluate_history_window(t, delay_ms, lead_ms, trail_ms)
    local hist = udp_state.history
    if #hist == 0 then return {}, 0 end

    if delay_ms <= 0 then
        return udp_state.rects, udp_state.flags
    end

    local onset_s = math.max(0.0, (delay_ms - lead_ms) / 1000.0)
    local release_s = math.max(0.02, (delay_ms + trail_ms) / 1000.0)
    local win_start = t - release_s
    local win_end = t - onset_s

    local combined = {}
    local flags = 0
    for i = 1, #hist do
        local s = hist[i]
        local s_end = (i < #hist) and hist[i + 1].t or t
        if s_end >= win_start and s.t <= win_end then
            if #s.rects > 0 then
                for k = 1, #s.rects do
                    combined[#combined + 1] = s.rects[k]
                end
                flags = bit.bor(flags, s.flags or 0)
            end
        end
    end

    if #combined == 0 then return {}, 0 end
    return merge_rects(combined), flags
end

local function parse_packet(payload, expected_token)
    -- Handle lightweight live-status ping: SPB_PING|<token>
    local ping_tok = payload:match("^SPB_PING|(.*)$")
    if ping_tok ~= nil then
        if expected_token and expected_token ~= "" and ping_tok ~= expected_token then
            return false, false
        end
        return true, true
    end

    local prefix, token, seq_s, flags_s, count_s, body =
        payload:match("^([^|]+)|([^|]*)|([^|]+)|([^|]+)|([^|]+)|(.*)$")
    if prefix ~= PROTOCOL_PREFIX then
        return false, false
    end

    if expected_token and expected_token ~= "" and token ~= expected_token then
        udp_state.invalid_token_count = udp_state.invalid_token_count + 1
        return false, false
    end

    local seq = tonumber(seq_s)
    local flags = tonumber(flags_s) or 0
    local count = tonumber(count_s) or 0
    if not seq then return false, false end

    local t = now_sec()
    if seq < udp_state.last_seq and (t - udp_state.last_rx_time) < 1.5 and seq > 2 then
        return false, false
    end

    local rects = {}
    if count > 0 and body and body ~= "" then
        for seg in body:gmatch("[^;]+") do
            if #rects >= MAX_RECTS then break end
            local x0, y0, x1, y1 = seg:match("^([%-%d%.]+),([%-%d%.]+),([%-%d%.]+),([%-%d%.]+)$")
            x0, y0, x1, y1 = tonumber(x0), tonumber(y0), tonumber(x1), tonumber(y1)
            if x0 and y0 and x1 and y1 then
                x0, y0, x1, y1 = clamp01(x0), clamp01(y0), clamp01(x1), clamp01(y1)
                if x1 > x0 + 0.001 and y1 > y0 + 0.001 then
                    rects[#rects + 1] = { x0, y0, x1, y1 }
                end
            end
        end
    end

    udp_state.last_seq = seq
    udp_state.last_rx_time = t
    udp_state.flags = flags
    udp_state.rects = rects
    udp_state.packet_count = udp_state.packet_count + 1
    if udp_state.packet_count == 1 then
        log_info("First valid UDP packet received (seq=" .. tostring(seq) .. ", rects=" .. tostring(#rects) .. ")")
    end
    record_history(t, rects, flags)
    return true, true
end

local rx_buf = nil
local rx_from = nil
local rx_fromlen = nil

local function send_live_status_reply(filter, addr, addr_len)
    if udp_state.sock == nil or udp_state.ws2 == nil then return end
    local s_flag = live_state.streaming and 1 or 0
    local r_flag = live_state.recording and 1 or 0
    local d_ms = filter and filter.detected_gpu_delay_ms or 0
    local reply = string.format("SPB_STAT|%d|%d|%d", s_flag, r_flag, d_ms)
    pcall(function()
        udp_state.ws2.sendto(udp_state.sock, reply, #reply, 0, addr, addr_len)
    end)
end

local function poll_udp(filter, expected_token)
    if udp_state.sock == nil or udp_state.ws2 == nil then
        return
    end
    if rx_buf == nil then
        rx_buf = ffi.new("char[2048]")
        rx_from = ffi.new("SPB_SOCKADDR_IN")
        rx_fromlen = ffi.new("int[1]", ffi.sizeof("SPB_SOCKADDR_IN"))
    end

    local ws2 = udp_state.ws2
    for _ = 1, 32 do
        rx_fromlen[0] = ffi.sizeof("SPB_SOCKADDR_IN")
        local n = ws2.recvfrom(udp_state.sock, rx_buf, 2047, 0, rx_from, rx_fromlen)
        if n <= 0 then
            break
        end
        local payload = ffi.string(rx_buf, n)
        payload = payload:gsub("[\r\n]+$", "")
        local valid, should_reply = parse_packet(payload, expected_token)
        if valid and should_reply then
            send_live_status_reply(filter, rx_from, rx_fromlen[0])
        end
    end
end

-- ============================================================================
-- Automatic Upstream 'gpu_delay' (Render Delay) Detector
-- ============================================================================
local function detect_upstream_gpu_delay_ms(filter)
    local total_delay = 0
    if not filter or not filter.context then return 0 end

    local parent = obs.obs_filter_get_parent(filter.context)
    if parent == nil then return 0 end

    local my_name = obs.obs_source_get_name(filter.context)
    local filters = obs.obs_source_enum_filters(parent)
    if filters ~= nil then
        for _, f in ipairs(filters) do
            local fname = obs.obs_source_get_name(f)
            if fname == my_name then
                break
            end
            local fid = obs.obs_source_get_id(f)
            if fid == "gpu_delay" and obs.obs_source_enabled(f) then
                local fset = obs.obs_source_get_settings(f)
                if fset ~= nil then
                    local d = obs.obs_data_get_int(fset, "delay_ms")
                    if d > 0 then total_delay = total_delay + d end
                    obs.obs_data_release(fset)
                end
            end
        end
        obs.source_list_release(filters)
    end

    return total_delay
end

-- ============================================================================
-- GPU Gaussian Blur Shader (37-tap 3-ring isotropic Gaussian + Rounded SDF)
-- ============================================================================
local SHADER_CODE = [[
uniform float4x4 ViewProj;
uniform texture2d image;

uniform float2 tex_size;
uniform float  blur_radius;
uniform float  corner_radius;
uniform float  frost_tint;
uniform float  fade_alpha;
uniform int    rect_count;

uniform float4 rect0;
uniform float4 rect1;
uniform float4 rect2;
uniform float4 rect3;
uniform float4 rect4;
uniform float4 rect5;
uniform float4 rect6;
uniform float4 rect7;

sampler_state def_sampler {
    Filter   = Linear;
    AddressU = Clamp;
    AddressV = Clamp;
};

struct VertData {
    float4 pos : POSITION;
    float2 uv  : TEXCOORD0;
};

VertData VSDefault(VertData v_in) {
    VertData v_out;
    v_out.pos = mul(float4(v_in.pos.xyz, 1.0), ViewProj);
    v_out.uv  = v_in.uv;
    return v_out;
}

float eval_rect_mask(float2 px, float4 r_uv, float radius_px) {
    float2 p0 = r_uv.xy * tex_size;
    float2 p1 = r_uv.zw * tex_size;
    float2 half_sz = (p1 - p0) * 0.5;
    if (half_sz.x <= 1.0 || half_sz.y <= 1.0) {
        return 0.0;
    }
    float2 center = (p0 + p1) * 0.5;
    float cr = min(radius_px, min(half_sz.x, half_sz.y));
    float2 q = abs(px - center) - (half_sz - float2(cr, cr));
    float d = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - cr;
    return saturate(0.5 - d / 5.0);
}

float4 PSBlur(VertData v_in) : TARGET {
    float2 uv = v_in.uv;
    float4 orig = image.Sample(def_sampler, uv);

    if (rect_count <= 0 || fade_alpha <= 0.001) {
        return orig;
    }

    float2 px = uv * tex_size;
    float mask = 0.0;
    if (rect_count > 0) mask = max(mask, eval_rect_mask(px, rect0, corner_radius));
    if (rect_count > 1) mask = max(mask, eval_rect_mask(px, rect1, corner_radius));
    if (rect_count > 2) mask = max(mask, eval_rect_mask(px, rect2, corner_radius));
    if (rect_count > 3) mask = max(mask, eval_rect_mask(px, rect3, corner_radius));
    if (rect_count > 4) mask = max(mask, eval_rect_mask(px, rect4, corner_radius));
    if (rect_count > 5) mask = max(mask, eval_rect_mask(px, rect5, corner_radius));
    if (rect_count > 6) mask = max(mask, eval_rect_mask(px, rect6, corner_radius));
    if (rect_count > 7) mask = max(mask, eval_rect_mask(px, rect7, corner_radius));

    mask *= fade_alpha;
    if (mask <= 0.001) {
        return orig;
    }

    float2 inv_size = 1.0 / max(tex_size, float2(1.0, 1.0));
    float2 rad_uv = blur_radius * inv_size;

    float4 accum = orig * 1.0;
    float  wsum  = 1.0;

    float w1 = 0.775;
    float2 r1 = rad_uv * 0.34;
    for (int i = 0; i < 8; i++) {
        float ang = ((float)i * 0.78539816) + 0.19634954;
        float2 off = float2(cos(ang), sin(ang)) * r1;
        accum += image.Sample(def_sampler, uv + off) * w1;
        wsum += w1;
    }

    float w2 = 0.372;
    float2 r2 = rad_uv * 0.67;
    for (int j = 0; j < 12; j++) {
        float ang = ((float)j * 0.52359877) + 0.13089969;
        float2 off = float2(cos(ang), sin(ang)) * r2;
        accum += image.Sample(def_sampler, uv + off) * w2;
        wsum += w2;
    }

    float w3 = 0.111;
    float2 r3 = rad_uv;
    for (int k = 0; k < 16; k++) {
        float ang = ((float)k * 0.39269908) + 0.09817477;
        float2 off = float2(cos(ang), sin(ang)) * r3;
        accum += image.Sample(def_sampler, uv + off) * w3;
        wsum += w3;
    }

    float4 blurred = accum / wsum;
    float4 frosted = lerp(blurred, float4(0.05, 0.06, 0.08, blurred.a), saturate(frost_tint));
    return lerp(orig, frosted, mask);
}

technique Draw
{
    pass
    {
        vertex_shader = VSDefault(v_in);
        pixel_shader  = PSBlur(v_in);
    }
}
]]

-- ============================================================================
-- OBS Filter Definition
-- ============================================================================
local S_PORT          = "udp_port"
local S_TOKEN         = "secret_token"
local S_ONLY_LIVE     = "only_when_live"
local S_INCLUDE_REC   = "include_recording"
local S_AUTO_SYNC     = "auto_sync_gpu_delay"
local S_LEAD_MS       = "lead_safety_ms"
local S_TRAIL_MS      = "trail_safety_ms"
local S_BLUR_RADIUS   = "blur_radius"
local S_CORNER_RADIUS = "corner_radius"
local S_FROST_TINT    = "frost_tint"
local S_FADE_OUT_MS   = "fade_out_ms"
local S_TIMEOUT_MS    = "timeout_ms"
local S_TEST_PREVIEW  = "test_preview"
local S_BYPASS        = "bypass"

local source_def = {}
source_def.id = FILTER_ID
source_def.type = obs.OBS_SOURCE_TYPE_FILTER
source_def.output_flags = bit.bor(obs.OBS_SOURCE_VIDEO, obs.OBS_SOURCE_CUSTOM_DRAW)

source_def.get_name = function()
    return FILTER_NAME
end

local function make_vec2(x, y)
    local v = obs.vec2()
    obs.vec2_set(v, x, y)
    return v
end

local function make_vec4(x, y, z, w)
    local v = obs.vec4()
    obs.vec4_set(v, x, y, z, w)
    return v
end

source_def.create = function(settings, source)
    local filter = {
        context = source,
        effect = nil,
        params = {},
        width = 0,
        height = 0,
        udp_port = DEFAULT_PORT,
        secret_token = "",
        only_when_live = true,
        include_recording = true,
        auto_sync_gpu_delay = true,
        lead_safety_ms = 35,
        trail_safety_ms = 60,
        detected_gpu_delay_ms = 0,
        last_delay_probe_t = 0,
        blur_radius = 36.0,
        corner_radius = 16.0,
        frost_tint = 0.14,
        fade_out_ms = 110,
        timeout_ms = 1500,
        test_preview = false,
        bypass = false,
        fade_alpha = 0.0,
        v_tex_size = make_vec2(1920, 1080),
        v_rects = {},
        active_rects = {},
        active_flags = 0,
        last_rects = {},
    }

    for i = 1, MAX_RECTS do
        filter.v_rects[i] = make_vec4(0, 0, 0, 0)
    end

    local ok, err = pcall(function()
        obs.obs_enter_graphics()
        filter.effect = obs.gs_effect_create(SHADER_CODE, nil, nil)
        if filter.effect ~= nil then
            filter.params.tex_size      = obs.gs_effect_get_param_by_name(filter.effect, "tex_size")
            filter.params.blur_radius   = obs.gs_effect_get_param_by_name(filter.effect, "blur_radius")
            filter.params.corner_radius = obs.gs_effect_get_param_by_name(filter.effect, "corner_radius")
            filter.params.frost_tint    = obs.gs_effect_get_param_by_name(filter.effect, "frost_tint")
            filter.params.fade_alpha    = obs.gs_effect_get_param_by_name(filter.effect, "fade_alpha")
            filter.params.rect_count    = obs.gs_effect_get_param_by_name(filter.effect, "rect_count")
            filter.params.rects = {}
            for i = 0, MAX_RECTS - 1 do
                filter.params.rects[i + 1] = obs.gs_effect_get_param_by_name(filter.effect, "rect" .. tostring(i))
            end
        else
            log_warn("gs_effect_create returned nil")
        end
        obs.obs_leave_graphics()
    end)

    if not ok then
        pcall(obs.obs_leave_graphics)
        log_warn("Shader compile error: " .. tostring(err))
    end

    source_def.update(filter, settings)
    return filter
end

source_def.destroy = function(filter)
    if not filter then return end
    if filter.effect ~= nil then
        pcall(function()
            obs.obs_enter_graphics()
            obs.gs_effect_destroy(filter.effect)
            obs.obs_leave_graphics()
        end)
        filter.effect = nil
    end
end

source_def.get_defaults = function(settings)
    obs.obs_data_set_default_int(settings, S_PORT, DEFAULT_PORT)
    obs.obs_data_set_default_string(settings, S_TOKEN, "")
    obs.obs_data_set_default_bool(settings, S_ONLY_LIVE, true)
    obs.obs_data_set_default_bool(settings, S_INCLUDE_REC, true)
    obs.obs_data_set_default_bool(settings, S_AUTO_SYNC, true)
    obs.obs_data_set_default_int(settings, S_LEAD_MS, 35)
    obs.obs_data_set_default_int(settings, S_TRAIL_MS, 60)
    obs.obs_data_set_default_double(settings, S_BLUR_RADIUS, 36.0)
    obs.obs_data_set_default_double(settings, S_CORNER_RADIUS, 16.0)
    obs.obs_data_set_default_double(settings, S_FROST_TINT, 0.14)
    obs.obs_data_set_default_int(settings, S_FADE_OUT_MS, 110)
    obs.obs_data_set_default_int(settings, S_TIMEOUT_MS, 1500)
    obs.obs_data_set_default_bool(settings, S_TEST_PREVIEW, false)
    obs.obs_data_set_default_bool(settings, S_BYPASS, false)
end

source_def.get_properties = function(filter)
    local props = obs.obs_properties_create()
    obs.obs_properties_add_int(props, S_PORT, "UDP 수신 포트", 1024, 65535, 1)
    obs.obs_properties_add_text(props, S_TOKEN, "보안 토큰 (비우면 spb-secret.txt 사용)", obs.OBS_TEXT_PASSWORD)
    obs.obs_properties_add_bool(props, S_ONLY_LIVE, "방송 중일 때만 블러 활성화 (비방 시 자동 끄기)")
    obs.obs_properties_add_bool(props, S_INCLUDE_REC, "녹화 중에도 블러 활성화")
    obs.obs_properties_add_bool(props, S_AUTO_SYNC, "기존 렌더링 지연(gpu_delay) 자동 감지 및 타이밍 보정 (권장)")
    obs.obs_properties_add_int(props, S_LEAD_MS, "자동 보정 선제 여유 (ms)", 0, 150, 5)
    obs.obs_properties_add_int(props, S_TRAIL_MS, "자동 보정 해제 여유 (ms)", 0, 250, 10)
    obs.obs_properties_add_float_slider(props, S_BLUR_RADIUS, "블러 강도 (px)", 12.0, 90.0, 1.0)
    obs.obs_properties_add_float_slider(props, S_CORNER_RADIUS, "모서리 둥글기 (px)", 0.0, 40.0, 1.0)
    obs.obs_properties_add_float_slider(props, S_FROST_TINT, "프로스트 틴트", 0.0, 0.45, 0.01)
    obs.obs_properties_add_int(props, S_FADE_OUT_MS, "해제 페이드 시간 (ms)", 0, 500, 10)
    obs.obs_properties_add_int(props, S_TIMEOUT_MS, "자동 해제 타임아웃 (ms)", 500, 10000, 100)
    obs.obs_properties_add_bool(props, S_TEST_PREVIEW, "테스트 블러 미리보기 (비방 중에도 확인 가능)")
    obs.obs_properties_add_bool(props, S_BYPASS, "일시 중지 (블러 끄기)")
    return props
end

source_def.update = function(filter, settings)
    filter.udp_port            = obs.obs_data_get_int(settings, S_PORT)
    filter.only_when_live      = obs.obs_data_get_bool(settings, S_ONLY_LIVE)
    filter.include_recording   = obs.obs_data_get_bool(settings, S_INCLUDE_REC)
    filter.auto_sync_gpu_delay = obs.obs_data_get_bool(settings, S_AUTO_SYNC)
    filter.lead_safety_ms      = obs.obs_data_get_int(settings, S_LEAD_MS)
    filter.trail_safety_ms     = obs.obs_data_get_int(settings, S_TRAIL_MS)
    filter.blur_radius         = obs.obs_data_get_double(settings, S_BLUR_RADIUS)
    filter.corner_radius       = obs.obs_data_get_double(settings, S_CORNER_RADIUS)
    filter.frost_tint          = obs.obs_data_get_double(settings, S_FROST_TINT)
    filter.fade_out_ms         = obs.obs_data_get_int(settings, S_FADE_OUT_MS)
    filter.timeout_ms          = obs.obs_data_get_int(settings, S_TIMEOUT_MS)
    filter.test_preview        = obs.obs_data_get_bool(settings, S_TEST_PREVIEW)
    filter.bypass              = obs.obs_data_get_bool(settings, S_BYPASS)

    local tok = obs.obs_data_get_string(settings, S_TOKEN)
    if tok == nil or tok == "" then
        tok = load_secret_from_sidecar()
    end
    filter.secret_token = tok or ""
    udp_state.secret_token = filter.secret_token

    ensure_udp_socket(filter.udp_port)
end

source_def.video_tick = function(filter, seconds)
    local target = obs.obs_filter_get_target(filter.context)
    if target ~= nil then
        filter.width  = obs.obs_source_get_base_width(target)
        filter.height = obs.obs_source_get_base_height(target)
    else
        filter.width, filter.height = 0, 0
    end

    if filter.bypass then
        filter.fade_alpha = 0.0
        filter.active_rects = {}
        return
    end

    ensure_udp_socket(filter.udp_port)
    poll_udp(filter, filter.secret_token)

    local t = now_sec()
    local timeout_s = math.max(0.5, (filter.timeout_ms or 1500) / 1000.0)
    if #udp_state.rects > 0 and (t - udp_state.last_rx_time) > timeout_s then
        udp_state.rects = {}
        record_history(t, {}, 0)
    end

    -- Re-probe upstream gpu_delay and OBS live status every 1.0s
    if (t - filter.last_delay_probe_t) >= 1.0 then
        filter.last_delay_probe_t = t
        refresh_obs_live_state()
        if filter.auto_sync_gpu_delay then
            local prev = filter.detected_gpu_delay_ms
            local cur = detect_upstream_gpu_delay_ms(filter)
            if cur ~= prev then
                filter.detected_gpu_delay_ms = cur
                log_info("Upstream Render Delay (gpu_delay) auto-detected: " .. tostring(cur) .. " ms")
            end
        else
            filter.detected_gpu_delay_ms = 0
        end
    end

    if filter.test_preview then
        filter.active_rects = { { 0.08, 0.025, 0.68, 0.34 } }
        filter.active_flags = 0
        filter.fade_alpha = 1.0
        return
    end

    local desired_rects, desired_flags
    if filter.auto_sync_gpu_delay and filter.detected_gpu_delay_ms > 0 then
        desired_rects, desired_flags = evaluate_history_window(
            t, filter.detected_gpu_delay_ms, filter.lead_safety_ms, filter.trail_safety_ms)
    else
        desired_rects = udp_state.rects
        desired_flags = udp_state.flags
    end

    -- Live-broadcast gating: automatically stay OFF when offline unless test/calibration/manual override flag is set
    local effective_only_live = filter.only_when_live
    local effective_inc_rec = filter.include_recording
    if bit.band(desired_flags or 0, FLAG_HAS_LIVE_POLICY) ~= 0 then
        effective_only_live = bit.band(desired_flags, FLAG_LIVE_ONLY) ~= 0
        effective_inc_rec = bit.band(desired_flags, FLAG_INCLUDE_REC) ~= 0
    end

    local force_offline = bit.band(desired_flags or 0, FLAG_FORCE_OFFLINE) ~= 0
    local is_live = live_state.streaming or (effective_inc_rec and live_state.recording)
    if effective_only_live and not is_live and not force_offline then
        desired_rects = {}
        desired_flags = 0
    end

    if #desired_rects > 0 then
        filter.active_rects = desired_rects
        filter.active_flags = desired_flags
        filter.last_rects = desired_rects
        filter.fade_alpha = 1.0
    elseif filter.fade_alpha > 0.0 and #filter.last_rects > 0 then
        local fade_sec = math.max(0.0, (filter.fade_out_ms or 110) / 1000.0)
        if fade_sec <= 0.005 then
            filter.fade_alpha = 0.0
            filter.active_rects = {}
        else
            filter.active_rects = filter.last_rects
            filter.fade_alpha = math.max(0.0, filter.fade_alpha - (seconds / fade_sec))
            if filter.fade_alpha <= 0.001 then
                filter.fade_alpha = 0.0
                filter.active_rects = {}
            end
        end
    else
        filter.fade_alpha = 0.0
        filter.active_rects = {}
    end
end

source_def.video_render = function(filter, effect)
    if not filter or not filter.effect or filter.bypass then
        if filter and filter.context then
            obs.obs_source_skip_video_filter(filter.context)
        end
        return
    end

    local count = #filter.active_rects
    if count <= 0 or filter.fade_alpha <= 0.001 then
        obs.obs_source_skip_video_filter(filter.context)
        return
    end

    local target = obs.obs_filter_get_target(filter.context)
    local width, height = 0, 0
    if target ~= nil then
        width  = obs.obs_source_get_base_width(target)
        height = obs.obs_source_get_base_height(target)
    end
    if width <= 0 or height <= 0 then
        obs.obs_source_skip_video_filter(filter.context)
        return
    end

    if not obs.obs_source_process_filter_begin(filter.context, obs.GS_RGBA, obs.OBS_NO_DIRECT_RENDERING) then
        return
    end

    local ok, err = pcall(function()
        local scale = height / 2160.0
        local effective_blur = filter.blur_radius * math.max(0.5, scale)
        if bit.band(filter.active_flags or 0, FLAG_STRONG_BLUR) ~= 0 then
            effective_blur = effective_blur * 1.45
        end
        local effective_corner = filter.corner_radius * math.max(0.5, scale)

        obs.vec2_set(filter.v_tex_size, width, height)
        obs.gs_effect_set_vec2(filter.params.tex_size, filter.v_tex_size)
        obs.gs_effect_set_float(filter.params.blur_radius, effective_blur)
        obs.gs_effect_set_float(filter.params.corner_radius, effective_corner)
        obs.gs_effect_set_float(filter.params.frost_tint, filter.frost_tint)
        obs.gs_effect_set_float(filter.params.fade_alpha, filter.fade_alpha)
        obs.gs_effect_set_int(filter.params.rect_count, math.min(count, MAX_RECTS))

        for i = 1, MAX_RECTS do
            local r = filter.active_rects[i]
            if r then
                obs.vec4_set(filter.v_rects[i], r[1], r[2], r[3], r[4])
            else
                obs.vec4_set(filter.v_rects[i], 0, 0, 0, 0)
            end
            obs.gs_effect_set_vec4(filter.params.rects[i], filter.v_rects[i])
        end

        local tech = obs.gs_effect_get_technique(filter.effect, "Draw")
        if tech then
            obs.gs_technique_begin(tech)
            obs.gs_technique_begin_pass(tech, 0)
            obs.obs_source_process_filter_end(filter.context, filter.effect, width, height)
            obs.gs_technique_end_pass(tech)
            obs.gs_technique_end(tech)
        else
            obs.obs_source_process_filter_end(filter.context, nil, width, height)
        end
    end)

    if not ok then
        log_warn("Render error: " .. tostring(err))
        obs.obs_source_process_filter_end(filter.context, nil, width, height)
    end
end

function script_description()
    return [[
<b>Stream Privacy Blur (GPU) v2.3</b><br/>
내 화면은 원본으로 보이고, OBS 방송 화면에만 실시간 GPU 가우시안 블러를 적용합니다.<br/><br/>
• <b>방송 중 감시 기능</b>: 방송(및 녹화) 중일 때만 자동으로 블러가 켜지고, 비방 시 자동으로 꺼집니다.<br/>
• <b>렌더링 지연 자동 감지</b>: 기존 <code>gpu_delay</code>가 있으면 자동 보정, 없으면 0ms 그대로 기존 환경 유지.<br/>
• 비활성 시 GPU 부하 0%로 자동 바이패스됩니다.
]]
end

function script_load(settings)
    obs.obs_register_source(source_def)
    obs.obs_frontend_add_event_callback(on_frontend_event)
    refresh_obs_live_state()
    log_info("Registered filter: " .. FILTER_ID)
end

function script_unload()
    close_udp_socket()
    log_info("Unloaded Stream Privacy Blur filter")
end
