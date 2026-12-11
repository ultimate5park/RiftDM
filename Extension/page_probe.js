// Read-only MAIN-world helper: extracts already-loaded YouTube player formats & sizes in <30ms
(() => {
  if (window.__fluxDmMainProbe) return;
  window.__fluxDmMainProbe = true;

  let lastDispatchedUrl = "";
  let lastFormatCount = 0;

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

  function extractYouTubeFormats() {
    try {
      const player = document.getElementById("movie_player");
      let pr = null;
      if (player && typeof player.getPlayerResponse === "function") {
        pr = player.getPlayerResponse();
      }
      if (!pr && window.ytInitialPlayerResponse) {
        pr = window.ytInitialPlayerResponse;
      }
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

      return result.length > 0 ? { title, formats: result } : null;
    } catch {
      return null;
    }
  }

  function tryEmit() {
    if (!/\/(watch|shorts\/|live\/)/i.test(location.pathname)) return;
    const data = extractYouTubeFormats();
    if (!data || !data.formats || data.formats.length === 0) return;

    if (lastDispatchedUrl === location.href && lastFormatCount === data.formats.length)
      return;

    lastDispatchedUrl = location.href;
    lastFormatCount = data.formats.length;

    window.dispatchEvent(new CustomEvent("FLUXDM_PAGE_FORMATS", {
      detail: {
        url: location.href,
        title: data.title,
        formats: data.formats
      }
    }));
  }

  tryEmit();
  window.addEventListener("yt-navigate-finish", () => {
    lastDispatchedUrl = "";
    lastFormatCount = 0;
    setTimeout(tryEmit, 120);
    setTimeout(tryEmit, 600);
  });
  setInterval(tryEmit, 1000);
})();
