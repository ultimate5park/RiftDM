// FluxDM Chrome & Edge Integration Service Worker (Manifest V3)
const HOST_NAME = "com.fluxdm.host";

const DEFAULT_SETTINGS = {
  interceptDownloads: true,
  showVideoPanel: true,
  autoStartDownloads: false,
  minSizeBytes: 0,
  bypassHosts: [],
  interceptExtensions: [
    "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso", "img",
    "exe", "msi", "msix", "apk", "dmg", "deb", "rpm",
    "mp4", "mkv", "avi", "mov", "wmv", "webm", "flv", "m4v",
    "mp3", "flac", "wav", "aac", "ogg", "m4a", "opus",
    "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "epub",
    "bin", "pkg", "torrent"
  ]
};

const STREAMING_SITES = [
  { host: "youtube.com",       pathPattern: /(\/watch|\/shorts\/|\/live\/)/i, name: "YouTube" },
  { host: "youtu.be",          pathPattern: /\/[A-Za-z0-9_-]{6,}/,            name: "YouTube" },
  { host: "music.youtube.com", pathPattern: /\/watch/i,                       name: "YouTube Music" },
  { host: "vimeo.com",         pathPattern: /\/\d+/,                          name: "Vimeo" },
  { host: "twitch.tv",         pathPattern: /(\/videos\/|\/clip\/)/i,         name: "Twitch" },
  { host: "clips.twitch.tv",   pathPattern: /\/.+/,                           name: "Twitch Clip" },
  { host: "tiktok.com",        pathPattern: /\/video\/\d+/i,                  name: "TikTok" },
  { host: "instagram.com",     pathPattern: /(\/reel\/|\/p\/|\/tv\/)/i,       name: "Instagram" },
  { host: "dailymotion.com",   pathPattern: /\/video\//i,                     name: "Dailymotion" },
  { host: "twitter.com",       pathPattern: /\/status\/\d+/i,                 name: "X / Twitter" },
  { host: "x.com",             pathPattern: /\/status\/\d+/i,                 name: "X / Twitter" },
  { host: "reddit.com",        pathPattern: /\/comments\//i,                  name: "Reddit" },
  { host: "facebook.com",      pathPattern: /(\/watch|\/videos\/|\/reel\/)/i, name: "Facebook" },
  { host: "bilibili.com",      pathPattern: /\/video\//i,                     name: "Bilibili" },
  { host: "rumble.com",        pathPattern: /\/v[a-z0-9]+/i,                  name: "Rumble" },
  { host: "kick.com",          pathPattern: /\/video\//i,                     name: "Kick" },
  { host: "soundcloud.com",    pathPattern: /\/[^/]+\/[^/]+/,                 name: "SoundCloud" },
  { host: "streamable.com",    pathPattern: /\/[a-z0-9]+/i,                   name: "Streamable" }
];

const SITE_QUALITY_PRESETS = [
  { quality: "best",  label: "Best Available",  badge: "AUTO",  fmt: "MP4" },
  { quality: "2160p", label: "4K Ultra HD",     badge: "2160p", fmt: "MP4" },
  { quality: "1440p", label: "2K QHD",          badge: "1440p", fmt: "MP4" },
  { quality: "1080p", label: "Full HD",         badge: "1080p", fmt: "MP4" },
  { quality: "720p",  label: "HD",              badge: "720p",  fmt: "MP4" },
  { quality: "480p",  label: "SD",              badge: "480p",  fmt: "MP4" },
  { quality: "360p",  label: "Low",             badge: "360p",  fmt: "MP4" },
  { quality: "audio", label: "Audio Only",      badge: "MP3",   fmt: "MP3" }
];

const tabMediaMap = new Map();
const bypassOnceUrls = new Set();

async function getSettings() {
  const stored = await chrome.storage.local.get("fluxSettings");
  return { ...DEFAULT_SETTINGS, ...(stored.fluxSettings || {}) };
}

async function saveSettings(partial) {
  const current = await getSettings();
  const next = { ...current, ...partial };
  await chrome.storage.local.set({ fluxSettings: next });
  return next;
}

function getHostname(url) {
  try {
    return new URL(url).hostname.replace(/^www\./i, "").toLowerCase();
  } catch {
    return "";
  }
}

function cleanTitle(rawTitle) {
  if (!rawTitle) return "video";
  return rawTitle
    .replace(/\s*[-|•]\s*(YouTube|Vimeo|Twitch|Dailymotion|TikTok|Instagram|X|Reddit|Facebook|Rumble|Bilibili)\s*$/i, "")
    .replace(/^\(\d+\)\s*/, "")
    .replace(/[<>:"/\\|?*\x00-\x1F]/g, "_")
    .trim()
    .slice(0, 140) || "video";
}

function formatSize(bytes) {
  if (!bytes || bytes <= 0) return "";
  if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(2) + " GB";
  if (bytes >= 1048576) return (bytes / 1048576).toFixed(1) + " MB";
  if (bytes >= 1024) return (bytes / 1024).toFixed(0) + " KB";
  return bytes + " B";
}

async function getCookiesHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (!cookies || cookies.length === 0) return "";
    return cookies.map(c => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

function sendNative(payload) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(HOST_NAME, payload, (response) => {
        if (chrome.runtime.lastError) {
          resolve({ ok: false, error: chrome.runtime.lastError.message });
        } else {
          resolve(response || { ok: false, error: "Empty response from FluxDM." });
        }
      });
    } catch (err) {
      resolve({ ok: false, error: String(err) });
    }
  });
}

async function handoffToFluxDM(options) {
  const cookieStr = options.cookie || await getCookiesHeader(options.url);
  const pageCookies = options.pageUrl && options.pageUrl !== options.url
    ? await getCookiesHeader(options.pageUrl)
    : "";
  const combinedCookies = cookieStr || pageCookies;

  const payload = {
    action: "add",
    url: options.url,
    pageUrl: options.pageUrl || options.referer || "",
    referer: options.referer || options.pageUrl || "",
    cookie: combinedCookies,
    userAgent: navigator.userAgent,
    fileName: options.fileName || "",
    quality: options.quality || "",
    useYtDlp: typeof options.useYtDlp === "boolean" ? options.useYtDlp : undefined,
    autoStart: Boolean(options.autoStart)
  };

  return await sendNative(payload);
}

function setupContextMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "fluxdm-download-link",
      title: "Download with FluxDM",
      contexts: ["link", "video", "audio", "image"]
    });
    chrome.contextMenus.create({
      id: "fluxdm-download-page-video",
      title: "Download page video with FluxDM",
      contexts: ["page"]
    });
  });
}

