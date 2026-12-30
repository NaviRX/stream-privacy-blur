const AGENT_URL = "http://127.0.0.1:19848/state";
const AGENT_HEALTH_URL = "http://127.0.0.1:19848/health";

const SENSITIVE_PREFIXES = [
  "edge://history",
  "edge://downloads",
  "edge://settings",
  "edge://wallet",
  "edge://favorites",
  "edge://password-manager",
  "edge://extensions",
  "edge://sync-internals",
  "chrome://history",
  "chrome://downloads",
  "chrome://settings",
  "chrome://password-manager",
  "chrome://bookmarks",
  "chrome://extensions",
  "whale://history",
  "whale://downloads",
  "whale://settings",
  "brave://history",
  "brave://downloads",
  "brave://settings"
];

const WEBMAIL_HOSTS = [
  "mail.google.com",
  "mail.naver.com",
  "mail.daum.net",
  "mail.kakao.com",
  "outlook.live.com",
  "outlook.office.com",
  "outlook.office365.com"
];

const PAYMENT_HOSTS = [
  "pay.naver.com",
  "order.pay.naver.com",
  "orders.pay.naver.com",
  "pay.kakao.com",
  "pay.toss.im",
  "payment.toss.im",
  "iniweb.inicis.com",
  "stdpay.inicis.com",
  "pay.kcp.co.kr",
  "web.nicepay.co.kr",
  "checkout.stripe.com",
  "www.paypal.com"
];

const MAP_HOSTS = [
  "map.naver.com",
  "map.kakao.com"
];

const STUDIO_FULL_BLUR_PATTERNS = [
  /^https?:\/\/studio\.chzzk\.naver\.com\/.*(settlement|revenue|income|account|setting|stream-key)/i,
  /^https?:\/\/(studio|dashboard|my|point)\.sooplive\.co\.kr\/.*(settlement|revenue|exchange|balloon|point|info|setting|stream)/i,
  /^https?:\/\/studio\.youtube\.com\/.*(monetization|earn|revenue|settings)/i,
  /^https?:\/\/dashboard\.twitch\.tv\/.*(settings\/stream|analytics\/revenue|payout|monetization)/i
];

const PAYMENT_PATH_PATTERN = /\/(checkout|ordersheet|order\/sheet|payment|pay\/order|billing|mypage\/address|mypage\/info|member\/modify)/i;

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

let cachedSettings = { ...DEFAULT_SETTINGS };
let agentOnline = false;

async function loadSettings() {
  try {
    const res = await chrome.storage.local.get(DEFAULT_SETTINGS);
    cachedSettings = { ...DEFAULT_SETTINGS, ...res };
    if (!Array.isArray(cachedSettings.customDomains)) cachedSettings.customDomains = [];
    if (!Array.isArray(cachedSettings.excludedDomains)) cachedSettings.excludedDomains = [];
    if (!Array.isArray(cachedSettings.protectedKeywords)) cachedSettings.protectedKeywords = [];
  } catch {
    cachedSettings = { ...DEFAULT_SETTINGS };
  }
}

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== "local") return;
  for (const [k, v] of Object.entries(changes)) {
    cachedSettings[k] = v.newValue;
  }
  inspectActiveTab();
});

loadSettings();

function isExcludedUrl(url) {
  if (!url) return false;
  try {
    const host = new URL(url).hostname.toLowerCase();
    return cachedSettings.excludedDomains.some((d) => host === d || host.endsWith("." + d));
  } catch {
    return false;
  }
}

