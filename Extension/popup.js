const statusDot = document.getElementById("statusDot");
const statusText = document.getElementById("statusText");
const interceptCheck = document.getElementById("interceptCheck");
const videoPanelCheck = document.getElementById("videoPanelCheck");
const bypassSiteCheck = document.getElementById("bypassSiteCheck");
const siteHostLabel = document.getElementById("siteHostLabel");
const mediaSection = document.getElementById("mediaSection");
const mediaToggleBtn = document.getElementById("mediaToggleBtn");
const mediaList = document.getElementById("mediaList");
const mediaCount = document.getElementById("mediaCount");
const openAppBtn = document.getElementById("openAppBtn");
const extIdLabel = document.getElementById("extIdLabel");
const extVerLabel = document.getElementById("extVerLabel");
const updateBanner = document.getElementById("updateBanner");
const updateBannerText = document.getElementById("updateBannerText");
const reloadExtBtn = document.getElementById("reloadExtBtn");
const captureHint = document.getElementById("captureHint");

let currentHost = "";
let currentSettings = null;
let currentTabId = null;
let mediaExpanded = false;
let mediaPollTimer = null;

function setMediaExpanded(expanded) {
  mediaExpanded = Boolean(expanded);
  if (mediaList) mediaList.hidden = !mediaExpanded;
  if (mediaToggleBtn) mediaToggleBtn.setAttribute("aria-expanded", String(mediaExpanded));
  if (mediaSection) mediaSection.classList.toggle("expanded", mediaExpanded);
}

if (mediaToggleBtn) {
  mediaToggleBtn.addEventListener("click", () => {
    setMediaExpanded(!mediaExpanded);
  });
}

const extVersion = (chrome.runtime.getManifest && chrome.runtime.getManifest().version) || "1.0.141.0";
extIdLabel.textContent = "ID: " + chrome.runtime.id;
if (extVerLabel) extVerLabel.textContent = "v" + extVersion;

function compareVersions(a, b) {
  const parse = (v) => String(v || "")
    .trim()
    .replace(/^v/i, "")
    .split(/[-+\s]/)[0]
    .split(".")
    .map((s) => {
      const n = parseInt(s, 10);
      return Number.isFinite(n) && n >= 0 ? n : 0;
    });
  const pa = parse(a);
  const pb = parse(b);
  const len = Math.max(pa.length, pb.length);
  for (let i = 0; i < len; i++) {
    const va = pa[i] || 0;
    const vb = pb[i] || 0;
    if (va !== vb) return va > vb ? 1 : -1;
  }
  return 0;
}

function syncVersionMismatchBanner(hostVersion) {
  if (!updateBanner || !updateBannerText) return;
  const hostVer = String(hostVersion || "").trim().replace(/^v/i, "");
  if (hostVer && compareVersions(hostVer, extVersion) > 0) {
    updateBannerText.textContent =
      `Extension v${extVersion} • RiftDM v${hostVer} installed. Reload from the RiftDM install folder to update.`;
    updateBanner.hidden = false;
  } else {
    updateBanner.hidden = true;
  }
}

chrome.storage.local.get("riftVersionMismatch").then((stored) => {
  if (stored?.riftVersionMismatch?.hostVersion) {
    syncVersionMismatchBanner(stored.riftVersionMismatch.hostVersion);
  }
}).catch(() => { });

if (reloadExtBtn) {
  reloadExtBtn.addEventListener("click", async () => {
    try {
      await chrome.storage.local.remove(["riftLastAutoReloadVersion", "riftVersionMismatch"]);
    } catch { }
    chrome.runtime.reload();
  });
}

function getHost(url) {
  try { return new URL(url).hostname.replace(/^www\./i, "").toLowerCase(); }
  catch { return ""; }
}

