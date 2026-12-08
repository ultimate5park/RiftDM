using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace FluxDM.Engine.Media;

/// <summary>
/// Pure C# MPEG-TS (.ts) to MP4 remuxer for HLS streams (zero FFmpeg dependency).
/// Demuxes 188-byte MPEG-TS packets (PAT/PMT/PES), converts H.264 Annex-B video to MP4 AVCC
/// and ADTS AAC audio to raw AAC + esds, then writes a fast-start MP4 via NativeMp4Muxer.
/// </summary>
public static class NativeTsToMp4Remuxer
{
    private const int TsPacketSize = 188;
    private static readonly int[] AacSampleRates =
    {
        96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350
    };

    public static bool IsMpegTsFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < TsPacketSize * 2) return false;
            byte[] buf = new byte[TsPacketSize * 2];
            if (fs.Read(buf, 0, buf.Length) < buf.Length) return false;
            return buf[0] == 0x47 && buf[TsPacketSize] == 0x47;
        }
        catch
        {
            return false;
        }
    }

    public static void RemuxFilesToMp4(
        IReadOnlyList<string> tsFiles,
        string outputMp4Path,
        string tempWorkDir,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(tempWorkDir);
        string vRawPath = Path.Combine(tempWorkDir, "es_video.raw");
        string aRawPath = Path.Combine(tempWorkDir, "es_audio.raw");

        try
        {
            using var vRaw = new FileStream(vRawPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 512 * 1024);
            using var aRaw = new FileStream(aRawPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 256 * 1024);

            var parser = new TsDemuxState(vRaw, aRaw);

            for (int fi = 0; fi < tsFiles.Count; fi++)
            {
                ct.ThrowIfCancellationRequested();
                using var fs = new FileStream(tsFiles[fi], FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024);
                parser.FeedStream(fs, ct);
                onProgress?.Invoke(0.5 * (fi + 1) / Math.Max(1, tsFiles.Count));
            }

            parser.FlushAll();
            vRaw.Flush();
            aRaw.Flush();

            var tracks = parser.BuildMuxTracks();
            if (tracks.Count == 0)
                throw new InvalidDataException("No supported H.264 video or AAC audio tracks found in MPEG-TS stream.");

            NativeMp4Muxer.WriteMuxedMp4(
                tracks,
                outputMp4Path,
                p => onProgress?.Invoke(0.5 + 0.5 * p),
                ct);
        }
        finally
        {
            try { if (File.Exists(vRawPath)) File.Delete(vRawPath); } catch { }
            try { if (File.Exists(aRawPath)) File.Delete(aRawPath); } catch { }
        }
    }

    // =========================================================================
    // MPEG-TS DEMUXER STATE
    // =========================================================================

    private readonly record struct RawVideoFrame(long Offset, int Size, long Pts90k, long Dts90k, bool IsSync);
    private readonly record struct RawAudioFrame(long Offset, int Size, long Pts90k);

    private sealed class TsDemuxState
    {
        private readonly FileStream _vOut;
        private readonly FileStream _aOut;

        private int _pmtPid = -1;
        private int _videoPid = -1;
        private int _audioPid = -1;

        private readonly MemoryStream _videoPesBuf = new(128 * 1024);
        private readonly MemoryStream _audioPesBuf = new(32 * 1024);
        private bool _videoPesActive;
        private bool _audioPesActive;

        private byte[]? _sps;
        private byte[]? _pps;
        private int _videoWidth = 1280;
        private int _videoHeight = 720;

        private int _aacSampleRate = 48000;
        private int _aacFreqIdx = 3;
        private int _aacProfile = 2; // AAC-LC
        private int _aacChannels = 2;
        private bool _aacConfigDetected;

        private long _lastPtsUnwrapV = -1;
        private long _lastDtsUnwrapV = -1;
        private long _lastPtsUnwrapA = -1;

        private readonly List<RawVideoFrame> _videoFrames = new();
        private readonly List<RawAudioFrame> _audioFrames = new();

        public TsDemuxState(FileStream vOut, FileStream aOut)
        {
            _vOut = vOut;
            _aOut = aOut;
        }

        public void FeedStream(Stream tsStream, CancellationToken ct)
        {
            byte[] buf = new byte[TsPacketSize * 256];
            int buffered = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = tsStream.Read(buf, buffered, buf.Length - buffered);
                if (n <= 0) break;
                buffered += n;

                int offset = 0;
                while (offset + TsPacketSize <= buffered)
                {
                    if (buf[offset] != 0x47)
                    {
                        offset++;
                        continue;
                    }

                    ProcessPacket(buf.AsSpan(offset, TsPacketSize));
                    offset += TsPacketSize;
                }

                int leftover = buffered - offset;
                if (leftover > 0 && offset > 0)
                    Buffer.BlockCopy(buf, offset, buf, 0, leftover);
                buffered = leftover;
            }
        }

        public void FlushAll()
        {
            if (_videoPesActive && _videoPesBuf.Length > 0)
            {
                ProcessCompletedVideoPes(_videoPesBuf.GetBuffer().AsSpan(0, (int)_videoPesBuf.Length));
                _videoPesBuf.SetLength(0);
                _videoPesActive = false;
            }
            if (_audioPesActive && _audioPesBuf.Length > 0)
            {
                ProcessCompletedAudioPes(_audioPesBuf.GetBuffer().AsSpan(0, (int)_audioPesBuf.Length));
                _audioPesBuf.SetLength(0);
                _audioPesActive = false;
            }
        }

        private void ProcessPacket(ReadOnlySpan<byte> pkt)
        {
            bool pusi = (pkt[1] & 0x40) != 0;
            int pid = ((pkt[1] & 0x1F) << 8) | pkt[2];
            int afc = (pkt[3] >> 4) & 0x03;

            if ((afc & 0x01) == 0) return; // no payload

            int pos = 4;
            if ((afc & 0x02) != 0)
            {
                int adaptLen = pkt[4];
                pos = 5 + adaptLen;
            }
            if (pos >= TsPacketSize) return;

            var payload = pkt[pos..];

            if (pid == 0x0000)
            {
                ParsePat(payload, pusi);
                return;
            }

            if (pid == _pmtPid)
            {
                ParsePmt(payload, pusi);
                return;
            }

            if (pid == _videoPid && _videoPid >= 0)
            {
                if (pusi)
                {
                    if (_videoPesActive && _videoPesBuf.Length > 0)
                        ProcessCompletedVideoPes(_videoPesBuf.GetBuffer().AsSpan(0, (int)_videoPesBuf.Length));
                    _videoPesBuf.SetLength(0);
                    _videoPesActive = true;
                }
                if (_videoPesActive)
                    _videoPesBuf.Write(payload);
            }
            else if (pid == _audioPid && _audioPid >= 0)
            {
                if (pusi)
                {
                    if (_audioPesActive && _audioPesBuf.Length > 0)
                        ProcessCompletedAudioPes(_audioPesBuf.GetBuffer().AsSpan(0, (int)_audioPesBuf.Length));
                    _audioPesBuf.SetLength(0);
                    _audioPesActive = true;
                }
                if (_audioPesActive)
                    _audioPesBuf.Write(payload);
            }
        }

        private void ParsePat(ReadOnlySpan<byte> payload, bool pusi)
        {
            int pos = 0;
            if (pusi)
            {
                if (payload.Length < 1) return;
                pos = 1 + payload[0];
            }
            if (pos + 8 > payload.Length) return;
            if (payload[pos] != 0x00) return; // PAT table_id

            int secLen = ((payload[pos + 1] & 0x0F) << 8) | payload[pos + 2];
            int end = Math.Min(payload.Length, pos + 3 + secLen - 4);
            int cur = pos + 8;

            while (cur + 4 <= end)
            {
                ushort progNum = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(cur, 2));
                int pid = ((payload[cur + 2] & 0x1F) << 8) | payload[cur + 3];
                if (progNum != 0)
                {
                    _pmtPid = pid;
                    return;
                }
                cur += 4;
            }
        }

        private void ParsePmt(ReadOnlySpan<byte> payload, bool pusi)
        {
            int pos = 0;
            if (pusi)
            {
                if (payload.Length < 1) return;
                pos = 1 + payload[0];
            }
            if (pos + 12 > payload.Length) return;
            if (payload[pos] != 0x02) return; // PMT table_id

            int secLen = ((payload[pos + 1] & 0x0F) << 8) | payload[pos + 2];
            int progInfoLen = ((payload[pos + 10] & 0x0F) << 8) | payload[pos + 11];
            int end = Math.Min(payload.Length, pos + 3 + secLen - 4);
            int cur = pos + 12 + progInfoLen;

            while (cur + 5 <= end)
            {
                byte streamType = payload[cur];
                int esPid = ((payload[cur + 1] & 0x1F) << 8) | payload[cur + 2];
                int esInfoLen = ((payload[cur + 3] & 0x0F) << 8) | payload[cur + 4];

                if (streamType == 0x1B && _videoPid < 0) // H.264 / AVC
                    _videoPid = esPid;
                else if (streamType == 0x0F && _audioPid < 0) // AAC ADTS
                    _audioPid = esPid;

                cur += 5 + esInfoLen;
            }
        }

        private static bool ParsePesHeader(ReadOnlySpan<byte> pes, out int dataOffset, out long pts, out long dts)
        {
            dataOffset = 0;
            pts = -1;
            dts = -1;
            if (pes.Length < 9) return false;
            if (pes[0] != 0x00 || pes[1] != 0x00 || pes[2] != 0x01) return false;

            byte ptsDtsFlags = (byte)((pes[7] >> 6) & 0x03);
            int hdrLen = pes[8];
            dataOffset = 9 + hdrLen;
            if (dataOffset > pes.Length) return false;

            if ((ptsDtsFlags & 0x02) != 0 && pes.Length >= 14)
            {
                pts = ReadTs33(pes.Slice(9, 5));
                if ((ptsDtsFlags & 0x01) != 0 && pes.Length >= 19)
                    dts = ReadTs33(pes.Slice(14, 5));
                else
                    dts = pts;
            }

            return true;
        }

        private static long ReadTs33(ReadOnlySpan<byte> b)
        {
            long v = ((long)(b[0] & 0x0E) << 29)
                   | ((long)b[1] << 22)
                   | ((long)(b[2] & 0xFE) << 14)
                   | ((long)b[3] << 7)
                   | ((long)(b[4] >> 1));
            return v;
        }

        private static long Unwrap90k(long raw, ref long last)
        {
            if (raw < 0) return last >= 0 ? last : 0;
            const long wrap = 1L << 33;
            if (last < 0)
            {
                last = raw;
                return raw;
            }
            long delta = raw - (last % wrap);
            if (delta < -(wrap / 2)) raw += wrap * ((last / wrap) + 1);
            else if (delta > (wrap / 2) && last >= wrap) raw += wrap * ((last / wrap) - 1);
            else raw += wrap * (last / wrap);
            last = raw;
            return raw;
        }

        private void ProcessCompletedVideoPes(ReadOnlySpan<byte> pes)
        {
            if (!ParsePesHeader(pes, out int dataOff, out long rawPts, out long rawDts))
                return;

            long pts = Unwrap90k(rawPts, ref _lastPtsUnwrapV);
            long dts = rawDts >= 0 ? Unwrap90k(rawDts, ref _lastDtsUnwrapV) : pts;

            var es = pes[dataOff..];
            var nalus = SplitAnnexBNalus(es);
            if (nalus.Count == 0) return;

            long frameOffset = _vOut.Position;
            int frameBytes = 0;
            bool isSync = false;
            Span<byte> lenPrefix = stackalloc byte[4];

            foreach (var (start, length) in nalus)
            {
                if (length <= 0) continue;
                var nalu = es.Slice(start, length);
                int nalType = nalu[0] & 0x1F;

                if (nalType == 7) // SPS
                {
                    if (_sps == null)
                    {
                        _sps = nalu.ToArray();
                        if (TryParseSpsDimensions(_sps, out int w, out int h) && w > 0 && h > 0)
                        {
                            _videoWidth = w;
                            _videoHeight = h;
                        }
                    }
                    continue;
                }
                if (nalType == 8) // PPS
                {
                    _pps ??= nalu.ToArray();
                    continue;
                }
                if (nalType == 9 || nalType == 12) // AUD or Filler
                    continue;

                if (nalType == 5) // IDR keyframe
                    isSync = true;

                BinaryPrimitives.WriteUInt32BigEndian(lenPrefix, (uint)length);
                _vOut.Write(lenPrefix);
                _vOut.Write(nalu);
                frameBytes += 4 + length;
            }

            if (frameBytes > 0)
            {
                _videoFrames.Add(new RawVideoFrame(frameOffset, frameBytes, pts, dts, isSync));
            }
        }

        private void ProcessCompletedAudioPes(ReadOnlySpan<byte> pes)
        {
            if (!ParsePesHeader(pes, out int dataOff, out long rawPts, out _))
                return;

            long basePts = Unwrap90k(rawPts, ref _lastPtsUnwrapA);
            var es = pes[dataOff..];
            int pos = 0;
            int frameInPes = 0;

            while (pos + 7 <= es.Length)
            {
                if (es[pos] != 0xFF || (es[pos + 1] & 0xF0) != 0xF0)
                {
                    pos++;
                    continue;
                }

                bool noCrc = (es[pos + 1] & 0x01) != 0;
                int profileMinus1 = (es[pos + 2] >> 6) & 0x03;
                int freqIdx = (es[pos + 2] >> 2) & 0x0F;
                int chCfg = ((es[pos + 2] & 0x01) << 2) | ((es[pos + 3] >> 6) & 0x03);
                int frameLen = ((es[pos + 3] & 0x03) << 11) | (es[pos + 4] << 3) | ((es[pos + 5] >> 5) & 0x07);
                int headerLen = noCrc ? 7 : 9;

                if (frameLen < headerLen || pos + frameLen > es.Length)
                    break;

                if (!_aacConfigDetected && freqIdx < AacSampleRates.Length)
                {
                    _aacProfile = profileMinus1 + 1;
                    _aacFreqIdx = freqIdx;
                    _aacSampleRate = AacSampleRates[freqIdx];
                    _aacChannels = chCfg > 0 ? chCfg : 2;
                    _aacConfigDetected = true;
                }

                int payloadLen = frameLen - headerLen;
                if (payloadLen > 0)
                {
                    long rawOffset = _aOut.Position;
                    _aOut.Write(es.Slice(pos + headerLen, payloadLen));
                    long approxPts = basePts + (long)frameInPes * 1024L * 90000L / Math.Max(1, _aacSampleRate);
                    _audioFrames.Add(new RawAudioFrame(rawOffset, payloadLen, approxPts));
                    frameInPes++;
                }

                pos += frameLen;
            }
        }

        public List<MuxTrack> BuildMuxTracks()
        {
            var tracks = new List<MuxTrack>();

            if (_videoFrames.Count > 0 && _sps != null && _pps != null)
            {
                var vt = new MuxTrack
                {
                    HandlerType = "vide",
                    Timescale = 90000,
                    WidthFixed = (uint)_videoWidth << 16,
                    HeightFixed = (uint)_videoHeight << 16,
                    RawStsdPayload = BuildAvc1StsdPayload(_videoWidth, _videoHeight, _sps, _pps),
                    SourceStream = _vOut
                };

                // Compute typical frame duration from consecutive DTS deltas
                uint defaultDur = 3000; // 30 fps @ 90 kHz
                for (int i = 0; i + 1 < _videoFrames.Count; i++)
                {
                    long delta = _videoFrames[i + 1].Dts90k - _videoFrames[i].Dts90k;
                    if (delta is > 500 and < 15000)
                    {
                        defaultDur = (uint)delta;
                        break;
                    }
                }

                for (int i = 0; i < _videoFrames.Count; i++)
                {
                    var f = _videoFrames[i];
                    uint dur = defaultDur;
                    if (i + 1 < _videoFrames.Count)
                    {
                        long delta = _videoFrames[i + 1].Dts90k - f.Dts90k;
                        if (delta is > 0 and < 90000) dur = (uint)delta;
                    }
                    int cto = (int)Math.Clamp(f.Pts90k - f.Dts90k, -90000, 90000);
                    vt.Samples.Add(new MuxSample(f.Offset, f.Size, dur, cto, f.IsSync));
                }

                tracks.Add(vt);
            }

            if (_audioFrames.Count > 0 && _aacConfigDetected)
            {
                var at = new MuxTrack
                {
                    HandlerType = "soun",
                    Timescale = (uint)_aacSampleRate,
                    VolumeFixed = 0x0100,
                    RawStsdPayload = BuildMp4aStsdPayload(_aacProfile, _aacFreqIdx, _aacChannels, _aacSampleRate),
                    SourceStream = _aOut
                };

                foreach (var af in _audioFrames)
                {
                    at.Samples.Add(new MuxSample(af.Offset, af.Size, 1024, 0, true));
                }

                tracks.Add(at);
            }

            return tracks;
        }

        private static List<(int Start, int Length)> SplitAnnexBNalus(ReadOnlySpan<byte> data)
        {
            var result = new List<(int, int)>();
            int n = data.Length;
            int i = 0;
            int curStart = -1;

            while (i + 2 < n)
            {
                int scLen = 0;
                if (data[i] == 0x00 && data[i + 1] == 0x00)
                {
                    if (data[i + 2] == 0x01) scLen = 3;
                    else if (i + 3 < n && data[i + 2] == 0x00 && data[i + 3] == 0x01) scLen = 4;
                }

                if (scLen > 0)
                {
                    if (curStart >= 0 && i > curStart)
                        result.Add((curStart, i - curStart));
                    i += scLen;
                    curStart = i;
                }
                else
                {
                    i++;
                }
            }

            if (curStart >= 0 && curStart < n)
                result.Add((curStart, n - curStart));

            return result;
        }

        private static byte[] BuildAvc1StsdPayload(int width, int height, byte[] sps, byte[] pps)
        {
            // Build avcC box
            using var avccMs = new MemoryStream(16 + sps.Length + pps.Length);
            avccMs.WriteByte(1); // configurationVersion
            avccMs.WriteByte(sps.Length > 1 ? sps[1] : (byte)0x64);
            avccMs.WriteByte(sps.Length > 2 ? sps[2] : (byte)0x00);
            avccMs.WriteByte(sps.Length > 3 ? sps[3] : (byte)0x28);
            avccMs.WriteByte(0xFF); // 4-byte length prefix
            avccMs.WriteByte(0xE1); // 1 SPS
            NativeMp4Muxer.WriteU16(avccMs, (ushort)sps.Length);
            avccMs.Write(sps, 0, sps.Length);
            avccMs.WriteByte(1);    // 1 PPS
            NativeMp4Muxer.WriteU16(avccMs, (ushort)pps.Length);
            avccMs.Write(pps, 0, pps.Length);
            byte[] avccBox = NativeMp4Muxer.WrapBox("avcC", avccMs.ToArray());

            using var avc1Ms = new MemoryStream(128 + avccBox.Length);
            NativeMp4Muxer.WriteZeros(avc1Ms, 6);
            NativeMp4Muxer.WriteU16(avc1Ms, 1); // data_reference_index
            NativeMp4Muxer.WriteZeros(avc1Ms, 16);
            NativeMp4Muxer.WriteU16(avc1Ms, (ushort)width);
            NativeMp4Muxer.WriteU16(avc1Ms, (ushort)height);
            NativeMp4Muxer.WriteU32(avc1Ms, 0x00480000);
            NativeMp4Muxer.WriteU32(avc1Ms, 0x00480000);
            NativeMp4Muxer.WriteU32(avc1Ms, 0);
            NativeMp4Muxer.WriteU16(avc1Ms, 1); // frame_count
            NativeMp4Muxer.WriteZeros(avc1Ms, 32);
            NativeMp4Muxer.WriteU16(avc1Ms, 0x0018);
            NativeMp4Muxer.WriteU16(avc1Ms, 0xFFFF);
            avc1Ms.Write(avccBox, 0, avccBox.Length);
            byte[] avc1Box = NativeMp4Muxer.WrapBox("avc1", avc1Ms.ToArray());

            using var stsdMs = new MemoryStream(8 + avc1Box.Length);
            NativeMp4Muxer.WriteZeros(stsdMs, 4);
            NativeMp4Muxer.WriteU32(stsdMs, 1);
            stsdMs.Write(avc1Box, 0, avc1Box.Length);
            return stsdMs.ToArray();
        }

        private static byte[] BuildMp4aStsdPayload(int audioObjectType, int freqIdx, int channels, int sampleRate)
        {
            ushort ascVal = (ushort)(((audioObjectType & 0x1F) << 11) | ((freqIdx & 0x0F) << 7) | ((channels & 0x0F) << 3));
            byte[] asc = { (byte)(ascVal >> 8), (byte)(ascVal & 0xFF) };

            using var esdsMs = new MemoryStream(48);
            NativeMp4Muxer.WriteZeros(esdsMs, 4); // FullBox version + flags
            esdsMs.WriteByte(0x03);               // ES_DescrTag
            esdsMs.WriteByte((byte)(23 + asc.Length));
            NativeMp4Muxer.WriteU16(esdsMs, 1);   // ES_ID
            esdsMs.WriteByte(0x00);               // flags

            esdsMs.WriteByte(0x04);               // DecoderConfigDescrTag
            esdsMs.WriteByte((byte)(15 + asc.Length));
            esdsMs.WriteByte(0x40);               // MPEG-4 Audio
            esdsMs.WriteByte(0x15);               // AudioStream
            esdsMs.WriteByte(0); esdsMs.WriteByte(0); esdsMs.WriteByte(0); // bufferSizeDB
            NativeMp4Muxer.WriteU32(esdsMs, 128000);
            NativeMp4Muxer.WriteU32(esdsMs, 128000);

            esdsMs.WriteByte(0x05);               // DecSpecificInfoTag
            esdsMs.WriteByte((byte)asc.Length);
            esdsMs.Write(asc, 0, asc.Length);

            esdsMs.WriteByte(0x06);               // SLConfigDescrTag
            esdsMs.WriteByte(1);
            esdsMs.WriteByte(0x02);
            byte[] esdsBox = NativeMp4Muxer.WrapBox("esds", esdsMs.ToArray());

            using var mp4aMs = new MemoryStream(64 + esdsBox.Length);
            NativeMp4Muxer.WriteZeros(mp4aMs, 6);
            NativeMp4Muxer.WriteU16(mp4aMs, 1); // data_reference_index
            NativeMp4Muxer.WriteZeros(mp4aMs, 8);
            NativeMp4Muxer.WriteU16(mp4aMs, (ushort)channels);
            NativeMp4Muxer.WriteU16(mp4aMs, 16);
            NativeMp4Muxer.WriteU16(mp4aMs, 0);
            NativeMp4Muxer.WriteU16(mp4aMs, 0);
            NativeMp4Muxer.WriteU32(mp4aMs, (uint)sampleRate << 16);
            mp4aMs.Write(esdsBox, 0, esdsBox.Length);
            byte[] mp4aBox = NativeMp4Muxer.WrapBox("mp4a", mp4aMs.ToArray());

            using var stsdMs = new MemoryStream(8 + mp4aBox.Length);
            NativeMp4Muxer.WriteZeros(stsdMs, 4);
            NativeMp4Muxer.WriteU32(stsdMs, 1);
            stsdMs.Write(mp4aBox, 0, mp4aBox.Length);
            return stsdMs.ToArray();
        }

        // Minimal H.264 SPS Exp-Golomb parser for exact video width & height
        private static bool TryParseSpsDimensions(byte[] sps, out int width, out int height)
        {
            width = 0; height = 0;
            try
            {
                // Strip emulation prevention bytes (0x00 0x00 0x03 -> 0x00 0x00)
                var rbsp = new List<byte>(sps.Length);
                for (int i = 1; i < sps.Length; i++)
                {
                    if (i >= 3 && sps[i] == 0x03 && sps[i - 1] == 0x00 && sps[i - 2] == 0x00)
                        continue;
                    rbsp.Add(sps[i]);
                }

                var br = new BitReader(rbsp.ToArray());
                int profileIdc = (int)br.ReadBits(8);
                br.ReadBits(8); // constraints
                br.ReadBits(8); // level_idc
                br.ReadUe();    // seq_parameter_set_id

                int chromaFormatIdc = 1;
                if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
                {
                    chromaFormatIdc = (int)br.ReadUe();
                    if (chromaFormatIdc == 3) br.ReadBits(1);
                    br.ReadUe(); // bit_depth_luma_minus8
                    br.ReadUe(); // bit_depth_chroma_minus8
                    br.ReadBits(1); // qpprime_y_zero_transform_bypass_flag
                    if (br.ReadBits(1) == 1) // seq_scaling_matrix_present_flag
                    {
                        int cnt = chromaFormatIdc != 3 ? 8 : 12;
                        for (int i = 0; i < cnt; i++)
                        {
                            if (br.ReadBits(1) == 1)
                            {
                                int sz = i < 6 ? 16 : 64;
                                int lastScale = 8, nextScale = 8;
                                for (int j = 0; j < sz; j++)
                                {
                                    if (nextScale != 0)
                                        nextScale = (lastScale + br.ReadSe() + 256) % 256;
                                    lastScale = nextScale == 0 ? lastScale : nextScale;
                                }
                            }
                        }
                    }
                }

                br.ReadUe(); // log2_max_frame_num_minus4
                int pocType = (int)br.ReadUe();
                if (pocType == 0)
                {
                    br.ReadUe();
                }
                else if (pocType == 1)
                {
                    br.ReadBits(1);
                    br.ReadSe();
                    br.ReadSe();
                    uint numRef = br.ReadUe();
                    for (uint i = 0; i < numRef; i++) br.ReadSe();
                }

                br.ReadUe();    // max_num_ref_frames
                br.ReadBits(1); // gaps_in_frame_num_value_allowed_flag
                int picWidthMbs = (int)br.ReadUe() + 1;
                int picHeightMapUnits = (int)br.ReadUe() + 1;
                int frameMbsOnly = (int)br.ReadBits(1);
                if (frameMbsOnly == 0) br.ReadBits(1);
                br.ReadBits(1); // direct_8x8_inference_flag

                int cropL = 0, cropR = 0, cropT = 0, cropB = 0;
                if (br.ReadBits(1) == 1)
                {
                    cropL = (int)br.ReadUe();
                    cropR = (int)br.ReadUe();
                    cropT = (int)br.ReadUe();
                    cropB = (int)br.ReadUe();
                }

                int subW = (chromaFormatIdc is 1 or 2) ? 2 : 1;
                int subH = chromaFormatIdc == 1 ? 2 : 1;
                int cropUnitX = chromaFormatIdc == 0 ? 1 : subW;
                int cropUnitY = (chromaFormatIdc == 0 ? 1 : subH) * (2 - frameMbsOnly);

                width = picWidthMbs * 16 - (cropL + cropR) * cropUnitX;
                height = (2 - frameMbsOnly) * picHeightMapUnits * 16 - (cropT + cropB) * cropUnitY;
                return width > 0 && height > 0;
            }
            catch
            {
                return false;
            }
        }

        private ref struct BitReader
        {
            private readonly byte[] _data;
            private int _bitPos;

            public BitReader(byte[] data)
            {
                _data = data;
                _bitPos = 0;
            }

            public uint ReadBits(int count)
            {
                uint val = 0;
                for (int i = 0; i < count; i++)
                {
                    int byteIdx = _bitPos >> 3;
                    int bitIdx = 7 - (_bitPos & 7);
                    val = (val << 1) | (uint)((_data[byteIdx] >> bitIdx) & 1);
                    _bitPos++;
                }
                return val;
            }

            public uint ReadUe()
            {
                int zeros = 0;
                while (ReadBits(1) == 0 && zeros < 32) zeros++;
                if (zeros == 0) return 0;
                return ((1u << zeros) - 1u) + ReadBits(zeros);
            }

            public int ReadSe()
            {
                uint ue = ReadUe();
                int sign = (ue & 1) == 1 ? 1 : -1;
                return sign * (int)((ue + 1) >> 1);
            }
        }
    }
}