function classifyFullPageBlur(url) {
  if (!url || isExcludedUrl(url)) return null;
  const lower = url.toLowerCase();

  if (cachedSettings.sensitivePages && SENSITIVE_PREFIXES.some((p) => lower.startsWith(p))) {
    return "브라우저 민감 페이지";
  }

  let parsed;
  try {
    parsed = new URL(url);
  } catch {
    return null;
  }
  const host = parsed.hostname.toLowerCase();

  if (cachedSettings.customDomains.some((d) => host === d || host.endsWith("." + d))) {
    return `사용자 지정 (${host})`;
  }

  if (cachedSettings.webMail && WEBMAIL_HOSTS.some((h) => host === h || host.endsWith("." + h))) {
    return "웹 메일 보호";
  }

  if (cachedSettings.studioDashboard && STUDIO_FULL_BLUR_PATTERNS.some((rx) => rx.test(url))) {
    return "방송 대시보드(수익·설정)";
  }

  if (cachedSettings.paymentPrivacy) {
    if (PAYMENT_HOSTS.some((h) => host === h || host.endsWith("." + h)) || PAYMENT_PATH_PATTERN.test(parsed.pathname)) {
      return "결제·주문서 보호";
    }
  }

  if (cachedSettings.locationPrivacy) {
    if (MAP_HOSTS.some((h) => host === h) || (host.includes("google.") && parsed.pathname.startsWith("/maps"))) {
      return "지도·위치 정보 보호";
    }
  }

  return null;
}

async function postState(payload) {
  try {
    const res = await fetch(AGENT_URL, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
      keepalive: true
    });
    agentOnline = res.ok;
  } catch {
    agentOnline = false;
  }
  return agentOnline;
}

async function probeAgentHealth() {
  try {
    const res = await fetch(AGENT_HEALTH_URL);
    agentOnline = res.ok;
  } catch {
    agentOnline = false;
  }
  return agentOnline;
}

async function inspectActiveTab() {
  try {
    const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
    if (!tab) return;
    if (!cachedSettings.enabled) {
      await postState({ site: "", sensitivePage: false, viewportWidth: 1, viewportHeight: 1, rects: [] });
      return;
    }

    const fullReason = classifyFullPageBlur(tab.url || "");
    if (fullReason) {
      await postState({
        site: fullReason,
        sensitivePage: true,
        viewportWidth: 1,
        viewportHeight: 1,
        rects: []
      });
    } else {
      await postState({
        site: "",
        sensitivePage: false,
        viewportWidth: 1,
        viewportHeight: 1,
        rects: []
      });
    }
  } catch {}
}

chrome.tabs.onActivated.addListener(() => inspectActiveTab());
chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (tab.active && (changeInfo.url || changeInfo.status === "loading" || changeInfo.status === "complete")) {
    inspectActiveTab();
  }
});
chrome.windows.onFocusChanged.addListener((winId) => {
  if (winId !== chrome.windows.WINDOW_ID_NONE) inspectActiveTab();
});

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg) return;

  if (msg.type === "SPB_GET_STATUS") {
    probeAgentHealth().then((online) => {
      const url = sender.tab?.url || "";
      sendResponse({
        agentOnline: online,
        excluded: isExcludedUrl(url),
        fullBlurReason: classifyFullPageBlur(url)
      });
    });
    return true;
  }

  if (msg.type !== "SPB_STATE") return;

  if (!cachedSettings.enabled) {
    postState({ site: "", sensitivePage: false, viewportWidth: 1, viewportHeight: 1, rects: [] })
      .then((online) => sendResponse({ ok: true, agentOnline: online, excluded: false }));
    return true;
  }

  if (sender.tab && !sender.tab.active) {
    sendResponse({ ok: false, ignored: true, agentOnline });
    return;
  }

  const tabUrl = sender.tab?.url || "";
  if (isExcludedUrl(tabUrl)) {
    postState({ site: "", sensitivePage: false, viewportWidth: 1, viewportHeight: 1, rects: [] })
      .then((online) => sendResponse({ ok: true, agentOnline: online, excluded: true }));
    return true;
  }

  const fullReason = classifyFullPageBlur(tabUrl);
  if (fullReason) {
    postState({
      site: fullReason,
      sensitivePage: true,
      viewportWidth: 1,
      viewportHeight: 1,
      rects: []
    }).then((online) => sendResponse({ ok: true, agentOnline: online, fullBlur: true }));
    return true;
  }

  postState({
    site: msg.site || "",
    sensitivePage: Boolean(msg.sensitivePage),
    viewportWidth: msg.viewportWidth || 1,
    viewportHeight: msg.viewportHeight || 1,
    rects: Array.isArray(msg.rects) ? msg.rects : []
  }).then((online) => sendResponse({ ok: true, agentOnline: online, fullBlur: false }));
  return true;
});
