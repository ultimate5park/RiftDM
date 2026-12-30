// RiftDM Chrome & Edge Integration Service Worker (Manifest V3)
const HOST_NAME = "com.riftdm.host";

const DEFAULT_SETTINGS = {
  interceptDownloads: true,
  showVideoPanel: true,
  autoStartDownloads: false,
  minSizeBytes: 0,
  bypassHosts: [],
  syncedExcludedHosts: [],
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
  { host: "bilibili.com",      pathPattern: /(\/video\/|\/bangumi\/play\/)/i,  name: "Bilibili" },
  { host: "bilibili.tv",       pathPattern: /(\/video\/|\/play\/)/i,          name: "Bilibili" },
  { host: "rumble.com",        pathPattern: /\/v[a-z0-9]+/i,                  name: "Rumble" },
  { host: "kick.com",          pathPattern: /\/video\//i,                     name: "Kick" },
  { host: "soundcloud.com",    pathPattern: /\/[^/]+\/[^/]+/,                 name: "SoundCloud" },
  { host: "streamable.com",    pathPattern: /\/[a-z0-9]+/i,                   name: "Streamable" }
];

const tabMediaMap = new Map();
const probeCache = new Map();      // canonicalKey -> { title, formats, ts }
const probeInFlight = new Set();   // canonicalKey currently being probed
const bypassOnceUrls = new Map();  // url -> expiryMs
const bypassRefHostUntil = new Map(); // refHost -> expiryMs
const recentNonGetUrls = new Map();   // url -> { method, ts }
const lastSkipByTab = new Map();      // tabId -> { reason, url, ts }
let globalLastSkip = null;            // { reason, url, ts }
const PROBE_CACHE_TTL_MS = 10 * 60 * 1000;
const MAX_PROBE_CACHE_ENTRIES = 60;
const SKIP_BY_TAB_TTL_MS = 30 * 60 * 1000;
const MAX_SKIP_BY_TAB_ENTRIES = 80;

function recordSkip(tabId, url, reason) {
  const entry = { reason: String(reason || ""), url: String(url || ""), ts: Date.now() };
  globalLastSkip = entry;
  if (typeof tabId === "number" && tabId >= 0) {
    lastSkipByTab.set(tabId, entry);
  }
}

function getAllExcludedHosts(settings) {
  const set = new Set();
  for (const h of (settings?.bypassHosts || [])) {
    if (h) set.add(String(h).toLowerCase());
  }
  for (const h of (settings?.syncedExcludedHosts || [])) {
    if (h) set.add(String(h).toLowerCase());
  }
  return set;
}

function isHostExcluded(host, settings) {
  if (!host) return false;
  const h = String(host).replace(/^www\./i, "").toLowerCase();
  const excluded = getAllExcludedHosts(settings);
  if (excluded.has(h)) return true;
  for (const pattern of excluded) {
    if (pattern && h.endsWith("." + pattern)) return true;
  }
  return false;
}

function normalizeStreamingUrl(url) {
  if (!url || typeof url !== "string") return "";
  const trimmed = url.trim();
  try {
    const u = new URL(trimmed);
    const h = u.hostname.replace(/^www\./i, "").toLowerCase();
    if (h === "bilibili.com" || h.endsWith(".bilibili.com")) {
      const m = u.pathname.match(/^\/[^/]+\/(video\/(?:BV|av)[A-Za-z0-9]+|bangumi\/play\/[A-Za-z0-9]+)(\/.*)?$/i);
      if (m) {
        u.pathname = `/${m[1]}${m[2] || ""}`;
        return u.href;
      }
    }
    return trimmed;
  } catch {
    return trimmed;
  }
}

function getCanonicalCacheKey(url) {
  if (!url) return "";
  try {
    const u = new URL(normalizeStreamingUrl(url));
    const h = u.hostname.replace(/^www\./i, "").toLowerCase();
    if (h === "youtu.be") {
      const id = u.pathname.replace(/^\/+/, "").split("/")[0];
      if (id) return `yt:${id}`;
    }
    if (h.endsWith("youtube.com")) {
      const v = u.searchParams.get("v");
      if (v) return `yt:${v}`;
      const sm = u.pathname.match(/^\/(shorts|live|embed)\/([A-Za-z0-9_-]{6,})/i);
      if (sm) return `yt:${sm[2]}`;
    }
    if (h === "vimeo.com" || h === "player.vimeo.com") {
      const vm = u.pathname.match(/\/(\d{5,})/);
      if (vm) return `vimeo:${vm[1]}`;
    }
    const strip = ["t", "start", "pp", "si", "feature", "fbclid", "gclid", "ab_channel"];
    for (const k of strip) u.searchParams.delete(k);
    for (const k of Array.from(u.searchParams.keys())) {
      if (k.toLowerCase().startsWith("utm_")) u.searchParams.delete(k);
    }
    u.hash = "";
    return u.href;
  } catch {
    return url;
  }
}

function generateHandoffId() {
  const rand = Math.random().toString(36).slice(2, 12);
  return `h_${Date.now().toString(36)}_${rand}`;
}

function pruneTransientMaps() {
  const now = Date.now();
  for (const [k, v] of recentNonGetUrls) {
    if (now - v.ts > 20000) recentNonGetUrls.delete(k);
  }
  for (const [k, exp] of bypassOnceUrls) {
    if (now > exp) bypassOnceUrls.delete(k);
  }
  for (const [k, exp] of bypassRefHostUntil) {
    if (now > exp) bypassRefHostUntil.delete(k);
  }
  for (const [k, v] of probeCache) {
    if (!v || (now - v.ts) > PROBE_CACHE_TTL_MS) probeCache.delete(k);
  }
  while (probeCache.size > MAX_PROBE_CACHE_ENTRIES) {
    const oldestKey = probeCache.keys().next().value;
    if (oldestKey === undefined) break;
    probeCache.delete(oldestKey);
  }
  for (const [k, v] of lastSkipByTab) {
    if (!v || (now - v.ts) > SKIP_BY_TAB_TTL_MS) lastSkipByTab.delete(k);
  }
  while (lastSkipByTab.size > MAX_SKIP_BY_TAB_ENTRIES) {
    const oldestTab = lastSkipByTab.keys().next().value;
    if (oldestTab === undefined) break;
    lastSkipByTab.delete(oldestTab);
  }
}

if (chrome.webRequest && chrome.webRequest.onBeforeRequest) {
  chrome.webRequest.onBeforeRequest.addListener(
    (details) => {
      if (details.tabId < 0) return;
      const m = (details.method || "GET").toUpperCase();
      if (m !== "GET" && m !== "HEAD") {
        pruneTransientMaps();
        recentNonGetUrls.set(details.url, { method: m, ts: Date.now() });
      }
    },
    { urls: ["http://*/*", "https://*/*"] }
  );
}

let cachedSettings = null;
let _settingsInitPromise = null;

function syncDownloadUiShelf(interceptEnabled) {
  try {
    if (chrome.downloads && typeof chrome.downloads.setUiOptions === "function") {
      chrome.downloads.setUiOptions({ enabled: !Boolean(interceptEnabled) }).catch(() => { });
    }
  } catch { }
}

async function getSettings() {
  if (cachedSettings) return cachedSettings;
  if (!_settingsInitPromise) {
    _settingsInitPromise = chrome.storage.local.get("riftSettings")
      .then((stored) => {
        cachedSettings = { ...DEFAULT_SETTINGS, ...(stored.riftSettings || {}) };
        syncDownloadUiShelf(cachedSettings.interceptDownloads);
        return cachedSettings;
      })
      .catch(() => ({ ...DEFAULT_SETTINGS }))
      .finally(() => { _settingsInitPromise = null; });
  }
  return await _settingsInitPromise;
}

async function saveSettings(partial) {
  const current = await getSettings();
  const next = { ...current, ...partial };
  cachedSettings = next;
  await chrome.storage.local.set({ riftSettings: next });
  syncDownloadUiShelf(next.interceptDownloads);
  return next;
}

if (chrome.storage && chrome.storage.onChanged) {
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area === "local" && changes.riftSettings) {
      cachedSettings = { ...DEFAULT_SETTINGS, ...(changes.riftSettings.newValue || {}) };
      syncDownloadUiShelf(cachedSettings.interceptDownloads);
    }
  });
}

// Eagerly warm settings cache on service worker boot so chrome.downloads.onCreated pauses in <1ms
getSettings().catch(() => { });

function getHostname(url) {
  try { return new URL(url).hostname.replace(/^www\./i, "").toLowerCase(); }
  catch { return ""; }
}