chrome.runtime.onInstalled.addListener(setupContextMenus);
chrome.runtime.onStartup.addListener(setupContextMenus);

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === "fluxdm-download-link") {
    const targetUrl = info.linkUrl || info.srcUrl;
    if (!targetUrl || !/^https?:\/\//i.test(targetUrl)) return;
    await handoffToFluxDM({
      url: targetUrl,
      pageUrl: info.pageUrl || tab?.url || "",
      referer: info.pageUrl || tab?.url || ""
    });
  } else if (info.menuItemId === "fluxdm-download-page-video" && tab?.url) {
    await handoffToFluxDM({
      url: tab.url,
      pageUrl: tab.url,
      referer: tab.url,
      useYtDlp: true,
      quality: "best"
    });
  }
});

chrome.downloads.onCreated.addListener(async (downloadItem) => {
  const url = downloadItem.finalUrl || downloadItem.url || "";
  if (!/^https?:\/\//i.test(url)) return;

  if (bypassOnceUrls.has(url)) {
    bypassOnceUrls.delete(url);
    return;
  }

  const settings = await getSettings();
  if (!settings.interceptDownloads) return;

  const host = getHostname(url);
  const refHost = getHostname(downloadItem.referrer || "");
  if (settings.bypassHosts.includes(host) || (refHost && settings.bypassHosts.includes(refHost))) {
    return;
  }

  if (settings.minSizeBytes > 0 && downloadItem.fileSize > 0 && downloadItem.fileSize < settings.minSizeBytes) {
    return;
  }

  const fname = (downloadItem.filename || "").split(/[\\/]/).pop() || "";
  const urlPath = (() => { try { return new URL(url).pathname; } catch { return ""; } })();
  const extMatch = (fname || urlPath).match(/\.([a-z0-9]{2,6})$/i);
  const ext = extMatch ? extMatch[1].toLowerCase() : "";
  const mime = (downloadItem.mime || "").toLowerCase();

  const isHtmlOrText = mime.startsWith("text/html") || mime.startsWith("application/xhtml");
  if (isHtmlOrText) return;

  const extAllowed = !ext || settings.interceptExtensions.includes(ext) ||
    mime.startsWith("application/octet-stream") ||
    mime.startsWith("video/") ||
    mime.startsWith("audio/");

  if (!extAllowed) return;

  try {
    await chrome.downloads.cancel(downloadItem.id);
    await chrome.downloads.erase({ id: downloadItem.id });
  } catch { }

  let pageUrl = downloadItem.referrer || "";
  if (!pageUrl) {
    try {
      const [activeTab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
      if (activeTab?.url && /^https?:\/\//i.test(activeTab.url)) pageUrl = activeTab.url;
    } catch { }
  }

  const res = await handoffToFluxDM({
    url,
    pageUrl,
    referer: downloadItem.referrer || pageUrl,
    fileName: fname,
    autoStart: settings.autoStartDownloads
  });

  if (!res.ok) {
    bypassOnceUrls.add(url);
    try {
      chrome.downloads.download({ url });
    } catch { }
  }
});

function ensureTabBucket(tabId) {
  if (!tabMediaMap.has(tabId)) {
    tabMediaMap.set(tabId, {
      pageUrl: "",
      pageTitle: "",
      siteName: "",
      sitePresets: [],
      streams: new Map()
    });
  }
  return tabMediaMap.get(tabId);
}

function getSerializedMediaForTab(tabId) {
  const bucket = tabMediaMap.get(tabId);
  if (!bucket) return { siteName: "", pageTitle: "", items: [] };

  const items = [];
  const detected = Array.from(bucket.streams.values());
  detected.sort((a, b) => (b.sortWeight || 0) - (a.sortWeight || 0));
  for (const s of detected) items.push(s);
  for (const p of bucket.sitePresets) items.push(p);

  return {
    siteName: bucket.siteName,
    pageTitle: bucket.pageTitle,
    pageUrl: bucket.pageUrl,
    items
  };
}

function updateBadgeAndNotifyTab(tabId) {
  const data = getSerializedMediaForTab(tabId);
  const count = data.items.length;

  try {
    chrome.action.setBadgeText({ tabId, text: count > 0 ? String(Math.min(count, 99)) : "" });
    chrome.action.setBadgeBackgroundColor({ tabId, color: "#0284C7" });
  } catch { }

  if (count > 0) {
    chrome.tabs.sendMessage(tabId, { type: "FLUX_MEDIA_UPDATE", data }).catch(() => { });
  }
}

function checkStreamingSite(tabId, url, title) {
  if (!url || !/^https?:\/\//i.test(url)) return;
  let parsed;
  try { parsed = new URL(url); } catch { return; }

  const host = parsed.hostname.replace(/^www\./i, "").toLowerCase();
  const matched = STREAMING_SITES.find(s =>
    (host === s.host || host.endsWith("." + s.host)) && s.pathPattern.test(parsed.pathname + parsed.search)
  );

  const bucket = ensureTabBucket(tabId);
  const urlChanged = bucket.pageUrl !== url;
  if (urlChanged) {
    bucket.streams.clear();
  }
  bucket.pageUrl = url;
  if (title) bucket.pageTitle = cleanTitle(title);

  if (matched) {
    bucket.siteName = matched.name;
    const baseTitle = bucket.pageTitle || matched.name + "_video";
    bucket.sitePresets = SITE_QUALITY_PRESETS.map(p => ({
      id: `site:${p.quality}`,
      url,
      pageUrl: url,
      referer: url,
      title: baseTitle,
      label: p.label,
      badge: p.badge,
      format: p.fmt,
      sizeText: "",
      quality: p.quality,
      useYtDlp: true,
      kind: "site-preset"
    }));
  } else {
    bucket.siteName = "";
    bucket.sitePresets = [];
  }

  updateBadgeAndNotifyTab(tabId);
}

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (changeInfo.url || changeInfo.title || changeInfo.status === "complete") {
    checkStreamingSite(tabId, tab.url, tab.title);
  }
});

chrome.tabs.onRemoved.addListener((tabId) => {
  tabMediaMap.delete(tabId);
});

async function parseHlsMasterPlaylist(tabId, masterUrl, pageUrl, pageTitle) {
  try {
    const resp = await fetch(masterUrl, { credentials: "include" });
    if (!resp.ok) return;
    const text = await resp.text();
    if (!text.includes("#EXT-X-STREAM-INF")) return;

    const bucket = ensureTabBucket(tabId);
    const lines = text.split(/\r?\n/);
    let foundVariants = 0;

    for (let i = 0; i < lines.length; i++) {
      const line = lines[i].trim();
      if (!line.startsWith("#EXT-X-STREAM-INF:")) continue;

      let nextUrl = "";
      for (let j = i + 1; j < lines.length; j++) {
        const cand = lines[j].trim();
        if (cand && !cand.startsWith("#")) {
          nextUrl = cand;
          break;
        }
      }
      if (!nextUrl) continue;

      let resolvedUrl;
      try { resolvedUrl = new URL(nextUrl, masterUrl).href; } catch { continue; }

      const resMatch = line.match(/RESOLUTION=(\d+)x(\d+)/i);
      const bwMatch = line.match(/BANDWIDTH=(\d+)/i);
      const height = resMatch ? parseInt(resMatch[2], 10) : 0;
      const kbps = bwMatch ? Math.round(parseInt(bwMatch[1], 10) / 1000) : 0;

      const badge = height > 0 ? `${height}p` : (kbps > 0 ? `${kbps}k` : "HLS");
      const label = height > 0
        ? `HLS Stream (${resMatch[1]}x${height}${kbps ? ` • ${kbps} kbps` : ""})`
        : `HLS Stream${kbps ? ` (${kbps} kbps)` : ""}`;

      const key = `hls:${resolvedUrl}`;
      bucket.streams.set(key, {
        id: key,
        url: resolvedUrl,
        pageUrl,
        referer: pageUrl,
        title: pageTitle || "video",
        label,
        badge,
        format: "MP4",
        sizeText: kbps > 0 ? `${kbps} kbps` : "HLS",
        quality: "best",
        useYtDlp: true,
        sortWeight: 100000 + (height * 100) + kbps,
        kind: "hls-variant"
      });
      foundVariants++;
    }

    if (foundVariants > 0) {
      updateBadgeAndNotifyTab(tabId);
    }
  } catch { }
}

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0) return;
    if (details.statusCode !== 200 && details.statusCode !== 206) return;

    const url = details.url || "";
    if (!/^https?:\/\//i.test(url)) return;

    if (/googlevideo\.com\/videoplayback/i.test(url)) return;
    if (/\.(ts|m4s|cmfv|cmfa)(\?|$)/i.test(url)) return;

    const headers = details.responseHeaders || [];
    let contentType = "";
    let contentLength = 0;

    for (const h of headers) {
      const n = (h.name || "").toLowerCase();
      if (n === "content-type") contentType = (h.value || "").toLowerCase();
      else if (n === "content-length") contentLength = parseInt(h.value || "0", 10) || 0;
      else if (n === "content-range") {
        const m = (h.value || "").match(/\/(\d+)$/);
        if (m) contentLength = parseInt(m[1], 10) || contentLength;
      }
    }

    const isHls = contentType.includes("mpegurl") || /\.m3u8(\?|$)/i.test(url);
    const isDash = contentType.includes("dash+xml") || /\.mpd(\?|$)/i.test(url);
    const isDirectVideo = contentType.startsWith("video/") || /\.(mp4|webm|mkv|mov|m4v)(\?|$)/i.test(url);
    const isDirectAudio = contentType.startsWith("audio/") || /\.(mp3|m4a|flac|ogg|opus)(\?|$)/i.test(url);

    if (!isHls && !isDash && !isDirectVideo && !isDirectAudio) return;

    if ((isDirectVideo || isDirectAudio) && contentLength > 0 && contentLength < 200 * 1024) {
      return;
    }

    chrome.tabs.get(details.tabId, (tab) => {
      if (chrome.runtime.lastError || !tab) return;
      const pageUrl = tab.url || details.initiator || "";
      const pageTitle = cleanTitle(tab.title || "video");
      const bucket = ensureTabBucket(details.tabId);
      bucket.pageUrl = pageUrl;
      bucket.pageTitle = pageTitle;

      if (isHls) {
        const key = `hls-master:${url}`;
        if (!bucket.streams.has(key)) {
          bucket.streams.set(key, {
            id: key,
            url,
            pageUrl,
            referer: pageUrl,
            title: pageTitle,
            label: "HLS Playlist (Auto Best)",
            badge: "HLS",
            format: "MP4",
            sizeText: "Stream",
            quality: "best",
            useYtDlp: true,
            sortWeight: 90000,
            kind: "hls"
          });
          updateBadgeAndNotifyTab(details.tabId);
          parseHlsMasterPlaylist(details.tabId, url, pageUrl, pageTitle);
        }
        return;
      }

      if (isDash) {
        const key = `dash:${url}`;
        if (!bucket.streams.has(key)) {
          bucket.streams.set(key, {
            id: key,
            url,
            pageUrl,
            referer: pageUrl,
            title: pageTitle,
            label: "DASH Stream (Best Quality)",
            badge: "DASH",
            format: "MP4",
            sizeText: "Stream",
            quality: "best",
            useYtDlp: true,
            sortWeight: 85000,
            kind: "dash"
          });
          updateBadgeAndNotifyTab(details.tabId);
        }
        return;
      }

      const cleanUrlKey = url.split("?")[0];
      const extMatch = cleanUrlKey.match(/\.([a-z0-9]{2,5})$/i);
      let fmt = extMatch ? extMatch[1].toUpperCase() : (isDirectAudio ? "AUDIO" : "MP4");
      if (contentType.includes("webm")) fmt = "WEBM";
      else if (contentType.includes("mp4")) fmt = "MP4";
      else if (contentType.includes("mpeg")) fmt = "MP3";

      const key = `direct:${cleanUrlKey}`;
      const existing = bucket.streams.get(key);
      if (!existing || contentLength > (existing.sizeBytes || 0)) {
        bucket.streams.set(key, {
          id: key,
          url,
          pageUrl,
          referer: pageUrl,
          title: pageTitle,
          label: isDirectAudio ? `Direct Audio (${fmt})` : `Direct Video (${fmt})`,
          badge: fmt,
          format: fmt,
          sizeBytes: contentLength,
          sizeText: formatSize(contentLength) || "Direct",
          quality: "best",
          useYtDlp: false,
          sortWeight: 50000 + Math.min(contentLength / 1024, 40000),
          kind: "direct"
        });
        updateBadgeAndNotifyTab(details.tabId);
      }
    });
  },
  { urls: ["http://*/*", "https://*/*"] },
  ["responseHeaders"]
);

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  (async () => {
    if (!msg || !msg.type) {
      sendResponse({ ok: false });
      return;
    }

    if (msg.type === "FLUX_PING") {
      const res = await sendNative({ action: "ping" });
      sendResponse(res);
      return;
    }

    if (msg.type === "FLUX_FOCUS_APP") {
      const res = await sendNative({ action: "focus" });
      sendResponse(res);
      return;
    }

    if (msg.type === "FLUX_GET_SETTINGS") {
      const settings = await getSettings();
      sendResponse({ ok: true, settings });
      return;
    }

    if (msg.type === "FLUX_UPDATE_SETTINGS") {
      const settings = await saveSettings(msg.settings || {});
      try {
        const tabs = await chrome.tabs.query({});
        for (const t of tabs) {
          if (t.id) chrome.tabs.sendMessage(t.id, { type: "FLUX_SETTINGS_CHANGED", settings }).catch(() => { });
        }
      } catch { }
      sendResponse({ ok: true, settings });
      return;
    }

    if (msg.type === "FLUX_GET_TAB_MEDIA") {
      const tabId = msg.tabId ?? sender.tab?.id;
      if (typeof tabId === "number") {
        try {
          const tab = await chrome.tabs.get(tabId);
          if (tab?.url) checkStreamingSite(tabId, tab.url, tab.title);
        } catch { }
        sendResponse({ ok: true, data: getSerializedMediaForTab(tabId) });
      } else {
        sendResponse({ ok: true, data: { siteName: "", pageTitle: "", items: [] } });
      }
      return;
    }

    if (msg.type === "FLUX_DOWNLOAD_ITEM") {
      const item = msg.item;
      if (!item || !item.url) {
        sendResponse({ ok: false, error: "No URL provided." });
        return;
      }

      const settings = await getSettings();
      const res = await handoffToFluxDM({
        url: item.url,
        pageUrl: item.pageUrl || sender.tab?.url || "",
        referer: item.referer || item.pageUrl || sender.tab?.url || "",
        fileName: item.fileName || "",
        quality: item.quality || "best",
        useYtDlp: item.useYtDlp,
        autoStart: settings.autoStartDownloads
      });
      sendResponse(res);
      return;
    }

    sendResponse({ ok: false });
  })();

  return true;
});
