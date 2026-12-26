// Read-only MAIN-world helper: extracts already-loaded YouTube player formats, sizes & captions in <30ms
(() => {
  if (window.__riftDmMainProbe) return;
  window.__riftDmMainProbe = true;

  let lastDispatchedUrl = "";
  let lastSignature = "";
  let lastPlayerResponseRef = null;
  let lastVideoId = "";

  function bucketHeight(w, h) {
    const dim = (w > 0 && h > 0) ? Math.min(w, h) : Math.max(w, h);
    if (dim < 100) return 0;
    if (dim >= 4000) return 4320;
    if (dim >= 2000) return 2160;
    if (dim >= 1350) return 1440;
    if (dim >= 1000) return 1080;
    if (dim >= 680) return 720;
    if (dim >= 520) return 540;
    if (dim >= 450) return 480;
    if (dim >= 330) return 360;
    if (dim >= 220) return 240;
    if (dim >= 130) return 144;
    return dim;
  }

  function formatBytes(b) {
    if (!b || b <= 0) return "";
    if (b >= 1073741824) return (b / 1073741824).toFixed(2) + " GB";
    if (b >= 1048576) return (b / 1048576).toFixed(1) + " MB";
    if (b >= 1024) return (b / 1024).toFixed(0) + " KB";
    return b + " B";
  }

  function extractYouTubeCaptions(pr) {
    try {
      const tracks = pr?.captions?.playerCaptionsTracklistRenderer?.captionTracks;
      if (!Array.isArray(tracks) || tracks.length === 0) return [];

      const byLang = new Map();
      for (const t of tracks) {
        if (!t || !t.baseUrl) continue;
        const lang = String(t.languageCode || "").trim().toLowerCase() || "sub";
        const isAuto = String(t.kind || "").toLowerCase() === "asr";

        let label = "";
        if (t.name?.simpleText) label = String(t.name.simpleText).trim();
        else if (Array.isArray(t.name?.runs)) label = t.name.runs.map(r => r?.text || "").join("").trim();
        if (!label) label = lang.toUpperCase();

        if (isAuto && !/auto/i.test(label)) {
          label = `${label} (Auto)`;
        }

        // Convert baseUrl to clean standard WebVTT format
        let vttUrl = "";
        try {
          const u = new URL(t.baseUrl, location.origin);
          u.searchParams.set("fmt", "vtt");
          vttUrl = u.href;
        } catch {
          continue;
        }

        const existing = byLang.get(lang);
        // Prefer manual subtitles over auto-generated ASR for the same language
        if (!existing || (existing.isAuto && !isAuto)) {
          byLang.set(lang, {
            url: vttUrl,
            lang,
            label,
            format: "vtt",
            isAuto
          });
        }
      }

      const list = Array.from(byLang.values());
      // Sort: manual subtitles first, English near top, then alphabetical
      list.sort((a, b) => {
        if (a.isAuto !== b.isAuto) return a.isAuto ? 1 : -1;
        const aEn = a.lang === "en" || a.lang.startsWith("en-") ? 0 : 1;
        const bEn = b.lang === "en" || b.lang.startsWith("en-") ? 0 : 1;
        if (aEn !== bEn) return aEn - bEn;
        return a.label.localeCompare(b.label);
      });

      return list.slice(0, 12);
    } catch {
      return [];
    }
  }

  function getCurrentPlayerResponse() {
    try {
      const player = document.getElementById("movie_player");
      if (player && typeof player.getPlayerResponse === "function") {
        const resp = player.getPlayerResponse();
        if (resp) return resp;
      }
      if (window.ytInitialPlayerResponse) {
        return window.ytInitialPlayerResponse;
      }
    } catch { }
    return null;
  }

  function extractYouTubeFormats(pr) {
    try {
      if (!pr || !pr.streamingData) return null;

      const title = pr.videoDetails?.title || "";
      const durationSec = parseFloat(pr.videoDetails?.lengthSeconds || "0") || 0;
      const allFormats = [
        ...(pr.streamingData.formats || []),
        ...(pr.streamingData.adaptiveFormats || [])
      ];
      if (allFormats.length === 0) return null;

      // 1. Best original/English M4A audio size
      let bestAudioBytes = 0;
      let bestAudioScore = -1e9;
      for (const f of allFormats) {
        const mime = (f.mimeType || "").toLowerCase();
        if (!mime.startsWith("audio/")) continue;
        const isMp4Audio = mime.includes("audio/mp4");
        const trackName = (f.audioTrack?.displayName || "").toLowerCase();
        const isOrig = f.audioTrack?.audioIsDefault ? 100000 : 0;
        const isDub = (f.audioTrack?.isAutoDubbed || trackName.includes("dub")) ? -150000 : 0;
        const br = f.bitrate || 0;
        const score = isOrig + isDub + (isMp4Audio ? 5000 : 0) + (br / 1000);
        const bytes = parseInt(f.contentLength || "0", 10) || (durationSec > 0 && br > 0 ? Math.round(br / 8 * durationSec) : 0);
        if (score > bestAudioScore) {
          bestAudioScore = score;
          bestAudioBytes = bytes;
        }
      }

      // 2. Group video formats by resolution height
      const byHeight = new Map();
      for (const f of allFormats) {
        const mime = (f.mimeType || "").toLowerCase();
        if (!mime.startsWith("video/")) continue;
        const b = bucketHeight(f.width || 0, f.height || 0);
        if (b < 100) continue;

        const isMp4 = mime.includes("video/mp4");
        const isAvc = mime.includes("avc1");
        const hasAudio = Boolean(f.audioQuality || f.audioChannels);
        const br = f.bitrate || 0;
        const rawBytes = parseInt(f.contentLength || "0", 10) || (durationSec > 0 && br > 0 ? Math.round(br / 8 * durationSec) : 0);
        const totalBytes = rawBytes > 0 ? (rawBytes + (hasAudio ? 0 : bestAudioBytes)) : 0;
        const exact = Boolean(f.contentLength);

        const score = (isMp4 ? 50000 : 0) + (isAvc ? 3000 : 0) + (br / 1000);
        const cur = byHeight.get(b);
        if (!cur || score > cur.score) {
          byHeight.set(b, {
            quality: `${b}p`,
            label: `${b}p`,
            badge: `${b}p`,
            format: "MP4",
            sizeBytes: totalBytes,
            sizeText: totalBytes > 0 ? ((exact ? "" : "~") + formatBytes(totalBytes)) : "",
            score
          });
        }
      }

      const heights = Array.from(byHeight.keys()).sort((a, b) => b - a);
      const result = heights.map(h => {
        const item = byHeight.get(h);
        return {
          quality: item.quality,
          label: item.label,
          badge: item.badge,
          format: item.format,
          sizeBytes: item.sizeBytes,
          sizeText: item.sizeText
        };
      });

      if (bestAudioScore > -1e8) {
        result.push({
          quality: "audio",
          label: "Audio",
          badge: "M4A",
          format: "M4A",
          sizeBytes: bestAudioBytes,
          sizeText: bestAudioBytes > 0 ? formatBytes(bestAudioBytes) : ""
        });
      }

      const subtitles = extractYouTubeCaptions(pr);
      return result.length > 0 ? { title, formats: result, subtitles } : null;
    } catch {
      return null;
    }
  }

  function tryEmit() {
    if (document.hidden) return;
    if (!/\/(watch|shorts\/|live\/)/i.test(location.pathname)) return;

    const pr = getCurrentPlayerResponse();
    if (!pr || !pr.streamingData) return;

    const videoId = String(pr.videoDetails?.videoId || "");
    if (lastDispatchedUrl === location.href &&
        (pr === lastPlayerResponseRef || (videoId && videoId === lastVideoId))) {
      return;
    }

    const data = extractYouTubeFormats(pr);
    if (!data || !data.formats || data.formats.length === 0) return;

    const sig = `${videoId}:${data.formats.length}:${(data.subtitles || []).length}`;
    if (lastDispatchedUrl === location.href && lastSignature === sig) {
      lastPlayerResponseRef = pr;
      lastVideoId = videoId;
      return;
    }

    lastDispatchedUrl = location.href;
    lastSignature = sig;
    lastPlayerResponseRef = pr;
    lastVideoId = videoId;

    window.dispatchEvent(new CustomEvent("RIFTDM_PAGE_FORMATS", {
      detail: {
        url: location.href,
        title: data.title,
        formats: data.formats,
        subtitles: data.subtitles || []
      }
    }));
  }

  tryEmit();
  window.addEventListener("yt-navigate-finish", () => {
    lastDispatchedUrl = "";
    lastSignature = "";
    lastPlayerResponseRef = null;
    lastVideoId = "";
    setTimeout(tryEmit, 120);
    setTimeout(tryEmit, 600);
  });
  document.addEventListener("visibilitychange", () => {
    if (!document.hidden) tryEmit();
  });
  setInterval(tryEmit, 1500);
})();
