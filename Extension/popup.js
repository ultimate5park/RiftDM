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

extIdLabel.textContent = "ID: " + chrome.runtime.id;

function getHost(url) {
  try { return new URL(url).hostname.replace(/^www\./i, "").toLowerCase(); }
  catch { return ""; }
}

chrome.runtime.sendMessage({ type: "FLUX_PING" }, (res) => {
  if (res && res.ok) {
    statusDot.className = "dot ok";
    statusText.textContent = res.appRunning
      ? `Connected • FluxDM v${res.version || "13"} (Running)`
      : `Connected • FluxDM v${res.version || "13"} (Ready to launch)`;
  } else {
    statusDot.className = "dot err";
    statusText.textContent = "Host not connected — launch FluxDM.exe once";
  }
});

chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
  const tab = tabs && tabs[0];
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

  if (tab && typeof tab.id === "number") {
    chrome.runtime.sendMessage({ type: "FLUX_GET_TAB_MEDIA", tabId: tab.id }, (res) => {
      renderMedia(res && res.data ? res.data : { pageTitle: "", items: [] });
    });
  }
});

function renderMedia(data) {
  const items = data.items || [];
  mediaCount.textContent = String(items.length);
  mediaList.innerHTML = "";

  if (items.length === 0) {
    const empty = document.createElement("div");
    empty.className = "empty";
    empty.textContent = "No downloadable videos detected on this page yet.";
    mediaList.appendChild(empty);
    return;
  }

  for (const item of items) {
    const row = document.createElement("div");
    row.className = "media-item";

    const info = document.createElement("div");
    info.className = "media-info";

    const badge = document.createElement("span");
    badge.className = "badge";
    badge.textContent = item.badge || item.format || "MP4";

    const txtCol = document.createElement("div");
    txtCol.className = "media-text";

    const nameEl = document.createElement("span");
    nameEl.className = "media-name";
    nameEl.textContent = item.title || data.pageTitle || "Video";
    nameEl.title = nameEl.textContent;

    const metaEl = document.createElement("span");
    metaEl.className = "media-meta";
    const sizePart = item.sizeText ? ` • ${item.sizeText}` : (data.probing ? " • ..." : "");
    metaEl.textContent = `${item.label || item.quality || "Video"} (${item.format || "MP4"})${sizePart}`;

    txtCol.appendChild(nameEl);
    txtCol.appendChild(metaEl);

    info.appendChild(badge);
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
  }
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