function cleanTitle(rawTitle) {
  if (!rawTitle) return "";
  let t = rawTitle
    .replace(/^\(\d+\)\s*/, "")
    .replace(/\s*[-|•]\s*(YouTube|YouTube Music|Vimeo|Twitch|Dailymotion|TikTok|Instagram|X|Reddit|Facebook|Rumble|Bilibili|SoundCloud)\s*$/i, "")
    .replace(/[<>:"/\\|?*\x00-\x1F]/g, "_")
    .trim()
    .slice(0, 140);

  if (!t || /^(YouTube|Vimeo|Twitch|TikTok|Instagram|Facebook|Home)$/i.test(t)) {
    return "";
  }
  return t;
}

function buildSuggestedFileName(title, format) {
  const ext = (format || "mp4").toLowerCase().replace(/[^a-z0-9]/g, "") || "mp4";
  const base = cleanTitle(title);
  if (!base) return "";
  if (base.toLowerCase().endsWith("." + ext)) return base;
  return `${base}.${ext}`;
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

const DEFAULT_THEME = {
  mode: "Dark",
  effect: "Solid",
  backgroundStyle: "Single",
  windowBg: "#0D1119",
  windowBgEnd: "#1E1B4B",
  gradientDirection: "Diagonal",
  titleBarBg: "#090D14",
  surfaceBg: "#121826",
  border: "#1E293B",
  rowBorder: "#151C2A",
  buttonBg: "#1A2232",
  buttonHover: "#232E42",
  accent: "#0284C7",
  accentHover: "#0369A1",
  accentSoft: "#1B3252",
  accentText: "#38BDF8",
  accentFg: "#FFFFFF",
  textPrimary: "#F1F5F9",
  textSecondary: "#CBD5E1",
  textMuted: "#94A3B8"
};

async function getStoredTheme() {
  const stored = await chrome.storage.local.get("riftTheme");
  return { ...DEFAULT_THEME, ...(stored.riftTheme || {}) };
}

async function applyHostCaptureConfig(res) {
  if (!res || !res.ok) return;
  const hasExts = Array.isArray(res.interceptExtensions);
  const hasMinSize = typeof res.minSizeBytes === "number" && Number.isFinite(res.minSizeBytes) && res.minSizeBytes >= 0;
  const hasExcluded = Array.isArray(res.excludedSites);
  if (!hasExts && !hasMinSize && !hasExcluded) return;

  const current = await getSettings();
  const patch = {};
  let changed = false;

  if (hasExts) {
    const normalized = res.interceptExtensions
      .map(x => String(x || "").trim().replace(/^[*\.]+/, "").toLowerCase())
      .filter(x => /^[a-z0-9]{1,12}$/.test(x));
    if (JSON.stringify(current.interceptExtensions || []) !== JSON.stringify(normalized)) {
      patch.interceptExtensions = normalized;
      changed = true;
    }
  }

  if (hasMinSize) {
    const nextMin = Math.round(res.minSizeBytes);
    if ((current.minSizeBytes || 0) !== nextMin) {
      patch.minSizeBytes = nextMin;
      changed = true;
    }
  }

  if (hasExcluded) {
    const normalizedHosts = res.excludedSites
      .map(x => String(x || "").trim().replace(/^www\./i, "").toLowerCase())
      .filter(x => x.length > 0 && x.length <= 253);
    if (JSON.stringify(current.syncedExcludedHosts || []) !== JSON.stringify(normalizedHosts)) {
      patch.syncedExcludedHosts = normalizedHosts;
      changed = true;
    }
  }

  if (changed) {
    const updated = await saveSettings(patch);
    try {
      const tabs = await chrome.tabs.query({});
      for (const t of tabs) {
        if (t.id) chrome.tabs.sendMessage(t.id, { type: "RIFT_SETTINGS_CHANGED", settings: updated }).catch(() => { });
      }
    } catch { }
  }
}

async function applyAndBroadcastTheme(theme) {
  if (!theme || !theme.windowBg) return;
  const merged = { ...DEFAULT_THEME, ...theme };
  const prev = await getStoredTheme();
  if (JSON.stringify(prev) === JSON.stringify(merged)) return;

  await chrome.storage.local.set({ riftTheme: merged });
  try {
    const tabs = await chrome.tabs.query({});
    for (const t of tabs) {
      if (t.id) chrome.tabs.sendMessage(t.id, { type: "RIFT_THEME_CHANGED", theme: merged }).catch(() => { });
    }
  } catch { }
}

let _selfUninstallCheckInFlight = false;
let _lastHostPresenceCheckMs = 0;
let _autoReloadScheduled = false;

function isHostNotFoundError(errMsg) {
  return /native messaging host not found/i.test(String(errMsg || ""));
}

function getExtensionVersion() {
  try {
    return (chrome.runtime.getManifest && chrome.runtime.getManifest().version) || "0.0.0";
  } catch {
    return "0.0.0";
  }
}

function compareVersions(a, b) {
  const parse = (v) => String(v || "")
    .trim()
    .replace(/^v/i, "")
    .split(/[-+]/)[0]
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

async function checkExtensionAutoUpdate(hostVersion, delayMs = 600) {
  const hostVer = String(hostVersion || "").trim().replace(/^v/i, "");
  if (!hostVer) return { mismatch: false, reloading: false };

  const extVer = getExtensionVersion();
  if (compareVersions(hostVer, extVer) <= 0) {
    // Extension is up to date — clear any prior reload guard or mismatch banner
    try {
      await chrome.storage.local.remove(["riftLastAutoReloadVersion", "riftVersionMismatch"]);
    } catch { }
    return { mismatch: false, reloading: false };
  }

  try {
    const stored = await chrome.storage.local.get("riftLastAutoReloadVersion");
    if (stored.riftLastAutoReloadVersion === hostVer) {
      // Already attempted one auto-reload for this host version, yet manifest on disk is still older
      // (e.g. unpacked extension was loaded from a copied/portable folder). Never loop — show popup notice.
      await chrome.storage.local.set({
        riftVersionMismatch: { hostVersion: hostVer, extVersion: extVer }
      });
      return { mismatch: true, reloading: false };
    }

    if (_autoReloadScheduled) {
      return { mismatch: true, reloading: true };
    }

    _autoReloadScheduled = true;
    await chrome.storage.local.set({ riftLastAutoReloadVersion: hostVer });
    await chrome.storage.local.remove("riftVersionMismatch").catch(() => { });

    setTimeout(() => {
      try {
        chrome.runtime.reload();
      } catch {
        _autoReloadScheduled = false;
      }
    }, Math.max(150, delayMs));

    return { mismatch: true, reloading: true };
  } catch {
    _autoReloadScheduled = false;
    return { mismatch: true, reloading: false };
  }
}

let _warmPort = null;
let _warmPortIdleTimer = null;
const _warmPortQueue = [];
let _warmPortInFlight = null;

function disposeWarmPort(errorMessage) {
  if (_warmPortIdleTimer) {
    clearTimeout(_warmPortIdleTimer);
    _warmPortIdleTimer = null;
  }
  const p = _warmPort;
  _warmPort = null;
  if (p) {
    try { p.disconnect(); } catch { }
  }
  const err = errorMessage || "Native host disconnected.";
  if (_warmPortInFlight) {
    const cur = _warmPortInFlight;
    _warmPortInFlight = null;
    cur.resolve({ ok: false, error: err });
  }
  while (_warmPortQueue.length > 0) {
    const next = _warmPortQueue.shift();
    next.resolve({ ok: false, error: err });
  }
}

function resetWarmPortIdleTimer() {
  if (_warmPortIdleTimer) clearTimeout(_warmPortIdleTimer);
  _warmPortIdleTimer = setTimeout(() => {
    if (!_warmPortInFlight && _warmPortQueue.length === 0) {
      disposeWarmPort("Idle timeout");
    }
  }, 45000);
}

function flushWarmPortQueue() {
  if (_warmPortInFlight || _warmPortQueue.length === 0) return;
  if (!_warmPort) {
    try {
      _warmPort = chrome.runtime.connectNative(HOST_NAME);
      _warmPort.onMessage.addListener((response) => {
        const cur = _warmPortInFlight;
        _warmPortInFlight = null;
        resetWarmPortIdleTimer();
        if (cur) cur.resolve(response || { ok: false, error: "Empty response from RiftDM." });
        flushWarmPortQueue();
      });
      _warmPort.onDisconnect.addListener(() => {
        const errMsg = chrome.runtime.lastError?.message || "Native host disconnected.";
        disposeWarmPort(errMsg);
      });
    } catch (err) {
      disposeWarmPort(String(err));
      return;
    }
  }

  const item = _warmPortQueue.shift();
  _warmPortInFlight = item;
  resetWarmPortIdleTimer();
  try {
    _warmPort.postMessage(item.payload);
  } catch (err) {
    disposeWarmPort(String(err));
  }
}

function sendNativeOneShot(payload) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(HOST_NAME, payload, (response) => {
        if (chrome.runtime.lastError) {
          resolve({ ok: false, error: chrome.runtime.lastError.message });
        } else {
          resolve(response || { ok: false, error: "Empty response from RiftDM." });
        }
      });
    } catch (err) {
      resolve({ ok: false, error: String(err) });
    }
  });
}

function sendNativeRaw(payload) {
  // Long-running yt-dlp video probes stay one-shot so they never block instant download handoffs on the warm port
  if (payload && payload.action === "probe_video") {
    return sendNativeOneShot(payload);
  }
  return new Promise((resolve) => {
    _warmPortQueue.push({ payload, resolve });
    flushWarmPortQueue();
  });
}