function formatOptionSubtitle(item) {
  const fmt = (item.format || "mp4").toLowerCase();
  const q = (item.quality || "").toLowerCase();
  let qualTag = "";

  if (item.kind === "site-format") {
    if (q === "audio") qualTag = "Audio";
    else if (/^\d+p$/.test(q)) qualTag = q;
    else qualTag = item.label || item.badge || "Video";
  } else if (item.kind === "hls-variant") {
    qualTag = item.label || item.badge || "HLS";
  } else if (item.kind === "hls") {
    qualTag = "HLS";
  } else if (item.kind === "dash") {
    qualTag = "DASH";
  } else if (item.kind === "subtitle") {
    qualTag = `Subtitle • ${item.label || "Text"}`;
  } else {
    qualTag = item.label || "Video";
  }

  const base = `${qualTag} (${fmt})`;
  const sz = (item.sizeText || "").trim();
  const hasRealSize = sz && !/^(mp4|m4a|mp3|webm|mkv|avi|direct|stream|hls)$/i.test(sz);

  return hasRealSize ? `${base} • ${sz}` : base;
}

function resolveGradientAngle(dir) {
  const d = String(dir || "").toLowerCase();
  if (d === "vertical") return "180deg";
  if (d === "horizontal") return "90deg";
  return "135deg";
}

function applyPopupTheme(t) {
  if (!t || !t.windowBg) return;
  const r = document.documentElement.style;
  const isGrad = String(t.backgroundStyle || "").toLowerCase() === "gradient" && t.windowBgEnd;
  const bgVal = isGrad
    ? `linear-gradient(${resolveGradientAngle(t.gradientDirection)}, ${t.windowBg}, ${t.windowBgEnd})`
    : t.windowBg;
  r.setProperty("--rd-bg", bgVal);
  r.setProperty("--rd-title-bg", t.titleBarBg);
  r.setProperty("--rd-surface", t.surfaceBg);
  r.setProperty("--rd-border", t.border);
  r.setProperty("--rd-row-border", t.rowBorder);
  r.setProperty("--rd-btn-bg", t.buttonBg);
  r.setProperty("--rd-btn-hover", t.buttonHover);
  r.setProperty("--rd-accent", t.accent);
  r.setProperty("--rd-accent-hover", t.accentHover);
  r.setProperty("--rd-accent-soft", t.accentSoft);
  r.setProperty("--rd-accent-text", t.accentText);
  r.setProperty("--rd-accent-fg", t.accentFg);
  r.setProperty("--rd-text", t.textPrimary);
  r.setProperty("--rd-text-sec", t.textSecondary);
  r.setProperty("--rd-text-muted", t.textMuted);
}

chrome.runtime.sendMessage({ type: "RIFT_GET_THEME", refresh: false }, (res) => {
  if (res && res.theme) applyPopupTheme(res.theme);
});

chrome.runtime.sendMessage({ type: "RIFT_PING" }, (res) => {
  if (res && res.ok) {
    if (res.syncTheme === false) {
      chrome.runtime.sendMessage({ type: "RIFT_GET_THEME", refresh: true }, (tr) => {
        if (tr && tr.theme) applyPopupTheme(tr.theme);
      });
    } else if (res.theme) {
      applyPopupTheme(res.theme);
    }
    const hostVer = res.version || extVersion;
    const hostDisplay = res.channel ? `${hostVer} ${res.channel}` : hostVer;
    statusDot.className = "dot ok";
    statusText.textContent = res.appRunning
      ? `Connected • RiftDM v${hostDisplay} (Running)`
      : `Connected • RiftDM v${hostDisplay} (Standby)`;
    syncVersionMismatchBanner(hostVer);
  } else {
    statusDot.className = "dot err";
    statusText.textContent = "Not connected — open RiftDM once";
  }
});

function refreshMediaList() {
  if (typeof currentTabId !== "number") return;
  chrome.runtime.sendMessage({ type: "RIFT_GET_TAB_MEDIA", tabId: currentTabId }, (res) => {
    renderMedia(res && res.data ? res.data : { pageTitle: "", probing: false, probeFailed: false, items: [] });
  });
}

chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
  const tab = tabs && tabs[0];
  currentTabId = tab?.id ?? null;
  currentHost = tab?.url ? getHost(tab.url) : "";
  siteHostLabel.textContent = currentHost || "this site";
  bypassSiteCheck.disabled = !currentHost;

  chrome.runtime.sendMessage({ type: "RIFT_GET_SETTINGS" }, (res) => {
    if (!res || !res.settings) return;
    currentSettings = res.settings;
    interceptCheck.checked = currentSettings.interceptDownloads !== false;
    videoPanelCheck.checked = currentSettings.showVideoPanel !== false;
    bypassSiteCheck.checked = currentHost && (currentSettings.bypassHosts || []).includes(currentHost);
  });

  chrome.runtime.sendMessage({ type: "RIFT_GET_CAPTURE_HINT", tabId: currentTabId, url: tab?.url || "" }, (res) => {
    if (!captureHint) return;
    const hint = (res && res.hint ? String(res.hint) : "").trim();
    if (hint) {
      captureHint.textContent = hint;
      captureHint.hidden = false;
    } else {
      captureHint.hidden = true;
    }
  });

  refreshMediaList();
});

