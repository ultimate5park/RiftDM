using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace RiftDM.Engine.Media;

/// <summary>
/// Pure C# MPEG-DASH (.mpd) downloader and muxer (100% Native AOT compatible, zero FFmpeg required for MP4/M4A;
/// automatically uses optional ffmpeg.exe when muxing WebM/Opus streams).
/// Supports SegmentTemplate (with SegmentTimeline or fixed duration), SegmentList, BaseURL single-file streams,
/// quality selection, DRM ContentProtection detection, concurrent downloads, SpeedLimiter, and crash-safe resume.
/// </summary>
public sealed partial class NativeDashEngine
{
    internal const int MaxManifestBytes = 4 * 1024 * 1024;
    internal const int MaxSegmentBytes = 128 * 1024 * 1024;
    private const string CacheManifestFileName = "cache_manifest.json";

    [GeneratedRegex(@"\$Number(?:%0?(\d+)d)?\$")]
    private static partial Regex NumberTokenRegex();

    [GeneratedRegex(@"\$Time(?:%0?(\d+)d)?\$")]
    private static partial Regex TimeTokenRegex();

    [GeneratedRegex(@"^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex IsoDurationRegex();

    private static HttpClient _sharedClient = CreateClient();
    private static HttpClient SharedClient => Volatile.Read(ref _sharedClient);

    static NativeDashEngine()
    {
        ProxyConfig.Changed += () => Volatile.Write(ref _sharedClient, CreateClient());
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 32,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = false,
            UseCookies = false
        };
        ProxyConfig.ApplyToHandler(handler);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    internal sealed class DashSegment
    {
        public int Sequence;
        public string Url = string.Empty;
    }

    internal sealed class DashRepresentationPlan
    {
        public string Id { get; set; } = string.Empty;
        public bool IsVideo { get; set; }
        public bool IsAudio { get; set; }
        public string MimeType { get; set; } = string.Empty;
        public string Codecs { get; set; } = string.Empty;
        public string Language { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public long Bandwidth { get; set; }
        public bool HasDrm { get; set; }
        public string? InitSegmentUrl { get; set; }
        public List<DashSegment> Segments { get; } = new();

        public bool IsMp4Container =>
            MimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase) ||
            MimeType.Contains("m4a", StringComparison.OrdinalIgnoreCase);

        public bool IsWebmContainer =>
            MimeType.Contains("webm", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class DashManifestPlan
    {
        public bool IsDynamic { get; set; }
        public bool AnyDrmProtected { get; set; }
        public double DurationSeconds { get; set; }
        public List<DashRepresentationPlan> VideoTracks { get; } = new();
        public List<DashRepresentationPlan> AudioTracks { get; } = new();
    }

    private readonly string _mpdUrl;
    private readonly string _outputPath;
    private readonly string _tempDir;
    private readonly string _quality;
    private readonly DownloadHeaders _headers;
    private readonly SpeedLimiter _localLimiter = new();

    private CancellationTokenSource? _cts;
    private volatile bool _pauseRequested;
    private volatile bool _cancelRequested;

    private long _downloadedBytes;
    private long _estimatedTotalBytes = -1;
    private double _speedBytesPerSec;
    private double _percent;
    private double _etaSeconds = -1;

    public long DownloadedBytes => Interlocked.Read(ref _downloadedBytes);
    public long TotalBytes => Interlocked.Read(ref _estimatedTotalBytes);
    public double SpeedBytesPerSec => Volatile.Read(ref _speedBytesPerSec);
    public double Percent => Volatile.Read(ref _percent);
    public double EtaSeconds => Volatile.Read(ref _etaSeconds);
    public string? FinalPath { get; private set; }
    public string? Error { get; private set; }

    public event Action<string>? StatusMessage;
    public event Action? TransferStarted;

    public NativeDashEngine(
        string mpdUrl,
        string outputPath,
        string tempDir,
        string quality,
        DownloadHeaders? headers,
        int speedLimitKBps = 0)
    {
        _mpdUrl = mpdUrl;
        _outputPath = outputPath;
        _tempDir = tempDir;
        _quality = string.IsNullOrWhiteSpace(quality) ? "best" : quality;
        _headers = headers?.Clone() ?? new DownloadHeaders();
        _localLimiter.SetLimitKBps(speedLimitKBps);
    }

    public void SetSpeedLimitKBps(int kbps) => _localLimiter.SetLimitKBps(kbps);

    public void Pause()
    {
        _pauseRequested = true;
        try { _cts?.Cancel(); } catch { }
    }

    public void Cancel()
    {
        _cancelRequested = true;
        try { _cts?.Cancel(); } catch { }
    }

    public async Task<DownloadStatus> RunAsync()
    {
        _pauseRequested = false;
        _cancelRequested = false;
        Error = null;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            Directory.CreateDirectory(_tempDir);
            StatusMessage?.Invoke("Fetching DASH manifest...");

            string mpdXml = await FetchStringAsync(_mpdUrl, ct).ConfigureAwait(false);
            var plan = ParseManifest(mpdXml, _mpdUrl);

            if (plan.IsDynamic && plan.VideoTracks.Count == 0 && plan.AudioTracks.Count == 0)
                throw new NotSupportedException("Live dynamic DASH manifests without static segments are not supported natively.");

            bool allowFfmpeg = YtDlpDetector.IsFfmpegEnabledAndAvailable();
            bool audioOnly = string.Equals(_quality.Trim(), "audio", StringComparison.OrdinalIgnoreCase);

            var clearVideos = plan.VideoTracks.Where(t => !t.HasDrm && t.Segments.Count > 0 && (t.IsMp4Container || (allowFfmpeg && t.IsWebmContainer))).ToList();
            var clearAudios = plan.AudioTracks.Where(t => !t.HasDrm && t.Segments.Count > 0 && (t.IsMp4Container || (allowFfmpeg && t.IsWebmContainer))).ToList();

            if (clearVideos.Count == 0 && clearAudios.Count == 0)
            {
                if (plan.AnyDrmProtected)
                    throw new NotSupportedException("DRM-protected DASH streams are not supported.");
                throw new InvalidDataException("No supported unencrypted video or audio tracks found in DASH manifest.");
            }

            DashRepresentationPlan? chosenVideo = audioOnly ? null : SelectVideoTrack(clearVideos, _quality);
            DashRepresentationPlan? chosenAudio = SelectAudioTrack(clearAudios, preferMp4: chosenVideo == null || chosenVideo.IsMp4Container);

            if (chosenVideo == null && chosenAudio == null)
                throw new InvalidDataException("No matching DASH track found for requested quality.");

            int totalSegments = (chosenVideo?.Segments.Count ?? 0) + (chosenAudio?.Segments.Count ?? 0);
            int completedSegments = 0;

            var sw = Stopwatch.StartNew();
            long speedWindowBytes = 0;
            long speedWindowMs = 0;

            void OnBytesProgress(int bytes)
            {
                long done = Interlocked.Add(ref _downloadedBytes, bytes);
                long winB = Interlocked.Add(ref speedWindowBytes, bytes);
                long nowMs = sw.ElapsedMilliseconds;
                long prevMs = Interlocked.Read(ref speedWindowMs);
                if (nowMs - prevMs >= 600)
                {
                    if (Interlocked.CompareExchange(ref speedWindowMs, nowMs, prevMs) == prevMs)
                    {
                        double spd = winB * 1000.0 / Math.Max(1, nowMs - prevMs);
                        Volatile.Write(ref _speedBytesPerSec, spd);
                        Interlocked.Exchange(ref speedWindowBytes, 0);

                        int doneSegs = Volatile.Read(ref completedSegments);
                        if (doneSegs > 0 && totalSegments > 0)
                        {
                            long estTotal = done * totalSegments / doneSegs;
                            Interlocked.Exchange(ref _estimatedTotalBytes, estTotal);
                            double pct = Math.Clamp(doneSegs * 100.0 / totalSegments, 0, 99.5);
                            Volatile.Write(ref _percent, pct);
                            if (spd > 0 && estTotal > done)
                                Volatile.Write(ref _etaSeconds, (estTotal - done) / spd);
                        }
                    }
                }
            }

            TransferStarted?.Invoke();
            StatusMessage?.Invoke("Downloading DASH stream...");

            List<string>? videoFiles = null;
            if (chosenVideo != null)
            {
                videoFiles = await DownloadTrackSegmentsAsync(
                    chosenVideo,
                    Path.Combine(_tempDir, "dash_video"),
                    OnBytesProgress,
                    () =>
                    {
                        int c = Interlocked.Increment(ref completedSegments);
                        Volatile.Write(ref _percent, Math.Clamp(c * 100.0 / Math.Max(1, totalSegments), 0, 99.5));
                    },
                    ct).ConfigureAwait(false);
            }

            List<string>? audioFiles = null;
            if (chosenAudio != null)
            {
                audioFiles = await DownloadTrackSegmentsAsync(
                    chosenAudio,
                    Path.Combine(_tempDir, "dash_audio"),
                    OnBytesProgress,
                    () =>
                    {
                        int c = Interlocked.Increment(ref completedSegments);
                        Volatile.Write(ref _percent, Math.Clamp(c * 100.0 / Math.Max(1, totalSegments), 0, 99.5));
                    },
                    ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            StatusMessage?.Invoke("Muxing DASH stream...");
            Volatile.Write(ref _speedBytesPerSec, 0);
            Volatile.Write(ref _etaSeconds, 0);

            string? destDir = Path.GetDirectoryName(_outputPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            string finalTarget = _outputPath;
            bool needFfmpegMux = (chosenVideo != null && !chosenVideo.IsMp4Container) ||
                                 (chosenAudio != null && !chosenAudio.IsMp4Container);

            if (needFfmpegMux)
            {
                if (chosenVideo != null && chosenAudio != null && videoFiles != null && audioFiles != null)
                {
                    string vConcat = Path.Combine(_tempDir, chosenVideo.IsWebmContainer ? "v.webm" : "v.mp4");
                    string aConcat = Path.Combine(_tempDir, chosenAudio.IsWebmContainer ? "a.webm" : "a.m4a");
                    ConcatenateFiles(videoFiles, vConcat, ct);
                    ConcatenateFiles(audioFiles, aConcat, ct);

                    if (chosenVideo.IsWebmContainer && !finalTarget.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
                        finalTarget = Path.ChangeExtension(finalTarget, ".mkv");

                    bool muxed = await YtDlpDetector.TryMuxWithFfmpegAsync(vConcat, aConcat, finalTarget, ct).ConfigureAwait(false);
                    if (!muxed)
                        throw new IOException("FFmpeg muxing failed for non-MP4 DASH tracks.");
                }
                else if (videoFiles != null)
                {
                    ConcatenateFiles(videoFiles, finalTarget, ct);
                }
                else if (audioFiles != null)
                {
                    ConcatenateFiles(audioFiles, finalTarget, ct);
                }
            }
            else if (videoFiles != null && audioFiles != null)
            {
                string vConcat = Path.Combine(_tempDir, "dash_video.mp4");
                string aConcat = Path.Combine(_tempDir, "dash_audio.m4a");
                ConcatenateFiles(videoFiles, vConcat, ct);
                ConcatenateFiles(audioFiles, aConcat, ct);
                NativeMp4Muxer.MuxVideoAndAudio(vConcat, aConcat, finalTarget, null, ct);
            }
            else if (videoFiles != null)
            {
                string vConcat = Path.Combine(_tempDir, "dash_video.mp4");
                ConcatenateFiles(videoFiles, vConcat, ct);
                NativeMp4Muxer.RemuxSingleFile(vConcat, finalTarget, null, ct);
            }
            else if (audioFiles != null)
            {
                string aConcat = Path.Combine(_tempDir, "dash_audio.m4a");
                ConcatenateFiles(audioFiles, aConcat, ct);
                NativeMp4Muxer.RemuxSingleFile(aConcat, finalTarget, null, ct);
            }

            MarkOfTheWebHelper.TryApply(finalTarget, _mpdUrl, _headers.Referer);
            FinalPath = finalTarget;
            if (File.Exists(finalTarget))
            {
                long len = new FileInfo(finalTarget).Length;
                Interlocked.Exchange(ref _downloadedBytes, len);
                Interlocked.Exchange(ref _estimatedTotalBytes, len);
            }
            Volatile.Write(ref _percent, 100.0);
            CleanupTemp();
            return DownloadStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            if (_cancelRequested)
            {
                CleanupTemp();
                return DownloadStatus.Cancelled;
            }
            return _pauseRequested ? DownloadStatus.Paused : DownloadStatus.Cancelled;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return DownloadStatus.Failed;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    internal static DashManifestPlan ParseManifest(string mpdXml, string mpdUrl)
    {
        var plan = new DashManifestPlan();
        var doc = XDocument.Parse(mpdXml, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidDataException("Empty MPD manifest.");

        string mpdType = (string?)root.Attribute("type") ?? "static";
        plan.IsDynamic = string.Equals(mpdType, "dynamic", StringComparison.OrdinalIgnoreCase);

        double mpdDuration = ParseIsoDurationSeconds((string?)root.Attribute("mediaPresentationDuration"));
        plan.DurationSeconds = mpdDuration;

        string rootBase = ResolveBaseUrl(mpdUrl, GetChildText(root, "BaseURL"));

        var period = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Period");
        if (period == null) return plan;

        double periodDuration = ParseIsoDurationSeconds((string?)period.Attribute("duration"));
        if (periodDuration <= 0) periodDuration = mpdDuration;
        if (periodDuration > 0) plan.DurationSeconds = periodDuration;

        string periodBase = ResolveBaseUrl(rootBase, GetChildText(period, "BaseURL"));

        foreach (var aset in period.Elements().Where(e => e.Name.LocalName == "AdaptationSet"))
        {
            string asetMime = (string?)aset.Attribute("mimeType") ?? string.Empty;
            string asetContentType = (string?)aset.Attribute("contentType") ?? string.Empty;
            string asetLang = (string?)aset.Attribute("lang") ?? string.Empty;
            string asetCodecs = (string?)aset.Attribute("codecs") ?? string.Empty;
            int asetW = ParseInt((string?)aset.Attribute("width"));
            int asetH = ParseInt((string?)aset.Attribute("height"));
            bool asetDrm = HasDrmContentProtection(aset);
            if (asetDrm) plan.AnyDrmProtected = true;

            string asetBase = ResolveBaseUrl(periodBase, GetChildText(aset, "BaseURL"));
            var asetTemplate = aset.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTemplate");
            var asetList = aset.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentList");

            foreach (var rep in aset.Elements().Where(e => e.Name.LocalName == "Representation"))
            {
                string repId = (string?)rep.Attribute("id") ?? string.Empty;
                string mime = (string?)rep.Attribute("mimeType") ?? asetMime;
                string codecs = (string?)rep.Attribute("codecs") ?? asetCodecs;
                int w = ParseInt((string?)rep.Attribute("width"), asetW);
                int h = ParseInt((string?)rep.Attribute("height"), asetH);
                long bw = ParseLong((string?)rep.Attribute("bandwidth"));
                bool repDrm = asetDrm || HasDrmContentProtection(rep);
                if (repDrm) plan.AnyDrmProtected = true;

                bool isVideo = mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(asetContentType, "video", StringComparison.OrdinalIgnoreCase) ||
                               (w > 0 && h > 0);
                bool isAudio = !isVideo && (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(asetContentType, "audio", StringComparison.OrdinalIgnoreCase));
                if (!isVideo && !isAudio) continue;

                string repBase = ResolveBaseUrl(asetBase, GetChildText(rep, "BaseURL"));
                var repTemplate = rep.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTemplate") ?? asetTemplate;
                var repList = rep.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentList") ?? asetList;

                var track = new DashRepresentationPlan
                {
                    Id = repId,
                    IsVideo = isVideo,
                    IsAudio = isAudio,
                    MimeType = mime,
                    Codecs = codecs,
                    Language = asetLang,
                    Width = w,
                    Height = h,
                    Bandwidth = bw,
                    HasDrm = repDrm
                };

                if (repTemplate != null)
                {
                    PopulateFromSegmentTemplate(track, repTemplate, asetTemplate, repBase, periodDuration);
                }
                else if (repList != null)
                {
                    PopulateFromSegmentList(track, repList, repBase);
                }
                else if (!string.IsNullOrWhiteSpace(repBase) && !string.Equals(repBase, mpdUrl, StringComparison.Ordinal))
                {
                    // Single-file BaseURL representation
                    track.Segments.Add(new DashSegment { Sequence = 0, Url = repBase });
                }

                if (track.Segments.Count > 0 || repDrm)
                {
                    if (isVideo) plan.VideoTracks.Add(track);
                    else plan.AudioTracks.Add(track);
                }
            }
        }

        return plan;
    }

    private static void PopulateFromSegmentTemplate(
        DashRepresentationPlan track,
        XElement repTpl,
        XElement? asetTpl,
        string baseUrl,
        double periodDurationSec)
    {
        string? Attr(string name) => (string?)repTpl.Attribute(name) ?? (string?)asetTpl?.Attribute(name);

        string? initAttr = Attr("initialization");
        string? mediaAttr = Attr("media");
        long timescale = Math.Max(1, ParseLong(Attr("timescale"), 1));
        long startNum = ParseLong(Attr("startNumber"), 1);
        long fixedDur = ParseLong(Attr("duration"), 0);

        if (!string.IsNullOrWhiteSpace(initAttr))
        {
            string expandedInit = ExpandTemplate(initAttr, track.Id, track.Bandwidth, startNum, 0);
            track.InitSegmentUrl = ResolveUrl(baseUrl, expandedInit);
        }

        if (string.IsNullOrWhiteSpace(mediaAttr))
            return;

        var timeline = repTpl.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTimeline")
                    ?? asetTpl?.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTimeline");

        if (timeline != null)
        {
            long curTime = 0;
            long curNum = startNum;
            int seq = 0;
            var sElems = timeline.Elements().Where(e => e.Name.LocalName == "S").ToList();
            for (int si = 0; si < sElems.Count; si++)
            {
                var sEl = sElems[si];
                string? tStr = (string?)sEl.Attribute("t");
                if (!string.IsNullOrEmpty(tStr) && long.TryParse(tStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long explicitT))
                    curTime = explicitT;

                long d = ParseLong((string?)sEl.Attribute("d"), 0);
                if (d <= 0) continue;

                long r = ParseLong((string?)sEl.Attribute("r"), 0);
                long count;
                if (r < 0)
                {
                    // Repeat until next <S t="..."> or end of period
                    double endTimeTicks = periodDurationSec > 0 ? periodDurationSec * timescale : curTime + d;
                    if (si + 1 < sElems.Count &&
                        long.TryParse((string?)sElems[si + 1].Attribute("t"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long nextT))
                    {
                        endTimeTicks = nextT;
                    }
                    count = Math.Clamp((long)Math.Ceiling(Math.Max(d, endTimeTicks - curTime) / d), 1, 50_000);
                }
                else
                {
                    count = Math.Min(r + 1, 50_000);
                }

                for (long k = 0; k < count && seq < 50_000; k++)
                {
                    string segRel = ExpandTemplate(mediaAttr, track.Id, track.Bandwidth, curNum, curTime);
                    track.Segments.Add(new DashSegment { Sequence = seq++, Url = ResolveUrl(baseUrl, segRel) });
                    curTime += d;
                    curNum++;
                }
            }
        }
        else if (fixedDur > 0 && periodDurationSec > 0)
        {
            double segSec = (double)fixedDur / timescale;
            int segCount = (int)Math.Clamp(Math.Ceiling(periodDurationSec / Math.Max(0.05, segSec)), 1, 50_000);
            for (int i = 0; i < segCount; i++)
            {
                long num = startNum + i;
                long time = i * fixedDur;
                string segRel = ExpandTemplate(mediaAttr, track.Id, track.Bandwidth, num, time);
                track.Segments.Add(new DashSegment { Sequence = i, Url = ResolveUrl(baseUrl, segRel) });
            }
        }
    }

    private static void PopulateFromSegmentList(DashRepresentationPlan track, XElement segList, string baseUrl)
    {
        var initEl = segList.Elements().FirstOrDefault(e => e.Name.LocalName == "Initialization");
        string? initSrc = (string?)initEl?.Attribute("sourceURL");
        if (!string.IsNullOrWhiteSpace(initSrc))
            track.InitSegmentUrl = ResolveUrl(baseUrl, initSrc);

        int seq = 0;
        foreach (var su in segList.Elements().Where(e => e.Name.LocalName == "SegmentURL"))
        {
            string? media = (string?)su.Attribute("media");
            if (string.IsNullOrWhiteSpace(media)) continue;
            track.Segments.Add(new DashSegment { Sequence = seq++, Url = ResolveUrl(baseUrl, media) });
        }
    }

    internal static string ExpandTemplate(string template, string repId, long bandwidth, long number, long time)
    {
        string s = template.Replace("$$", "\u0001");
        s = s.Replace("$RepresentationID$", repId, StringComparison.Ordinal);
        s = s.Replace("$Bandwidth$", bandwidth.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        s = NumberTokenRegex().Replace(s, m =>
        {
            if (m.Groups[1].Success && int.TryParse(m.Groups[1].Value, out int width) && width > 0)
                return number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
            return number.ToString(CultureInfo.InvariantCulture);
        });

        s = TimeTokenRegex().Replace(s, m =>
        {
            if (m.Groups[1].Success && int.TryParse(m.Groups[1].Value, out int width) && width > 0)
                return time.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
            return time.ToString(CultureInfo.InvariantCulture);
        });

        return s.Replace("\u0001", "$");
    }

    internal static double ParseIsoDurationSeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var m = IsoDurationRegex().Match(raw.Trim());
        if (!m.Success) return 0;
        double days = m.Groups[1].Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        double hrs = m.Groups[2].Success ? double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        double mins = m.Groups[3].Success ? double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        double secs = m.Groups[4].Success ? double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
        return (days * 86400.0) + (hrs * 3600.0) + (mins * 60.0) + secs;
    }

    private static bool HasDrmContentProtection(XElement el)
    {
        foreach (var cp in el.Elements().Where(e => e.Name.LocalName == "ContentProtection"))
        {
            string scheme = ((string?)cp.Attribute("schemeIdUri") ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(scheme)) continue;
            if (scheme.Contains("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed") || // Widevine
                scheme.Contains("9a04f079-9840-4286-ab92-e65be0885f95") || // PlayReady
                scheme.Contains("94ce86fb-07ff-4f43-adb8-93d2fa968ca2") || // FairPlay
                scheme.Contains("mp4protection") ||
                scheme.Contains("drm"))
            {
                return true;
            }
        }
        return false;
    }

    private static DashRepresentationPlan? SelectVideoTrack(List<DashRepresentationPlan> tracks, string quality)
    {
        if (tracks.Count == 0) return null;
        int reqH = YtDlpDetector.ParseRequestedHeight(quality);

        // Sort highest resolution, then prefer MP4 for fast native muxing, then highest bandwidth
        var ordered = tracks
            .OrderByDescending(t => t.Height)
            .ThenByDescending(t => t.IsMp4Container ? 1 : 0)
            .ThenByDescending(t => t.Bandwidth)
            .ToList();

        if (reqH <= 0)
            return ordered[0];

        var under = ordered.FirstOrDefault(t => t.Height > 0 && t.Height <= reqH);
        return under ?? ordered.OrderBy(t => Math.Abs(t.Height - reqH)).First();
    }

    private static DashRepresentationPlan? SelectAudioTrack(List<DashRepresentationPlan> tracks, bool preferMp4)
    {
        if (tracks.Count == 0) return null;
        return tracks
            .OrderByDescending(t => (preferMp4 && t.IsMp4Container) ? 1 : 0)
            .ThenByDescending(t => t.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(t => t.Bandwidth)
            .First();
    }

    private async Task<List<string>> DownloadTrackSegmentsAsync(
        DashRepresentationPlan track,
        string dir,
        Action<int> onBytes,
        Action onSegmentDone,
        CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var orderedPaths = new List<string>();
        string manifestPath = Path.Combine(dir, CacheManifestFileName);
        var manifest = LoadCacheManifest(manifestPath);
        var entryByIndex = new Dictionary<int, HlsCacheSegmentEntry>();
        foreach (var e in manifest.Segments)
            entryByIndex[e.Index] = e;

        var manifestLock = new object();
        var manifestWriteLock = new object();

        HlsCacheManifest BuildSnapshotLocked() => new HlsCacheManifest
        {
            PlaylistIdentity = track.Id,
            InitUri = manifest.InitUri,
            InitSizeBytes = manifest.InitSizeBytes,
            Segments = new List<HlsCacheSegmentEntry>(entryByIndex.Values)
        };

        void FlushManifestOutsideLock(HlsCacheManifest snap)
        {
            lock (manifestWriteLock)
            {
                string tmp = manifestPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    File.WriteAllText(tmp, JsonSerializer.Serialize(snap, RiftJsonContext.Default.HlsCacheManifest));
                    AppSettings.MoveFileWithRetry(tmp, manifestPath);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(track.InitSegmentUrl))
        {
            string initPath = Path.Combine(dir, "init.dat");
            bool initValid = File.Exists(initPath) &&
                             new FileInfo(initPath).Length > 0 &&
                             manifest.InitSizeBytes == new FileInfo(initPath).Length &&
                             string.Equals(manifest.InitUri, track.InitSegmentUrl, StringComparison.Ordinal);

            if (initValid)
            {
                Interlocked.Add(ref _downloadedBytes, new FileInfo(initPath).Length);
            }
            else
            {
                string initTmp = initPath + ".tmp";
                long written = await FetchSegmentToFileWithRetryAsync(track.InitSegmentUrl, initTmp, onBytes, ct).ConfigureAwait(false);
                AppSettings.MoveFileWithRetry(initTmp, initPath);
                HlsCacheManifest snap;
                lock (manifestLock)
                {
                    manifest.InitUri = track.InitSegmentUrl;
                    manifest.InitSizeBytes = written;
                    snap = BuildSnapshotLocked();
                }
                FlushManifestOutsideLock(snap);
            }
            orderedPaths.Add(initPath);
        }

        string[] segPaths = new string[track.Segments.Count];
        for (int i = 0; i < track.Segments.Count; i++)
            segPaths[i] = Path.Combine(dir, $"seg_{i:D6}.dat");

        int nextIdx = -1;
        bool manifestDirty = false;
        int segmentsSinceFlush = 0;
        long lastFlushTick = Environment.TickCount64;
        int workers = (_localLimiter.IsLimited || SpeedLimiter.Global.IsLimited) ? 2 : 6;
        var tasks = new List<Task>(workers);

        for (int w = 0; w < workers; w++)
        {
            tasks.Add(Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    int idx = Interlocked.Increment(ref nextIdx);
                    if (idx >= track.Segments.Count) break;

                    string outFile = segPaths[idx];
                    var seg = track.Segments[idx];

                    bool cacheValid = false;
                    long existingLen = 0;
                    if (File.Exists(outFile))
                    {
                        existingLen = new FileInfo(outFile).Length;
                        if (existingLen > 0)
                        {
                            lock (manifestLock)
                            {
                                if (entryByIndex.TryGetValue(idx, out var entry) &&
                                    entry.Sequence == seg.Sequence &&
                                    entry.SizeBytes == existingLen &&
                                    string.Equals(entry.Uri, seg.Url, StringComparison.Ordinal))
                                {
                                    cacheValid = true;
                                }
                            }
                        }
                    }

                    if (cacheValid)
                    {
                        Interlocked.Add(ref _downloadedBytes, existingLen);
                        onSegmentDone();
                        continue;
                    }

                    string tmp = outFile + ".tmp";
                    long writtenBytes = await FetchSegmentToFileWithRetryAsync(seg.Url, tmp, onBytes, ct).ConfigureAwait(false);
                    AppSettings.MoveFileWithRetry(tmp, outFile);

                    HlsCacheManifest? flushSnap = null;
                    lock (manifestLock)
                    {
                        entryByIndex[idx] = new HlsCacheSegmentEntry
                        {
                            Index = idx,
                            Sequence = seg.Sequence,
                            Uri = seg.Url,
                            SizeBytes = writtenBytes
                        };
                        manifestDirty = true;
                        segmentsSinceFlush++;
                        long nowTick = Environment.TickCount64;
                        if (segmentsSinceFlush >= 5 && (nowTick - lastFlushTick >= 2000 || segmentsSinceFlush >= 20))
                        {
                            flushSnap = BuildSnapshotLocked();
                            segmentsSinceFlush = 0;
                            manifestDirty = false;
                            lastFlushTick = nowTick;
                        }
                    }
                    if (flushSnap != null)
                        FlushManifestOutsideLock(flushSnap);

                    onSegmentDone();
                }
            }, ct));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            HlsCacheManifest? finalSnap = null;
            lock (manifestLock)
            {
                if (manifestDirty)
                {
                    finalSnap = BuildSnapshotLocked();
                    manifestDirty = false;
                }
            }
            if (finalSnap != null)
                FlushManifestOutsideLock(finalSnap);
        }

        orderedPaths.AddRange(segPaths);
        return orderedPaths;
    }

    private async Task<long> FetchSegmentToFileWithRetryAsync(string url, string destTmpPath, Action<int>? onBytes, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var resp = await FastEngine.SendWithSafeRedirectsAsync(
                    SharedClient,
                    new Uri(url),
                    (uri, includeSensitive) => CreateRequest(uri, includeSensitive),
                    HttpCompletionOption.ResponseHeadersRead,
                    ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                if (resp.Content.Headers.ContentLength is long cl && cl > MaxSegmentBytes)
                    throw new InvalidDataException($"DASH segment Content-Length ({cl:N0}) exceeds safety limit.");

                await using var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                return await NativeHlsEngine.StreamToFileBoundedAsync(
                    st,
                    destTmpPath,
                    MaxSegmentBytes,
                    aesKey: null,
                    aesIv: null,
                    async (n, token) =>
                    {
                        await _localLimiter.ThrottleAsync(n, token).ConfigureAwait(false);
                        await SpeedLimiter.Global.ThrottleAsync(n, token).ConfigureAwait(false);
                        onBytes?.Invoke(n);
                    },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
                throw;
            }
            catch when (attempt < 4)
            {
                try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
            }
            catch
            {
                try { if (File.Exists(destTmpPath)) File.Delete(destTmpPath); } catch { }
                throw;
            }
        }
    }

    private async Task<string> FetchStringAsync(string url, CancellationToken ct)
    {
        using var resp = await FastEngine.SendWithSafeRedirectsAsync(
            SharedClient,
            new Uri(url),
            (uri, includeSensitive) => CreateRequest(uri, includeSensitive),
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] bytes = await NativeHlsEngine.ReadBoundedStreamAsync(st, MaxManifestBytes, null, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private HttpRequestMessage CreateRequest(Uri uri, bool includeSensitiveHeaders = true)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        string ua = !string.IsNullOrWhiteSpace(_headers.UserAgent) ? _headers.UserAgent! : FastEngine.DefaultUserAgent;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        string? safeReferer = FastEngine.ApplyRefererPolicy(_headers.Referer, includeSensitiveHeaders, uri);
        if (!string.IsNullOrWhiteSpace(safeReferer))
            req.Headers.TryAddWithoutValidation("Referer", safeReferer);
        if (includeSensitiveHeaders && !string.IsNullOrWhiteSpace(_headers.Cookie))
            req.Headers.TryAddWithoutValidation("Cookie", _headers.Cookie.Trim());
        if (_headers.CustomHeaders != null)
        {
            foreach (var kv in _headers.CustomHeaders)
            {
                string key = kv.Key?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key)) continue;
                if (!includeSensitiveHeaders && FastEngine.IsSensitiveHeaderName(key)) continue;
                req.Headers.TryAddWithoutValidation(key, kv.Value ?? string.Empty);
            }
        }
        return req;
    }

    private static HlsCacheManifest LoadCacheManifest(string path)
    {
        try
        {
            if (!File.Exists(path)) return new HlsCacheManifest();
            return JsonSerializer.Deserialize(File.ReadAllText(path), RiftJsonContext.Default.HlsCacheManifest) ?? new HlsCacheManifest();
        }
        catch { return new HlsCacheManifest(); }
    }

    private static string? GetChildText(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value?.Trim();

    private static string ResolveBaseUrl(string currentBase, string? childBase)
    {
        if (string.IsNullOrWhiteSpace(childBase)) return currentBase;
        return ResolveUrl(currentBase, childBase);
    }

    private static string ResolveUrl(string baseUrl, string relativeOrAbsolute)
    {
        if (Uri.TryCreate(relativeOrAbsolute, UriKind.Absolute, out var abs))
            return abs.AbsoluteUri;
        return new Uri(new Uri(baseUrl), relativeOrAbsolute).AbsoluteUri;
    }

    private static int ParseInt(string? raw, int fallback = 0) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static long ParseLong(string? raw, long fallback = 0) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : fallback;

    private static void ConcatenateFiles(IReadOnlyList<string> inputs, string outputPath, CancellationToken ct)
    {
        byte[] buf = new byte[512 * 1024];
        using var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 512 * 1024);
        foreach (string f in inputs)
        {
            ct.ThrowIfCancellationRequested();
            using var inFs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 512 * 1024);
            int n;
            while ((n = inFs.Read(buf, 0, buf.Length)) > 0)
                outFs.Write(buf, 0, n);
        }
        outFs.Flush();
    }

    private void CleanupTemp()
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
                return;
            }
            catch { Thread.Sleep(100); }
        }
    }
}