async function verifyHostUninstalledAndRemoveSelf() {
  if (_selfUninstallCheckInFlight) return;
  _selfUninstallCheckInFlight = true;
  try {
    const stored = await chrome.storage.local.get("riftHasConnectedOnce");
    if (stored.riftHasConnectedOnce !== true) return;

    // Wait 2 seconds and confirm once more so an in-place upgrade never triggers self-removal
    await new Promise(r => setTimeout(r, 2000));
    const recheck = await sendNativeRaw({ action: "ping" });
    if (!recheck.ok && isHostNotFoundError(recheck.error)) {
      try {
        if (chrome.management && typeof chrome.management.uninstallSelf === "function") {
          chrome.management.uninstallSelf({ showConfirmDialog: false });
        }
      } catch { }
    }
  } catch { }
  finally {
    _selfUninstallCheckInFlight = false;
  }
}

async function checkHostPresenceThrottled(force = false) {
  const now = Date.now();
  if (!force && (now - _lastHostPresenceCheckMs) < 30000) return;
  _lastHostPresenceCheckMs = now;

  try {
    const stored = await chrome.storage.local.get("riftHasConnectedOnce");
    if (stored.riftHasConnectedOnce !== true) return;

    const res = await sendNativeRaw({ action: "ping" });
    if (res && res.ok) {
      if (res.syncTheme === false) {
        applyAndBroadcastTheme(DEFAULT_THEME);
      } else if (res.theme) {
        applyAndBroadcastTheme(res.theme);
      }
      applyHostCaptureConfig(res).catch(() => { });
      if (res.version) {
        checkExtensionAutoUpdate(res.version, 250);
      }
    } else if (!res.ok && isHostNotFoundError(res.error)) {
      verifyHostUninstalledAndRemoveSelf();
    }
  } catch { }
}

function sendNative(payload) {
  return new Promise((resolve) => {
    sendNativeRaw(payload).then((res) => {
      if (res && res.ok) {
        chrome.storage.local.set({ riftHasConnectedOnce: true }).catch(() => { });
        if (res.syncTheme === false) {
          applyAndBroadcastTheme(DEFAULT_THEME);
        } else if (res.theme) {
          applyAndBroadcastTheme(res.theme);
        }
        applyHostCaptureConfig(res).catch(() => { });
      } else if (res && isHostNotFoundError(res.error)) {
        verifyHostUninstalledAndRemoveSelf();
      }
      resolve(res);

      // Run version check AFTER resolving so in-flight download handoffs finish chrome.downloads.cancel/erase
      // before an unpacked extension reloads from disk.
      if (res && res.ok && res.version) {
        const reloadDelay = payload && payload.action === "add" ? 800 : 350;
        checkExtensionAutoUpdate(res.version, reloadDelay);
      }
    });
  });
}

async function syncThemeFromHost() {
  const res = await sendNative({ action: "get_theme" });
  if (res && res.ok) {
    if (res.syncTheme === false) {
      await applyAndBroadcastTheme(DEFAULT_THEME);
      return { ...DEFAULT_THEME };
    }
    if (res.theme) {
      await applyAndBroadcastTheme(res.theme);
      return { ...DEFAULT_THEME, ...res.theme };
    }
  }
  return await getStoredTheme();
}

async function handoffToRiftDM(options) {
  // Security: Strictly send cookies scoped to the actual download URL only.
  // Never fall back to the referring page's cookies, which would leak session credentials
  // to third-party download hosts. chrome.cookies.getAll({ url }) already applies RFC 6265
  // domain/subdomain matching for legitimate same-site links.
  const cookieStr = options.cookie || await getCookiesHeader(options.url);

  const payload = {
    action: "add",
    url: options.url,
    pageUrl: options.pageUrl || options.referer || "",
    referer: options.referer || options.pageUrl || "",
    cookie: cookieStr,
    userAgent: navigator.userAgent,
    fileName: options.fileName || "",
    quality: options.quality || "",
    sizeBytes: options.sizeBytes > 0 ? Math.round(options.sizeBytes) : 0,
    useYtDlp: typeof options.useYtDlp === "boolean" ? options.useYtDlp : undefined,
    autoStart: Boolean(options.autoStart),
    handoffId: options.handoffId || undefined
  };

  return await sendNative(payload);
}

function waitForSafeHandoffAndFinalize(downloadId, handoffId, autoStart) {
  const maxWaitMs = autoStart ? 25000 : 600000;
  const pollIntervalMs = 250;

  return new Promise((resolve) => {
    let settled = false;
    let pollTimer = null;
    let timeoutTimer = null;
    let port = null;

    const cleanup = () => {
      if (pollTimer) { clearTimeout(pollTimer); pollTimer = null; }
      if (timeoutTimer) { clearTimeout(timeoutTimer); timeoutTimer = null; }
      if (port) {
        const p = port;
        port = null;
        try { p.disconnect(); } catch { }
      }
    };

    const finalizeCancel = async () => {
      if (settled) return;
      settled = true;
      cleanup();
      try {
        await chrome.downloads.cancel(downloadId);
        await chrome.downloads.erase({ id: downloadId });
      } catch { }
      resolve();
    };

    const finalizeResume = async () => {
      if (settled) return;
      settled = true;
      cleanup();
      try { await chrome.downloads.resume(downloadId); } catch { }
      resolve();
    };

    // Keep a single persistent native messaging port open while waiting so Chrome never spawns
    // a new RiftDM.exe process every second (and keeps the MV3 service worker cleanly alive).
    try {
      port = chrome.runtime.connectNative(HOST_NAME);
    } catch {
      finalizeResume();
      return;
    }

    const scheduleNextPoll = () => {
      if (settled || !port) return;
      pollTimer = setTimeout(() => {
        if (settled || !port) return;
        try {
          port.postMessage({ action: "handoff_status", handoffId });
        } catch {
          finalizeResume();
        }
      }, pollIntervalMs);
    };

    port.onMessage.addListener((statusRes) => {
      if (settled) return;
      if (!statusRes || !statusRes.ok) {
        finalizeResume();
        return;
      }

      const st = String(statusRes.handoffStatus || "").toLowerCase();
      // Both confirmed (RiftDM took over) and cancelled (user explicitly dismissed/cancelled CaptureWindow)
      // should cancel & erase the browser copy so cancelled downloads never restart behind the user's back.
      if (st === "confirmed" || st === "cancelled") {
        finalizeCancel();
        return;
      }
      // Genuine technical handoff failure — resume the original browser download so it is never lost.
      if (st === "failed" || st === "unknown") {
        finalizeResume();
        return;
      }

      scheduleNextPoll();
    });

    port.onDisconnect.addListener(() => {
      void chrome.runtime.lastError;
      if (!settled) {
        finalizeResume();
      }
    });

    timeoutTimer = setTimeout(() => {
      // On AutoStart (no dialog open), resume browser copy if validation stalled.
      // When CaptureWindow was left open past 10 min, cancel the orphaned paused browser item cleanly.
      if (autoStart) finalizeResume();
      else finalizeCancel();
    }, maxWaitMs);

    scheduleNextPoll();
  });
}

// ==============================================================================
// 1. CONTEXT MENUS
// ==============================================================================
function setupContextMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "riftdm-download-link",
      title: "Download with RiftDM",
      contexts: ["link", "video", "audio", "image"]
    });
    chrome.contextMenus.create({
      id: "riftdm-download-page-video",
      title: "Download page video with RiftDM",
      contexts: ["page"]
    });
    chrome.contextMenus.create({
      id: "riftdm-download-all-links",
      title: "Download all links with RiftDM",
      contexts: ["page", "selection"]
    });
  });
}

chrome.runtime.onInstalled.addListener(() => {
  setupContextMenus();
  getSettings().then(s => syncDownloadUiShelf(s.interceptDownloads)).catch(() => { });
  sendNative({ action: "ping" });
});
chrome.runtime.onStartup.addListener(() => {
  setupContextMenus();
  checkHostPresenceThrottled(true);
});
chrome.tabs.onActivated.addListener(() => {
  checkHostPresenceThrottled(false);
});
let _lastWindowFocusSyncMs = 0;
if (chrome.windows && chrome.windows.onFocusChanged) {
  chrome.windows.onFocusChanged.addListener((windowId) => {
    if (windowId === chrome.windows.WINDOW_ID_NONE) return;
    const now = Date.now();
    if ((now - _lastWindowFocusSyncMs) < 3000) return;
    _lastWindowFocusSyncMs = now;
    checkHostPresenceThrottled(true);
  });
}

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === "riftdm-download-link") {
    const targetUrl = info.linkUrl || info.srcUrl;
    if (!targetUrl || !/^https?:\/\//i.test(targetUrl)) return;
    await handoffToRiftDM({
      url: targetUrl,
      pageUrl: info.pageUrl || tab?.url || "",
      referer: info.pageUrl || tab?.url || ""
    });
  } else if (info.menuItemId === "riftdm-download-page-video" && tab?.url) {
    const fname = buildSuggestedFileName(tab.title || "", "mp4");
    await handoffToRiftDM({
      url: tab.url,
      pageUrl: tab.url,
      referer: tab.url,
      fileName: fname,
      useYtDlp: true,
      quality: "best"
    });
  } else if (info.menuItemId === "riftdm-download-all-links" && tab?.id != null) {
    try {
      const resp = await chrome.tabs.sendMessage(tab.id, { type: "RIFT_COLLECT_LINKS" });
      const urls = Array.isArray(resp?.urls) ? resp.urls : [];
      if (urls.length === 0) return;
      await sendNative({
        action: "batch_add",
        urls: urls.slice(0, 1000),
        pageUrl: info.pageUrl || tab.url || "",
        referer: info.pageUrl || tab.url || "",
        userAgent: navigator.userAgent
      });
    } catch { }
  }
});