function renderMedia(data) {
  if (mediaPollTimer) {
    clearTimeout(mediaPollTimer);
    mediaPollTimer = null;
  }
  const items = data.items || [];
  mediaCount.textContent = data.probing && items.length === 0 ? "..." : String(items.length);
  mediaList.innerHTML = "";

  if (items.length === 0) {
    const empty = document.createElement("div");
    empty.className = "empty";
    if (data.probing) {
      empty.textContent = "Detecting available qualities for this video...";
      mediaPollTimer = setTimeout(refreshMediaList, 1200);
    } else if (data.probeFailed) {
      empty.textContent = "Could not detect qualities on this page.";
    } else {
      empty.textContent = "No downloadable videos detected on this page yet.";
    }
    mediaList.appendChild(empty);
    return;
  }

  let renderedSubHeader = false;
  items.forEach((item, index) => {
    if (item.kind === "subtitle" && !renderedSubHeader) {
      renderedSubHeader = true;
      const hdr = document.createElement("div");
      hdr.className = "sub-group-title";
      hdr.textContent = "SUBTITLES";
      mediaList.appendChild(hdr);
    }
    const row = document.createElement("div");
    row.className = "media-item";

    const info = document.createElement("div");
    info.className = "media-info";

    const num = document.createElement("span");
    num.className = "media-num";
    num.textContent = `${index + 1}.`;

    const txtCol = document.createElement("div");
    txtCol.className = "media-text";

    const nameEl = document.createElement("span");
    nameEl.className = "media-name";
    nameEl.textContent = item.title || data.pageTitle || "Video";
    nameEl.title = nameEl.textContent;

    const metaEl = document.createElement("span");
    metaEl.className = "media-meta";
    metaEl.textContent = formatOptionSubtitle(item);

    txtCol.appendChild(nameEl);
    txtCol.appendChild(metaEl);

    info.appendChild(num);
    info.appendChild(txtCol);

    const btn = document.createElement("button");
    btn.className = "dl-btn";
    btn.textContent = "Download";
    btn.addEventListener("click", () => {
      btn.textContent = "Sending...";
      btn.disabled = true;
      chrome.runtime.sendMessage({ type: "RIFT_DOWNLOAD_ITEM", item }, (res) => {
        if (res && res.ok) {
          btn.textContent = "Sent";
          setTimeout(() => window.close(), 450);
        } else {
          btn.textContent = "Error";
          btn.disabled = false;
        }
      });
    });

    row.appendChild(info);
    row.appendChild(btn);
    mediaList.appendChild(row);
  });
}

interceptCheck.addEventListener("change", () => {
  chrome.runtime.sendMessage({
    type: "RIFT_UPDATE_SETTINGS",
    settings: { interceptDownloads: interceptCheck.checked }
  });
});

videoPanelCheck.addEventListener("change", () => {
  chrome.runtime.sendMessage({
    type: "RIFT_UPDATE_SETTINGS",
    settings: { showVideoPanel: videoPanelCheck.checked }
  });
});

bypassSiteCheck.addEventListener("change", () => {
  if (!currentHost || !currentSettings) return;
  const set = new Set(currentSettings.bypassHosts || []);
  if (bypassSiteCheck.checked) set.add(currentHost);
  else set.delete(currentHost);
  currentSettings.bypassHosts = Array.from(set);
  chrome.runtime.sendMessage({
    type: "RIFT_UPDATE_SETTINGS",
    settings: { bypassHosts: currentSettings.bypassHosts }
  });
});

openAppBtn.addEventListener("click", () => {
  chrome.runtime.sendMessage({ type: "RIFT_FOCUS_APP" }, () => window.close());
});
