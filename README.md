# FluxDM v14 (Pure C# Native MP4 & HLS Muxer — Zero FFmpeg Dependency)

Compact, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI, paired with a Chrome & Edge Manifest V3 extension and a built-in pure C# media muxing engine.

## What's New in v14
- **100% FFmpeg-Free Architecture:** Removed all FFmpeg downloads and external muxing dependencies completely. No more ~90 MB background FFmpeg setup wait on your first video download.
- **Pure C# Native MP4 & fMP4 Muxer (`Engine/Media/NativeMp4Muxer.cs`):** Parses both standard ISO BMFF MP4 (`moov`/`stbl`) and Fragmented MP4 (`moov`/`mvex` + `moof`/`mdat`) streams and writes fast-start (`moov` before `mdat`), 64-bit safe (`stco`/`co64`), ~0.5s interleaved MP4 files preserving codec descriptors (`avc1`, `hvc1`, `vp09`, `av01`, `mp4a`, `Opus`) losslessly.
- **Pure C# MPEG-TS to MP4 Remuxer (`Engine/Media/NativeTsToMp4Remuxer.cs`):** Demuxes 188-byte MPEG-TS packets (PAT/PMT/PES), converts H.264 Annex-B video to MP4 AVCC (with Exp-Golomb SPS dimension parsing) and ADTS AAC audio to raw AAC + `esds`, and outputs a clean seekable `.mp4`.
- **Pure C# Native HLS Engine (`Engine/Media/NativeHlsEngine.cs`):** Downloads `.m3u8` HLS master/media playlists directly with zero `yt-dlp` and zero FFmpeg, supporting quality selection, separate audio renditions, `#EXT-X-MAP` fMP4 init segments, native `.NET` AES-128-CBC decryption (`#EXT-X-KEY`), concurrent segment workers, `SpeedLimiter`, and pause/resume.
