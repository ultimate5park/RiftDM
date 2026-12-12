const statusDot = document.getElementById("statusDot");
const statusText = document.getElementById("statusText");
const interceptCheck = document.getElementById("interceptCheck");
const videoPanelCheck = document.getElementById("videoPanelCheck");
const bypassSiteCheck = document.getElementById("bypassSiteCheck");
const siteHostLabel = document.getElementById("siteHostLabel");
const mediaList = document.getElementById("mediaList");
const mediaCount = document.getElementById("mediaCount");
const openAppBtn = document.getElementById("openAppBtn");
const extIdLabel = document.getElementById("extIdLabel");

let currentHost = "";
let currentSettings = null;
let currentTabId = null;

extIdLabel.textContent = "ID: " + chrome.runtime.id;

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

function applyPopupTheme(t) {
  if (!t || !t.windowBg) return;
  const r = document.documentElement.style;
  r.setProperty("--fx-bg", t.windowBg);
  r.setProperty("--fx-title-bg", t.titleBarBg);
  r.setProperty("--fx-surface", t.surfaceBg);
  r.setProperty("--fx-border", t.border);
  r.setProperty("--fx-row-border", t.rowBorder);
  r.setProperty("--fx-btn-bg", t.buttonBg);
  r.setProperty("--fx-btn-hover", t.buttonHover);
  r.setProperty("--fx-accent", t.accent);
  r.setProperty("--fx-accent-hover", t.accentHover);
  r.setProperty("--fx-accent-soft", t.accentSoft);
  r.setProperty("--fx-accent-text", t.accentText);
  r.setProperty("--fx-accent-fg", t.accentFg);
  r.setProperty("--fx-text", t.textPrimary);
  r.setProperty("--fx-text-sec", t.textSecondary);
  r.setProperty("--fx-text-muted", t.textMuted);
}

chrome.runtime.sendMessage({ type: "FLUX_GET_THEME", refresh: false }, (res) => {
  if (res && res.theme) applyPopupTheme(res.theme);
});

chrome.runtime.sendMessage({ type: "FLUX_PING" }, (res) => {
  if (res && res.ok) {
    if (res.theme) applyPopupTheme(res.theme);
    statusDot.className = "dot ok";
    statusText.textContent = res.appRunning
      ? `Connected • FluxDM v${res.version || "23.7.0"} (Running)`
      : `Connected • FluxDM v${res.version || "23.7.0"} (Standby)`;
  } else {
    statusDot.className = "dot err";
    statusText.textContent = "Not connected — open FluxDM once";
  }
});

function refreshMediaList() {
  if (typeof currentTabId !== "number") return;
  chrome.runtime.sendMessage({ type: "FLUX_GET_TAB_MEDIA", tabId: currentTabId }, (res) => {
    renderMedia(res && res.data ? res.data : { pageTitle: "", probing: false, probeFailed: false, items: [] });
  });
}

chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
  const tab = tabs && tabs[0];
  currentTabId = tab?.id ?? null;
  currentHost = tab?.url ? getHost(tab.url) : "";
  siteHostLabel.textContent = currentHost || "this site";
  bypassSiteCheck.disabled = !currentHost;

  chrome.runtime.sendMessage({ type: "FLUX_GET_SETTINGS" }, (res) => {
    if (!res || !res.settings) return;
    currentSettings = res.settings;
    interceptCheck.checked = currentSettings.interceptDownloads !== false;
    videoPanelCheck.checked = currentSettings.showVideoPanel !== false;
    bypassSiteCheck.checked = currentHost && (currentSettings.bypassHosts || []).includes(currentHost);
  });

  refreshMediaList();
});

function renderMedia(data) {
  const items = data.items || [];
  mediaCount.textContent = data.probing && items.length === 0 ? "..." : String(items.length);
  mediaList.innerHTML = "";

  if (items.length === 0) {
    const empty = document.createElement("div");
    empty.className = "empty";
    if (data.probing) {
      empty.textContent = "Detecting available qualities for this video...";
      setTimeout(refreshMediaList, 1200);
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
      chrome.runtime.sendMessage({ type: "FLUX_DOWNLOAD_ITEM", item }, (res) => {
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
    type: "FLUX_UPDATE_SETTINGS",
    settings: { interceptDownloads: interceptCheck.checked }
  });
});

videoPanelCheck.addEventListener("change", () => {
  chrome.runtime.sendMessage({
    type: "FLUX_UPDATE_SETTINGS",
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
    type: "FLUX_UPDATE_SETTINGS",
    settings: { bypassHosts: currentSettings.bypassHosts }
  });
});

openAppBtn.addEventListener("click", () => {
  chrome.runtime.sendMessage({ type: "FLUX_FOCUS_APP" }, () => window.close());
});
