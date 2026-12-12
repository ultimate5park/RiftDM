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

  function isCurrentSiteBypassed(bypassHosts) {
    if (!Array.isArray(bypassHosts) || bypassHosts.length === 0) return false;
    const h = location.hostname.replace(/^www\./i, "").toLowerCase();
    return bypassHosts.includes(h);
  }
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
    const bgAlpha = eff === "frosted" ? 0.68 : (eff === "acrylic" ? 0.80 : (eff === "mica" ? 0.88 : 0.96));
    const blurPx = eff === "frosted" ? "16px" : (eff === "acrylic" ? "12px" : (eff === "mica" ? "8px" : "4px"));

    hostEl.style.setProperty("--rd-bg", hexToRgba(t.windowBg, bgAlpha));
    hostEl.style.setProperty("--rd-blur", blurPx);
    hostEl.style.setProperty("--rd-title-bg", t.titleBarBg);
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

  function ensureShadowHost() {
    if (hostEl && document.documentElement.contains(hostEl)) return;

    hostEl = document.createElement("div");
    hostEl.id = "riftdm-video-bar-host";
    hostEl.style.cssText = "position:fixed;top:10px;right:12px;z-index:2147483647;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;";
    shadow = hostEl.attachShadow({ mode: "open" });

    shadow.innerHTML = `
      <style>
        * { box-sizing: border-box; margin: 0; padding: 0; }
        .wrap { position: relative; display: flex; flex-direction: column; align-items: flex-end; }
        .pill {
          display: inline-flex;
          align-items: center;
          gap: 5px;
          height: 24px;
          padding: 0 5px 0 6px;
          background: var(--rd-bg, #0D1119);
          border: 1px solid var(--rd-accent, #0284C7);
          border-radius: 5px;
          color: var(--rd-text, #F1F5F9);
          font-size: 11px;
          font-weight: 600;
          cursor: pointer;
          opacity: 0.78;
          box-shadow: 0 3px 10px rgba(0, 0, 0, 0.35);
          backdrop-filter: blur(var(--rd-blur, 6px));
          user-select: none;
          transition: opacity 0.15s ease, background 0.15s ease, border-color 0.15s ease;
        }
        .pill:hover, .pill.active {
          opacity: 1;
          background: var(--rd-surface, #121826);
          border-color: var(--rd-accent-text, #38BDF8);
          color: var(--rd-text, #F1F5F9);
        }
        .icon { width: 13px; height: 13px; flex-shrink: 0; }
        .count {
          background: var(--rd-accent, #0284C7);
          color: var(--rd-accent-fg, #FFFFFF);
          font-size: 9.5px;
          font-weight: 700;
          padding: 0 4px;
          line-height: 14px;
          border-radius: 99px;
        }
        .dismiss {
          width: 15px;
          height: 15px;
          border: none;
          background: transparent;
          color: var(--rd-text-muted, #94A3B8);
          font-size: 12px;
          line-height: 14px;
          border-radius: 3px;
          cursor: pointer;
          display: inline-flex;
          align-items: center;
          justify-content: center;
        }
        .dismiss:hover { background: rgba(239, 68, 68, 0.22); color: #FCA5A5; }
        .menu {
          margin-top: 4px;
          width: 288px;
          max-height: 320px;
          overflow-y: auto;
          background: var(--rd-bg, #0D1119);
          backdrop-filter: blur(var(--rd-blur, 6px));
          border: 1px solid var(--rd-border, #243147);
          border-radius: 6px;
          box-shadow: 0 10px 26px rgba(0, 0, 0, 0.58);
          display: none;
          flex-direction: column;
        }
        .menu.open { display: flex; }
        .menu-hdr {
          padding: 7px 10px;
          border-bottom: 1px solid var(--rd-border, #1A2333);
          background: var(--rd-title-bg, #090D14);
          display: flex;
          flex-direction: column;
          gap: 2px;
        }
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
          margin-top: 4px;
          padding: 5px 8px;
          background: var(--rd-surface, #121826);
          border: 1px solid #22C55E;
          border-radius: 4px;
          color: #4ADE80;
          font-size: 11px;
          display: none;
        }
        .toast.err { border-color: #EF4444; color: #FCA5A5; }
        .toast.show { display: block; }
      </style>
      <div class="wrap">
        <div class="pill" id="pillBtn" title="Download video with RiftDM">
          <svg class="icon" viewBox="0 0 24 24" fill="none">
            <rect x="1.5" y="1.5" width="21" height="21" rx="5" fill="#0B1120" stroke="#38BDF8" stroke-width="2"/>
            <rect x="9.8" y="4.5" width="4.4" height="2.4" rx="0.9" fill="#64748B"/>
            <rect x="9.8" y="7.8" width="4.4" height="2.4" rx="0.9" fill="#CBD5E1"/>
            <path d="M5.5 12.2H18.5L12 19.2L5.5 12.2Z" fill="#38BDF8"/>
          </svg>
          <span>Download</span>
          <span class="count" id="countBadge">0</span>
          <button class="dismiss" id="dismissBtn" title="Hide on this page">&times;</button>
        </div>
        <div class="menu" id="dropdownMenu"></div>
        <div class="toast" id="toastEl"></div>
      </div>
    `;

    const pillBtn = shadow.getElementById("pillBtn");
    const dismissBtn = shadow.getElementById("dismissBtn");
    const menuEl = shadow.getElementById("dropdownMenu");

    pillBtn.addEventListener("click", (e) => {
      if (e.target === dismissBtn) return;
      menuOpen = !menuOpen;
      menuEl.classList.toggle("open", menuOpen);
      pillBtn.classList.toggle("active", menuOpen);
    });

    dismissBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      dismissedForUrl = location.href;
      menuOpen = false;
      render();
    });

    document.addEventListener("click", (e) => {
      if (menuOpen && e.target !== hostEl) {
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

  function positionNearVideo() {
    if (!hostEl) return;
    if (document.fullscreenElement) {
      hostEl.style.display = "none";
      return;
    }

    const videos = Array.from(document.querySelectorAll("video"));
    let bestRect = null;
    let bestArea = 0;

    for (const v of videos) {
      const r = v.getBoundingClientRect();
      if (r.width >= 260 && r.height >= 150 && r.bottom > 40 && r.top < window.innerHeight - 40) {
        const area = r.width * r.height;
        if (area > bestArea) {
          bestArea = area;
          bestRect = r;
        }
      }
    }

    if (bestRect) {
      const top = Math.max(6, Math.min(bestRect.top + 8, window.innerHeight - 38));
      const right = Math.max(8, Math.min(window.innerWidth - bestRect.right + 8, window.innerWidth - 140));
      hostEl.style.top = `${top}px`;
      hostEl.style.right = `${right}px`;
    } else {
      hostEl.style.top = "10px";
      hostEl.style.right = "12px";
    }
  }

  function render() {
    const items = mediaData.items || [];
    const shouldShow = enabled && !siteDisabled && dismissedForUrl !== location.href &&
      (items.length > 0 || mediaData.probing || (mediaData.isStreamingSite && mediaData.probeFailed));

    if (!shouldShow) {
      if (hostEl) hostEl.style.display = "none";
      return;
    }

    ensureShadowHost();
    hostEl.style.display = "block";
    positionNearVideo();

    const countBadge = shadow.getElementById("countBadge");
    const menuEl = shadow.getElementById("dropdownMenu");
    const pillBtn = shadow.getElementById("pillBtn");

    if (items.length > 0) {
      countBadge.textContent = String(items.length);
      countBadge.style.display = "inline-block";
    } else if (mediaData.probing) {
      countBadge.textContent = "...";
      countBadge.style.display = "inline-block";
    } else {
      countBadge.style.display = "none";
    }

    menuEl.classList.toggle("open", menuOpen);
    pillBtn.classList.toggle("active", menuOpen);

    const videoTitle = mediaData.pageTitle || items[0]?.title || extractDomVideoTitle() || "Video";

    menuEl.innerHTML = "";
    const hdr = document.createElement("div");
    hdr.className = "menu-hdr";
    hdr.innerHTML = `
      <div class="menu-hdr-top">
        <span>AVAILABLE MEDIA</span>
        <span id="hdrStatus"></span>
      </div>
      <div class="menu-video-title" id="hdrTitle"></div>
    `;
    hdr.querySelector("#hdrStatus").textContent = mediaData.probing ? "Scanning..." : "RiftDM";
    const hdrTitle = hdr.querySelector("#hdrTitle");
    hdrTitle.textContent = videoTitle;
    hdrTitle.title = videoTitle;
    menuEl.appendChild(hdr);

    if (items.length === 0 && mediaData.probing) {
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

      btn.addEventListener("click", () => {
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
    chrome.runtime.sendMessage({ type: "RIFT_GET_TAB_MEDIA" }, (res) => {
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
    if (!d || !d.url || !Array.isArray(d.formats) || d.formats.length === 0) return;
    chrome.runtime.sendMessage({
      type: "RIFT_FAST_PAGE_FORMATS",
      url: d.url,
      title: d.title || extractDomVideoTitle(),
      formats: d.formats,
      subtitles: Array.isArray(d.subtitles) ? d.subtitles : []
    }, () => { void chrome.runtime.lastError; });
  });

  chrome.runtime.sendMessage({ type: "RIFT_GET_SETTINGS" }, (res) => {
    if (!chrome.runtime.lastError && res && res.settings) {
      enabled = res.settings.showVideoPanel !== false;
      siteDisabled = isCurrentSiteBypassed(res.settings.bypassHosts);
    }
    requestTabMedia();
  });

  chrome.runtime.onMessage.addListener((msg) => {
    if (!msg) return;
    if (msg.type === "RIFT_MEDIA_UPDATE" && msg.data) {
      mediaData = msg.data;
      render();
    } else if (msg.type === "RIFT_SETTINGS_CHANGED" && msg.settings) {
      enabled = msg.settings.showVideoPanel !== false;
      siteDisabled = isCurrentSiteBypassed(msg.settings.bypassHosts);
      if (siteDisabled) menuOpen = false;
      render();
    } else if (msg.type === "RIFT_THEME_CHANGED" && msg.theme) {
      activeTheme = { ...activeTheme, ...msg.theme };
      applyThemeVars();
    }
  });

  setInterval(() => {
    if (location.href !== currentUrl) {
      currentUrl = location.href;
      lastReportedTitle = "";
      reportedTopTracks.clear();
      menuOpen = false;
      requestTabMedia();
    } else {
      reportLiveTitleIfChanged();
      scanTopDomSubtitles();
      if (hostEl && hostEl.style.display === "block") positionNearVideo();
    }
  }, 900);

  window.addEventListener("scroll", () => {
    if (hostEl && hostEl.style.display === "block") positionNearVideo();
  }, { passive: true });
  window.addEventListener("resize", () => {
    if (hostEl && hostEl.style.display === "block") positionNearVideo();
  }, { passive: true });
  document.addEventListener("fullscreenchange", render);
})();
