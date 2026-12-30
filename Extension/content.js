// RiftDM Compact Floating Video Download Panel (Shadow DOM isolated)
(() => {
  if (window.__riftDmInjected) return;
  window.__riftDmInjected = true;

  // Subframe mode: detect embedded players (YouTube/Vimeo/Dailymotion/Twitch) and direct <video> elements
  // and report them to the top tab's single floating panel (never spawn duplicate pills inside iframes).
  if (window !== window.top) {
    const reported = new Set();

    function normalizeEmbedUrl(rawUrl) {
      try {
        const u = new URL(rawUrl);
        const h = u.hostname.replace(/^www\./i, "").toLowerCase();
        if (h === "youtube.com" || h === "youtube-nocookie.com") {
          const m = u.pathname.match(/^\/embed\/([A-Za-z0-9_-]{6,})/);
          if (m) return { url: `https://www.youtube.com/watch?v=${m[1]}`, isStreaming: true, site: "YouTube" };
        }
        if (h === "player.vimeo.com") {
          const m = u.pathname.match(/^\/video\/(\d+)/);
          if (m) return { url: `https://vimeo.com/${m[1]}`, isStreaming: true, site: "Vimeo" };
        }
        if (h === "dailymotion.com" || h === "geo.dailymotion.com") {
          const m = u.pathname.match(/\/video\/([A-Za-z0-9]+)/);
          if (m) return { url: `https://www.dailymotion.com/video/${m[1]}`, isStreaming: true, site: "Dailymotion" };
        }
      } catch { }
      return null;
    }

    function scanIframe() {
      const embed = normalizeEmbedUrl(location.href);
      if (embed && !reported.has(embed.url)) {
        reported.add(embed.url);
        chrome.runtime.sendMessage({
          type: "RIFT_IFRAME_MEDIA",
          mediaUrl: embed.url,
          isStreaming: true,
          siteName: embed.site,
          title: document.title || ""
        }, () => { void chrome.runtime.lastError; });
      }

      const videos = document.querySelectorAll("video");
      for (const v of videos) {
        const srcs = [];
        if (v.currentSrc && /^https?:\/\//i.test(v.currentSrc)) srcs.push(v.currentSrc);
        if (v.src && /^https?:\/\//i.test(v.src)) srcs.push(v.src);
        for (const s of v.querySelectorAll("source")) {
          if (s.src && /^https?:\/\//i.test(s.src)) srcs.push(s.src);
        }
        for (const srcUrl of srcs) {
          if (reported.has(srcUrl)) continue;
          reported.add(srcUrl);
          chrome.runtime.sendMessage({
            type: "RIFT_IFRAME_MEDIA",
            mediaUrl: srcUrl,
            isStreaming: /\.(m3u8|mpd)(\?|$)/i.test(srcUrl),
            siteName: "",
            title: document.title || ""
          }, () => { void chrome.runtime.lastError; });
        }
        const tracks = [];
        for (const tr of v.querySelectorAll("track")) {
          const kind = (tr.kind || "subtitles").toLowerCase();
          if (kind !== "subtitles" && kind !== "captions" && kind !== "") continue;
          if (!tr.src || !/^https?:\/\//i.test(tr.src) || reported.has("sub:" + tr.src)) continue;
          reported.add("sub:" + tr.src);
          tracks.push({ url: tr.src, label: tr.label || "", lang: tr.srclang || "" });
        }
        if (tracks.length > 0) {
          chrome.runtime.sendMessage({
            type: "RIFT_SUBTITLE_TRACKS",
            tracks,
            title: document.title || ""
          }, () => { void chrome.runtime.lastError; });
        }
      }
    }

    scanIframe();
    setTimeout(scanIframe, 1500);
    setTimeout(scanIframe, 4000);
    return;
  }

  let enabled = true;
  let siteDisabled = false;
  let dismissedForUrl = "";
  let currentSettings = null;

  // Unambiguous binary/archive/installer extensions that browsers never render inline as web pages.
  // Pre-hijacking clicks on these skips Chrome's download manager and download animation completely.
  const SAFE_PREHIJACK_EXTS = new Set([
    "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "iso", "img",
    "exe", "msi", "msix", "apk", "dmg", "deb", "rpm", "bin", "pkg",
    "torrent", "cab", "appimage", "vhdx", "wim",
    "doc", "docx", "xls", "xlsx", "ppt", "pptx", "epub"
  ]);

  function isHostExcludedBySettings(hostname, settings) {
    if (!hostname || !settings) return false;
    const h = String(hostname).replace(/^www\./i, "").toLowerCase();
    const list = [
      ...(Array.isArray(settings.bypassHosts) ? settings.bypassHosts : []),
      ...(Array.isArray(settings.syncedExcludedHosts) ? settings.syncedExcludedHosts : [])
    ];
    for (const raw of list) {
      const p = String(raw || "").replace(/^www\./i, "").toLowerCase();
      if (p && (h === p || h.endsWith("." + p))) return true;
    }
    return false;
  }

  function isCurrentSiteBypassed(settings) {
    return isHostExcludedBySettings(location.hostname, settings);
  }

  // Reliable Alt-click bypass: let the browser handle a single click without interception
  function notifyAltClickBypass(ev) {
    if (!ev || !ev.altKey) return;
    const target = ev.target && typeof ev.target.closest === "function" ? ev.target.closest("a[href]") : null;
    if (!target || !target.href || !/^https?:\/\//i.test(target.href)) return;
    chrome.runtime.sendMessage({
      type: "RIFT_BYPASS_ONCE",
      url: target.href,
      pageUrl: location.href
    }, () => { void chrome.runtime.lastError; });
  }
  document.addEventListener("pointerdown", notifyAltClickBypass, true);
  document.addEventListener("click", notifyAltClickBypass, true);
  document.addEventListener("auxclick", notifyAltClickBypass, true);

  // Instant direct-link click pre-hijack: hands off explicit download links directly to RiftDM
  // BEFORE Chrome starts a download or triggers its toolbar download animation.
  function shouldPreHijackAnchor(anchor) {
    if (!currentSettings || currentSettings.interceptDownloads === false || siteDisabled) return false;
    if ((currentSettings.minSizeBytes || 0) > 0) return false; // let onCreated verify exact fileSize
    if (!anchor || !anchor.href || !/^https?:\/\//i.test(anchor.href)) return false;

    const rawHref = (anchor.getAttribute("href") || "").trim();
    if (!rawHref || rawHref.startsWith("#") || /^(javascript|mailto|tel|blob|data):/i.test(rawHref)) return false;

    let parsed;
    try { parsed = new URL(anchor.href, location.href); } catch { return false; }
    if (isHostExcludedBySettings(parsed.hostname, currentSettings)) return false;

    const allowed = Array.isArray(currentSettings.interceptExtensions)
      ? currentSettings.interceptExtensions
      : [];
    if (allowed.length === 0) return false;

    const dlAttr = anchor.getAttribute("download");
    const hasDownloadAttr = anchor.hasAttribute("download");
    const pathLower = (parsed.pathname || "").toLowerCase();

    // Never pre-hijack code-viewer pages on GitHub/GitLab/Bitbucket (e.g. /blob/main/file.zip)
    if (!hasDownloadAttr && /\/(blob|tree|edit|blame|commits|src)\//i.test(pathLower)) {
      return false;
    }

    const dlMatch = dlAttr ? dlAttr.match(/\.([a-z0-9]{1,12})$/i) : null;
    const pathMatch = pathLower.match(/\.([a-z0-9]{1,12})$/i);
    const ext = dlMatch ? dlMatch[1].toLowerCase() : (pathMatch ? pathMatch[1].toLowerCase() : "");

    if (hasDownloadAttr) {
      if (!ext) return true;
      return allowed.includes(ext);
    }

    return Boolean(ext && SAFE_PREHIJACK_EXTS.has(ext) && allowed.includes(ext));
  }

  document.addEventListener("click", (ev) => {
    if (!ev || ev.defaultPrevented || ev.button !== 0) return;
    if (ev.altKey || ev.ctrlKey || ev.metaKey || ev.shiftKey) return;
    const target = ev.target && typeof ev.target.closest === "function" ? ev.target.closest("a[href]") : null;
    if (!target || target.isContentEditable) return;
    if (!shouldPreHijackAnchor(target)) return;

    ev.preventDefault();
    ev.stopPropagation();

    const suggestedName = (target.getAttribute("download") || "").trim();
    chrome.runtime.sendMessage({
      type: "RIFT_PREHIJACK_CLICK",
      url: target.href,
      pageUrl: location.href,
      fileName: suggestedName
    }, () => { void chrome.runtime.lastError; });
  }, true);
  let mediaData = { pageTitle: "", isStreamingSite: false, probing: false, probeFailed: false, items: [] };
  let activeTheme = {
    mode: "Dark", windowBg: "#0D1119", titleBarBg: "#090D14", surfaceBg: "#121826",
    border: "#243147", rowBorder: "#141C2B", buttonBg: "#1A2232", buttonHover: "#243046",
    accent: "#0284C7", accentHover: "#0369A1", accentSoft: "#1B3252", accentText: "#38BDF8",
    accentFg: "#FFFFFF", textPrimary: "#F1F5F9", textSecondary: "#CBD5E1", textMuted: "#94A3B8"
  };

  function hexToRgba(hex, alpha) {
    if (!hex || typeof hex !== "string") return `rgba(13, 17, 25, ${alpha})`;
    const h = hex.replace("#", "").trim();
    if (h.length !== 6) return hex;
    const r = parseInt(h.slice(0, 2), 16);
    const g = parseInt(h.slice(2, 4), 16);
    const b = parseInt(h.slice(4, 6), 16);
    return `rgba(${r}, ${g}, ${b}, ${alpha})`;
  }

  function applyThemeVars() {
    if (!hostEl) return;
    const t = activeTheme;
    const eff = (t.effect || "Solid").toLowerCase();
    const isLight = String(t.mode || "").toLowerCase() === "light";

    // Progressive translucency, backdrop blur, saturation & specular 3D depth per RiftDM effect
    const presets = {
      solid:   { alpha: 1.00, hoverAlpha: 1.00, menuAlpha: 1.00, pillOpacity: 1.00, blur: "0px",  sat: "100%", sheenTop: isLight ? 0.55 : 0.08, sheenMid: isLight ? 0.14 : 0.02, rimTop: isLight ? 0.72 : 0.20, rimSide: isLight ? 0.40 : 0.11, rimBot: isLight ? 0.18 : 0.58, insetTop: isLight ? 0.65 : 0.14, insetBot: isLight ? 0.10 : 0.38, glowAlpha: 0.16, hoverGlowAlpha: 0.34, iconBgAlpha: 0.14, iconBorderAlpha: 0.32, shadowAlpha: isLight ? 0.18 : 0.50 },
      mica:    { alpha: isLight ? 0.86 : 0.84, hoverAlpha: isLight ? 0.92 : 0.90, menuAlpha: isLight ? 0.90 : 0.88, pillOpacity: 0.96, blur: "10px", sat: "130%", sheenTop: isLight ? 0.62 : 0.11, sheenMid: isLight ? 0.18 : 0.03, rimTop: isLight ? 0.82 : 0.28, rimSide: isLight ? 0.48 : 0.15, rimBot: isLight ? 0.18 : 0.50, insetTop: isLight ? 0.75 : 0.20, insetBot: isLight ? 0.10 : 0.32, glowAlpha: 0.22, hoverGlowAlpha: 0.40, iconBgAlpha: 0.18, iconBorderAlpha: 0.42, shadowAlpha: isLight ? 0.20 : 0.54 },
      acrylic: { alpha: isLight ? 0.76 : 0.72, hoverAlpha: isLight ? 0.84 : 0.80, menuAlpha: isLight ? 0.84 : 0.80, pillOpacity: 0.95, blur: "16px", sat: "160%", sheenTop: isLight ? 0.72 : 0.16, sheenMid: isLight ? 0.22 : 0.04, rimTop: isLight ? 0.90 : 0.38, rimSide: isLight ? 0.56 : 0.22, rimBot: isLight ? 0.20 : 0.45, insetTop: isLight ? 0.85 : 0.28, insetBot: isLight ? 0.12 : 0.28, glowAlpha: 0.28, hoverGlowAlpha: 0.48, iconBgAlpha: 0.22, iconBorderAlpha: 0.52, shadowAlpha: isLight ? 0.22 : 0.58 },
      frosted: { alpha: isLight ? 0.64 : 0.58, hoverAlpha: isLight ? 0.74 : 0.68, menuAlpha: isLight ? 0.78 : 0.74, pillOpacity: 0.94, blur: "22px", sat: "185%", sheenTop: isLight ? 0.82 : 0.22, sheenMid: isLight ? 0.26 : 0.05, rimTop: isLight ? 0.95 : 0.48, rimSide: isLight ? 0.64 : 0.28, rimBot: isLight ? 0.22 : 0.42, insetTop: isLight ? 0.92 : 0.36, insetBot: isLight ? 0.12 : 0.26, glowAlpha: 0.34, hoverGlowAlpha: 0.56, iconBgAlpha: 0.26, iconBorderAlpha: 0.62, shadowAlpha: isLight ? 0.24 : 0.62 }
    };
    const p = presets[eff] || presets.solid;

    const isGrad = String(t.backgroundStyle || "").toLowerCase() === "gradient" && t.windowBgEnd;
    const gradDir = String(t.gradientDirection || "").toLowerCase();
    const gradAngle = gradDir === "vertical" ? "180deg" : (gradDir === "horizontal" ? "90deg" : "135deg");
    const makeBg = (a) => isGrad
      ? `linear-gradient(${gradAngle}, ${hexToRgba(t.windowBg, a)}, ${hexToRgba(t.windowBgEnd, a)})`
      : hexToRgba(t.windowBg, a);

    const accentGlowSrc = t.accentText || t.accent || "#38BDF8";
    const sheenCss = `linear-gradient(135deg, rgba(255, 255, 255, ${p.sheenTop}) 0%, rgba(255, 255, 255, ${p.sheenMid}) 46%, ${hexToRgba(accentGlowSrc, eff === "solid" ? 0.03 : 0.08)} 100%)`;
    const menuBg = makeBg(p.menuAlpha);

    hostEl.style.setProperty("--rd-pill-opacity", String(p.pillOpacity));
    hostEl.style.setProperty("--rd-bg", makeBg(p.alpha));
    hostEl.style.setProperty("--rd-bg-hover", makeBg(p.hoverAlpha));
    hostEl.style.setProperty("--rd-menu-bg", menuBg);
    hostEl.style.setProperty("--rd-glass-sheen", sheenCss);
    hostEl.style.setProperty("--rd-backdrop", eff === "solid" ? "none" : `blur(${p.blur}) saturate(${p.sat})`);
    hostEl.style.setProperty("--rd-rim-top", `rgba(255, 255, 255, ${p.rimTop})`);
    hostEl.style.setProperty("--rd-rim-side", `rgba(255, 255, 255, ${p.rimSide})`);
    hostEl.style.setProperty("--rd-rim-bot", isLight ? `rgba(15, 23, 42, ${p.rimBot})` : `rgba(0, 0, 0, ${p.rimBot})`);
    hostEl.style.setProperty("--rd-inset-top", `rgba(255, 255, 255, ${p.insetTop})`);
    hostEl.style.setProperty("--rd-inset-bot", isLight ? `rgba(15, 23, 42, ${p.insetBot})` : `rgba(0, 0, 0, ${p.insetBot})`);
    hostEl.style.setProperty("--rd-accent-glow", hexToRgba(accentGlowSrc, p.glowAlpha));
    hostEl.style.setProperty("--rd-accent-glow-hover", hexToRgba(accentGlowSrc, p.hoverGlowAlpha));
    hostEl.style.setProperty("--rd-icon-bg", hexToRgba(t.accent || accentGlowSrc, p.iconBgAlpha));
    hostEl.style.setProperty("--rd-icon-border", hexToRgba(accentGlowSrc, p.iconBorderAlpha));
    hostEl.style.setProperty("--rd-btn-glass", isLight ? "rgba(15, 23, 42, 0.06)" : "rgba(255, 255, 255, 0.07)");
    hostEl.style.setProperty("--rd-btn-glass-hover", hexToRgba(t.accent || accentGlowSrc, isLight ? 0.16 : 0.24));
    hostEl.style.setProperty("--rd-shadow-drop", isLight ? `rgba(15, 23, 42, ${p.shadowAlpha})` : `rgba(0, 0, 0, ${p.shadowAlpha})`);
    hostEl.style.setProperty("--rd-sep-dark", isLight ? "rgba(15, 23, 42, 0.16)" : "rgba(0, 0, 0, 0.45)");
    hostEl.style.setProperty("--rd-sep-light", isLight ? "rgba(255, 255, 255, 0.70)" : "rgba(255, 255, 255, 0.14)");

    hostEl.style.setProperty("--rd-title-bg", hexToRgba(t.titleBarBg, eff === "solid" ? 1.0 : Math.min(0.95, p.menuAlpha + 0.08)));
    hostEl.style.setProperty("--rd-surface", t.surfaceBg);
    hostEl.style.setProperty("--rd-border", t.border);
    hostEl.style.setProperty("--rd-row-border", t.rowBorder);
    hostEl.style.setProperty("--rd-btn-bg", t.buttonBg);
    hostEl.style.setProperty("--rd-btn-hover", t.buttonHover);
    hostEl.style.setProperty("--rd-accent", t.accent);
    hostEl.style.setProperty("--rd-accent-hover", t.accentHover);
    hostEl.style.setProperty("--rd-accent-soft", t.accentSoft);
    hostEl.style.setProperty("--rd-accent-text", t.accentText);
    hostEl.style.setProperty("--rd-accent-fg", t.accentFg);
    hostEl.style.setProperty("--rd-text", t.textPrimary);
    hostEl.style.setProperty("--rd-text-sec", t.textSecondary);
    hostEl.style.setProperty("--rd-text-muted", t.textMuted);
  }
  let hostEl = null;
  let shadow = null;
  let menuOpen = false;
  let currentUrl = location.href;
  let lastReportedTitle = "";
  let userDragged = false;
  let isDragging = false;
  let manualPos = null; // { left, top }
  let suppressNextPillClick = false;
  let activeVideoEl = null;
  let activeVideoHeight = 0;
  let resizeObservedVideo = null;
  let autoProbedUrl = "";
  let autoProbeTimer = null;

  function bucketVideoHeight(w, h) {
    const dim = (w > 0 && h > 0) ? Math.min(w, h) : Math.max(w, h);
    if (dim < 120) return 0;
    if (dim >= 2000) return 2160;
    if (dim >= 1350) return 1440;
    if (dim >= 1000) return 1080;
    if (dim >= 680) return 720;
    if (dim >= 520) return 540;
    if (dim >= 450) return 480;
    if (dim >= 330) return 360;
    if (dim >= 220) return 240;
    return 144;
  }

  function isYouTubeNonWatchPreview(el) {
    const host = (location.hostname || "").toLowerCase();
    if (host !== "youtube.com" && host !== "www.youtube.com" && host !== "m.youtube.com" && host !== "music.youtube.com") {
      return false;
    }
    if (!/\/(watch|shorts\/|live\/)/i.test(location.pathname)) {
      return true;
    }
    return Boolean(el && typeof el.closest === "function" &&
      el.closest("ytd-video-preview, #inline-preview-player, ytd-thumbnail-overlay-inline-playback-renderer, ytm-video-preview"));
  }

  function isReadyDownloadableMedia(item) {
    if (!item || item.kind === "subtitle" || item.pendingParse) return false;
    if (!item.url || !item.format) return false;
    if (item.kind === "site-format") {
      return Boolean(item.quality && (item.sizeBytes > 0 || (item.sizeText && item.sizeText.trim()) || item.label));
    }
    return true;
  }

  function getReadyDownloadableItems() {
    return (mediaData.items || []).filter(isReadyDownloadableMedia);
  }

  function scheduleAutoProbeForMedia(mediaEl) {
    if (!enabled || siteDisabled || document.hidden) return;
    if (!mediaEl || !mediaEl.isConnected) return;
    const isAudio = mediaEl.tagName === "AUDIO";
    if (!isAudio && isYouTubeNonWatchPreview(mediaEl)) return;
    if (getReadyDownloadableItems().length > 0 || mediaData.probing || mediaData.probeFailed) return;
    const pageHref = location.href;
    if (autoProbedUrl === pageHref) return;

    const src = mediaEl.currentSrc || mediaEl.src || "";
    const isBlob = /^blob:/i.test(src);

    if (autoProbeTimer) {
      clearTimeout(autoProbeTimer);
      autoProbeTimer = null;
    }

    autoProbeTimer = setTimeout(() => {
      autoProbeTimer = null;
      if (!enabled || siteDisabled || document.hidden) return;
      if (location.href !== pageHref || autoProbedUrl === pageHref) return;
      if (getReadyDownloadableItems().length > 0 || mediaData.probing || mediaData.probeFailed) return;
      if (!mediaEl.isConnected || mediaEl.ended) return;

      if (isAudio) {
        // Only auto-probe audio elements that are actively playing & longer than a short UI sound effect (>= 8s or streaming)
        if (mediaEl.paused) return;
        const dur = Number(mediaEl.duration);
        if (Number.isFinite(dur) && dur > 0 && dur < 8) return;
      } else {
        if (isYouTubeNonWatchPreview(mediaEl) || !isElementVisiblyRendered(mediaEl)) return;
        const r = mediaEl.getBoundingClientRect();
        const vHeight = Math.max(mediaEl.videoHeight || 0, r.height || 0);
        if (vHeight < 180) return;

        // Skip small muted feed/thumbnail/ad previews on unlisted pages
        if (!mediaData.isStreamingSite && !mediaData.iframeStreamUrl && mediaEl.muted && r.width < 420 && r.height < 360) {
          return;
        }
      }

      autoProbedUrl = pageHref;
      chrome.runtime.sendMessage({
        type: "RIFT_VIDEO_PLAYING",
        url: pageHref,
        isBlob,
        isAudio,
        hasActiveMedia: true,
        title: extractDomVideoTitle()
      }, () => { void chrome.runtime.lastError; });
    }, 450);
  }

  function updateActiveVideoQuality() {
    if (isYouTubeNonWatchPreview(null)) {
      if (resizeObservedVideo) {
        try { resizeObservedVideo.removeEventListener("resize", onActiveVideoResize); } catch { }
        resizeObservedVideo = null;
      }
      activeVideoEl = null;
      if (activeVideoHeight !== 0) {
        activeVideoHeight = 0;
        return true;
      }
      return false;
    }

    let target = activeVideoEl && activeVideoEl.isConnected && !isYouTubeNonWatchPreview(activeVideoEl) ? activeVideoEl : null;
    if (!target || !target.videoHeight) {
      let bestArea = 0;
      const videos = document.querySelectorAll("video");
      for (const v of videos) {
        if (isYouTubeNonWatchPreview(v)) continue;
        if (!v.videoHeight || v.videoHeight < 120) continue;
        const r = v.getBoundingClientRect();
        const area = Math.max(0, r.width) * Math.max(0, r.height);
        const playingBoost = (!v.paused && !v.ended) ? 10_000_000 : 0;
        if (playingBoost + area > bestArea) {
          bestArea = playingBoost + area;
          target = v;
        }
      }
    }

    if (target && target !== resizeObservedVideo) {
      if (resizeObservedVideo) {
        try { resizeObservedVideo.removeEventListener("resize", onActiveVideoResize); } catch { }
      }
      resizeObservedVideo = target;
      try { target.addEventListener("resize", onActiveVideoResize); } catch { }
    }

    const nextH = target ? bucketVideoHeight(target.videoWidth || 0, target.videoHeight || 0) : 0;
    if (nextH !== activeVideoHeight) {
      activeVideoHeight = nextH;
      return true;
    }
    return false;
  }

  function onActiveVideoResize() {
    if (updateActiveVideoQuality()) {
      render();
    }
  }

  function pickPreferredItem(items, targetHeight) {
    if (!Array.isArray(items) || items.length === 0) return null;
    const videoItems = items.filter(it => it && it.kind !== "subtitle" && it.quality !== "audio");
    if (videoItems.length === 0) return items[0];
    if (targetHeight > 0) {
      const exact = videoItems.find(it => String(it.quality || "").toLowerCase() === `${targetHeight}p`);
      if (exact) return exact;
      const withH = videoItems
        .map(it => {
          const m = String(it.quality || "").match(/^(\d+)p$/i);
          return { it, h: m ? parseInt(m[1], 10) : 0 };
        })
        .filter(x => x.h > 0)
        .sort((a, b) => Math.abs(a.h - targetHeight) - Math.abs(b.h - targetHeight));
      if (withH.length > 0) return withH[0].it;
    }
    return videoItems[0];
  }

  function extractDomVideoTitle() {
    const ytH1 = document.querySelector("h1.ytd-watch-metadata yt-formatted-string, ytd-watch-metadata h1, #title h1 yt-formatted-string");
    if (ytH1 && ytH1.textContent && ytH1.textContent.trim()) {
      return ytH1.textContent.trim();
    }
    const ogTitle = document.querySelector('meta[property="og:title"]');
    if (ogTitle && ogTitle.content && ogTitle.content.trim()) {
      return ogTitle.content.trim();
    }
    return document.title || "";
  }

  function reportLiveTitleIfChanged() {
    const t = extractDomVideoTitle();
    if (t && t !== lastReportedTitle) {
      lastReportedTitle = t;
      chrome.runtime.sendMessage({ type: "RIFT_PAGE_TITLE", url: location.href, title: t }, () => {
        void chrome.runtime.lastError;
      });
    }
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

  function getViewportSize() {
    return {
      vw: document.documentElement.clientWidth || window.innerWidth || 1280,
      vh: document.documentElement.clientHeight || window.innerHeight || 720
    };
  }

  function getPillSize() {
    const pillBtn = shadow ? shadow.getElementById("pillBtn") : null;
    const w = (pillBtn && pillBtn.offsetWidth > 40) ? pillBtn.offsetWidth : 138;
    const h = (pillBtn && pillBtn.offsetHeight > 16) ? pillBtn.offsetHeight : 26;
    return { w, h };
  }

  function clampHostPosition(left, top) {
    const { vw, vh } = getViewportSize();
    const { w, h } = getPillSize();
    const pad = 8;
    return {
      left: Math.round(Math.max(pad, Math.min(left, vw - w - pad))),
      top: Math.round(Math.max(pad, Math.min(top, vh - h - pad)))
    };
  }

  function updateMenuAlignment(left, top) {
    if (!shadow) return;
    const wrap = shadow.getElementById("wrapEl");
    if (!wrap) return;
    const { vw, vh } = getViewportSize();
    const { w, h } = getPillSize();

    // Flip dropdown horizontally so 288px menu never clips off the left or right edge
    const spaceLeft = left + w;
    const spaceRight = vw - left;
    const alignLeft = spaceLeft < 300 && spaceRight > spaceLeft;
    wrap.classList.toggle("align-left", alignLeft);

    // Flip dropdown upward when the pill sits near the bottom of the browser viewport
    const openUp = (vh - (top + h)) < 250 && top > 220;
    wrap.classList.toggle("open-up", openUp);
  }

  function applyHostPosition(left, top) {
    if (!hostEl) return;
    const clamped = clampHostPosition(left, top);
    hostEl.style.left = `${clamped.left}px`;
    hostEl.style.top = `${clamped.top}px`;
    hostEl.style.right = "auto";
    hostEl.style.bottom = "auto";
    updateMenuAlignment(clamped.left, clamped.top);
    return clamped;
  }

  function attachDragBehavior(targetEl) {
    if (!targetEl) return;
    let pointerId = null;
    let startX = 0;
    let startY = 0;
    let startLeft = 0;
    let startTop = 0;
    let moved = false;

    const onPointerMove = (ev) => {
      if (pointerId === null || ev.pointerId !== pointerId) return;
      const dx = ev.clientX - startX;
      const dy = ev.clientY - startY;
      if (!moved && Math.hypot(dx, dy) < 4) return;

      if (!moved) {
        moved = true;
        isDragging = true;
        userDragged = true;
        // Capture pointer only after a real drag starts so normal clicks on inner buttons
        // (Download active quality, dropdown caret, dismiss) are never swallowed!
        try { targetEl.setPointerCapture(pointerId); } catch { }
        const pillBtn = shadow ? shadow.getElementById("pillBtn") : null;
        if (pillBtn) pillBtn.classList.add("dragging");
      }

      ev.preventDefault();
      manualPos = applyHostPosition(startLeft + dx, startTop + dy);
    };

    const finishDrag = (ev) => {
      if (pointerId === null || (ev && ev.pointerId !== undefined && ev.pointerId !== pointerId)) return;
      try { targetEl.releasePointerCapture(pointerId); } catch { }
      pointerId = null;
      window.removeEventListener("pointermove", onPointerMove, true);
      window.removeEventListener("pointerup", finishDrag, true);
      window.removeEventListener("pointercancel", finishDrag, true);

      const pillBtn = shadow ? shadow.getElementById("pillBtn") : null;
      if (pillBtn) pillBtn.classList.remove("dragging");

      if (moved) {
        suppressNextPillClick = true;
        setTimeout(() => { suppressNextPillClick = false; }, 120);
      }
      isDragging = false;
      moved = false;
    };

    targetEl.addEventListener("pointerdown", (ev) => {
      if (ev.button !== 0) return;
      const dismissBtn = shadow ? shadow.getElementById("dismissBtn") : null;
      if (dismissBtn && (ev.target === dismissBtn || dismissBtn.contains(ev.target))) return;

      const rect = hostEl.getBoundingClientRect();
      pointerId = ev.pointerId;
      startX = ev.clientX;
      startY = ev.clientY;
      startLeft = rect.left;
      startTop = rect.top;
      moved = false;

      window.addEventListener("pointermove", onPointerMove, true);
      window.addEventListener("pointerup", finishDrag, true);
      window.addEventListener("pointercancel", finishDrag, true);
    });
  }

  function ensureShadowHost() {
    if (hostEl && document.documentElement.contains(hostEl)) return;

    hostEl = document.createElement("div");
    hostEl.id = "riftdm-video-bar-host";
    hostEl.style.cssText = "position:fixed;top:10px;left:12px;z-index:2147483647;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;";
    shadow = hostEl.attachShadow({ mode: "closed" });

    shadow.innerHTML = `
      <style>
        * { box-sizing: border-box; margin: 0; padding: 0; }
        .wrap { position: relative; display: inline-block; }
        .pill {
          display: inline-flex;
          align-items: center;
          gap: 2px;
          height: 30px;
          padding: 0 5px 0 4px;
          background: var(--rd-glass-sheen, linear-gradient(135deg, rgba(255, 255, 255, 0.12) 0%, rgba(255, 255, 255, 0.02) 55%, rgba(56, 189, 248, 0.06) 100%)), var(--rd-bg, rgba(13, 17, 25, 0.85));
          border: 1px solid var(--rd-rim-side, rgba(255, 255, 255, 0.18));
          border-top-color: var(--rd-rim-top, rgba(255, 255, 255, 0.36));
          border-left-color: var(--rd-rim-side, rgba(255, 255, 255, 0.24));
          border-bottom-color: var(--rd-rim-bot, rgba(0, 0, 0, 0.45));
          border-radius: 9px;
          color: var(--rd-text, #F1F5F9);
          font-size: 11px;
          font-weight: 600;
          opacity: var(--rd-pill-opacity, 1);
          box-shadow:
            inset 0 1px 1.5px var(--rd-inset-top, rgba(255, 255, 255, 0.28)),
            inset 0 -1px 1.5px var(--rd-inset-bot, rgba(0, 0, 0, 0.32)),
            0 0 14px var(--rd-accent-glow, rgba(56, 189, 248, 0.22)),
            0 6px 18px var(--rd-shadow-drop, rgba(0, 0, 0, 0.55)),
            0 2px 5px rgba(0, 0, 0, 0.32);
          backdrop-filter: var(--rd-backdrop, blur(14px) saturate(160%));
          -webkit-backdrop-filter: var(--rd-backdrop, blur(14px) saturate(160%));
          user-select: none;
          touch-action: none;
          white-space: nowrap;
          transition: opacity 0.16s ease, background 0.16s ease, border-color 0.16s ease, box-shadow 0.16s ease, transform 0.12s ease;
        }
        .pill:hover, .pill.active, .pill.dragging {
          opacity: 1;
          background: var(--rd-glass-sheen, linear-gradient(135deg, rgba(255, 255, 255, 0.16) 0%, rgba(255, 255, 255, 0.03) 55%, rgba(56, 189, 248, 0.08) 100%)), var(--rd-bg-hover, rgba(18, 24, 38, 0.92));
          border-color: var(--rd-icon-border, rgba(56, 189, 248, 0.5));
          border-top-color: var(--rd-rim-top, rgba(255, 255, 255, 0.48));
          color: var(--rd-text, #F1F5F9);
          box-shadow:
            inset 0 1px 2px var(--rd-inset-top, rgba(255, 255, 255, 0.34)),
            inset 0 -1px 1.5px var(--rd-inset-bot, rgba(0, 0, 0, 0.35)),
            0 0 18px var(--rd-accent-glow-hover, rgba(56, 189, 248, 0.42)),
            0 8px 22px var(--rd-shadow-drop, rgba(0, 0, 0, 0.62));
        }
        .pill.dragging { cursor: grabbing; transform: scale(1.015); }
        .main-btn {
          display: inline-flex;
          align-items: center;
          gap: 5px;
          height: 22px;
          padding: 0 7px 0 5px;
          border: 1px solid transparent;
          background: transparent;
          color: var(--rd-text, #F1F5F9);
          font-size: 11px;
          font-weight: 600;
          cursor: pointer;
          border-radius: 6px;
          transition: background 0.14s ease, border-color 0.14s ease, box-shadow 0.14s ease, transform 0.08s ease;
        }
        .main-btn:hover {
          background: linear-gradient(180deg, rgba(255, 255, 255, 0.14) 0%, rgba(255, 255, 255, 0.02) 100%), var(--rd-btn-glass-hover, rgba(2, 132, 199, 0.22));
          border-color: var(--rd-icon-border, rgba(56, 189, 248, 0.45));
          border-top-color: var(--rd-rim-top, rgba(255, 255, 255, 0.42));
          box-shadow: inset 0 1px 1px var(--rd-inset-top, rgba(255, 255, 255, 0.26)), 0 0 8px var(--rd-accent-glow, rgba(56, 189, 248, 0.25));
        }
        .main-btn:active { transform: translateY(0.5px); }
        .icon-chip {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          width: 15px;
          height: 15px;
          background: transparent;
          border: none;
          box-shadow: none;
          flex-shrink: 0;
          pointer-events: none;
        }
        .split-sep {
          width: 1px;
          height: 14px;
          background: var(--rd-sep-dark, rgba(0, 0, 0, 0.45));
          box-shadow: 1px 0 0 var(--rd-sep-light, rgba(255, 255, 255, 0.14));
          margin: 0 2px 0 1px;
          flex-shrink: 0;
        }
        .caret-btn {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          width: 20px;
          height: 20px;
          padding: 0;
          border: 1px solid transparent;
          background: transparent;
          color: var(--rd-text-sec, #CBD5E1);
          font-size: 10px;
          cursor: pointer;
          border-radius: 5px;
          box-shadow: none;
          transition: background 0.14s ease, border-color 0.14s ease, color 0.14s ease, box-shadow 0.14s ease;
        }
        .caret-btn:hover, .pill.active .caret-btn {
          background: linear-gradient(180deg, rgba(255, 255, 255, 0.16) 0%, rgba(255, 255, 255, 0.02) 100%), var(--rd-icon-bg, rgba(2, 132, 199, 0.22));
          border-color: var(--rd-icon-border, rgba(56, 189, 248, 0.5));
          border-top-color: var(--rd-rim-top, rgba(255, 255, 255, 0.4));
          color: var(--rd-text, #F1F5F9);
          box-shadow: inset 0 1px 1px var(--rd-inset-top, rgba(255, 255, 255, 0.28)), 0 0 8px var(--rd-accent-glow, rgba(56, 189, 248, 0.3));
        }
        .grip {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          width: 11px;
          height: 16px;
          color: var(--rd-text-muted, #94A3B8);
          cursor: grab;
          opacity: 0.72;
          flex-shrink: 0;
        }
        .pill:hover .grip { opacity: 1; color: var(--rd-text-sec, #CBD5E1); }
        .pill.dragging .grip { cursor: grabbing; }
        .icon { width: 13px; height: 13px; flex-shrink: 0; pointer-events: none; color: var(--rd-accent-text, #38BDF8); transition: color 0.15s ease, filter 0.15s ease; }
        .main-btn:hover .icon { filter: drop-shadow(0 0 4px var(--rd-accent-glow, rgba(56, 189, 248, 0.5))); }
        .dismiss {
          width: 20px;
          height: 20px;
          border: 1px solid transparent;
          background: transparent;
          color: var(--rd-text-muted, #94A3B8);
          font-size: 12px;
          line-height: 14px;
          border-radius: 5px;
          cursor: pointer;
          display: inline-flex;
          align-items: center;
          justify-content: center;
          box-shadow: none;
          transition: background 0.14s ease, border-color 0.14s ease, color 0.14s ease, box-shadow 0.14s ease;
        }
        .dismiss:hover {
          background: rgba(239, 68, 68, 0.22);
          border-color: rgba(248, 113, 113, 0.52);
          box-shadow: inset 0 1px 0.5px rgba(255, 255, 255, 0.18);
          color: #FCA5A5;
        }
        .menu {
          position: absolute;
          top: calc(100% + 6px);
          right: 0;
          width: 288px;
          max-height: 320px;
          overflow-y: auto;
          background: var(--rd-glass-sheen, linear-gradient(135deg, rgba(255, 255, 255, 0.1) 0%, rgba(255, 255, 255, 0.01) 60%, transparent 100%)), var(--rd-menu-bg, rgba(13, 17, 25, 0.92));
          backdrop-filter: var(--rd-backdrop, blur(14px) saturate(160%));
          -webkit-backdrop-filter: var(--rd-backdrop, blur(14px) saturate(160%));
          border: 1px solid var(--rd-rim-side, rgba(255, 255, 255, 0.18));
          border-top-color: var(--rd-rim-top, rgba(255, 255, 255, 0.34));
          border-bottom-color: var(--rd-rim-bot, rgba(0, 0, 0, 0.48));
          border-radius: 9px;
          box-shadow:
            inset 0 1px 1.5px var(--rd-inset-top, rgba(255, 255, 255, 0.22)),
            0 12px 30px var(--rd-shadow-drop, rgba(0, 0, 0, 0.62));
          display: none;
          flex-direction: column;
        }
        .wrap.align-left .menu { left: 0; right: auto; }
        .wrap.open-up .menu { top: auto; bottom: calc(100% + 5px); }
        .menu.open { display: flex; }
        .menu-hdr {
          padding: 7px 10px;
          border-bottom: 1px solid var(--rd-border, #1A2333);
          background: var(--rd-title-bg, #090D14);
          display: flex;
          flex-direction: column;
          gap: 2px;
          cursor: grab;
          user-select: none;
          touch-action: none;
        }
        .menu-hdr:active { cursor: grabbing; }
        .menu-hdr-top {
          display: flex;
          justify-content: space-between;
          align-items: center;
          font-size: 9.5px;
          font-weight: 700;
          letter-spacing: 0.03em;
          color: var(--rd-text-muted, #94A3B8);
        }
        .menu-video-title {
          font-size: 11.5px;
          font-weight: 600;
          color: var(--rd-text, #F1F5F9);
          white-space: nowrap;
          overflow: hidden;
          text-overflow: ellipsis;
        }
        .state-box {
          padding: 12px 10px;
          font-size: 11px;
          color: var(--rd-text-muted, #94A3B8);
          display: flex;
          flex-direction: column;
          gap: 8px;
          align-items: flex-start;
        }
        .state-actions {
          display: flex;
          gap: 6px;
        }
        .mini-btn {
          background: var(--rd-btn-bg, #1A2232);
          color: var(--rd-text, #F1F5F9);
          border: 1px solid var(--rd-border, #2C3A52);
          border-radius: 4px;
          padding: 4px 8px;
          font-size: 10.5px;
          cursor: pointer;
        }
        .mini-btn:hover { background: var(--rd-btn-hover, #243046); border-color: var(--rd-accent-text, #38BDF8); }
        .mini-btn.primary { background: var(--rd-accent, #0284C7); border-color: var(--rd-accent, #0284C7); color: var(--rd-accent-fg, #FFFFFF); font-weight: 600; }
        .mini-btn.primary:hover { background: var(--rd-accent-hover, #0369A1); }
        .item {
          display: flex;
          align-items: flex-start;
          gap: 6px;
          padding: 6px 10px;
          border: none;
          border-bottom: 1px solid var(--rd-row-border, #141C2B);
          background: transparent;
          color: var(--rd-text, #F1F5F9);
          font-size: 11px;
          text-align: left;
          cursor: pointer;
          width: 100%;
        }
        .item:last-child { border-bottom: none; }
        .sub-divider {
          padding: 5px 10px 4px 10px;
          font-size: 9.5px;
          font-weight: 700;
          letter-spacing: 0.05em;
          color: var(--rd-accent-text, #38BDF8);
          background: var(--rd-title-bg, #090D14);
          border-top: 1px solid var(--rd-border, #243147);
          border-bottom: 1px solid var(--rd-row-border, #141C2B);
        }
        .item:hover { background: var(--rd-accent-soft, #1B3252); }
        .item-num {
          color: var(--rd-accent-text, #38BDF8);
          font-size: 11px;
          font-weight: 600;
          min-width: 16px;
          flex-shrink: 0;
          line-height: 1.35;
        }
        .item-text {
          display: flex;
          flex-direction: column;
          min-width: 0;
          flex: 1;
          gap: 1px;
        }
        .item-name {
          white-space: nowrap;
          overflow: hidden;
          text-overflow: ellipsis;
          color: var(--rd-text, #F1F5F9);
          font-size: 11px;
          font-weight: 500;
          line-height: 1.35;
        }
        .item-qual {
          white-space: nowrap;
          overflow: hidden;
          text-overflow: ellipsis;
          color: var(--rd-text-muted, #94A3B8);
          font-size: 10px;
          line-height: 1.3;
        }
        .toast {
          position: absolute;
          top: calc(100% + 5px);
          right: 0;
          white-space: nowrap;
          padding: 5px 8px;
          background: var(--rd-surface, #121826);
          border: 1px solid #22C55E;
          border-radius: 4px;
          color: #4ADE80;
          font-size: 11px;
          display: none;
        }
        .wrap.align-left .toast { left: 0; right: auto; }
        .wrap.open-up .toast { top: auto; bottom: calc(100% + 5px); }
        .toast.err { border-color: #EF4444; color: #FCA5A5; }
        .toast.show { display: block; }
      </style>
      <div class="wrap" id="wrapEl">
        <div class="pill" id="pillBtn" title="Click Download for active quality • ▾ for all qualities • Drag to move">
          <span class="grip" id="dragGrip" title="Drag to move • Double-click to snap to video">
            <svg width="8" height="12" viewBox="0 0 8 12" fill="currentColor">
              <circle cx="2" cy="2" r="1.1"/><circle cx="6" cy="2" r="1.1"/>
              <circle cx="2" cy="6" r="1.1"/><circle cx="6" cy="6" r="1.1"/>
              <circle cx="2" cy="10" r="1.1"/><circle cx="6" cy="10" r="1.1"/>
            </svg>
          </span>
          <button class="main-btn" id="mainDownloadBtn" type="button" title="Download active quality now">
            <span class="icon-chip">
              <svg class="icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                <path d="M12 3.5v11.5"/>
                <path d="M7.5 10.5L12 15l4.5-4.5"/>
                <path d="M4.5 19.5h15"/>
              </svg>
            </span>
            <span id="mainDownloadLabel">Best</span>
          </button>
          <span class="split-sep"></span>
          <button class="caret-btn" id="caretBtn" type="button" title="Choose quality, audio, or subtitles">
            <span>&#9662;</span>
          </button>
          <button class="dismiss" id="dismissBtn" title="Hide on this page">&times;</button>
        </div>
        <div class="menu" id="dropdownMenu"></div>
        <div class="toast" id="toastEl"></div>
      </div>
    `;

    const pillBtn = shadow.getElementById("pillBtn");
    const dragGrip = shadow.getElementById("dragGrip");
    const mainDownloadBtn = shadow.getElementById("mainDownloadBtn");
    const caretBtn = shadow.getElementById("caretBtn");
    const dismissBtn = shadow.getElementById("dismissBtn");
    const menuEl = shadow.getElementById("dropdownMenu");

    attachDragBehavior(pillBtn);

    dragGrip.addEventListener("dblclick", (e) => {
      e.stopPropagation();
      userDragged = false;
      manualPos = null;
      positionNearVideo();
    });

    mainDownloadBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      if (!e || !e.isTrusted) return;
      if (suppressNextPillClick || isDragging) return;
      updateActiveVideoQuality();
      const readyItems = getReadyDownloadableItems();
      const chosen = pickPreferredItem(readyItems, activeVideoHeight);
      if (!chosen) return;
      const videoTitle = mediaData.pageTitle || chosen.title || extractDomVideoTitle() || "Video";
      const payloadItem = chosen || {
        url: mediaData.iframeStreamUrl || location.href,
        pageUrl: location.href,
        referer: location.href,
        title: videoTitle,
        format: "mp4",
        quality: activeVideoHeight > 0 ? `${activeVideoHeight}p` : "best",
        useYtDlp: true
      };
      chrome.runtime.sendMessage({ type: "RIFT_DOWNLOAD_ITEM", item: payloadItem }, (res) => {
        showToast(res && res.ok ? "Sent to RiftDM" : (res?.error || "Open RiftDM.exe first"), !(res && res.ok));
      });
    });

    caretBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      if (suppressNextPillClick || isDragging) return;
      menuOpen = !menuOpen;
      menuEl.classList.toggle("open", menuOpen);
      pillBtn.classList.toggle("active", menuOpen);
      if (menuOpen) {
        const rect = hostEl.getBoundingClientRect();
        updateMenuAlignment(rect.left, rect.top);
        const hasFormats = (mediaData.items || []).some(it => it.kind === "site-format" || it.kind === "hls-variant");
        if (!hasFormats && !mediaData.probing) {
          chrome.runtime.sendMessage({ type: "RIFT_FETCH_FORMATS_ON_DEMAND" }, () => { void chrome.runtime.lastError; });
        }
        render();
      }
    });

    dismissBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      dismissedForUrl = location.href;
      menuOpen = false;
      render();
    });

    document.addEventListener("click", (e) => {
      if (menuOpen && e.target !== hostEl && !hostEl.contains(e.target)) {
        menuOpen = false;
        menuEl.classList.remove("open");
        pillBtn.classList.remove("active");
      }
    });

    document.documentElement.appendChild(hostEl);
    applyThemeVars();
  }

  function showToast(text, isError) {
    if (!shadow) return;
    const el = shadow.getElementById("toastEl");
    el.textContent = text;
    el.className = "toast show" + (isError ? " err" : "");
    setTimeout(() => { el.className = "toast"; }, 2400);
  }

  function isElementVisiblyRendered(el) {
    if (!el || !el.isConnected) return false;
    try {
      const style = window.getComputedStyle(el);
      if (!style || style.display === "none" || style.visibility === "hidden" || parseFloat(style.opacity) <= 0.05) {
        return false;
      }
    } catch { }
    return true;
  }

  function collectDeepMediaElements(root, outVideos, outIframes, outPlayers, depth = 0) {
    if (!root || depth > 5) return;
    try {
      for (const v of root.querySelectorAll("video")) outVideos.push(v);
      for (const f of root.querySelectorAll("iframe")) outIframes.push(f);
      for (const p of root.querySelectorAll(
        "#movie_player, .html5-video-player, .video-js, .plyr, .jwplayer, .shaka-video-container, .fp-player, .art-video-player, .dplayer, [data-player], .mw-mmv-image-wrapper, canvas"
      )) {
        outPlayers.push(p);
      }

      // Traverse open shadow roots (Reddit, custom web-component video players, etc.)
      const all = root.querySelectorAll("*");
      const limit = Math.min(all.length, 2500);
      for (let i = 0; i < limit; i++) {
        const el = all[i];
        if (el !== hostEl && el.shadowRoot) {
          collectDeepMediaElements(el.shadowRoot, outVideos, outIframes, outPlayers, depth + 1);
        }
      }
    } catch { }
  }

  function getVisibleOverlapRect(r, vw, vh) {
    const left = Math.max(0, r.left);
    const right = Math.min(vw, r.right);
    const top = Math.max(0, r.top);
    const bottom = Math.min(vh, r.bottom);
    const width = right - left;
    const height = bottom - top;
    return { left, right, top, bottom, width, height, area: width > 0 && height > 0 ? width * height : 0 };
  }

  function isLikelyVideoIframe(iframe) {
    const src = (iframe.getAttribute("src") || "").toLowerCase();
    const cls = `${iframe.id || ""} ${iframe.className || ""} ${iframe.title || ""}`.toLowerCase();
    if (iframe.hasAttribute("allowfullscreen") || /fullscreen|autoplay|encrypted-media/i.test(iframe.getAttribute("allow") || "")) {
      return true;
    }
    if (/(youtube|youtu\.be|vimeo|dailymotion|twitch|jwplayer|vidstream|stream|embed|player|video|hls)/i.test(src)) {
      return true;
    }
    if (/(player|video|embed)/i.test(cls)) {
      return true;
    }
    return false;
  }

  function findBestVideoCanvasRect() {
    const { vw, vh } = getViewportSize();
    const videos = [];
    const iframes = [];
    const players = [];
    collectDeepMediaElements(document, videos, iframes, players, 0);

    let bestVis = null;
    let bestScore = -1;

    const consider = (el, baseBonus, minW, minH) => {
      if (!isElementVisiblyRendered(el)) return;
      const r = el.getBoundingClientRect();
      if (r.width < minW || r.height < minH) return;
      const vis = getVisibleOverlapRect(r, vw, vh);
      if (vis.width < Math.min(minW, 140) || vis.height < Math.min(minH, 90)) return;
      const score = baseBonus + vis.area;
      if (score > bestScore) {
        bestScore = score;
        bestVis = vis;
      }
    };

    // 1. Prioritize actively playing or most recently played <video> elements
    for (const v of videos) {
      if (isYouTubeNonWatchPreview(v)) continue;
      const playing = !v.paused && !v.ended && v.readyState >= 2;
      const isLastActive = activeVideoEl && v === activeVideoEl;
      const bonus = playing ? 20_000_000 : (isLastActive ? 14_000_000 : 10_000_000);
      consider(v, bonus, 180, 100);
    }

    // 2. Fallback to visible embedded video <iframe> players (YouTube/Vimeo/third-party embeds)
    if (!bestVis) {
      const hasDetectedMedia = (mediaData.items || []).length > 0 || mediaData.probing || mediaData.isStreamingSite;
      for (const f of iframes) {
        const r = f.getBoundingClientRect();
        const aspect = r.height > 0 ? r.width / r.height : 0;
        const looksLikeVideo = isLikelyVideoIframe(f) || (hasDetectedMedia && r.width >= 280 && r.height >= 160 && aspect >= 1.1 && aspect <= 2.6);
        if (looksLikeVideo) {
          consider(f, 6_000_000, 220, 130);
        }
      }
    }

    // 3. Fallback to explicit video player wrappers or large video <canvas> elements
    if (!bestVis) {
      for (const p of players) {
        if (p.tagName === "CANVAS") {
          const r = p.getBoundingClientRect();
          const aspect = r.height > 0 ? r.width / r.height : 0;
          if (r.width >= 300 && r.height >= 170 && aspect >= 1.1 && aspect <= 2.6) {
            consider(p, 2_000_000, 300, 170);
          }
        } else {
          consider(p, 4_000_000, 220, 130);
        }
      }
    }

    return bestVis;
  }

  function positionNearVideo() {
    if (!hostEl) return;
    if (document.fullscreenElement) {
      hostEl.style.display = "none";
      return;
    }

    if (isDragging) return;

    // Respect user's manually dragged position (only re-clamp if viewport shrank)
    if (userDragged && manualPos) {
      manualPos = applyHostPosition(manualPos.left, manualPos.top);
      return;
    }

    const { vw } = getViewportSize();
    const { w } = getPillSize();
    const visRect = findBestVideoCanvasRect();

    if (visRect) {
      const left = visRect.right - w - 10;
      const top = visRect.top + 10;
      applyHostPosition(left, top);
    } else {
      applyHostPosition(vw - w - 12, 10);
    }
  }

  function render() {
    updateActiveVideoQuality();
    const items = mediaData.items || [];
    const readyItems = getReadyDownloadableItems();
    const shouldShow = enabled && !siteDisabled && dismissedForUrl !== location.href &&
      readyItems.length > 0;

    if (!shouldShow) {
      if (hostEl) hostEl.style.display = "none";
      return;
    }

    ensureShadowHost();
    hostEl.style.display = "block";
    positionNearVideo();

    const chosenQuick = pickPreferredItem(readyItems, activeVideoHeight);
    const qualLabel = chosenQuick?.quality && /^\d+p$/i.test(chosenQuick.quality)
      ? chosenQuick.quality
      : (activeVideoHeight > 0 ? `${activeVideoHeight}p` : (chosenQuick?.badge || chosenQuick?.label || "Best"));
    const quickSize = (chosenQuick?.sizeText || "").trim();
    const hasQuickSize = Boolean(quickSize && !/^(mp4|m4a|mp3|webm|mkv|avi|direct|stream|hls)$/i.test(quickSize));
    const quickFmt = (chosenQuick?.format || "mp4").toUpperCase();

    const mainDownloadLabel = shadow.getElementById("mainDownloadLabel");
    if (mainDownloadLabel) {
      mainDownloadLabel.textContent = hasQuickSize ? `${qualLabel} [${quickSize}]` : qualLabel;
    }
    const mainDownloadBtn = shadow.getElementById("mainDownloadBtn");
    if (mainDownloadBtn) {
      mainDownloadBtn.title = hasQuickSize
        ? `Download ${qualLabel} (${quickFmt} • ${quickSize}) with RiftDM`
        : `Download ${qualLabel} (${quickFmt}) with RiftDM`;
    }

    const menuEl = shadow.getElementById("dropdownMenu");
    const pillBtn = shadow.getElementById("pillBtn");

    menuEl.classList.toggle("open", menuOpen);
    pillBtn.classList.toggle("active", menuOpen);

    const videoTitle = mediaData.pageTitle || items[0]?.title || extractDomVideoTitle() || "Video";

    menuEl.innerHTML = "";
    const hdr = document.createElement("div");
    hdr.className = "menu-hdr";
    hdr.innerHTML = `
      <div class="menu-hdr-top">
        <span id="hdrLabel">AVAILABLE MEDIA</span>
        <span id="hdrStatus"></span>
      </div>
      <div class="menu-video-title" id="hdrTitle"></div>
    `;
    hdr.querySelector("#hdrLabel").textContent = items.length > 0
      ? `AVAILABLE MEDIA (${items.length})`
      : "AVAILABLE MEDIA";
    hdr.querySelector("#hdrStatus").textContent = mediaData.probing ? "Scanning..." : "RiftDM";
    const hdrTitle = hdr.querySelector("#hdrTitle");
    hdrTitle.textContent = videoTitle;
    hdrTitle.title = videoTitle;
    attachDragBehavior(hdr);
    menuEl.appendChild(hdr);

    if (items.length === 0 && !mediaData.probeFailed) {
      const box = document.createElement("div");
      box.className = "state-box";
      box.textContent = "Detecting available qualities and sizes for this video...";
      menuEl.appendChild(box);
      return;
    }

    if (items.length === 0 && mediaData.probeFailed) {
      const box = document.createElement("div");
      box.className = "state-box";
      const msg = document.createElement("span");
      msg.textContent = "Could not fetch quality list. Make sure RiftDM is installed and try again.";
      const actions = document.createElement("div");
      actions.className = "state-actions";

      const retryBtn = document.createElement("button");
      retryBtn.className = "mini-btn";
      retryBtn.textContent = "Retry Scan";
      retryBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        chrome.runtime.sendMessage({ type: "RIFT_RETRY_PROBE" });
      });

      const bestBtn = document.createElement("button");
      bestBtn.className = "mini-btn primary";
      bestBtn.textContent = "Download Best";
      bestBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        menuOpen = false;
        menuEl.classList.remove("open");
        pillBtn.classList.remove("active");
        chrome.runtime.sendMessage({
          type: "RIFT_DOWNLOAD_ITEM",
          item: {
            url: location.href,
            pageUrl: location.href,
            referer: location.href,
            title: videoTitle,
            format: "mp4",
            quality: "best",
            useYtDlp: true
          }
        }, (res) => {
          showToast(res && res.ok ? "Sent to RiftDM" : (res?.error || "Open RiftDM.exe first"), !(res && res.ok));
        });
      });

      actions.appendChild(retryBtn);
      actions.appendChild(bestBtn);
      box.appendChild(msg);
      box.appendChild(actions);
      menuEl.appendChild(box);
      return;
    }

    let renderedSubHeader = false;
    items.forEach((item, index) => {
      if (item.kind === "subtitle" && !renderedSubHeader) {
        renderedSubHeader = true;
        const div = document.createElement("div");
        div.className = "sub-divider";
        div.textContent = "SUBTITLES";
        menuEl.appendChild(div);
      }
      const btn = document.createElement("button");
      btn.className = "item";
      const itemTitle = item.title || videoTitle;
      const subtitle = formatOptionSubtitle(item);

      btn.innerHTML = `
        <span class="item-num"></span>
        <span class="item-text">
          <span class="item-name"></span>
          <span class="item-qual"></span>
        </span>
      `;
      btn.querySelector(".item-num").textContent = `${index + 1}.`;
      btn.querySelector(".item-name").textContent = itemTitle;
      btn.querySelector(".item-qual").textContent = subtitle;
      btn.title = `${index + 1}. ${itemTitle} — ${subtitle}`;

      btn.addEventListener("click", (e) => {
        if (!e || !e.isTrusted) return;
        menuOpen = false;
        menuEl.classList.remove("open");
        pillBtn.classList.remove("active");
        chrome.runtime.sendMessage({ type: "RIFT_DOWNLOAD_ITEM", item }, (res) => {
          if (res && res.ok) {
            showToast("Sent to RiftDM", false);
          } else {
            showToast(res?.error || "Open RiftDM.exe first", true);
          }
        });
      });

      menuEl.appendChild(btn);
    });
  }

  function requestTabMedia() {
    reportLiveTitleIfChanged();
    chrome.runtime.sendMessage({ type: "RIFT_GET_TAB_MEDIA", visible: !document.hidden }, (res) => {
      if (chrome.runtime.lastError || !res || !res.ok) return;
      mediaData = res.data || { pageTitle: "", isStreamingSite: false, probing: false, probeFailed: false, items: [] };
      render();
    });
  }

  chrome.runtime.sendMessage({ type: "RIFT_GET_THEME", refresh: true }, (res) => {
    if (!chrome.runtime.lastError && res && res.theme) {
      activeTheme = { ...activeTheme, ...res.theme };
      applyThemeVars();
    }
  });

  const reportedTopTracks = new Set();
  function scanTopDomSubtitles() {
    if (siteDisabled) return;
    const tracks = [];
    for (const tr of document.querySelectorAll("video track")) {
      const kind = (tr.kind || "subtitles").toLowerCase();
      if (kind !== "subtitles" && kind !== "captions" && kind !== "") continue;
      if (!tr.src || !/^https?:\/\//i.test(tr.src) || reportedTopTracks.has(tr.src)) continue;
      reportedTopTracks.add(tr.src);
      tracks.push({ url: tr.src, label: tr.label || "", lang: tr.srclang || "" });
    }
    if (tracks.length > 0) {
      chrome.runtime.sendMessage({
        type: "RIFT_SUBTITLE_TRACKS",
        tracks,
        pageUrl: location.href,
        title: extractDomVideoTitle()
      }, () => { void chrome.runtime.lastError; });
    }
  }

  window.addEventListener("RIFTDM_PAGE_FORMATS", (e) => {
    const d = e && e.detail;
    if (!d || typeof d.url !== "string" || !Array.isArray(d.formats) || d.formats.length === 0) return;
    // Only accept page-world format hints matching the current document URL (ignoring fragment)
    const stripHash = (u) => {
      try { const parsed = new URL(u); parsed.hash = ""; return parsed.href; } catch { return ""; }
    };
    const currentNorm = stripHash(location.href);
    const detailNorm = stripHash(d.url);
    if (!currentNorm || currentNorm !== detailNorm) return;
    chrome.runtime.sendMessage({
      type: "RIFT_FAST_PAGE_FORMATS",
      url: location.href,
      title: d.title || extractDomVideoTitle(),
      formats: d.formats.slice(0, 64),
      subtitles: Array.isArray(d.subtitles) ? d.subtitles.slice(0, 64) : []
    }, () => { void chrome.runtime.lastError; });
  });

  chrome.runtime.sendMessage({ type: "RIFT_GET_SETTINGS" }, (res) => {
    if (!chrome.runtime.lastError && res && res.settings) {
      currentSettings = res.settings;
      enabled = res.settings.showVideoPanel !== false;
      siteDisabled = isCurrentSiteBypassed(res.settings);
    }
    requestTabMedia();
  });

  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (!msg) return;
    if (msg.type === "RIFT_COLLECT_LINKS") {
      const seen = new Set();
      const urls = [];
      const addUrl = (raw) => {
        if (!raw || typeof raw !== "string") return;
        let abs = "";
        try { abs = new URL(raw, location.href).href; } catch { return; }
        if (!/^https?:\/\//i.test(abs)) return;
        if (!seen.has(abs) && urls.length < 1000) {
          seen.add(abs);
          urls.push(abs);
        }
      };

      const scanRoot = (root) => {
        if (!root || typeof root.querySelectorAll !== "function") return;
        for (const a of root.querySelectorAll("a[href]")) addUrl(a.href);
        for (const v of root.querySelectorAll("video[src], video source[src], audio[src], audio source[src]")) {
          addUrl(v.currentSrc || v.src);
        }
      };

      const sel = window.getSelection();
      if (sel && !sel.isCollapsed && sel.rangeCount > 0) {
        const frag = sel.getRangeAt(0).cloneContents();
        scanRoot(frag);
      }
      if (urls.length === 0) scanRoot(document);
      sendResponse({ ok: true, urls });
      return true;
    }
    if (msg.type === "RIFT_MEDIA_UPDATE" && msg.data) {
      mediaData = msg.data;
      render();
    } else if (msg.type === "RIFT_SETTINGS_CHANGED" && msg.settings) {
      currentSettings = msg.settings;
      enabled = msg.settings.showVideoPanel !== false;
      siteDisabled = isCurrentSiteBypassed(msg.settings);
      if (siteDisabled) menuOpen = false;
      render();
    } else if (msg.type === "RIFT_THEME_CHANGED" && msg.theme) {
      activeTheme = { ...activeTheme, ...msg.theme };
      applyThemeVars();
    }
  });

  function syncVisiblePageState() {
    if (location.href !== currentUrl) {
      currentUrl = location.href;
      lastReportedTitle = "";
      reportedTopTracks.clear();
      menuOpen = false;
      userDragged = false;
      manualPos = null;
      activeVideoEl = null;
      activeVideoHeight = 0;
      autoProbedUrl = "";
      if (autoProbeTimer) {
        clearTimeout(autoProbeTimer);
        autoProbeTimer = null;
      }
      if (resizeObservedVideo) {
        try { resizeObservedVideo.removeEventListener("resize", onActiveVideoResize); } catch { }
        resizeObservedVideo = null;
      }
      mediaData = { pageTitle: "", isStreamingSite: false, probing: false, probeFailed: false, items: [] };
      render();
      requestTabMedia();
    } else {
      reportLiveTitleIfChanged();
      scanTopDomSubtitles();
      if (updateActiveVideoQuality()) render();
      else if (hostEl && hostEl.style.display === "block") positionNearVideo();
      if (getReadyDownloadableItems().length === 0 && !mediaData.probing && !mediaData.probeFailed && autoProbedUrl !== location.href) {
        const playingEl = (activeVideoEl && activeVideoEl.isConnected && !activeVideoEl.paused && !activeVideoEl.ended)
          ? activeVideoEl
          : (Array.from(document.querySelectorAll("video")).find(v => !v.paused && !v.ended && v.readyState >= 2 && !isYouTubeNonWatchPreview(v)) ||
             Array.from(document.querySelectorAll("audio")).find(a => !a.paused && !a.ended && a.readyState >= 2));
        if (playingEl) scheduleAutoProbeForMedia(playingEl);
      }
    }
  }

  setInterval(() => {
    if (document.hidden) return;
    syncVisiblePageState();
  }, 900);

  document.addEventListener("visibilitychange", () => {
    if (!document.hidden) syncVisiblePageState();
  });

  window.addEventListener("scroll", () => {
    if (hostEl && hostEl.style.display === "block") positionNearVideo();
  }, { passive: true });
  window.addEventListener("resize", () => {
    if (hostEl && hostEl.style.display === "block") positionNearVideo();
  }, { passive: true });
  document.addEventListener("play", (e) => {
    const tag = e && e.target ? e.target.tagName : "";
    if (tag === "VIDEO") {
      if (isYouTubeNonWatchPreview(e.target)) return;
      activeVideoEl = e.target;
      updateActiveVideoQuality();
      scheduleAutoProbeForMedia(e.target);
      render();
    } else if (tag === "AUDIO") {
      scheduleAutoProbeForMedia(e.target);
    }
  }, true);
  document.addEventListener("playing", (e) => {
    const tag = e && e.target ? e.target.tagName : "";
    if (tag === "VIDEO") {
      if (isYouTubeNonWatchPreview(e.target)) return;
      activeVideoEl = e.target;
      updateActiveVideoQuality();
      scheduleAutoProbeForMedia(e.target);
      render();
    } else if (tag === "AUDIO") {
      scheduleAutoProbeForMedia(e.target);
    }
  }, true);
  document.addEventListener("loadedmetadata", (e) => {
    const tag = e && e.target ? e.target.tagName : "";
    if (tag === "VIDEO") {
      if (isYouTubeNonWatchPreview(e.target)) return;
      updateActiveVideoQuality();
      if (!e.target.paused && !e.target.ended) scheduleAutoProbeForMedia(e.target);
      render();
    } else if (tag === "AUDIO") {
      if (!e.target.paused && !e.target.ended) scheduleAutoProbeForMedia(e.target);
    }
  }, true);
  document.addEventListener("fullscreenchange", render);
})();