// ==============================================================================
// 2. AUTOMATIC BROWSER DOWNLOAD INTERCEPTION
// ==============================================================================
chrome.downloads.onCreated.addListener(async (downloadItem) => {
  pruneTransientMaps();
  const url = downloadItem.finalUrl || downloadItem.url || "";
  if (!/^https?:\/\//i.test(url)) return;

  const refHost = getHostname(downloadItem.referrer || "");
  if (bypassOnceUrls.has(url) || bypassOnceUrls.has(downloadItem.url || "")) {
    bypassOnceUrls.delete(url);
    bypassOnceUrls.delete(downloadItem.url || "");
    recordSkip(downloadItem.tabId, url, "Alt-click bypass — left to browser");
    return;
  }
  if (refHost && bypassRefHostUntil.has(refHost)) {
    bypassRefHostUntil.delete(refHost);
    recordSkip(downloadItem.tabId, url, "Alt-click bypass — left to browser");
    return;
  }

  // Skip form-POST / non-GET downloads so exports never break on GET re-request
  const nonGet = recentNonGetUrls.get(url) || recentNonGetUrls.get(downloadItem.url || "");
  if (nonGet) {
    recentNonGetUrls.delete(url);
    recentNonGetUrls.delete(downloadItem.url || "");
    recordSkip(downloadItem.tabId, url, `Form ${nonGet.method} download — left to browser`);
    return;
  }

  // Fast synchronous check using cachedSettings so we pause on the very first microtask
  const settings = cachedSettings || await getSettings();
  if (!settings.interceptDownloads) {
    recordSkip(downloadItem.tabId, url, "Download capture is paused");
    return;
  }

  const host = getHostname(url);
  if (isHostExcluded(host, settings) || (refHost && isHostExcluded(refHost, settings))) {
    recordSkip(downloadItem.tabId, url, `Excluded site (${host || refHost})`);
    return;
  }

  if (settings.minSizeBytes > 0 && downloadItem.fileSize > 0 && downloadItem.fileSize < settings.minSizeBytes) {
    recordSkip(downloadItem.tabId, url, `Below minimum size (${formatSize(downloadItem.fileSize)} < ${formatSize(settings.minSizeBytes)})`);
    return;
  }

  const DYNAMIC_SCRIPT_EXTS = new Set(["php", "asp", "aspx", "jsp", "cgi", "do", "cfm", "pl", "action"]);
  const EXPLICIT_MIME_EXT = {
    "application/pdf": "pdf",
    "application/zip": "zip",
    "application/x-zip-compressed": "zip",
    "application/x-rar-compressed": "rar",
    "application/vnd.rar": "rar",
    "application/x-7z-compressed": "7z",
    "application/x-bittorrent": "torrent",
    "application/epub+zip": "epub"
  };

  const fname = (downloadItem.filename || "").split(/[\\/]/).pop() || "";
  const urlPath = (() => { try { return new URL(url).pathname; } catch { return ""; } })();
  const fnameMatch = fname.match(/\.([a-z0-9]{1,12})$/i);
  const pathMatch = !fnameMatch ? urlPath.match(/\.([a-z0-9]{1,12})$/i) : null;
  let ext = fnameMatch
    ? fnameMatch[1].toLowerCase()
    : (pathMatch ? pathMatch[1].toLowerCase() : "");
  if (!fnameMatch && ext && DYNAMIC_SCRIPT_EXTS.has(ext)) {
    ext = "";
  }

  const mime = (downloadItem.mime || "").split(";")[0].trim().toLowerCase();
  if (mime.startsWith("text/html") || mime.startsWith("application/xhtml")) return;

  if (!ext && EXPLICIT_MIME_EXT[mime]) {
    ext = EXPLICIT_MIME_EXT[mime];
  }

  const allowedList = Array.isArray(settings.interceptExtensions)
    ? settings.interceptExtensions
    : DEFAULT_SETTINGS.interceptExtensions;

  // Strictly obey the user's File Types list whenever an extension is known (or explicitly mapped from MIME).
  // Only fall back to generic binary/media MIME matching when no file extension is present yet.
  const extAllowed = ext
    ? allowedList.includes(ext)
    : (allowedList.length > 0 && (
        mime.startsWith("application/octet-stream") ||
        mime.startsWith("video/") ||
        mime.startsWith("audio/") ||
        !mime
      ));

  if (!extAllowed) {
    recordSkip(downloadItem.tabId, url, ext ? `File type .${ext} not in capture list` : "MIME type not in capture list");
    return;
  }

  // Pause first so browser holds original auth/cookies/filename until RiftDM confirms or times out.
  // Single-owner guarantee: never start a desktop handoff unless Chrome accepted the pause.
  let pausedOk = false;
  try {
    await chrome.downloads.pause(downloadItem.id);
    pausedOk = true;
  } catch { }

  if (!pausedOk) {
    recordSkip(downloadItem.tabId, url, "Browser could not pause download — kept in browser");
    return;
  }

  let pageUrl = downloadItem.referrer || "";
  if (!pageUrl) {
    try {
      const [activeTab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
      if (activeTab?.url && /^https?:\/\//i.test(activeTab.url)) pageUrl = activeTab.url;
    } catch { }
  }

  const handoffId = generateHandoffId();
  const res = await handoffToRiftDM({
    url,
    pageUrl,
    referer: downloadItem.referrer || pageUrl,
    fileName: fname,
    autoStart: settings.autoStartDownloads,
    handoffId
  });

  if (res.ok && res.handoffStatus === "pending") {
    // Keep browser download paused until user confirms or valid initial HTTP response arrives
    waitForSafeHandoffAndFinalize(downloadItem.id, handoffId, settings.autoStartDownloads);
  } else if (res.ok && res.handoffStatus !== "pending") {
    try {
      await chrome.downloads.cancel(downloadItem.id);
      await chrome.downloads.erase({ id: downloadItem.id });
    } catch { }
  } else {
    // Handoff failed — resume the original browser download intact with all auth context preserved
    recordSkip(downloadItem.tabId, url, "Could not reach RiftDM — resumed in browser");
    try { await chrome.downloads.resume(downloadItem.id); } catch { }
  }
});

// ==============================================================================
// 3. REAL PER-SITE / PER-VIDEO QUALITY & SIZE DETECTION (NO FAKE DEFAULTS)
// ==============================================================================
function ensureTabBucket(tabId) {
  if (!tabMediaMap.has(tabId)) {
    tabMediaMap.set(tabId, {
      pageUrl: "",
      pageTitle: "",
      siteName: "",
      iframeStreamUrl: "",
      isStreamingSite: false,
      probing: false,
      probeFailed: false,
      siteFormats: [],
      streams: new Map(),
      subtitles: new Map()
    });
  }
  return tabMediaMap.get(tabId);
}

function getSerializedMediaForTab(tabId) {
  const bucket = tabMediaMap.get(tabId);
  if (!bucket) {
    return { siteName: "", pageTitle: "", pageUrl: "", iframeStreamUrl: "", isStreamingSite: false, probing: false, probeFailed: false, items: [] };
  }

  const items = [];
  const detected = Array.from(bucket.streams.values()).filter(s => s && !s.pendingParse);
  detected.sort((a, b) => (b.sortWeight || 0) - (a.sortWeight || 0));
  for (const s of detected) items.push(s);
  for (const f of bucket.siteFormats) items.push(f);

  const subs = Array.from(bucket.subtitles.values());
  subs.sort((a, b) => (b.sortWeight || 0) - (a.sortWeight || 0));
  for (const sub of subs) items.push(sub);

  return {
    siteName: bucket.siteName,
    pageTitle: bucket.pageTitle,
    pageUrl: bucket.pageUrl,
    iframeStreamUrl: bucket.iframeStreamUrl || "",
    isStreamingSite: bucket.isStreamingSite,
    probing: bucket.probing,
    probeFailed: bucket.probeFailed,
    items
  };
}

function updateBadgeAndNotifyTab(tabId) {
  const data = getSerializedMediaForTab(tabId);
  const count = data.items.length;

  try {
    let badgeText = "";
    if (count > 0) badgeText = String(Math.min(count, 99));
    else if (data.probing) badgeText = "...";
    chrome.action.setBadgeText({ tabId, text: badgeText });
    chrome.action.setBadgeBackgroundColor({ tabId, color: "#0284C7" });
  } catch { }

  chrome.tabs.sendMessage(tabId, { type: "RIFT_MEDIA_UPDATE", data }).catch(() => { });
}

function buildSiteItemsFromFormats(url, title, formats) {
  const displayTitle = cleanTitle(title) || "Video";
  return formats.map(f => {
    const fmt = (f.format || "mp4").toLowerCase();
    const fname = buildSuggestedFileName(displayTitle, fmt);
    return {
      id: `site:${f.quality}:${fmt}`,
      url,
      pageUrl: url,
      referer: url,
      title: displayTitle,
      fileName: fname,
      label: f.label || f.quality,
      badge: f.badge || f.quality,
      format: fmt,
      sizeBytes: f.sizeBytes || 0,
      sizeText: f.sizeText || "",
      quality: f.quality,
      useYtDlp: true,
      kind: "site-format"
    };
  });
}


function normalizeSubtitleExt(rawFmt, url, contentType) {
  const ct = (contentType || "").toLowerCase();
  let fmt = (rawFmt || "").toLowerCase().replace(/^\./, "");
  if (!fmt) {
    const clean = (url || "").split("?")[0];
    const m = clean.match(/\.(vtt|srt|ass|ssa|ttml|dfxp|sbv)$/i);
    if (m) fmt = m[1].toLowerCase();
  }
  if (!fmt) {
    if (ct.includes("vtt")) fmt = "vtt";
    else if (ct.includes("subrip") || ct.includes("srt")) fmt = "srt";
    else if (ct.includes("ttml")) fmt = "ttml";
    else fmt = "vtt";
  }
  return fmt;
}

function buildSubtitleFileName(title, lang, ext) {
  const cleanBase = sanitizeFileName(cleanTitle(title) || "Subtitles");
  const cleanLang = (lang || "").toLowerCase().replace(/[^a-z0-9_-]/g, "").slice(0, 12);
  const safeExt = (ext || "vtt").replace(/[^a-z0-9]/gi, "").toLowerCase() || "vtt";
  const base = cleanBase.replace(/\.[a-z0-9]{2,5}$/i, "");
  return cleanLang ? `${base}.${cleanLang}.${safeExt}` : `${base}.${safeExt}`;
}

function addSubtitleToTab(tabId, subInfo) {
  if (!subInfo || !subInfo.url || !/^https?:\/\//i.test(subInfo.url)) return false;
  const bucket = ensureTabBucket(tabId);
  const displayTitle = cleanTitle(subInfo.title || bucket.pageTitle) || "Video";
  const ext = normalizeSubtitleExt(subInfo.format, subInfo.url, subInfo.contentType);
  const lang = (subInfo.lang || "").trim().toLowerCase();
  const label = (subInfo.label || (lang ? lang.toUpperCase() : "Subtitle")).trim();
  const isAuto = Boolean(subInfo.isAuto) || /\(auto\)/i.test(label);

  const urlKey = subInfo.url.split("?")[0];
  const dedupKey = lang
    ? `sub:${lang}:${isAuto ? "auto" : "manual"}:${ext}`
    : `sub-url:${urlKey}`;

  if (bucket.subtitles.has(dedupKey)) {
    const cur = bucket.subtitles.get(dedupKey);
    if (subInfo.sizeBytes && subInfo.sizeBytes > (cur.sizeBytes || 0)) {
      cur.sizeBytes = subInfo.sizeBytes;
      cur.sizeText = formatSize(subInfo.sizeBytes);
      return true;
    }
    return false;
  }

  const isEn = lang === "en" || lang.startsWith("en-") || /^english/i.test(label);
  const weight = (isAuto ? 1000 : 3000) + (isEn ? 500 : 0);

  bucket.subtitles.set(dedupKey, {
    id: dedupKey,
    url: subInfo.url,
    pageUrl: subInfo.pageUrl || bucket.pageUrl || subInfo.url,
    referer: subInfo.referer || subInfo.pageUrl || bucket.pageUrl || subInfo.url,
    title: displayTitle,
    fileName: buildSubtitleFileName(displayTitle, lang, ext),
    label,
    badge: ext.toUpperCase(),
    format: ext,
    lang,
    sizeBytes: subInfo.sizeBytes || 0,
    sizeText: subInfo.sizeBytes ? formatSize(subInfo.sizeBytes) : "",
    quality: "subtitle",
    useYtDlp: false,
    sortWeight: weight,
    kind: "subtitle"
  });
  return true;
}

function doesProbeUrlMatchBucket(bucket, url) {
  if (!bucket || !url) return false;
  if (bucket.pageUrl === url || bucket.iframeStreamUrl === url) return true;
  const targetKey = getCanonicalCacheKey(url);
  if (!targetKey) return false;
  return (bucket.pageUrl && getCanonicalCacheKey(bucket.pageUrl) === targetKey) ||
         (bucket.iframeStreamUrl && getCanonicalCacheKey(bucket.iframeStreamUrl) === targetKey);
}

async function probeSiteFormatsInBackground(tabId, url, forceRefresh = false) {
  if (!url) return;
  const probeUrl = normalizeStreamingUrl(url);
  const cacheKey = getCanonicalCacheKey(probeUrl);

  if (!forceRefresh) {
    const cached = probeCache.get(cacheKey);
    if (cached && (Date.now() - cached.ts) < 10 * 60 * 1000) {
      applyProbeToTab(tabId, cached.url || probeUrl, cached.title, cached.formats);
      return;
    }
  } else {
    probeCache.delete(cacheKey);
  }

  if (probeInFlight.has(cacheKey)) return;
  probeInFlight.add(cacheKey);

  const bucket = ensureTabBucket(tabId);
  bucket.probing = true;
  bucket.probeFailed = false;
  updateBadgeAndNotifyTab(tabId);

  try {
    const cookie = await getCookiesHeader(url);
    const res = await sendNative({
      action: "probe_video",
      url: probeUrl,
      referer: url,
      cookie,
      userAgent: navigator.userAgent
    });

    if (res && res.ok && res.formats && res.formats.length > 0) {
      probeCache.set(cacheKey, { url: probeUrl, title: res.videoTitle || "", formats: res.formats, ts: Date.now() });
      pruneTransientMaps();
      applyProbeToTab(tabId, probeUrl, res.videoTitle || "", res.formats);
    } else {
      const b = tabMediaMap.get(tabId);
      if (b && doesProbeUrlMatchBucket(b, url)) {
        b.probing = false;
        b.probeFailed = true;
        updateBadgeAndNotifyTab(tabId);
      }
    }
  } catch {
    const b = tabMediaMap.get(tabId);
    if (b && doesProbeUrlMatchBucket(b, url)) {
      b.probing = false;
      b.probeFailed = true;
      updateBadgeAndNotifyTab(tabId);
    }
  } finally {
    probeInFlight.delete(cacheKey);
  }
}

function applyProbeToTab(tabId, url, probedTitle, formats) {
  const bucket = tabMediaMap.get(tabId);
  if (!bucket) return;
  if (!doesProbeUrlMatchBucket(bucket, url)) return;

  const bestTitle = cleanTitle(probedTitle) || bucket.pageTitle || "Video";
  bucket.pageTitle = bestTitle;
  bucket.probing = false;
  bucket.probeFailed = false;
  bucket.siteFormats = buildSiteItemsFromFormats(url, bestTitle, formats);
  updateBadgeAndNotifyTab(tabId);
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
    bucket.subtitles.clear();
    bucket.siteFormats = [];
    bucket.iframeStreamUrl = "";
    bucket.probing = false;
    bucket.probeFailed = false;
  }
  bucket.pageUrl = url;

  const cleaned = cleanTitle(title);
  if (cleaned) bucket.pageTitle = cleaned;

  if (matched) {
    bucket.isStreamingSite = true;
    bucket.siteName = matched.name;

    const cached = probeCache.get(getCanonicalCacheKey(url));
    if (cached && (Date.now() - cached.ts) < 10 * 60 * 1000) {
      applyProbeToTab(tabId, cached.url || url, cached.title, cached.formats);
    } else if (cleaned && bucket.siteFormats.length > 0) {
      for (const item of bucket.siteFormats) {
        item.title = cleaned;
        item.fileName = buildSuggestedFileName(cleaned, item.format);
      }
    }
    // Floating panel stays hidden until verified metadata (quality, format & size) is ready.
  } else {
    bucket.isStreamingSite = false;
    bucket.siteName = "";
    bucket.siteFormats = [];
    bucket.probing = false;
    bucket.probeFailed = false;
  }

  updateBadgeAndNotifyTab(tabId);
}

chrome.tabs.onUpdated.addListener(async (tabId, changeInfo, tab) => {
  if (changeInfo.url || changeInfo.title || changeInfo.status === "complete") {
    const settings = await getSettings();
    const host = tab.url ? getHostname(tab.url) : "";
    if (host && isHostExcluded(host, settings)) {
      const bucket = ensureTabBucket(tabId);
      bucket.pageUrl = tab.url || "";
      bucket.streams.clear();
      bucket.subtitles.clear();
      bucket.siteFormats = [];
      bucket.isStreamingSite = false;
      bucket.probing = false;
      bucket.probeFailed = false;
      updateBadgeAndNotifyTab(tabId);
      return;
    }
    checkStreamingSite(tabId, tab.url, tab.title);
  }
});

chrome.tabs.onRemoved.addListener((tabId) => {
  tabMediaMap.delete(tabId);
  lastSkipByTab.delete(tabId);
});

async function parseDashManifest(tabId, mpdUrl, dashKey, pageUrl, pageTitle) {
  try {
    const resp = await fetch(mpdUrl, { credentials: "include" });
    if (!resp.ok) return;
    const text = await resp.text();
    if (!text || !text.includes("<MPD")) return;

    const bucket = ensureTabBucket(tabId);
    const displayTitle = cleanTitle(pageTitle) || bucket.pageTitle || "Video";

    const repRegex = /<Representation\b([^>]*)>/gi;
    const seenHeights = new Map();
    let m;
    while ((m = repRegex.exec(text)) !== null) {
      const attrs = m[1] || "";
      const hM = attrs.match(/\bheight\s*=\s*"(\d+)"/i);
      const wM = attrs.match(/\bwidth\s*=\s*"(\d+)"/i);
      const bwM = attrs.match(/\bbandwidth\s*=\s*"(\d+)"/i);
      const h = hM ? parseInt(hM[1], 10) : 0;
      const w = wM ? parseInt(wM[1], 10) : 0;
      const bw = bwM ? parseInt(bwM[1], 10) : 0;
      const dim = Math.min(w || h, h || w);
      if (dim < 120) continue;

      const prev = seenHeights.get(dim);
      if (!prev || bw > prev.bw) {
        seenHeights.set(dim, { dim, bw });
      }
    }

    let foundVariants = 0;
    for (const { dim, bw } of seenHeights.values()) {
      const kbps = bw > 0 ? Math.round(bw / 1000) : 0;
      const label = `${dim}p`;
      const key = `dash-var:${mpdUrl}:${dim}`;
      bucket.streams.set(key, {
        id: key,
        url: mpdUrl,
        pageUrl,
        referer: pageUrl,
        title: displayTitle,
        fileName: buildSuggestedFileName(displayTitle, "mp4"),
        label,
        badge: label,
        format: "mp4",
        kbps,
        sizeText: kbps > 0 ? `${kbps} kbps` : "DASH",
        quality: `${dim}p`,
        useYtDlp: true,
        sortWeight: 95000 + (dim * 100) + kbps,
        kind: "hls-variant"
      });
      foundVariants++;
    }

    if (foundVariants > 0) {
      bucket.streams.delete(dashKey);
      updateBadgeAndNotifyTab(tabId);
    } else {
      const entry = bucket.streams.get(dashKey);
      if (entry && entry.pendingParse) {
        entry.pendingParse = false;
        updateBadgeAndNotifyTab(tabId);
      }
    }
  } catch {
    const bucket = tabMediaMap.get(tabId);
    const entry = bucket?.streams.get(dashKey);
    if (entry && entry.pendingParse) {
      entry.pendingParse = false;
      updateBadgeAndNotifyTab(tabId);
    }
  }
}

async function parseHlsMasterPlaylist(tabId, masterUrl, masterKey, pageUrl, pageTitle) {
  try {
    const resp = await fetch(masterUrl, { credentials: "include" });
    if (!resp.ok) return;
    const text = await resp.text();
    if (!text.includes("#EXT-X-STREAM-INF")) return;

    const bucket = ensureTabBucket(tabId);
    const displayTitle = cleanTitle(pageTitle) || bucket.pageTitle || "Video";
    const lines = text.split(/\r?\n/);
    let foundVariants = 0;

    let foundSubtitles = false;
    for (let i = 0; i < lines.length; i++) {
      const line = lines[i].trim();

      if (line.startsWith("#EXT-X-MEDIA:") && /TYPE=SUBTITLES/i.test(line)) {
        const uriM = line.match(/URI="([^"]+)"/i);
        if (uriM && uriM[1]) {
          let subUrl;
          try { subUrl = new URL(uriM[1], masterUrl).href; } catch { subUrl = ""; }
          if (subUrl) {
            const nameM = line.match(/NAME="([^"]+)"/i);
            const langM = line.match(/LANGUAGE="([^"]+)"/i);
            const subLabel = nameM ? nameM[1] : (langM ? langM[1].toUpperCase() : "Subtitle");
            const subLang = langM ? langM[1] : "";

            if (/\.(vtt|srt|ass|ssa|ttml)(\?|$)/i.test(subUrl)) {
              if (addSubtitleToTab(tabId, { url: subUrl, pageUrl, referer: pageUrl, title: displayTitle, label: subLabel, lang: subLang })) {
                foundSubtitles = true;
              }
            } else if (/\.m3u8(\?|$)/i.test(subUrl)) {
              try {
                const subResp = await fetch(subUrl, { credentials: "include" });
                if (subResp.ok) {
                  const subText = await subResp.text();
                  const segs = subText.split(/\r?\n/).map(x => x.trim()).filter(x => x && !x.startsWith("#"));
                  if (segs.length === 1 && /\.(vtt|srt)(\?|$)/i.test(segs[0])) {
                    const directVtt = new URL(segs[0], subUrl).href;
                    if (addSubtitleToTab(tabId, { url: directVtt, pageUrl, referer: pageUrl, title: displayTitle, label: subLabel, lang: subLang })) {
                      foundSubtitles = true;
                    }
                  }
                }
              } catch { }
            }
          }
        }
        continue;
      }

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
      const w = resMatch ? parseInt(resMatch[1], 10) : 0;
      const h = resMatch ? parseInt(resMatch[2], 10) : 0;
      const dim = (w > 0 && h > 0) ? Math.min(w, h) : Math.max(w, h);
      const kbps = bwMatch ? Math.round(parseInt(bwMatch[1], 10) / 1000) : 0;

      const label = dim > 0 ? `${dim}p` : (kbps > 0 ? `${kbps} kbps` : "HLS");
      const key = `hls:${dim > 0 ? dim + "p" : resolvedUrl}`;
      const existing = bucket.streams.get(key);
      if (existing && (existing.kbps || 0) >= kbps) continue;

      bucket.streams.set(key, {
        id: key,
        url: resolvedUrl,
        pageUrl,
        referer: pageUrl,
        title: displayTitle,
        fileName: buildSuggestedFileName(displayTitle, "mp4"),
        label,
        badge: label,
        format: "mp4",
        kbps,
        sizeText: kbps > 0 ? `${kbps} kbps` : "",
        quality: dim > 0 ? `${dim}p` : "best",
        useYtDlp: true,
        sortWeight: 100000 + (dim * 100) + kbps,
        kind: "hls-variant"
      });
      foundVariants++;
    }

    if (foundVariants > 0) {
      // Remove the generic master playlist entry once exact per-site variants are parsed
      bucket.streams.delete(masterKey);
      updateBadgeAndNotifyTab(tabId);
    } else {
      const masterEntry = bucket.streams.get(masterKey);
      if (masterEntry && masterEntry.pendingParse) {
        masterEntry.pendingParse = false;
        updateBadgeAndNotifyTab(tabId);
      } else if (foundSubtitles) {
        updateBadgeAndNotifyTab(tabId);
      }
    }
  } catch {
    const bucket = tabMediaMap.get(tabId);
    const masterEntry = bucket?.streams.get(masterKey);
    if (masterEntry && masterEntry.pendingParse) {
      masterEntry.pendingParse = false;
      updateBadgeAndNotifyTab(tabId);
    }
  }
}

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0) return;
    if (details.statusCode !== 200 && details.statusCode !== 206) return;

    const url = details.url || "";
    if (!/^https?:\/\//i.test(url)) return;

    if (/\/videoplayback(\?|$)/i.test(url) || /googlevideo\.com/i.test(url)) return;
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
    const isSubtitle =
      contentType.includes("text/vtt") ||
      contentType.includes("application/x-subrip") ||
      contentType.includes("text/srt") ||
      contentType.includes("application/ttml+xml") ||
      /\.(vtt|srt|ass|ssa|ttml|dfxp|sbv)(\?|$)/i.test(url);

    if (!isHls && !isDash && !isDirectVideo && !isDirectAudio && !isSubtitle) return;
    if ((isDirectVideo || isDirectAudio) && !isSubtitle && contentLength > 0 && contentLength < 200 * 1024) return;

    chrome.tabs.get(details.tabId, (tab) => {
      if (chrome.runtime.lastError || !tab) return;
      const pageUrl = tab.url || details.initiator || "";
      const pageTitle = cleanTitle(tab.title) || "Video";
      const bucket = ensureTabBucket(details.tabId);
      bucket.pageUrl = pageUrl;
      if (!bucket.pageTitle || bucket.pageTitle === "Video") bucket.pageTitle = pageTitle;

      if (isSubtitle) {
        if (/(?:seg|chunk|part)[_-]?\d+\.vtt(\?|$)/i.test(url)) return;
        const langMatch = url.match(/(?:[._/-]|lang=)([a-z]{2}(?:-[a-z]{2})?)(?:\.(?:vtt|srt|ass|ssa|ttml)|[&_/-]|$)/i);
        const lang = langMatch ? langMatch[1].toLowerCase() : "";
        const label = lang ? lang.toUpperCase() : "Subtitle";
        if (addSubtitleToTab(details.tabId, {
          url,
          pageUrl,
          referer: pageUrl,
          title: bucket.pageTitle,
          label,
          lang,
          contentType,
          sizeBytes: contentLength
        })) {
          updateBadgeAndNotifyTab(details.tabId);
        }
        return;
      }

      // On known streaming sites (YouTube, Vimeo, etc.), let real probed formats handle the list cleanly
      if (bucket.isStreamingSite) return;

      if (isHls) {
        const key = `hls-master:${url}`;
        if (!bucket.streams.has(key)) {
          bucket.streams.set(key, {
            id: key,
            url,
            pageUrl,
            referer: pageUrl,
            title: bucket.pageTitle,
            fileName: buildSuggestedFileName(bucket.pageTitle, "mp4"),
            label: "HLS",
            badge: "HLS",
            format: "mp4",
            sizeText: "",
            quality: "best",
            useYtDlp: true,
            sortWeight: 90000,
            kind: "hls",
            pendingParse: true
          });
          parseHlsMasterPlaylist(details.tabId, url, key, pageUrl, bucket.pageTitle);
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
            title: bucket.pageTitle,
            fileName: buildSuggestedFileName(bucket.pageTitle, "mp4"),
            label: "DASH",
            badge: "DASH",
            format: "mp4",
            sizeText: "",
            quality: "best",
            useYtDlp: true,
            sortWeight: 85000,
            kind: "dash",
            pendingParse: true
          });
          parseDashManifest(details.tabId, url, key, pageUrl, bucket.pageTitle);
        }
        return;
      }

      const cleanUrlKey = url.split("?")[0];
      const extMatch = cleanUrlKey.match(/\.([a-z0-9]{2,5})$/i);
      let fmt = extMatch ? extMatch[1].toLowerCase() : (isDirectAudio ? "m4a" : "mp4");
      if (contentType.includes("webm")) fmt = "webm";
      else if (contentType.includes("mp4")) fmt = "mp4";
      else if (contentType.includes("mpeg")) fmt = "mp3";

      const resInUrl = url.match(/(?:^|[^0-9])(2160|1440|1080|720|540|480|360|240|144)p(?:[^a-z0-9]|$)/i);
      const label = resInUrl ? `${resInUrl[1]}p` : (isDirectAudio ? "Audio" : "Video");

      const key = `direct:${cleanUrlKey}`;
      const existing = bucket.streams.get(key);
      if (!existing || contentLength > (existing.sizeBytes || 0)) {
        bucket.streams.set(key, {
          id: key,
          url,
          pageUrl,
          referer: pageUrl,
          title: bucket.pageTitle,
          fileName: buildSuggestedFileName(bucket.pageTitle, fmt),
          label,
          badge: label,
          format: fmt,
          sizeBytes: contentLength,
          sizeText: formatSize(contentLength),
          quality: resInUrl ? `${resInUrl[1]}p` : "best",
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

// ==============================================================================
// 4. MESSAGE BUS
// ==============================================================================
chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  (async () => {
    if (!msg || !msg.type) {
      sendResponse({ ok: false });
      return;
    }

    if (msg.type === "RIFT_PING") {
      sendResponse(await sendNative({ action: "ping" }));
      return;
    }

    if (msg.type === "RIFT_GET_THEME") {
      const theme = msg.refresh ? await syncThemeFromHost() : await getStoredTheme();
      sendResponse({ ok: true, theme });
      return;
    }

    if (msg.type === "RIFT_FOCUS_APP") {
      sendResponse(await sendNative({ action: "focus" }));
      return;
    }

    if (msg.type === "RIFT_GET_SETTINGS") {
      sendResponse({ ok: true, settings: await getSettings() });
      return;
    }

    if (msg.type === "RIFT_UPDATE_SETTINGS") {
      const settings = await saveSettings(msg.settings || {});
      try {
        const tabs = await chrome.tabs.query({});
        for (const t of tabs) {
          if (t.id) chrome.tabs.sendMessage(t.id, { type: "RIFT_SETTINGS_CHANGED", settings }).catch(() => { });
        }
      } catch { }
      sendResponse({ ok: true, settings });
      return;
    }

    if (msg.type === "RIFT_PAGE_TITLE" && sender.tab?.id != null) {
      const t = cleanTitle(msg.title);
      if (t) {
        const bucket = ensureTabBucket(sender.tab.id);
        if (bucket.pageUrl === msg.url || !bucket.pageUrl) {
          bucket.pageTitle = t;
          for (const item of bucket.siteFormats) {
            item.title = t;
            item.fileName = buildSuggestedFileName(t, item.format);
          }
          for (const item of bucket.streams.values()) {
            item.title = t;
            item.fileName = buildSuggestedFileName(t, item.format);
          }
          for (const sub of bucket.subtitles.values()) {
            sub.title = t;
            sub.fileName = buildSubtitleFileName(t, sub.lang, sub.format);
          }
          updateBadgeAndNotifyTab(sender.tab.id);
        }
      }
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_IFRAME_MEDIA" && sender.tab?.id != null && msg.mediaUrl) {
      const tabId = sender.tab.id;
      const mediaUrl = String(msg.mediaUrl).trim();
      if (/\/videoplayback(\?|$)/i.test(mediaUrl) || /googlevideo\.com/i.test(mediaUrl)) { sendResponse({ ok: true }); return; }
      if (/^https?:\/\//i.test(mediaUrl)) {
        const bucket = ensureTabBucket(tabId);
        const tabTitle = cleanTitle(msg.title || sender.tab.title || "") || bucket.pageTitle || "Video";
        if (!bucket.pageTitle) bucket.pageTitle = tabTitle;

        if (msg.isStreaming && !/\.(m3u8|mpd)(\?|$)/i.test(mediaUrl)) {
          // Embedded YouTube / Vimeo / Dailymotion player inside an iframe on a webpage.
          // Store metadata lazily and only launch yt-dlp when the user opens the dropdown on demand.
          if (!bucket.isStreamingSite || !bucket.iframeStreamUrl) {
            bucket.isStreamingSite = true;
            bucket.siteName = msg.siteName || "Embedded Video";
            bucket.iframeStreamUrl = mediaUrl;
            updateBadgeAndNotifyTab(tabId);
          }
        } else {
          const isHls = /\.m3u8(\?|$)/i.test(mediaUrl);
          const cleanKey = (isHls ? "hls-iframe:" : "direct-iframe:") + mediaUrl.split("?")[0];
          if (!bucket.streams.has(cleanKey)) {
            const fmt = isHls ? "mp4" : ((mediaUrl.split("?")[0].match(/\.([a-z0-9]{2,5})$/i)?.[1] || "mp4").toLowerCase());
            bucket.streams.set(cleanKey, {
              id: cleanKey,
              url: mediaUrl,
              pageUrl: sender.tab.url || mediaUrl,
              referer: sender.tab.url || mediaUrl,
              title: tabTitle,
              fileName: buildSuggestedFileName(tabTitle, fmt),
              label: isHls ? "HLS" : "Embedded Video",
              badge: isHls ? "HLS" : fmt.toUpperCase(),
              format: fmt,
              sizeText: "",
              quality: "best",
              useYtDlp: isHls,
              sortWeight: isHls ? 88000 : 48000,
              kind: isHls ? "hls" : "direct",
              pendingParse: isHls
            });
            if (isHls) {
              parseHlsMasterPlaylist(tabId, mediaUrl, cleanKey, sender.tab.url || mediaUrl, tabTitle);
            } else {
              updateBadgeAndNotifyTab(tabId);
            }
          }
        }
      }
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_PREHIJACK_CLICK" && msg.url) {
      const targetUrl = String(msg.url).trim();
      const pageUrl = String(msg.pageUrl || sender.tab?.url || "");
      const suggestedName = String(msg.fileName || "").trim();
      const settings = cachedSettings || await getSettings();

      const triggerBrowserFallback = async () => {
        bypassOnceUrls.set(targetUrl, Date.now() + 15000);
        try {
          await chrome.downloads.download({
            url: targetUrl,
            filename: suggestedName && !/[\\/:*?"<>|]/.test(suggestedName) ? suggestedName : undefined
          });
        } catch { }
      };

      if (!settings.interceptDownloads || !/^https?:\/\//i.test(targetUrl)) {
        await triggerBrowserFallback();
        sendResponse({ ok: false, fallback: true });
        return;
      }

      const res = await handoffToRiftDM({
        url: targetUrl,
        pageUrl,
        referer: pageUrl,
        fileName: suggestedName,
        autoStart: settings.autoStartDownloads
      });

      if (!res || !res.ok) {
        recordSkip(sender.tab?.id, targetUrl, "Could not reach RiftDM — downloaded in browser");
        await triggerBrowserFallback();
        sendResponse({ ok: false, fallback: true, error: res?.error });
        return;
      }

      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_BYPASS_ONCE") {
      pruneTransientMaps();
      const exp = Date.now() + 4000;
      if (msg.url) bypassOnceUrls.set(String(msg.url), exp);
      const refHost = getHostname(msg.pageUrl || sender.tab?.url || "");
      if (refHost) bypassRefHostUntil.set(refHost, exp);
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_GET_CAPTURE_HINT") {
      const tabId = msg.tabId ?? sender.tab?.id;
      const settings = await getSettings();
      const url = msg.url || "";
      const host = getHostname(url);
      let hint = "";
      if (!settings.interceptDownloads) {
        hint = "Auto-capture is paused.";
      } else if (host && isHostExcluded(host, settings)) {
        hint = `Excluded site (${host}).`;
      } else {
        const entry = (typeof tabId === "number" && lastSkipByTab.get(tabId)) || globalLastSkip;
        if (entry && (Date.now() - entry.ts) < 5 * 60 * 1000 && entry.reason) {
          hint = `Last skipped: ${entry.reason}`;
        }
      }
      sendResponse({ ok: true, hint });
      return;
    }

    if (msg.type === "RIFT_VIDEO_PLAYING" && sender.tab?.id != null) {
      const tabId = sender.tab.id;
      const tabUrl = sender.tab.url || "";
      if (!/^https?:\/\//i.test(tabUrl)) {
        sendResponse({ ok: false });
        return;
      }
      if (msg.url && getCanonicalCacheKey(tabUrl) !== getCanonicalCacheKey(msg.url)) {
        sendResponse({ ok: false });
        return;
      }
      const settings = await getSettings();
      const host = getHostname(tabUrl);
      if (host && isHostExcluded(host, settings)) {
        sendResponse({ ok: true });
        return;
      }
      const bucket = ensureTabBucket(tabId);
      if (!bucket.pageUrl) bucket.pageUrl = tabUrl;
      const cleaned = cleanTitle(msg.title || sender.tab.title || "");
      if (cleaned && (!bucket.pageTitle || bucket.pageTitle === "Video")) {
        bucket.pageTitle = cleaned;
      }
      const hasReadyStreams = Array.from(bucket.streams.values()).some(s => s && !s.pendingParse);
      const targetUrl = bucket.iframeStreamUrl || tabUrl;
      if (!hasReadyStreams && bucket.siteFormats.length === 0 && !bucket.probing && !bucket.probeFailed) {
        if (bucket.isStreamingSite || Boolean(bucket.iframeStreamUrl) || Boolean(msg.isBlob) || Boolean(msg.isAudio) || Boolean(msg.hasActiveMedia)) {
          probeSiteFormatsInBackground(tabId, targetUrl, false);
        }
      }
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_FETCH_FORMATS_ON_DEMAND") {
      const tabId = msg.tabId ?? sender.tab?.id;
      if (typeof tabId === "number") {
        try {
          const tab = await chrome.tabs.get(tabId);
          const bucket = ensureTabBucket(tabId);
          const targetUrl = bucket.iframeStreamUrl || tab?.url || "";
          if (targetUrl && bucket.siteFormats.length === 0 && !bucket.probing) {
            probeSiteFormatsInBackground(tabId, targetUrl, false);
          }
        } catch { }
      }
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_RETRY_PROBE") {
      const tabId = msg.tabId ?? sender.tab?.id;
      if (typeof tabId === "number") {
        try {
          const tab = await chrome.tabs.get(tabId);
          const bucket = ensureTabBucket(tabId);
          const targetUrl = bucket.iframeStreamUrl || tab?.url || "";
          if (targetUrl) {
            probeSiteFormatsInBackground(tabId, targetUrl, true);
          }
        } catch { }
      }
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_SUBTITLE_TRACKS" && sender.tab?.id != null && Array.isArray(msg.tracks)) {
      const settings = await getSettings();
      const pageUrl = sender.tab.url || msg.pageUrl || "";
      const host = getHostname(pageUrl);
      if (host && isHostExcluded(host, settings)) {
        sendResponse({ ok: true });
        return;
      }
      const tabId = sender.tab.id;
      let changed = false;
      for (const tr of msg.tracks) {
        if (!tr || !tr.url) continue;
        if (addSubtitleToTab(tabId, {
          url: tr.url,
          pageUrl,
          referer: pageUrl,
          title: msg.title || sender.tab.title || "",
          label: tr.label || "",
          lang: tr.lang || "",
          format: tr.format || ""
        })) {
          changed = true;
        }
      }
      if (changed) updateBadgeAndNotifyTab(tabId);
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_FAST_PAGE_FORMATS" && sender.tab?.id != null && msg.url && Array.isArray(msg.formats)) {
      const tabUrl = sender.tab.url || "";
      if (!/^https?:\/\//i.test(tabUrl) || getCanonicalCacheKey(tabUrl) !== getCanonicalCacheKey(msg.url)) {
        sendResponse({ ok: false });
        return;
      }
      const settings = await getSettings();
      const host = getHostname(tabUrl);
      if (host && isHostExcluded(host, settings)) {
        sendResponse({ ok: true });
        return;
      }
      const tabId = sender.tab.id;
      const bucket = ensureTabBucket(tabId);
      if (bucket.pageUrl === tabUrl || !bucket.pageUrl) {
        bucket.pageUrl = tabUrl;
        bucket.isStreamingSite = true;
        if (Array.isArray(msg.subtitles)) {
          for (const sub of msg.subtitles.slice(0, 64)) {
            if (!sub || typeof sub.url !== "string" || !/^https?:\/\//i.test(sub.url)) continue;
            addSubtitleToTab(tabId, {
              url: sub.url,
              pageUrl: tabUrl,
              referer: tabUrl,
              title: msg.title || bucket.pageTitle,
              label: sub.label,
              lang: sub.lang,
              format: sub.format || "vtt",
              isAuto: sub.isAuto
            });
          }
        }
        const cleanedFastTitle = cleanTitle(msg.title);
        if (cleanedFastTitle) bucket.pageTitle = cleanedFastTitle;
        // Wait for RiftDM's verified probe_video (populates exact sizes + warms disk cache so clicking Download starts immediately)
        if (bucket.siteFormats.length === 0 && !bucket.probing && !bucket.probeFailed) {
          probeSiteFormatsInBackground(tabId, tabUrl, false);
        } else {
          updateBadgeAndNotifyTab(tabId);
        }
      }
      sendResponse({ ok: true });
      return;
    }

    if (msg.type === "RIFT_GET_TAB_MEDIA") {
      const tabId = msg.tabId ?? sender.tab?.id;
      if (typeof tabId === "number") {
        try {
          const settings = await getSettings();
          const tab = await chrome.tabs.get(tabId);
          const host = tab?.url ? getHostname(tab.url) : "";
          if (host && isHostExcluded(host, settings)) {
            const bucket = ensureTabBucket(tabId);
            bucket.streams.clear();
            bucket.subtitles.clear();
            bucket.siteFormats = [];
            bucket.isStreamingSite = false;
            bucket.probing = false;
            bucket.probeFailed = false;
            sendResponse({ ok: true, data: getSerializedMediaForTab(tabId) });
            return;
          }
          if (tab?.url) checkStreamingSite(tabId, tab.url, tab.title);
          if (msg.visible === true) {
            const bucket = tabMediaMap.get(tabId);
            const targetUrl = bucket?.iframeStreamUrl || tab?.url || "";
            const hasReadyStreams = bucket ? Array.from(bucket.streams.values()).some(s => s && !s.pendingParse) : false;
            if (bucket && bucket.isStreamingSite && targetUrl && !hasReadyStreams &&
                bucket.siteFormats.length === 0 && !bucket.probing && !bucket.probeFailed) {
              probeSiteFormatsInBackground(tabId, targetUrl, false);
            }
          }
        } catch { }
        sendResponse({ ok: true, data: getSerializedMediaForTab(tabId) });
      } else {
        sendResponse({ ok: true, data: { siteName: "", pageTitle: "", pageUrl: "", isStreamingSite: false, probing: false, probeFailed: false, items: [] } });
      }
      return;
    }

    if (msg.type === "RIFT_DOWNLOAD_ITEM") {
      if (sender.id && sender.id !== chrome.runtime.id) {
        sendResponse({ ok: false, error: "Unauthorized sender." });
        return;
      }
      const item = msg.item;
      if (!item || typeof item.url !== "string" || !/^https?:\/\//i.test(item.url.trim())) {
        sendResponse({ ok: false, error: "Only valid http:// or https:// URLs are supported." });
        return;
      }

      const settings = await getSettings();
      const senderTabUrl = (sender.tab?.url && /^https?:\/\//i.test(sender.tab.url)) ? sender.tab.url : "";
      const safePageUrl = senderTabUrl || (typeof item.pageUrl === "string" && /^https?:\/\//i.test(item.pageUrl) ? item.pageUrl : "");
      const safeReferer = senderTabUrl || (typeof item.referer === "string" && /^https?:\/\//i.test(item.referer) ? item.referer : safePageUrl);
      const resolvedFileName = item.fileName || buildSuggestedFileName(item.title || sender.tab?.title || "", item.format || "mp4");

      const res = await handoffToRiftDM({
        url: item.url.trim(),
        pageUrl: safePageUrl,
        referer: safeReferer,
        fileName: resolvedFileName,
        quality: item.quality || "best",
        sizeBytes: item.sizeBytes || 0,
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
