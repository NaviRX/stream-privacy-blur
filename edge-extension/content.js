(() => {
  "use strict";

  const HOST = location.hostname.toLowerCase();

  const DEFAULT_SETTINGS = {
    enabled: true,
    youtube: true,
    naver: true,
    google: true,
    sensitivePages: true,
    studioDashboard: true,
    webMail: true,
    paymentPrivacy: true,
    locationPrivacy: true,
    geoSpoofDokdo: true,
    deliveryAndLogin: true,
    piiTextBlur: true,
    standaloneFallback: true,
    protectedKeywords: [],
    customDomains: [],
    excludedDomains: []
  };

  let settings = { ...DEFAULT_SETTINGS };
  let agentOnline = true; // assume OBS mode until background confirms offline
  let isSiteExcluded = false;
  let isFullBlurPage = false;

  // ============================================================================
  // 1) Search Site Rules (YouTube, Naver, Google)
  // ============================================================================
  const SEARCH_RULES = {
    youtube: {
      name: "YouTube 검색기록",
      key: "youtube",
      match: () => HOST.endsWith("youtube.com") && !HOST.startsWith("studio."),
      inputs: [
        "input.ytSearchboxComponentInput",
        "yt-searchbox input",
        "input#search",
        'input[name="search_query"]'
      ],
      containers: [
        "yt-searchbox",
        "ytd-searchbox",
        "form#search-form",
        ".ytSearchboxComponentInputBox"
      ],
      dropdowns: [
        ".ytSearchboxComponentSuggestionsContainer",
        'yt-searchbox [role="listbox"]',
        'div[role="listbox"].ytSearchboxComponentSuggestionsContainer',
        ".sbsb_a",
        ".gstl_50",
        "tp-yt-paper-listbox"
      ],
      predictedDropdownHeight: 420
    },
    naver: {
      name: "Naver 검색기록",
      key: "naver",
      match: () => HOST.endsWith("naver.com") && !HOST.startsWith("studio.chzzk.") && !HOST.startsWith("mail.") && !HOST.startsWith("pay."),
      inputs: [
        "#query",
        "input#nx_query",
        'input[name="query"]',
        "#search_input",
        ".search_input",
        'input[type="search"]'
      ],
      containers: [
        ".search_input_box",
        ".green_window",
        "#sform",
        ".search_area",
        ".search_box"
      ],
      dropdowns: [
        "#autoFrame",
        ".atcmp_layer",
        ".atcmp_wrap",
        ".kwd_lst",
        ".auto_complete",
        'div[class*="atcmp"]',
        'div[class*="autocomplete"]',
        ".box_window",
        ".ly_atcmp"
      ],
      predictedDropdownHeight: 380
    },
    google: {
      name: "Google 검색기록",
      key: "google",
      match: () => (HOST.endsWith("google.com") || HOST.endsWith("google.co.kr")) && !HOST.startsWith("mail."),
      inputs: [
        'textarea[name="q"]',
        'input[name="q"]',
        'input[type="search"]'
      ],
      containers: [
        ".RNNXgb",
        ".A8SBwf",
        'form[role="search"]'
      ],
      dropdowns: [
        ".UUbT9",
        ".aajZCb",
        ".OBMEnb",
        ".G43f7e",
        'div[role="listbox"]',
        'ul[role="listbox"]'
      ],
      predictedDropdownHeight: 420
    }
  };

  // ============================================================================
  // 2) Streaming Platform Studio Dashboard Rules
  // ============================================================================
  const STUDIO_HOSTS = [
    { name: "치지직 스튜디오", match: () => HOST === "studio.chzzk.naver.com" },
    { name: "SOOP 스튜디오", match: () => HOST.endsWith("sooplive.co.kr") && (HOST.startsWith("studio.") || HOST.startsWith("dashboard.") || HOST.startsWith("my.") || HOST.startsWith("point.")) },
    { name: "YouTube Studio", match: () => HOST === "studio.youtube.com" },
    { name: "Twitch 대시보드", match: () => HOST === "dashboard.twitch.tv" }
  ];

  const STUDIO_SENSITIVE_SELECTORS = [
    'input[type="password"]',
    'input[name*="stream" i]',
    'input[id*="stream" i]',
    'input[name*="key" i]',
    'input[id*="key" i]',
    'input[value*="rtmp://" i]',
    'input[value*="rtmps://" i]',
    '[class*="stream_key" i]',
    '[class*="streamKey" i]',
    '[class*="stream-key" i]',
    '[class*="rtmp" i]',
    '[class*="revenue" i]',
    '[class*="settlement" i]',
    '[class*="payout" i]',
    '[data-testid*="stream-key" i]',
    '[data-testid*="revenue" i]'
  ];

  // ============================================================================
  // 3) Location Widgets (Google Footer/Local, Naver Weather/Local) & Naver Login / Delivery
  // ============================================================================
  const GOOGLE_LOCATION_SELECTORS = [
    "#swml",
    ".uUUwGe",
    ".Q8LRLc",
    '[data-async-type="location"]',
    'div[data-hveid] [role="heading"][aria-level="2"] ~ div[data-cid]',
    ".VkpGBb",
    ".rllt__details"
  ];

  const NAVER_LOCATION_SELECTORS = [
    '[class*="DailyBoardView-module__weather"]',
    '[class*="weather_area"]',
    '[class*="location_area"]',
    ".api_subject_bx .location_info",
    ".weather_info",
    ".place_section"
  ];

  const NAVER_LOGIN_AND_DELIVERY_SELECTORS = [
    "#account",
    '[class*="MyView-module__my_login"]',
    '[class*="MyView-module__my_info"]',
    ".gnb_my_namebox",
    ".gnb_my_interface",
    // Naver SmartStore / BrandStore delivery address & receiver popups
    '[class*="delivery_address" i]',
    '[class*="DeliveryAddress" i]',
    '[class*="address_info" i]',
    '[class*="arrival_info" i]',
    '[class*="shipping_address" i]',
    '[class*="receiver_info" i]',
    '[data-testid*="address" i]',
    // Coupang delivery header
    ".delivery-address",
    ".my-address-box",
    "#header-delivery-address"
  ];

  // ============================================================================
  // 4) Sensitive Form Inputs & PII Text Regexes (IP, Phone, Email, RRN, Card, Bank Account)
  // ============================================================================
  const SENSITIVE_AUTOCOMPLETE = [
    "cc-number", "cc-csc", "cc-exp", "cc-name",
    "street-address", "address-line1", "address-line2", "postal-code",
    "tel", "tel-national", "one-time-code", "current-password", "new-password", "email"
  ];

  const SENSITIVE_FIELD_REGEX =
    /(card|cc[_-]?num|cvc|cvv|expir|카드번호|유효기간|비밀번호|password|passwd|배송지|상세주소|우편번호|도로명|지번|주소|address|zipcode|postal|휴대폰|전화번호|연락처|phone|mobile|계좌번호|예금주|주민등록|주민번호|생년월일|인증번호|otp|stream[_-]?key|스트림\s*키|rtmp)/i;

  // Careful patterns to avoid false positives on dates/versions while catching real PII
  const PII_PATTERNS = [
    // IPv4 address (not preceded by 'v' version tag)
    /(?<![A-Za-z0-9.])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?!\.\d)/g,
    // Korean mobile & landline phone numbers
    /\b01[016789][-\s]\d{3,4}[-\s]\d{4}\b/g,
    /\b0(?:2|[3-6][1-5])-\d{3,4}-\d{4}\b/g,
    // Email addresses
    /\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b/g,
    // Korean Resident Registration Number (RRN)
    /\b\d{6}-[1-4]\d{6}\b/g,
    // Credit card 16-digit groups
    /\b(?:\d{4}[-\s]){3}\d{4}\b/g,
    // Korean bank account hyphenated patterns (e.g. 110-123-456789, 1002-123-456789)
    /\b\d{3,4}-\d{2,6}-\d{4,7}\b/g
  ];

  const searchRule = Object.values(SEARCH_RULES).find((r) => r.match()) || null;
  const studioRule = STUDIO_HOSTS.find((r) => r.match()) || null;
  const isGoogleSite = HOST.endsWith("google.com") || HOST.endsWith("google.co.kr");
  const isNaverSite = HOST.endsWith("naver.com");
  const isShoppingSite =
    HOST.endsWith("smartstore.naver.com") ||
    HOST.endsWith("brand.naver.com") ||
    HOST.endsWith("shopping.naver.com") ||
    HOST.endsWith("coupang.com") ||
    HOST.endsWith("gmarket.co.kr") ||
    HOST.endsWith("11st.co.kr");

  let lastSignature = "";
  let lastSendTs = 0;
  let rafScheduled = false;
  let pointerPreemptUntil = 0;
  let pointerAnchorEl = null;
  let cachedTextScanRects = [];
  let lastTextScanTs = 0;
  let overlayContainer = null;

  // ============================================================================
  // Settings Sync & Dokdo Geolocation Spoof Bridge
  // ============================================================================
  function dispatchGeoConfig() {
    const active = Boolean(settings.enabled && settings.locationPrivacy && settings.geoSpoofDokdo && !isSiteExcluded);
    try {
      window.dispatchEvent(new CustomEvent("SPB_GEO_CONFIG", { detail: { enabled: active } }));
    } catch {}
  }

  function sanitizeDocumentTitle() {
    if (!settings.enabled || isSiteExcluded) return;
    const kws = settings.protectedKeywords || [];
    if (kws.length === 0 || !document.title) return;
    let nextTitle = document.title;
    let changed = false;
    for (const kw of kws) {
      if (!kw || kw.length < 2) continue;
      if (nextTitle.toLowerCase().includes(kw.toLowerCase())) {
        const escaped = kw.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
        nextTitle = nextTitle.replace(new RegExp(escaped, "gi"), "○○");
        changed = true;
      }
    }
    if (changed) {
      document.title = nextTitle;
    }
  }

  async function initSettings() {
    try {
      const res = await chrome.storage.local.get(DEFAULT_SETTINGS);
      settings = { ...DEFAULT_SETTINGS, ...res };
      if (!Array.isArray(settings.protectedKeywords)) settings.protectedKeywords = [];
      if (!Array.isArray(settings.excludedDomains)) settings.excludedDomains = [];
      isSiteExcluded = settings.excludedDomains.some((d) => HOST === d || HOST.endsWith("." + d));
    } catch {}
    dispatchGeoConfig();
    sanitizeDocumentTitle();

    try {
      chrome.runtime.sendMessage({ type: "SPB_GET_STATUS" }, (resp) => {
        if (chrome.runtime.lastError || !resp) return;
        agentOnline = Boolean(resp.agentOnline);
        isSiteExcluded = Boolean(resp.excluded);
        isFullBlurPage = Boolean(resp.fullBlurReason);
        dispatchGeoConfig();
        sendNow(true);
      });
    } catch {}
  }

  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== "local") return;
    for (const [k, v] of Object.entries(changes)) {
      settings[k] = v.newValue;
    }
    if (Array.isArray(settings.excludedDomains)) {
      isSiteExcluded = settings.excludedDomains.some((d) => HOST === d || HOST.endsWith("." + d));
    }
    lastTextScanTs = 0;
    dispatchGeoConfig();
    sanitizeDocumentTitle();
    sendNow(true);
  });

  initSettings();

  // ============================================================================
  // Standalone Browser CSS Blur Fallback (Active ONLY when PC Agent is Offline)
  // When OBS Agent is online: renders ZERO overlays so user sees 100% clear screen!
  // ============================================================================
  function renderStandaloneOverlay(rects, fullBlur) {
    const shouldRender = Boolean(settings.enabled && !isSiteExcluded && !agentOnline && settings.standaloneFallback);
    if (!shouldRender || (!fullBlur && rects.length === 0)) {
      if (overlayContainer) {
        overlayContainer.remove();
        overlayContainer = null;
      }
      return;
    }

    if (!document.documentElement) return;
    if (!overlayContainer || !overlayContainer.isConnected) {
      overlayContainer = document.createElement("div");
      overlayContainer.id = "__spb_standalone_overlay__";
      overlayContainer.style.cssText =
        "position:fixed;inset:0;pointer-events:none;z-index:2147483646;overflow:hidden;";
      document.documentElement.appendChild(overlayContainer);
    }

    overlayContainer.innerHTML = "";
    const drawList = fullBlur
      ? [{ left: 0, top: 0, right: window.innerWidth, bottom: window.innerHeight }]
      : rects;

    for (const r of drawList) {
      const box = document.createElement("div");
      const pad = fullBlur ? 0 : 4;
      const left = Math.max(0, r.left - pad);
      const top = Math.max(0, r.top - pad);
      const width = Math.max(12, r.right - r.left + pad * 2);
      const height = Math.max(12, r.bottom - r.top + pad * 2);
      box.style.cssText =
        `position:fixed;left:${left}px;top:${top}px;width:${width}px;height:${height}px;` +
        `backdrop-filter:blur(18px);-webkit-backdrop-filter:blur(18px);` +
        `background:rgba(15,23,42,0.18);border-radius:${fullBlur ? 0 : 10}px;pointer-events:none;`;
      overlayContainer.appendChild(box);
    }
  }

  // ============================================================================
  // DOM & Visible Text Range Scanners
  // ============================================================================
  function isVisibleElement(el) {
    if (!el || !el.isConnected) return false;
    const style = window.getComputedStyle(el);
    if (!style || style.display === "none" || style.visibility === "hidden" || parseFloat(style.opacity) === 0) {
      return false;
    }
    const r = el.getBoundingClientRect();
    return r.width > 10 && r.height > 10 && r.bottom > 0 && r.right > 0 && r.top < window.innerHeight && r.left < window.innerWidth;
  }

  function matchesAny(el, selectors) {
    if (!el || el.nodeType !== 1) return false;
    for (const sel of selectors) {
      try { if (el.matches(sel)) return true; } catch {}
    }
    return false;
  }

  function findClosestAny(el, selectors) {
    if (!el || el.nodeType !== 1) return null;
    for (const sel of selectors) {
      try { const hit = el.closest(sel); if (hit) return hit; } catch {}
    }
    return null;
  }

  function queryAllVisible(selectors) {
    const out = [];
    const seen = new Set();
    for (const sel of selectors) {
      let nodes;
      try { nodes = document.querySelectorAll(sel); } catch { continue; }
      for (const n of nodes) {
        if (seen.has(n)) continue;
        seen.add(n);
        if (isVisibleElement(n)) out.push(n);
      }
    }
    return out;
  }

  function toDto(rect) {
    return {
      left: Math.max(0, Math.round(rect.left)),
      top: Math.max(0, Math.round(rect.top)),
      right: Math.min(window.innerWidth, Math.round(rect.right)),
      bottom: Math.min(window.innerHeight, Math.round(rect.bottom))
    };
  }

  function isSensitiveInputField(el) {
    if (!el || el.nodeType !== 1) return false;
    const tag = el.tagName;
    if (tag !== "INPUT" && tag !== "TEXTAREA") return false;
    const type = (el.getAttribute("type") || "text").toLowerCase();
    if (type === "hidden" || type === "submit" || type === "button" || type === "checkbox" || type === "radio") {
      return false;
    }
    if (type === "password") return true;

    const ac = (el.getAttribute("autocomplete") || "").toLowerCase();
    if (ac && SENSITIVE_AUTOCOMPLETE.some((k) => ac.includes(k))) return true;

    const meta = [
      el.getAttribute("name") || "",
      el.getAttribute("id") || "",
      el.getAttribute("placeholder") || "",
      el.getAttribute("aria-label") || ""
    ].join(" ");

    return SENSITIVE_FIELD_REGEX.test(meta);
  }

  function scanVisiblePiiAndKeywords() {
    const now = Date.now();
    if (now - lastTextScanTs < 400) {
      return cachedTextScanRects;
    }
    lastTextScanTs = now;

    const needPii = Boolean(settings.piiTextBlur);
    const kws = (settings.protectedKeywords || []).filter((k) => typeof k === "string" && k.trim().length >= 2).map((k) => k.trim());
    const needKw = kws.length > 0;
    if ((!needPii && !needKw) || !document.body) {
      cachedTextScanRects = [];
      return cachedTextScanRects;
    }

    const found = [];
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, null);
    let inspected = 0;
    let node;
    const range = document.createRange();

    while ((node = walker.nextNode()) && inspected < 450 && found.length < 16) {
      const parent = node.parentElement;
      if (!parent) continue;
      const tag = parent.tagName;
      if (tag === "SCRIPT" || tag === "STYLE" || tag === "NOSCRIPT" || tag === "TEXTAREA" || tag === "INPUT") continue;

      const text = node.nodeValue;
      if (!text || text.length < 2) continue;

      // Quick viewport check on parent element before running regexes
      const pr = parent.getBoundingClientRect();
      if (pr.width < 4 || pr.height < 4 || pr.bottom < 0 || pr.top > window.innerHeight || pr.right < 0 || pr.left > window.innerWidth) {
        continue;
      }
      inspected++;

      const spans = [];

      if (needKw) {
        const lower = text.toLowerCase();
        for (const kw of kws) {
          const kwLower = kw.toLowerCase();
          let idx = lower.indexOf(kwLower);
          while (idx >= 0 && spans.length < 6) {
            spans.push([idx, idx + kw.length]);
            idx = lower.indexOf(kwLower, idx + kw.length);
          }
        }
      }

      if (needPii && text.length >= 6) {
        for (const rx of PII_PATTERNS) {
          rx.lastIndex = 0;
          let m;
          while ((m = rx.exec(text)) !== null && spans.length < 8) {
            spans.push([m.index, m.index + m[0].length]);
          }
        }
      }

      for (const [start, end] of spans) {
        try {
          range.setStart(node, start);
          range.setEnd(node, Math.min(end, text.length));
          const r = range.getBoundingClientRect();
          if (r.width > 4 && r.height > 4 && r.bottom > 0 && r.top < window.innerHeight) {
            found.push(toDto({
              left: r.left - 6,
              top: r.top - 4,
              right: r.right + 6,
              bottom: r.bottom + 4
            }));
          }
        } catch {}
      }
    }

    cachedTextScanRects = found;
    return cachedTextScanRects;
  }

  function collectState() {
    if (document.hidden || !settings.enabled || isSiteExcluded) {
      return { site: "", rects: [] };
    }

    const rects = [];
    let site = "";

    // A) Studio dashboard sensitive elements
    if (studioRule && settings.studioDashboard) {
      for (const el of queryAllVisible(STUDIO_SENSITIVE_SELECTORS)) {
        const r = el.getBoundingClientRect();
        if (r.width >= 40 && r.height >= 16) {
          rects.push(toDto({ left: r.left - 12, top: r.top - 8, right: r.right + 12, bottom: r.bottom + 8 }));
        }
      }
      if (rects.length > 0) site = `${studioRule.name} 민감 영역`;
    }

    // B) Search site inputs & dropdowns
    if (searchRule && settings[searchRule.key] !== false) {
      const active = document.activeElement;
      let activeInput = null;
      if (active && matchesAny(active, searchRule.inputs)) {
        activeInput = active;
      } else if (Date.now() < pointerPreemptUntil && pointerAnchorEl && pointerAnchorEl.isConnected) {
        activeInput = pointerAnchorEl;
      }

      for (const dd of queryAllVisible(searchRule.dropdowns)) {
        const r = dd.getBoundingClientRect();
        if (r.height >= 24 && r.width >= 100) rects.push(toDto(r));
      }

      if (activeInput && isVisibleElement(activeInput)) {
        const container = findClosestAny(activeInput, searchRule.containers) || activeInput;
        const cr = container.getBoundingClientRect();
        const ir = activeInput.getBoundingClientRect();
        const box = {
          left: Math.min(cr.left, ir.left),
          top: Math.min(cr.top, ir.top),
          right: Math.max(cr.right, ir.right),
          bottom: Math.max(cr.bottom, ir.bottom)
        };
        rects.push(toDto(box));

        const dropBottom = Math.min(window.innerHeight, box.bottom + searchRule.predictedDropdownHeight);
        if (dropBottom > box.bottom + 20) {
          rects.push(toDto({ left: box.left - 8, top: box.bottom - 2, right: box.right + 8, bottom: dropBottom }));
        }
      }

      if (rects.length > 0 && !site) site = searchRule.name;
    }

    // C) Location widgets (Google footer/local, Naver weather/local)
    if (settings.locationPrivacy) {
      const locSelectors = isGoogleSite
        ? GOOGLE_LOCATION_SELECTORS
        : (isNaverSite ? NAVER_LOCATION_SELECTORS : []);
      if (locSelectors.length > 0) {
        const before = rects.length;
        for (const el of queryAllVisible(locSelectors)) {
          const r = el.getBoundingClientRect();
          if (r.width >= 40 && r.height >= 14) rects.push(toDto(r));
        }
        if (rects.length > before && !site) site = "위치·날씨 보호";
      }
    }

    // D) Naver login box & SmartStore/BrandStore/Coupang delivery address & nicknames
    if (settings.deliveryAndLogin && (isNaverSite || isShoppingSite)) {
      const before = rects.length;
      for (const el of queryAllVisible(NAVER_LOGIN_AND_DELIVERY_SELECTORS)) {
        const r = el.getBoundingClientRect();
        if (r.width >= 40 && r.height >= 16) rects.push(toDto(r));
      }
      if (rects.length > before && !site) site = "로그인·배송지 보호";
    }

    // E) Universal sensitive form inputs (payment, password, address, OTP)
    if (settings.paymentPrivacy) {
      const focused = document.activeElement;
      if (focused && isSensitiveInputField(focused) && isVisibleElement(focused)) {
        const r = focused.getBoundingClientRect();
        rects.push(toDto({
          left: r.left - 14,
          top: r.top - 10,
          right: r.right + 14,
          bottom: Math.min(window.innerHeight, r.bottom + 260)
        }));
        if (!site) site = "결제·개인정보 입력 보호";
      }
    }

    // F) Visible PII text (IP, Phone, Email, RRN, Card, Account) + User Protected Keywords
    const textRects = scanVisiblePiiAndKeywords();
    if (textRects.length > 0) {
      rects.push(...textRects);
      if (!site) site = "민감 정보·키워드 보호";
    }

    const filtered = rects.filter((r) => r.right - r.left > 8 && r.bottom - r.top > 8);
    return { site, rects: filtered };
  }

  function sendNow(force) {
    sanitizeDocumentTitle();
    const state = collectState();
    const vw = Math.max(1, window.innerWidth);
    const vh = Math.max(1, window.innerHeight);
    const sig = `${vw}x${vh}|` + state.rects.map((r) => `${r.left},${r.top},${r.right},${r.bottom}`).join(";");
    const now = Date.now();

    renderStandaloneOverlay(state.rects, isFullBlurPage);

    if (!force && sig === lastSignature && (state.rects.length === 0 || now - lastSendTs < 600)) {
      return;
    }

    lastSignature = sig;
    lastSendTs = now;

    try {
      chrome.runtime.sendMessage({
        type: "SPB_STATE",
        site: state.site,
        viewportWidth: vw,
        viewportHeight: vh,
        rects: state.rects
      }, (resp) => {
        if (chrome.runtime.lastError || !resp) return;
        if (typeof resp.agentOnline === "boolean" && resp.agentOnline !== agentOnline) {
          agentOnline = resp.agentOnline;
          renderStandaloneOverlay(state.rects, Boolean(resp.fullBlur));
        }
        if (typeof resp.fullBlur === "boolean") {
          isFullBlurPage = resp.fullBlur;
          renderStandaloneOverlay(state.rects, isFullBlurPage);
        }
      });
    } catch {}
  }

  function scheduleUpdate(immediate) {
    if (immediate) {
      sendNow(false);
      return;
    }
    if (rafScheduled) return;
    rafScheduled = true;
    requestAnimationFrame(() => {
      rafScheduled = false;
      sendNow(false);
    });
  }

  // Event hooks
  document.addEventListener("pointerdown", (e) => {
    const target = e.target;
    if (!target || target.nodeType !== 1) return;

    if (searchRule) {
      const hitInput = matchesAny(target, searchRule.inputs) ? target : findClosestAny(target, searchRule.inputs);
      const hitContainer = hitInput || findClosestAny(target, searchRule.containers);
      if (hitContainer) {
        pointerAnchorEl = hitInput || hitContainer;
        pointerPreemptUntil = Date.now() + 800;
        sendNow(true);
        return;
      } else {
        pointerPreemptUntil = 0;
        pointerAnchorEl = null;
      }
    }

    if (isSensitiveInputField(target)) {
      sendNow(true);
    } else if (searchRule || studioRule) {
      scheduleUpdate(false);
    }
  }, true);

  document.addEventListener("focusin", (e) => {
    if ((searchRule && matchesAny(e.target, searchRule.inputs)) || isSensitiveInputField(e.target)) {
      sendNow(true);
    } else if (searchRule || studioRule) {
      scheduleUpdate(false);
    }
  }, true);

  document.addEventListener("focusout", () => {
    setTimeout(() => scheduleUpdate(false), 30);
  }, true);

  document.addEventListener("input", () => scheduleUpdate(true), true);
  window.addEventListener("scroll", () => { lastTextScanTs = 0; scheduleUpdate(false); }, true);
  window.addEventListener("resize", () => { lastTextScanTs = 0; scheduleUpdate(false); });
  document.addEventListener("visibilitychange", () => sendNow(true));

  const observer = new MutationObserver(() => {
    lastTextScanTs = 0;
    scheduleUpdate(false);
  });

  function startObserver() {
    if (!document.documentElement) return;
    observer.observe(document.documentElement, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ["style", "class", "hidden", "aria-expanded"]
    });
    sendNow(true);
  }

  if (document.documentElement) startObserver();
  else document.addEventListener("DOMContentLoaded", startObserver, { once: true });

  setInterval(() => {
    if (!document.hidden) {
      lastTextScanTs = 0;
      sendNow(false);
    }
  }, 600);
})();
