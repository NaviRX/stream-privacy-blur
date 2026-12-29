const DEFAULTS = {
  youtube: true,
  naver: true,
  google: true,
  studioDashboard: true,
  webMail: true,
  paymentPrivacy: true,
  sensitivePages: true,
  customDomains: [],
  excludedDomains: []
};

const BOOL_KEYS = [
  "youtube", "naver", "google",
  "studioDashboard", "webMail", "paymentPrivacy", "sensitivePages"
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

  for (const k of BOOL_KEYS) {
    const el = document.getElementById(k);
    if (!el) continue;
    el.checked = settings[k] !== false;
    el.addEventListener("change", () => {
      chrome.storage.local.set({ [k]: el.checked });
    });
  }

  // The agent also receives tray and hotkey changes. Keep one master switch.
  const btnMaster = document.getElementById("btnMaster");
  btnMaster.disabled = true;
  btnMaster.addEventListener("click", async () => {
    if (!agentOnline) return;
    btnMaster.disabled = true;
    try {
      await fetch("http://127.0.0.1:19848/toggle", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ enabled: !masterEnabled })
      });
    } catch {}
    await refreshHealth();
  });

  // Current site Always-Blur & Exclude (Whitelist) buttons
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
  const btnMaster = document.getElementById("btnMaster");

  try {
    const res = await fetch("http://127.0.0.1:19848/health");
    const data = await res.json();
    agentOnline = true;
    btnMaster.disabled = false;
    if (typeof data.enabled === "boolean") {
      masterEnabled = data.enabled;
      renderMasterBtn();
    }
    const modeLabel = data.mode === "SinglePc" ? "원컴 (1PC)" : "투컴 (2PC)";
    const timingText = data.timing
      ? `지연 ${data.timing.videoDelayMs}ms (ON +${data.timing.onsetDelayMs}ms / OFF +${data.timing.releaseDelayMs}ms)`
      : "";
    badge.textContent = data.enabled === false ? "꺼짐 (OFF)" : "에이전트 연결됨";
    badge.className = data.enabled === false ? "badge err" : "badge ok";
    info.style.whiteSpace = "pre-line";
    info.textContent = [
      `모드: ${modeLabel} → ${data.streamTarget}`,
      `캡처 모니터: ${data.captureMonitor}`,
      timingText,
      `현재 상태: ${data.reason} (블러 ${data.activeRectCount}개)`
    ].filter(Boolean).join("\n");
  } catch {
    agentOnline = false;
    btnMaster.disabled = true;
    btnMaster.textContent = "에이전트 연결 필요";
    badge.textContent = "에이전트 오프라인";
    badge.className = "badge err";
    info.textContent = "StreamPrivacyBlur 에이전트가 실행 중인지 확인하세요 (127.0.0.1:19848).";
  }
}

init();
