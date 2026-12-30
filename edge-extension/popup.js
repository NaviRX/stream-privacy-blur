const DEFAULTS = {
  enabled: true,
  youtube: true,
  naver: true,
  google: true,
  studioDashboard: true,
  webMail: true,
  paymentPrivacy: true,
  sensitivePages: true,
  locationPrivacy: true,
  geoSpoofDokdo: true,
  deliveryAndLogin: true,
  piiTextBlur: true,
  standaloneFallback: true,
  protectedKeywords: [],
  customDomains: [],
  excludedDomains: []
};

const SIMPLE_KEYS = [
  "locationPrivacy",
  "geoSpoofDokdo",
  "deliveryAndLogin",
  "piiTextBlur",
  "studioDashboard",
  "standaloneFallback"
];

let agentOnline = false;
let masterEnabled = true;

function renderMasterBtn() {
  const btn = document.getElementById("btnMaster");
  if (!btn) return;
  btn.className = "btn-master " + (masterEnabled ? "on" : "off");
  btn.textContent = masterEnabled
    ? "● 자동 블러 켜짐 (클릭하여 끄기)"
    : "○ 자동 블러 꺼짐 (클릭하여 켜기)";
}

async function init() {
  const settings = await chrome.storage.local.get(DEFAULTS);
  masterEnabled = settings.enabled !== false;
  renderMasterBtn();

  // Search group toggle (YouTube + Naver + Google)
  const elSearch = document.getElementById("youtube");
  if (elSearch) {
    elSearch.checked = settings.youtube !== false || settings.naver !== false || settings.google !== false;
    elSearch.addEventListener("change", () => {
      chrome.storage.local.set({ youtube: elSearch.checked, naver: elSearch.checked, google: elSearch.checked });
    });
  }

  // Web mail + payment + sensitive pages group toggle
  const elWebSensitive = document.getElementById("webMail");
  if (elWebSensitive) {
    elWebSensitive.checked = settings.webMail !== false;
    elWebSensitive.addEventListener("change", () => {
      chrome.storage.local.set({
        webMail: elWebSensitive.checked,
        paymentPrivacy: elWebSensitive.checked,
        sensitivePages: elWebSensitive.checked
      });
    });
  }

  for (const k of SIMPLE_KEYS) {
    const el = document.getElementById(k);
    if (!el) continue;
    el.checked = settings[k] !== false;
    el.addEventListener("change", () => {
      chrome.storage.local.set({ [k]: el.checked });
    });
  }

  // Protected keywords CSV input
  const txtKw = document.getElementById("txtKeywords");
  if (txtKw) {
    txtKw.value = Array.isArray(settings.protectedKeywords) ? settings.protectedKeywords.join(", ") : "";
    let kwTimer = null;
    txtKw.addEventListener("input", () => {
      clearTimeout(kwTimer);
      kwTimer = setTimeout(() => {
        const list = txtKw.value.split(",").map((s) => s.trim()).filter((s) => s.length >= 2);
        chrome.storage.local.set({ protectedKeywords: list });
      }, 250);
    });
  }

  // Master ON/OFF button
  const btnMaster = document.getElementById("btnMaster");
  btnMaster.addEventListener("click", async () => {
    const next = !masterEnabled;
    masterEnabled = next;
    renderMasterBtn();
    await chrome.storage.local.set({ enabled: next });
    if (agentOnline) {
      try {
        await fetch("http://127.0.0.1:19848/toggle", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ enabled: next })
        });
      } catch {}
    }
    await refreshHealth();
  });

  // Current site Always-Blur & Exclude buttons
  const hostLbl = document.getElementById("siteHostLabel");
  const btnAlways = document.getElementById("btnAlwaysBlur");
  const btnExclude = document.getElementById("btnExcludeSite");

  try {
    const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
    if (tab && tab.url && (tab.url.startsWith("http://") || tab.url.startsWith("https://"))) {
      const host = new URL(tab.url).hostname.toLowerCase();
      let customDomains = Array.isArray(settings.customDomains) ? [...settings.customDomains] : [];
      let excludedDomains = Array.isArray(settings.excludedDomains) ? [...settings.excludedDomains] : [];

      const refreshSiteBtns = () => {
        const isCustom = customDomains.includes(host);
        const isExcluded = excludedDomains.includes(host);

        hostLbl.textContent = isExcluded
          ? `현재 사이트: ${host} (제외됨 · 블러 안 함)`
          : isCustom
            ? `현재 사이트: ${host} (항상 블러 중)`
            : `현재 사이트: ${host}`;

        btnAlways.disabled = false;
        btnAlways.className = isCustom ? "btn-sm active" : "btn-sm";
        btnAlways.textContent = isCustom ? "항상 블러 해제" : "항상 블러 추가";

        btnExclude.disabled = false;
        btnExclude.className = isExcluded ? "btn-sm excl-active" : "btn-sm warn";
        btnExclude.textContent = isExcluded ? "제외 해제" : "이 사이트 제외";
      };

      refreshSiteBtns();

      btnAlways.addEventListener("click", async () => {
        if (customDomains.includes(host)) {
          customDomains = customDomains.filter((d) => d !== host);
        } else {
          customDomains.push(host);
          excludedDomains = excludedDomains.filter((d) => d !== host);
        }
        await chrome.storage.local.set({ customDomains, excludedDomains });
        refreshSiteBtns();
      });

      btnExclude.addEventListener("click", async () => {
        if (excludedDomains.includes(host)) {
          excludedDomains = excludedDomains.filter((d) => d !== host);
        } else {
          excludedDomains.push(host);
          customDomains = customDomains.filter((d) => d !== host);
        }
        await chrome.storage.local.set({ customDomains, excludedDomains });
        refreshSiteBtns();
      });
    } else {
      hostLbl.textContent = "일반 웹 페이지에서 사이트별 추가/제외 가능";
    }
  } catch {
    hostLbl.textContent = "현재 탭 정보 없음";
  }

  await refreshHealth();
}

async function refreshHealth() {
  const badge = document.getElementById("statusBadge");
  const info = document.getElementById("agentInfo");

  try {
    const res = await fetch("http://127.0.0.1:19848/health");
    const data = await res.json();
    agentOnline = true;
    if (typeof data.enabled === "boolean") {
      masterEnabled = data.enabled;
      renderMasterBtn();
    }
    const modeLabel = data.mode === "SinglePc" ? "원컴 (1PC)" : "투컴 (2PC)";
    const liveBadge = !data.obsConnected
      ? "OBS 대기"
      : (data.obsStreaming ? "LIVE" : (data.obsRecording ? "REC" : "비방 자동꺼짐"));
    badge.textContent = data.enabled === false ? "꺼짐 (OFF)" : `OBS ${liveBadge}`;
    badge.className = (data.enabled === false || (data.onlyWhenLive && !data.obsStreaming && !data.obsRecording)) ? "badge solo" : "badge ok";
    info.innerHTML =
      `모드: <b>${modeLabel} · ${liveBadge}</b><br/>` +
      `캡처 모니터: ${data.captureMonitor}<br/>` +
      `현재 상태: ${data.reason} (블러 ${data.activeRectCount}개)`;
  } catch {
    agentOnline = false;
    badge.textContent = "브라우저 단독 모드";
    badge.className = "badge solo";
    info.innerHTML =
      `PC 에이전트 미연결 → <b>브라우저 단독 보호 모드</b>로 작동 중입니다.<br/>` +
      `(내 화면은 선명하게 + OBS만 블러하려면 StreamPrivacyBlur-Setup.exe를 함께 실행하세요)`;
  }
}

init();
