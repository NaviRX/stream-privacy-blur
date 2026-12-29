(() => {
  "use strict";

  const HOST = location.hostname.toLowerCase();

  // ============================================================================
  // 1) Search Site Rules (YouTube, Naver, Google)
  // ============================================================================
  const SEARCH_RULES = {
    youtube: {
      name: "YouTube",
      category: "youtube",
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
      name: "Naver",
      category: "naver",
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
      name: "Google",
      category: "google",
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
  // 2) Streaming Platform Studio Dashboard Rules (Chzzk, SOOP, YouTube Studio, Twitch)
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
  // 3) Universal Payment / Address / Personal Info Input Detection (0% idle CPU)
  // ============================================================================
  const SENSITIVE_AUTOCOMPLETE = [
    "cc-number", "cc-csc", "cc-exp", "cc-name",
    "street-address", "address-line1", "address-line2", "postal-code",
    "tel", "tel-national", "one-time-code", "current-password", "new-password", "email"
  ];

  const SENSITIVE_FIELD_REGEX =
    /(card|cc[_-]?num|cvc|cvv|expir|카드번호|유효기간|비밀번호|password|passwd|배송지|상세주소|우편번호|도로명|지번|주소|address|zipcode|postal|휴대폰|전화번호|연락처|phone|mobile|계좌번호|예금주|주민등록|주민번호|생년월일|인증번호|otp|stream[_-]?key|스트림\s*키|rtmp)/i;

  const searchRule = Object.values(SEARCH_RULES).find((r) => r.match()) || null;
  const studioRule = STUDIO_HOSTS.find((r) => r.match()) || null;

  let lastSignature = "";
  let lastSendTs = 0;
  let rafScheduled = false;
  let pointerPreemptUntil = 0;
  let pointerAnchorEl = null;

  function isVisibleElement(el) {
    if (!el || !el.isConnected) return false;
    const style = window.getComputedStyle(el);
    if (!style || style.display === "none" || style.visibility === "hidden" || parseFloat(style.opacity) === 0) {
      return false;
    }
    const r = el.getBoundingClientRect();
    return r.width > 12 && r.height > 12 && r.bottom > 0 && r.right > 0 && r.top < window.innerHeight && r.left < window.innerWidth;
  }

  function matchesAny(el, selectors) {
    if (!el || el.nodeType !== 1) return false;
    for (const sel of selectors) {
      try {
        if (el.matches(sel)) return true;
      } catch {}
    }
    return false;
  }

  function findClosestAny(el, selectors) {
    if (!el || el.nodeType !== 1) return null;
    for (const sel of selectors) {
      try {
        const hit = el.closest(sel);
        if (hit) return hit;
      } catch {}
    }
    return null;
  }

  function queryAllVisible(selectors) {
    const out = [];
    const seen = new Set();
    for (const sel of selectors) {
      let nodes;
      try {
        nodes = document.querySelectorAll(sel);
      } catch {
        continue;
      }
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

  function collectState() {
    if (document.hidden) {
      return { site: "", category: "", rects: [] };
    }

    const rects = [];
    let site = "";
    let category = "";

    // A) Studio dashboard visible sensitive controls (Stream Key, RTMP, Revenue cards)
    if (studioRule) {
      const studioEls = queryAllVisible(STUDIO_SENSITIVE_SELECTORS);
      for (const el of studioEls) {
        const r = el.getBoundingClientRect();
        if (r.width >= 40 && r.height >= 16) {
          rects.push(toDto({
            left: r.left - 12,
            top: r.top - 8,
            right: r.right + 12,
            bottom: r.bottom + 8
          }));
        }
      }
      if (rects.length > 0) {
        site = `${studioRule.name} 민감 영역`;
        category = "studio";
      }
    }

    // B) Search site boxes & autocomplete/recent search dropdowns
    if (searchRule) {
      const active = document.activeElement;
      let activeInput = null;
      if (active && matchesAny(active, searchRule.inputs)) {
        activeInput = active;
      } else if (Date.now() < pointerPreemptUntil && pointerAnchorEl && pointerAnchorEl.isConnected) {
        activeInput = pointerAnchorEl;
      }

      const visibleDropdowns = queryAllVisible(searchRule.dropdowns);
      for (const dd of visibleDropdowns) {
        const r = dd.getBoundingClientRect();
        if (r.height >= 24 && r.width >= 100) {
          rects.push(toDto(r));
        }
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
          rects.push(toDto({
            left: box.left - 8,
            top: box.bottom - 2,
            right: box.right + 8,
            bottom: dropBottom
          }));
        }
      }

      if (rects.length > 0 && !site) {
        site = searchRule.name;
        category = searchRule.category;
      }
    }

    // C) Universal Payment / Personal Info / Password / Address input protection
    const focused = document.activeElement;
    if (focused && isSensitiveInputField(focused) && isVisibleElement(focused)) {
      const r = focused.getBoundingClientRect();
      // Blur input + slight area below for browser autofill popup (saved addresses/cards)
      rects.push(toDto({
        left: r.left - 14,
        top: r.top - 10,
        right: r.right + 14,
        bottom: Math.min(window.innerHeight, r.bottom + 260)
      }));
      if (!site) {
        site = "결제·개인정보 입력 보호";
        category = "payment";
      }
    }

    const filtered = rects.filter((r) => r.right - r.left > 10 && r.bottom - r.top > 10);
    return { site, category, rects: filtered };
  }

  function sendNow(force) {
    const state = collectState();
    const vw = Math.max(1, window.innerWidth);
    const vh = Math.max(1, window.innerHeight);
    const sig = `${state.category}|${vw}x${vh}|` + state.rects.map((r) => `${r.left},${r.top},${r.right},${r.bottom}`).join(";");
    const now = Date.now();

    if (!force && sig === lastSignature && (state.rects.length === 0 || now - lastSendTs < 600)) {
      return;
    }

    lastSignature = sig;
    lastSendTs = now;

    try {
      chrome.runtime.sendMessage({
        type: "SPB_STATE",
        site: state.site,
        category: state.category,
        viewportWidth: vw,
        viewportHeight: vh,
        rects: state.rects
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

  // Event listeners (ultra-lightweight on regular websites)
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
    if (lastSignature && !lastSignature.endsWith("|")) {
      setTimeout(() => scheduleUpdate(false), 30);
    }
  }, true);

  document.addEventListener("input", (e) => {
    if (searchRule || studioRule || isSensitiveInputField(e.target)) {
      scheduleUpdate(true);
    }
  }, true);

  document.addEventListener("visibilitychange", () => sendNow(true));

  // Refresh focused tabs before the agent expires their state, including static forms and mail.
  setInterval(() => {
    if (!document.hidden && document.hasFocus()) sendNow(true);
  }, 900);

  // Limit continuous DOM observation to pages with dynamic search and studio controls.
  if (searchRule || studioRule) {
    document.addEventListener("keydown", () => scheduleUpdate(false), true);
    window.addEventListener("scroll", () => scheduleUpdate(false), true);
    window.addEventListener("resize", () => scheduleUpdate(false));

    const observer = new MutationObserver(() => scheduleUpdate(false));
    const startObserver = () => {
      if (!document.documentElement) return;
      observer.observe(document.documentElement, {
        childList: true,
        subtree: true,
        attributes: true,
        attributeFilter: ["style", "class", "hidden", "aria-expanded"]
      });
      sendNow(true);
    };
    if (document.documentElement) startObserver();
    else document.addEventListener("DOMContentLoaded", startObserver, { once: true });

  }
})();
