// FluxDM IDM-Style Floating Video Download Panel (Shadow DOM isolated)
(() => {
  if (window.__fluxDmInjected) return;
  window.__fluxDmInjected = true;

  let enabled = true;
  let dismissedForUrl = "";
  let mediaItems = [];
  let hostEl = null;
  let shadow = null;
  let menuOpen = false;
  let currentUrl = location.href;

  function ensureShadowHost() {
    if (hostEl && document.documentElement.contains(hostEl)) return;

    hostEl = document.createElement("div");
    hostEl.id = "fluxdm-video-bar-host";
    hostEl.style.cssText = "position:fixed;top:14px;right:16px;z-index:2147483647;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;";
    shadow = hostEl.attachShadow({ mode: "open" });

    shadow.innerHTML = `
      <style>
        * { box-sizing: border-box; margin: 0; padding: 0; }
        .wrap { position: relative; display: flex; flex-direction: column; align-items: flex-end; }
        .pill {
          display: inline-flex;
          align-items: center;
          gap: 7px;
          height: 30px;
          padding: 0 8px 0 9px;
          background: rgba(15, 20, 32, 0.94);
          border: 1px solid #0284C7;
          border-radius: 6px;
          color: #F1F5F9;
          font-size: 12px;
          font-weight: 600;
          cursor: pointer;
          box-shadow: 0 6px 18px rgba(0, 0, 0, 0.45);
          backdrop-filter: blur(8px);
          user-select: none;
          transition: background 0.15s ease, border-color 0.15s ease;
        }
        .pill:hover { background: rgba(23, 33, 52, 0.98); border-color: #38BDF8; }
        .icon { width: 15px; height: 15px; flex-shrink: 0; }
        .count {
          background: #0284C7;
          color: #fff;
          font-size: 10px;
          font-weight: 700;
          padding: 1px 5px;
          border-radius: 99px;
        }
        .dismiss {
          margin-left: 2px;
          width: 18px;
          height: 18px;
          border: none;
          background: transparent;
          color: #94A3B8;
          font-size: 14px;
          line-height: 16px;
          border-radius: 4px;
          cursor: pointer;
          display: inline-flex;
          align-items: center;
          justify-content: center;
        }
        .dismiss:hover { background: rgba(239, 68, 68, 0.2); color: #FCA5A5; }
        .menu {
          margin-top: 6px;
          width: 280px;
          max-height: 340px;
          overflow-y: auto;
          background: #0F1420;
          border: 1px solid #26334A;
          border-radius: 7px;
          box-shadow: 0 12px 30px rgba(0, 0, 0, 0.55);
          display: none;
          flex-direction: column;
        }
        .menu.open { display: flex; }
        .menu-hdr {
          padding: 8px 10px;
          border-bottom: 1px solid #1E293B;
          font-size: 11px;
          color: #94A3B8;
          font-weight: 600;
          display: flex;
          justify-content: space-between;
          align-items: center;
        }
        .item {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 8px;
          padding: 7px 10px;
          border: none;
          border-bottom: 1px solid #161E2E;
          background: transparent;
          color: #E2E8F0;
          font-size: 12px;
          text-align: left;
          cursor: pointer;
          width: 100%;
        }
        .item:last-child { border-bottom: none; }
        .item:hover { background: #1B283E; }
        .item-left { display: flex; align-items: center; gap: 7px; min-width: 0; }
        .badge {
          background: #1B3252;
          color: #38BDF8;
          border: 1px solid #234672;
          font-size: 10px;
          font-weight: 700;
          padding: 1px 5px;
          border-radius: 4px;
          flex-shrink: 0;
        }
        .label {
          white-space: nowrap;
          overflow: hidden;
          text-overflow: ellipsis;
          color: #F1F5F9;
        }
        .meta {
          font-size: 10.5px;
          color: #94A3B8;
          flex-shrink: 0;
        }
        .toast {
          margin-top: 6px;
          padding: 6px 10px;
          background: #0F172A;
          border: 1px solid #22C55E;
          border-radius: 5px;
          color: #4ADE80;
          font-size: 11.5px;
          display: none;
        }
        .toast.err { border-color: #EF4444; color: #FCA5A5; }
        .toast.show { display: block; }
      </style>
      <div class="wrap">
        <div class="pill" id="pillBtn" title="Download video with FluxDM">
          <svg class="icon" viewBox="0 0 24 24" fill="none">
            <rect x="1.5" y="1.5" width="21" height="21" rx="5" fill="#0B1120" stroke="#38BDF8" stroke-width="2"/>
            <rect x="9.8" y="4.5" width="4.4" height="2.4" rx="0.9" fill="#64748B"/>
            <rect x="9.8" y="7.8" width="4.4" height="2.4" rx="0.9" fill="#CBD5E1"/>
            <path d="M5.5 12.2H18.5L12 19.2L5.5 12.2Z" fill="#38BDF8"/>
          </svg>
          <span>Download video</span>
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
      }
    });

    document.documentElement.appendChild(hostEl);
  }

  function showToast(text, isError) {
    if (!shadow) return;
    const el = shadow.getElementById("toastEl");
    el.textContent = text;
    el.className = "toast show" + (isError ? " err" : "");
    setTimeout(() => { el.className = "toast"; }, 2600);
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
      const top = Math.max(8, Math.min(bestRect.top + 10, window.innerHeight - 48));
      const right = Math.max(10, Math.min(window.innerWidth - bestRect.right + 10, window.innerWidth - 190));
      hostEl.style.top = `${top}px`;
      hostEl.style.right = `${right}px`;
    } else {
      hostEl.style.top = "14px";
      hostEl.style.right = "16px";
    }
  }

  function render() {
    if (!enabled || dismissedForUrl === location.href || mediaItems.length === 0) {
      if (hostEl) hostEl.style.display = "none";
      return;
    }

    ensureShadowHost();
    hostEl.style.display = "block";
    positionNearVideo();

    const countBadge = shadow.getElementById("countBadge");
    const menuEl = shadow.getElementById("dropdownMenu");
    countBadge.textContent = String(mediaItems.length);

    menuEl.innerHTML = "";
    const hdr = document.createElement("div");
    hdr.className = "menu-hdr";
    hdr.innerHTML = `<span>Select Video Quality</span><span>FluxDM</span>`;
    menuEl.appendChild(hdr);

    for (const item of mediaItems) {
      const btn = document.createElement("button");
      btn.className = "item";
      btn.innerHTML = `
        <span class="item-left">
          <span class="badge"></span>
          <span class="label"></span>
        </span>
        <span class="meta"></span>
      `;
      btn.querySelector(".badge").textContent = item.badge || item.format || "MP4";
      btn.querySelector(".label").textContent = item.label || item.title || "Video";
      btn.querySelector(".meta").textContent = item.sizeText || item.format || "";

      btn.addEventListener("click", () => {
        menuOpen = false;
        menuEl.classList.remove("open");
        chrome.runtime.sendMessage({ type: "FLUX_DOWNLOAD_ITEM", item }, (res) => {
          if (res && res.ok) {
            showToast("Sent to FluxDM", false);
          } else {
            showToast(res?.error || "Open FluxDM.exe first", true);
          }
        });
      });

      menuEl.appendChild(btn);
    }
  }

  function requestTabMedia() {
    chrome.runtime.sendMessage({ type: "FLUX_GET_TAB_MEDIA" }, (res) => {
      if (chrome.runtime.lastError || !res || !res.ok) return;
      mediaItems = (res.data && res.data.items) ? res.data.items : [];
      render();
    });
  }

  chrome.runtime.sendMessage({ type: "FLUX_GET_SETTINGS" }, (res) => {
    if (!chrome.runtime.lastError && res && res.settings) {
      enabled = res.settings.showVideoPanel !== false;
    }
    requestTabMedia();
  });

  chrome.runtime.onMessage.addListener((msg) => {
    if (!msg) return;
    if (msg.type === "FLUX_MEDIA_UPDATE" && msg.data) {
      mediaItems = msg.data.items || [];
      render();
    } else if (msg.type === "FLUX_SETTINGS_CHANGED" && msg.settings) {
      enabled = msg.settings.showVideoPanel !== false;
      render();
    }
  });

  setInterval(() => {
    if (location.href !== currentUrl) {
      currentUrl = location.href;
      menuOpen = false;
      requestTabMedia();
    } else if (hostEl && hostEl.style.display === "block") {
      positionNearVideo();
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
