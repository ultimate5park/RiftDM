using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace RiftDM.Engine.Media;

internal readonly record struct MuxSample(
    long Offset,
    int Size,
    uint Duration,
    int CompositionOffset,
    bool IsSync);

internal sealed class MuxTrack
{
    public uint SourceTrackId { get; set; }
    public string HandlerType { get; set; } = "vide"; // "vide" or "soun"
    public uint Timescale { get; set; } = 90000;
    public uint WidthFixed { get; set; }              // 16.16 fixed-point
    public uint HeightFixed { get; set; }             // 16.16 fixed-point
    public ushort VolumeFixed { get; set; }           // 8.8 fixed-point (0x0100 for audio)
    public ushort Language { get; set; } = 0x55C4;    // "und"
    public byte[] RawStsdPayload { get; set; } = Array.Empty<byte>();
    public List<MuxSample> Samples { get; } = new();
    public Stream? SourceStream { get; set; }

    // fMP4 defaults from mvex/trex
    public uint DefaultSampleDuration { get; set; }
    public uint DefaultSampleSize { get; set; }
    public uint DefaultSampleFlags { get; set; }

    public ulong TotalDurationTicks
    {
        get
        {
            ulong total = 0;
            for (int i = 0; i < Samples.Count; i++)
                total += Samples[i].Duration;
            return total;
        }
    }
}

/// <summary>
/// Pure C# ISO BMFF / MP4 & fMP4 lossless muxer (100% Native AOT compatible, zero FFmpeg dependency).
/// Parses both standard MP4 (moov/stbl) and fragmented MP4 (moov/mvex + moof/mdat) inputs and writes
/// a fast-start (moov before mdat), 64-bit safe (stco/co64), interleaved MP4 file preserving all codec
/// descriptors (H.264/avc1, H.265/hvc1, VP9/vp09, AV1/av01, AAC/mp4a, Opus) verbatim.
/// </summary>
public static class NativeMp4Muxer
{
    private const uint MovieTimescale = 1000;

    /// <summary>
    /// Combines a video-only MP4/fMP4 file and an audio-only M4A/MP4/fMP4 file into a single playable MP4.
    /// </summary>
    public static void MuxVideoAndAudio(
        string videoPath,
        string audioPath,
        string outputPath,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        using var vStream = new FileStream(videoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024);
        using var aStream = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024);

        var videoTracks = ParseMp4Tracks(vStream);
        var audioTracks = ParseMp4Tracks(aStream);

        MuxTrack? vTrack = videoTracks.Find(t => t.HandlerType == "vide" && t.Samples.Count > 0);
        MuxTrack? aTrack = audioTracks.Find(t => t.HandlerType == "soun" && t.Samples.Count > 0);

        if (vTrack == null && aTrack == null)
            throw new InvalidDataException("No readable video or audio tracks found in MP4 inputs.");

        var tracks = new List<MuxTrack>(2);
        if (vTrack != null) tracks.Add(vTrack);
        if (aTrack != null) tracks.Add(aTrack);

        WriteMuxedMp4(tracks, outputPath, onProgress, ct);
    }

    /// <summary>
    /// Remuxes a single MP4 or concatenated fMP4 file (e.g., HLS fMP4) into a clean fast-start seekable MP4.
    /// </summary>
    public static void RemuxSingleFile(
        string inputPath,
        string outputPath,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        using var stream = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024);
        var parsed = ParseMp4Tracks(stream);
        var tracks = parsed.FindAll(t => (t.HandlerType == "vide" || t.HandlerType == "soun") && t.Samples.Count > 0);

        if (tracks.Count == 0)
            throw new InvalidDataException("No playable video or audio tracks found in MP4 stream.");

        WriteMuxedMp4(tracks, outputPath, onProgress, ct);
    }

    /// <summary>
    /// Quick check whether a file starts with a valid ISO BMFF box (ftyp, styp, moov, moof).
    /// </summary>
    public static bool IsIsoBmffFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 12) return false;
            byte[] head = new byte[12];
            if (fs.Read(head, 0, 12) < 12) return false;
            string fourcc = Encoding.ASCII.GetString(head, 4, 4);
            return fourcc is "ftyp" or "styp" or "moov" or "moof" or "free" or "mdat";
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // ISO BMFF / fMP4 PARSER
    // =========================================================================

    private readonly record struct BoxHeader(string Type, long Start, long PayloadStart, long End);

    internal static List<MuxTrack> ParseMp4Tracks(Stream stream)
    {
        var tracks = new List<MuxTrack>();
        var trackById = new Dictionary<uint, MuxTrack>();
        var trexDefaults = new Dictionary<uint, (uint Dur, uint Size, uint Flags)>();

        long len = stream.Length;

        // First pass: walk top-level boxes in order (supports moov anywhere, plus moof+mdat fragments)
        var topBoxes = ReadChildBoxes(stream, 0, len);

        // Parse moov first so track metadata and trex defaults exist before parsing moof fragments
        foreach (var box in topBoxes)
        {
            if (box.Type == "moov")
            {
                ParseMoov(stream, box, tracks, trackById, trexDefaults);
            }
        }

        // Apply trex defaults to tracks
        foreach (var kv in trexDefaults)
        {
            if (trackById.TryGetValue(kv.Key, out var tr))
            {
                tr.DefaultSampleDuration = kv.Value.Dur;
                tr.DefaultSampleSize = kv.Value.Size;
                tr.DefaultSampleFlags = kv.Value.Flags;
            }
        }

        // Parse any moof + mdat pairs (fragmented MP4 / DASH / HLS fMP4)
        for (int i = 0; i < topBoxes.Count; i++)
        {
            var box = topBoxes[i];
            if (box.Type != "moof") continue;

            long nextMdatPayload = -1;
            for (int j = i + 1; j < topBoxes.Count; j++)
            {
                if (topBoxes[j].Type == "mdat")
                {
                    nextMdatPayload = topBoxes[j].PayloadStart;
                    break;
                }
                if (topBoxes[j].Type == "moof") break;
            }

            ParseMoof(stream, box, nextMdatPayload, trackById);
        }

        return tracks;
    }

    private static List<BoxHeader> ReadChildBoxes(Stream s, long start, long end)
    {
        var list = new List<BoxHeader>();
        byte[] hdr = new byte[16];
        long pos = start;

        while (pos + 8 <= end)
        {
            s.Position = pos;
            if (!ReadExact(s, hdr, 8)) break;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            string type = Encoding.ASCII.GetString(hdr, 4, 4);
            long boxSize;
            long headerLen = 8;

            if (size32 == 1)
            {
                if (pos + 16 > end || !ReadExact(s, hdr.AsSpan(8, 8))) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8, 8));
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                boxSize = end - pos;
            }
            else
            {
                boxSize = size32;
            }

            if (boxSize < headerLen || pos + boxSize > end)
                break;

            list.Add(new BoxHeader(type, pos, pos + headerLen, pos + boxSize));
            pos += boxSize;
        }

        return list;
    }

    private static void ParseMoov(
        Stream s,
        BoxHeader moov,
        List<MuxTrack> tracks,
        Dictionary<uint, MuxTrack> trackById,
        Dictionary<uint, (uint Dur, uint Size, uint Flags)> trexDefaults)
    {
        foreach (var child in ReadChildBoxes(s, moov.PayloadStart, moov.End))
        {
            if (child.Type == "trak")
            {
                var tr = ParseTrak(s, child);
                if (tr != null)
                {
                    tr.SourceStream = s;
                    tracks.Add(tr);
                    if (tr.SourceTrackId > 0)
                        trackById[tr.SourceTrackId] = tr;
                }
            }
            else if (child.Type == "mvex")
            {
                foreach (var mvexChild in ReadChildBoxes(s, child.PayloadStart, child.End))
                {
                    if (mvexChild.Type == "trex")
                    {
                        byte[] data = ReadBoxBytes(s, mvexChild);
                        if (data.Length >= 24)
                        {
                            uint tid = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
                            uint defDur = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12, 4));
                            uint defSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4));
                            uint defFlags = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
                            trexDefaults[tid] = (defDur, defSize, defFlags);
                        }
                    }
                }
            }
        }
    }

    private static MuxTrack? ParseTrak(Stream s, BoxHeader trak)
    {
        var track = new MuxTrack();
        BoxHeader? stblBox = null;

        foreach (var child in ReadChildBoxes(s, trak.PayloadStart, trak.End))
        {
            if (child.Type == "tkhd")
            {
                byte[] d = ReadBoxBytes(s, child);
                if (d.Length >= 84)
                {
                    byte ver = d[0];
                    if (ver == 1 && d.Length >= 96)
                    {
                        track.SourceTrackId = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(20, 4));
                        track.VolumeFixed = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(48, 2));
                        track.WidthFixed = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(88, 4));
                        track.HeightFixed = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(92, 4));
                    }
                    else
                    {
                        track.SourceTrackId = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(12, 4));
                        track.VolumeFixed = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(36, 2));
                        track.WidthFixed = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(76, 4));
                        track.HeightFixed = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(80, 4));
                    }
                }
            }
            else if (child.Type == "mdia")
            {
                foreach (var mChild in ReadChildBoxes(s, child.PayloadStart, child.End))
                {
                    if (mChild.Type == "mdhd")
                    {
                        byte[] d = ReadBoxBytes(s, mChild);
                        if (d.Length >= 24)
                        {
                            byte ver = d[0];
                            if (ver == 1 && d.Length >= 36)
                            {
                                track.Timescale = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(20, 4));
                                track.Language = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(32, 2));
                            }
                            else
                            {
                                track.Timescale = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(12, 4));
                                track.Language = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(20, 2));
                            }
                        }
                    }
                    else if (mChild.Type == "hdlr")
                    {
                        byte[] d = ReadBoxBytes(s, mChild);
                        if (d.Length >= 12)
                        {
                            track.HandlerType = Encoding.ASCII.GetString(d, 8, 4);
                        }
                    }
                    else if (mChild.Type == "minf")
                    {
                        foreach (var minfChild in ReadChildBoxes(s, mChild.PayloadStart, mChild.End))
                        {
                            if (minfChild.Type == "stbl")
                                stblBox = minfChild;
                        }
                    }
                }
            }
        }

        if (track.HandlerType != "vide" && track.HandlerType != "soun")
            return null;

        if (track.Timescale == 0)
            track.Timescale = track.HandlerType == "vide" ? 90000u : 48000u;

        if (track.HandlerType == "soun" && track.VolumeFixed == 0)
            track.VolumeFixed = 0x0100;

        if (stblBox.HasValue)
        {
            ParseStbl(s, stblBox.Value, track);
        }

        if (track.RawStsdPayload.Length == 0)
            return null;

        // Fallback: some fMP4 init segments omit dimensions in tkhd and only store them in stsd visual entry
        if (track.HandlerType == "vide" && (track.WidthFixed == 0 || track.HeightFixed == 0) && track.RawStsdPayload.Length >= 44)
        {
            ushort w = BinaryPrimitives.ReadUInt16BigEndian(track.RawStsdPayload.AsSpan(40, 2));
            ushort h = BinaryPrimitives.ReadUInt16BigEndian(track.RawStsdPayload.AsSpan(42, 2));
            if (w > 0 && h > 0)
            {
                track.WidthFixed = (uint)w << 16;
                track.HeightFixed = (uint)h << 16;
            }
        }

        return track;
    }

    private static void ParseStbl(Stream s, BoxHeader stbl, MuxTrack track)
    {
        var sttsEntries = new List<(uint Count, uint Delta)>();
        var cttsEntries = new List<(uint Count, int Offset)>();
        var stscEntries = new List<(uint FirstChunk, uint SamplesPerChunk)>();
        var chunkOffsets = new List<long>();
        uint fixedSampleSize = 0;
        var sampleSizes = new List<int>();
        HashSet<int>? syncSamples = null;

        foreach (var child in ReadChildBoxes(s, stbl.PayloadStart, stbl.End))
        {
            switch (child.Type)
            {
                case "stsd":
                    track.RawStsdPayload = ReadBoxBytes(s, child);
                    break;

                case "stts":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 8)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        int off = 8;
                        for (uint i = 0; i < count && off + 8 <= d.Length; i++, off += 8)
                        {
                            uint sc = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                            uint sd = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off + 4, 4));
                            sttsEntries.Add((sc, sd));
                        }
                    }
                    break;
                }

                case "ctts":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 8)
                    {
                        byte ver = d[0];
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        int off = 8;
                        for (uint i = 0; i < count && off + 8 <= d.Length; i++, off += 8)
                        {
                            uint sc = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                            int co = ver == 1
                                ? BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off + 4, 4))
                                : (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off + 4, 4));
                            cttsEntries.Add((sc, co));
                        }
                    }
                    break;
                }

                case "stsc":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 8)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        int off = 8;
                        for (uint i = 0; i < count && off + 12 <= d.Length; i++, off += 12)
                        {
                            uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                            uint spc = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off + 4, 4));
                            stscEntries.Add((firstChunk, spc));
                        }
                    }
                    break;
                }

                case "stsz":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 12)
                    {
                        fixedSampleSize = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(8, 4));
                        if (fixedSampleSize > 0)
                        {
                            sampleSizes.Capacity = (int)sampleCount;
                            for (uint i = 0; i < sampleCount; i++)
                                sampleSizes.Add((int)fixedSampleSize);
                        }
                        else
                        {
                            sampleSizes.Capacity = (int)sampleCount;
                            int off = 12;
                            for (uint i = 0; i < sampleCount && off + 4 <= d.Length; i++, off += 4)
                                sampleSizes.Add((int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4)));
                        }
                    }
                    break;
                }

                case "stco":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 8)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        chunkOffsets.Capacity = (int)count;
                        int off = 8;
                        for (uint i = 0; i < count && off + 4 <= d.Length; i++, off += 4)
                            chunkOffsets.Add(BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4)));
                    }
                    break;
                }

                case "co64":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 8)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        chunkOffsets.Capacity = (int)count;
                        int off = 8;
                        for (uint i = 0; i < count && off + 8 <= d.Length; i++, off += 8)
                            chunkOffsets.Add((long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(off, 8)));
                    }
                    break;
                }

                case "stss":
                {
                    byte[] d = ReadBoxBytes(s, child);
                    if (d.Length >= 8)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        syncSamples = new HashSet<int>((int)count);
                        int off = 8;
                        for (uint i = 0; i < count && off + 4 <= d.Length; i++, off += 4)
                            syncSamples.Add((int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4)));
                    }
                    break;
                }
            }
        }

        if (sampleSizes.Count == 0 || chunkOffsets.Count == 0 || stscEntries.Count == 0)
            return;

        // Expand stts durations
        int totalSamples = sampleSizes.Count;
        uint[] durations = new uint[totalSamples];
        int idx = 0;
        foreach (var (cnt, delta) in sttsEntries)
        {
            for (uint i = 0; i < cnt && idx < totalSamples; i++)
                durations[idx++] = delta;
        }
        uint fallbackDur = idx > 0 ? durations[idx - 1] : 1;
        while (idx < totalSamples) durations[idx++] = fallbackDur;

        // Expand ctts composition offsets
        int[] ctts = new int[totalSamples];
        if (cttsEntries.Count > 0)
        {
            int cIdx = 0;
            foreach (var (cnt, co) in cttsEntries)
            {
                for (uint i = 0; i < cnt && cIdx < totalSamples; i++)
                    ctts[cIdx++] = co;
            }
        }

        // Expand stsc + chunkOffsets into per-sample file offsets
        track.Samples.Capacity = totalSamples;
        int sampleIdx = 0;
        for (int e = 0; e < stscEntries.Count && sampleIdx < totalSamples; e++)
        {
            uint firstChunk1 = stscEntries[e].FirstChunk;
            uint spc = stscEntries[e].SamplesPerChunk;
            uint nextFirstChunk1 = (e + 1 < stscEntries.Count)
                ? stscEntries[e + 1].FirstChunk
                : (uint)(chunkOffsets.Count + 1);

            for (uint c1 = firstChunk1; c1 < nextFirstChunk1 && c1 <= (uint)chunkOffsets.Count && sampleIdx < totalSamples; c1++)
            {
                long offset = chunkOffsets[(int)(c1 - 1)];
                for (uint k = 0; k < spc && sampleIdx < totalSamples; k++)
                {
                    int sz = sampleSizes[sampleIdx];
                    bool isSync = syncSamples == null || syncSamples.Contains(sampleIdx + 1);
                    track.Samples.Add(new MuxSample(offset, sz, durations[sampleIdx], ctts[sampleIdx], isSync));
                    offset += sz;
                    sampleIdx++;
                }
            }
        }
    }

    private static void ParseMoof(
        Stream s,
        BoxHeader moof,
        long nextMdatPayload,
        Dictionary<uint, MuxTrack> trackById)
    {
        foreach (var child in ReadChildBoxes(s, moof.PayloadStart, moof.End))
        {
            if (child.Type != "traf") continue;

            uint trackId = 0;
            bool hasBaseDataOffset = false;
            long baseDataOffset = moof.Start;
            uint? tfhdDefDur = null;
            uint? tfhdDefSize = null;
            uint? tfhdDefFlags = null;

            var trunBoxes = new List<BoxHeader>();

            foreach (var tChild in ReadChildBoxes(s, child.PayloadStart, child.End))
            {
                if (tChild.Type == "tfhd")
                {
                    byte[] d = ReadBoxBytes(s, tChild);
                    if (d.Length >= 8)
                    {
                        uint flags = ((uint)d[1] << 16) | ((uint)d[2] << 8) | d[3];
                        trackId = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                        int off = 8;

                        if ((flags & 0x000001) != 0 && off + 8 <= d.Length)
                        {
                            baseDataOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(off, 8));
                            hasBaseDataOffset = true;
                            off += 8;
                        }
                        if ((flags & 0x000002) != 0) off += 4; // sample_description_index
                        if ((flags & 0x000008) != 0 && off + 4 <= d.Length)
                        {
                            tfhdDefDur = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                            off += 4;
                        }
                        if ((flags & 0x000010) != 0 && off + 4 <= d.Length)
                        {
                            tfhdDefSize = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                            off += 4;
                        }
                        if ((flags & 0x000020) != 0 && off + 4 <= d.Length)
                        {
                            tfhdDefFlags = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                        }
                    }
                }
                else if (tChild.Type == "trun")
                {
                    trunBoxes.Add(tChild);
                }
            }

            if (!trackById.TryGetValue(trackId, out var track)) continue;

            uint defDur = tfhdDefDur ?? track.DefaultSampleDuration;
            uint defSize = tfhdDefSize ?? track.DefaultSampleSize;
            uint defFlags = tfhdDefFlags ?? track.DefaultSampleFlags;
            if (defDur == 0) defDur = 1;

            long runningDataPos = hasBaseDataOffset ? baseDataOffset : (nextMdatPayload >= 0 ? nextMdatPayload : moof.Start);

            foreach (var trun in trunBoxes)
            {
                byte[] d = ReadBoxBytes(s, trun);
                if (d.Length < 8) continue;

                byte ver = d[0];
                uint flags = ((uint)d[1] << 16) | ((uint)d[2] << 8) | d[3];
                uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4, 4));
                int off = 8;

                long samplePos;
                if ((flags & 0x000001) != 0 && off + 4 <= d.Length)
                {
                    int dataOffset = BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off, 4));
                    off += 4;
                    samplePos = (hasBaseDataOffset ? baseDataOffset : moof.Start) + dataOffset;
                }
                else
                {
                    samplePos = runningDataPos;
                }

                uint? firstSampleFlags = null;
                if ((flags & 0x000004) != 0 && off + 4 <= d.Length)
                {
                    firstSampleFlags = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                    off += 4;
                }

                bool hasDur = (flags & 0x000100) != 0;
                bool hasSize = (flags & 0x000200) != 0;
                bool hasFlags = (flags & 0x000400) != 0;
                bool hasCto = (flags & 0x000800) != 0;

                for (uint i = 0; i < sampleCount; i++)
                {
                    uint dur = defDur;
                    if (hasDur && off + 4 <= d.Length)
                    {
                        dur = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                        off += 4;
                    }

                    int sz = (int)defSize;
                    if (hasSize && off + 4 <= d.Length)
                    {
                        sz = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                        off += 4;
                    }

                    uint sFlags = (i == 0 && firstSampleFlags.HasValue) ? firstSampleFlags.Value : defFlags;
                    if (hasFlags && off + 4 <= d.Length)
                    {
                        sFlags = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                        off += 4;
                    }

                    int cto = 0;
                    if (hasCto && off + 4 <= d.Length)
                    {
                        cto = ver == 1
                            ? BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off, 4))
                            : (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
                        off += 4;
                    }

                    // ISO 14496-12: bit 16 (0x00010000) is sample_is_non_sync_sample
                    bool isSync = track.HandlerType == "soun" || (sFlags & 0x00010000u) == 0;
                    track.Samples.Add(new MuxSample(samplePos, sz, dur, cto, isSync));
                    samplePos += sz;
                }

                runningDataPos = samplePos;
            }
        }
    }

    // =========================================================================
    // FAST-START INTERLEAVED MP4 WRITER
    // =========================================================================

    private sealed class OutputChunk
    {
        public int TrackIndex;
        public int FirstSampleIndex;
        public int SampleCount;
        public double StartTimeSec;
        public long RelativeMdatOffset;
        public long TotalBytes;
    }

    internal static void WriteMuxedMp4(
        List<MuxTrack> tracks,
        string outputPath,
        Action<double>? onProgress,
        CancellationToken ct)
    {
        if (tracks == null || tracks.Count == 0)
            throw new ArgumentException("At least one track is required for MP4 muxing.");

        // 1. Group each track's samples into ~0.5s chunks and interleave chronologically
        var allChunks = new List<OutputChunk>();
        var trackChunks = new List<OutputChunk>[tracks.Count];
        long totalPayloadBytes = 0;

        for (int ti = 0; ti < tracks.Count; ti++)
        {
            var tr = tracks[ti];
            trackChunks[ti] = new List<OutputChunk>();
            uint targetChunkTicks = Math.Max(1u, tr.Timescale / 2); // ~0.5s chunks

            int i = 0;
            ulong runningTicks = 0;
            while (i < tr.Samples.Count)
            {
                int first = i;
                ulong chunkTicks = 0;
                long chunkBytes = 0;
                double startSec = tr.Timescale > 0 ? (double)runningTicks / tr.Timescale : 0;

                while (i < tr.Samples.Count)
                {
                    var smp = tr.Samples[i];
                    if (i > first && (chunkTicks >= targetChunkTicks || chunkBytes + smp.Size > 2 * 1024 * 1024))
                        break;
                    chunkTicks += smp.Duration;
                    chunkBytes += smp.Size;
                    i++;
                }

                var oc = new OutputChunk
                {
                    TrackIndex = ti,
                    FirstSampleIndex = first,
                    SampleCount = i - first,
                    StartTimeSec = startSec,
                    TotalBytes = chunkBytes
                };
                trackChunks[ti].Add(oc);
                allChunks.Add(oc);
                runningTicks += chunkTicks;
                totalPayloadBytes += chunkBytes;
            }
        }

        // Interleave chunks by start timestamp (video before audio on ties)
        allChunks.Sort((a, b) =>
        {
            int c = a.StartTimeSec.CompareTo(b.StartTimeSec);
            return c != 0 ? c : a.TrackIndex.CompareTo(b.TrackIndex);
        });

        long relOffset = 0;
        for (int i = 0; i < allChunks.Count; i++)
        {
            allChunks[i].RelativeMdatOffset = relOffset;
            relOffset += allChunks[i].TotalBytes;
        }

        // 2. Build ftyp box
        byte[] ftypBytes = BuildFtypBox();

        // 3. Determine 64-bit chunk offsets & mdat header size
        bool useLargeMdat = (totalPayloadBytes + 8) > uint.MaxValue;
        long mdatHeaderSize = useLargeMdat ? 16 : 8;

        // Build moov pass 1 to measure exact size; switch to co64 if any offset could exceed uint.MaxValue
        bool useCo64 = totalPayloadBytes > 3_800_000_000L;
        byte[] moovProbe = BuildMoovBox(tracks, trackChunks, mdatDataStart: 0, useCo64);
        long mdatDataStart = ftypBytes.Length + moovProbe.Length + mdatHeaderSize;

        if (!useCo64 && (mdatDataStart + totalPayloadBytes) > uint.MaxValue)
        {
            useCo64 = true;
            moovProbe = BuildMoovBox(tracks, trackChunks, mdatDataStart: 0, useCo64: true);
            mdatDataStart = ftypBytes.Length + moovProbe.Length + mdatHeaderSize;
        }

        // Build final moov with exact file offsets
        byte[] moovFinal = BuildMoovBox(tracks, trackChunks, mdatDataStart, useCo64);
        if (moovFinal.Length != moovProbe.Length)
            throw new InvalidOperationException("Internal MP4 moov size mismatch.");

        // 4. Write ftyp -> moov -> mdat header -> interleaved media samples
        string? outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string tempOut = outputPath + ".muxing.tmp";
        try
        {
            using (var outFs = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                outFs.Write(ftypBytes, 0, ftypBytes.Length);
                outFs.Write(moovFinal, 0, moovFinal.Length);

                // Write mdat header
                if (useLargeMdat)
                {
                    byte[] mHdr = new byte[16];
                    BinaryPrimitives.WriteUInt32BigEndian(mHdr.AsSpan(0, 4), 1);
                    Encoding.ASCII.GetBytes("mdat", mHdr.AsSpan(4, 4));
                    BinaryPrimitives.WriteUInt64BigEndian(mHdr.AsSpan(8, 8), (ulong)(totalPayloadBytes + 16));
                    outFs.Write(mHdr, 0, 16);
                }
                else
                {
                    byte[] mHdr = new byte[8];
                    BinaryPrimitives.WriteUInt32BigEndian(mHdr.AsSpan(0, 4), (uint)(totalPayloadBytes + 8));
                    Encoding.ASCII.GetBytes("mdat", mHdr.AsSpan(4, 4));
                    outFs.Write(mHdr, 0, 8);
                }

                // Stream interleaved sample payloads
                byte[] copyBuf = new byte[512 * 1024];
                long writtenBytes = 0;
                double lastReportedPct = -1;

                for (int ci = 0; ci < allChunks.Count; ci++)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = allChunks[ci];
                    var tr = tracks[chunk.TrackIndex];
                    Stream src = tr.SourceStream ?? throw new IOException("Track source stream is missing.");

                    int endIdx = chunk.FirstSampleIndex + chunk.SampleCount;
                    int sIdx = chunk.FirstSampleIndex;

                    while (sIdx < endIdx)
                    {
                        // Coalesce contiguous source samples into a single read for fast sequential I/O
                        long runStart = tr.Samples[sIdx].Offset;
                        long runLen = tr.Samples[sIdx].Size;
                        sIdx++;

                        while (sIdx < endIdx &&
                               tr.Samples[sIdx].Offset == runStart + runLen &&
                               runLen + tr.Samples[sIdx].Size <= 4 * 1024 * 1024)
                        {
                            runLen += tr.Samples[sIdx].Size;
                            sIdx++;
                        }

                        if (runLen <= 0) continue;

                        src.Position = runStart;
                        long rem = runLen;
                        while (rem > 0)
                        {
                            int want = (int)Math.Min(copyBuf.Length, rem);
                            int n = src.Read(copyBuf, 0, want);
                            if (n <= 0)
                                throw new EndOfStreamException("Unexpected end of media stream during MP4 muxing.");
                            outFs.Write(copyBuf, 0, n);
                            rem -= n;
                            writtenBytes += n;
                        }
                    }

                    if (onProgress != null && totalPayloadBytes > 0)
                    {
                        double pct = (double)writtenBytes / totalPayloadBytes;
                        if (pct - lastReportedPct >= 0.02 || ci == allChunks.Count - 1)
                        {
                            lastReportedPct = pct;
                            onProgress(pct);
                        }
                    }
                }

                outFs.Flush();
            }

            File.Move(tempOut, outputPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
    }

    private static byte[] BuildFtypBox()
    {
        using var ms = new MemoryStream(32);
        WriteFourCC(ms, "isom");
        WriteU32(ms, 0x00000200);
        WriteFourCC(ms, "isom");
        WriteFourCC(ms, "iso2");
        WriteFourCC(ms, "avc1");
        WriteFourCC(ms, "mp41");
        return WrapBox("ftyp", ms.ToArray());
    }

    private static byte[] BuildMoovBox(
        List<MuxTrack> tracks,
        List<OutputChunk>[] trackChunks,
        long mdatDataStart,
        bool useCo64)
    {
        ulong maxMovieDuration = 0;
        var trackDurationsMs = new ulong[tracks.Count];

        for (int i = 0; i < tracks.Count; i++)
        {
            ulong ticks = tracks[i].TotalDurationTicks;
            uint ts = Math.Max(1u, tracks[i].Timescale);
            ulong durMs = (ulong)((double)ticks * MovieTimescale / ts);
            trackDurationsMs[i] = durMs;
            if (durMs > maxMovieDuration) maxMovieDuration = durMs;
        }

        using var ms = new MemoryStream(4096);
        byte[] mvhd = BuildMvhdBox(maxMovieDuration, (uint)(tracks.Count + 1));
        ms.Write(mvhd, 0, mvhd.Length);

        for (int i = 0; i < tracks.Count; i++)
        {
            byte[] trak = BuildTrakBox(tracks[i], (uint)(i + 1), trackDurationsMs[i], trackChunks[i], mdatDataStart, useCo64);
            ms.Write(trak, 0, trak.Length);
        }

        return WrapBox("moov", ms.ToArray());
    }

    private static byte[] BuildMvhdBox(ulong durationMs, uint nextTrackId)
    {
        using var ms = new MemoryStream(120);
        bool useV1 = durationMs > uint.MaxValue;
        ms.WriteByte(useV1 ? (byte)1 : (byte)0);
        WriteZeros(ms, 3); // flags

        if (useV1)
        {
            WriteU64(ms, 0); // creation_time
            WriteU64(ms, 0); // modification_time
            WriteU32(ms, MovieTimescale);
            WriteU64(ms, durationMs);
        }
        else
        {
            WriteU32(ms, 0);
            WriteU32(ms, 0);
            WriteU32(ms, MovieTimescale);
            WriteU32(ms, (uint)durationMs);
        }

        WriteU32(ms, 0x00010000); // rate = 1.0
        WriteU16(ms, 0x0100);     // volume = 1.0
        WriteZeros(ms, 10);       // reserved
        WriteIdentityMatrix(ms);
        WriteZeros(ms, 24);       // pre_defined
        WriteU32(ms, nextTrackId);

        return WrapBox("mvhd", ms.ToArray());
    }

    private static byte[] BuildTrakBox(
        MuxTrack tr,
        uint trackId,
        ulong trackDurationMs,
        List<OutputChunk> chunks,
        long mdatDataStart,
        bool useCo64)
    {
        using var ms = new MemoryStream(2048);

        byte[] tkhd = BuildTkhdBox(tr, trackId, trackDurationMs);
        ms.Write(tkhd, 0, tkhd.Length);

        byte[] mdia = BuildMdiaBox(tr, chunks, mdatDataStart, useCo64);
        ms.Write(mdia, 0, mdia.Length);

        return WrapBox("trak", ms.ToArray());
    }

    private static byte[] BuildTkhdBox(MuxTrack tr, uint trackId, ulong durationMs)
    {
        using var ms = new MemoryStream(104);
        bool useV1 = durationMs > uint.MaxValue;
        ms.WriteByte(useV1 ? (byte)1 : (byte)0);
        ms.WriteByte(0);
        ms.WriteByte(0);
        ms.WriteByte(0x03); // flags: track_enabled | track_in_movie

        if (useV1)
        {
            WriteU64(ms, 0); // creation_time
            WriteU64(ms, 0); // modification_time
            WriteU32(ms, trackId);
            WriteU32(ms, 0);
            WriteU64(ms, durationMs);
        }
        else
        {
            WriteU32(ms, 0);
            WriteU32(ms, 0);
            WriteU32(ms, trackId);
            WriteU32(ms, 0);
            WriteU32(ms, (uint)durationMs);
        }

        WriteZeros(ms, 8); // reserved
        WriteU16(ms, 0);   // layer
        WriteU16(ms, (ushort)(tr.HandlerType == "soun" ? 1 : 0)); // alternate_group
        WriteU16(ms, tr.HandlerType == "soun" ? (ushort)0x0100 : (ushort)0);
        WriteU16(ms, 0);   // reserved
        WriteIdentityMatrix(ms);
        WriteU32(ms, tr.HandlerType == "vide" ? tr.WidthFixed : 0);
        WriteU32(ms, tr.HandlerType == "vide" ? tr.HeightFixed : 0);

        return WrapBox("tkhd", ms.ToArray());
    }

    private static byte[] BuildMdiaBox(MuxTrack tr, List<OutputChunk> chunks, long mdatDataStart, bool useCo64)
    {
        using var ms = new MemoryStream(2048);

        byte[] mdhd = BuildMdhdBox(tr.Timescale, tr.TotalDurationTicks, tr.Language);
        ms.Write(mdhd, 0, mdhd.Length);

        byte[] hdlr = BuildHdlrBox(tr.HandlerType);
        ms.Write(hdlr, 0, hdlr.Length);

        byte[] minf = BuildMinfBox(tr, chunks, mdatDataStart, useCo64);
        ms.Write(minf, 0, minf.Length);

        return WrapBox("mdia", ms.ToArray());
    }

    private static byte[] BuildMdhdBox(uint timescale, ulong durationTicks, ushort language)
    {
        using var ms = new MemoryStream(40);
        bool useV1 = durationTicks > uint.MaxValue;
        ms.WriteByte(useV1 ? (byte)1 : (byte)0);
        WriteZeros(ms, 3);

        if (useV1)
        {
            WriteU64(ms, 0);
            WriteU64(ms, 0);
            WriteU32(ms, timescale);
            WriteU64(ms, durationTicks);
        }
        else
        {
            WriteU32(ms, 0);
            WriteU32(ms, 0);
            WriteU32(ms, timescale);
            WriteU32(ms, (uint)durationTicks);
        }

        WriteU16(ms, language == 0 ? (ushort)0x55C4 : language);
        WriteU16(ms, 0);

        return WrapBox("mdhd", ms.ToArray());
    }

    private static byte[] BuildHdlrBox(string handlerType)
    {
        using var ms = new MemoryStream(48);
        WriteZeros(ms, 4); // version + flags
        WriteU32(ms, 0);   // pre_defined
        WriteFourCC(ms, handlerType);
        WriteZeros(ms, 12); // reserved
        byte[] name = Encoding.ASCII.GetBytes(handlerType == "vide" ? "VideoHandler\0" : "SoundHandler\0");
        ms.Write(name, 0, name.Length);
        return WrapBox("hdlr", ms.ToArray());
    }

    private static byte[] BuildMinfBox(MuxTrack tr, List<OutputChunk> chunks, long mdatDataStart, bool useCo64)
    {
        using var ms = new MemoryStream(2048);

        if (tr.HandlerType == "vide")
        {
            byte[] vmhd = new byte[12];
            vmhd[3] = 1; // flags = 1
            byte[] w = WrapBox("vmhd", vmhd);
            ms.Write(w, 0, w.Length);
        }
        else
        {
            byte[] smhd = new byte[8];
            byte[] w = WrapBox("smhd", smhd);
            ms.Write(w, 0, w.Length);
        }

        byte[] dinf = BuildDinfBox();
        ms.Write(dinf, 0, dinf.Length);

        byte[] stbl = BuildStblBox(tr, chunks, mdatDataStart, useCo64);
        ms.Write(stbl, 0, stbl.Length);

        return WrapBox("minf", ms.ToArray());
    }

    private static byte[] BuildDinfBox()
    {
        byte[] urlPayload = { 0, 0, 0, 1 }; // flags = 1 (self-contained)
        byte[] urlBox = WrapBox("url ", urlPayload);
        using var drefMs = new MemoryStream(24);
        WriteZeros(drefMs, 4);
        WriteU32(drefMs, 1);
        drefMs.Write(urlBox, 0, urlBox.Length);
        byte[] drefBox = WrapBox("dref", drefMs.ToArray());
        return WrapBox("dinf", drefBox);
    }

    private static byte[] BuildStblBox(MuxTrack tr, List<OutputChunk> chunks, long mdatDataStart, bool useCo64)
    {
        using var ms = new MemoryStream(4096);

        // 1. stsd (verbatim codec box)
        byte[] stsd = WrapBox("stsd", tr.RawStsdPayload);
        ms.Write(stsd, 0, stsd.Length);

        // 2. stts (run-length encoded sample durations)
        byte[] stts = BuildSttsBox(tr.Samples);
        ms.Write(stts, 0, stts.Length);

        // 3. ctts (only if non-zero composition offsets exist)
        byte[]? ctts = BuildCttsBox(tr.Samples);
        if (ctts != null) ms.Write(ctts, 0, ctts.Length);

        // 4. stss (sync/keyframe table for video)
        if (tr.HandlerType == "vide")
        {
            byte[]? stss = BuildStssBox(tr.Samples);
            if (stss != null) ms.Write(stss, 0, stss.Length);
        }

        // 5. stsc (sample-to-chunk table)
        byte[] stsc = BuildStscBox(chunks);
        ms.Write(stsc, 0, stsc.Length);

        // 6. stsz (sample sizes)
        byte[] stsz = BuildStszBox(tr.Samples);
        ms.Write(stsz, 0, stsz.Length);

        // 7. stco or co64 (chunk file offsets)
        byte[] chunkBox = BuildChunkOffsetBox(chunks, mdatDataStart, useCo64);
        ms.Write(chunkBox, 0, chunkBox.Length);

        return WrapBox("stbl", ms.ToArray());
    }

    private static byte[] BuildSttsBox(List<MuxSample> samples)
    {
        var runs = new List<(uint Count, uint Delta)>();
        for (int i = 0; i < samples.Count; i++)
        {
            uint d = samples[i].Duration;
            if (runs.Count > 0 && runs[^1].Delta == d)
                runs[^1] = (runs[^1].Count + 1, d);
            else
                runs.Add((1, d));
        }

        using var ms = new MemoryStream(8 + runs.Count * 8);
        WriteZeros(ms, 4);
        WriteU32(ms, (uint)runs.Count);
        foreach (var (cnt, delta) in runs)
        {
            WriteU32(ms, cnt);
            WriteU32(ms, delta);
        }
        return WrapBox("stts", ms.ToArray());
    }

    private static byte[]? BuildCttsBox(List<MuxSample> samples)
    {
        bool anyNonZero = false;
        bool anyNegative = false;
        for (int i = 0; i < samples.Count; i++)
        {
            int co = samples[i].CompositionOffset;
            if (co != 0) anyNonZero = true;
            if (co < 0) anyNegative = true;
        }
        if (!anyNonZero) return null;

        var runs = new List<(uint Count, int Offset)>();
        for (int i = 0; i < samples.Count; i++)
        {
            int co = samples[i].CompositionOffset;
            if (runs.Count > 0 && runs[^1].Offset == co)
                runs[^1] = (runs[^1].Count + 1, co);
            else
                runs.Add((1, co));
        }

        using var ms = new MemoryStream(8 + runs.Count * 8);
        ms.WriteByte(anyNegative ? (byte)1 : (byte)0);
        WriteZeros(ms, 3);
        WriteU32(ms, (uint)runs.Count);
        foreach (var (cnt, co) in runs)
        {
            WriteU32(ms, cnt);
            WriteU32(ms, unchecked((uint)co));
        }
        return WrapBox("ctts", ms.ToArray());
    }

    private static byte[]? BuildStssBox(List<MuxSample> samples)
    {
        var syncs = new List<uint>();
        for (int i = 0; i < samples.Count; i++)
        {
            if (samples[i].IsSync)
                syncs.Add((uint)(i + 1));
        }
        if (syncs.Count == samples.Count || syncs.Count == 0)
            return null;

        using var ms = new MemoryStream(8 + syncs.Count * 4);
        WriteZeros(ms, 4);
        WriteU32(ms, (uint)syncs.Count);
        foreach (uint sNum in syncs)
            WriteU32(ms, sNum);

        return WrapBox("stss", ms.ToArray());
    }

    private static byte[] BuildStscBox(List<OutputChunk> chunks)
    {
        var runs = new List<(uint FirstChunk, uint Spc)>();
        for (int i = 0; i < chunks.Count; i++)
        {
            uint spc = (uint)chunks[i].SampleCount;
            if (runs.Count == 0 || runs[^1].Spc != spc)
                runs.Add(((uint)(i + 1), spc));
        }

        using var ms = new MemoryStream(8 + runs.Count * 12);
        WriteZeros(ms, 4);
        WriteU32(ms, (uint)runs.Count);
        foreach (var (fc, spc) in runs)
        {
            WriteU32(ms, fc);
            WriteU32(ms, spc);
            WriteU32(ms, 1); // sample_description_index
        }
        return WrapBox("stsc", ms.ToArray());
    }

    private static byte[] BuildStszBox(List<MuxSample> samples)
    {
        using var ms = new MemoryStream(12 + samples.Count * 4);
        WriteZeros(ms, 4);
        WriteU32(ms, 0); // variable sample sizes
        WriteU32(ms, (uint)samples.Count);
        for (int i = 0; i < samples.Count; i++)
            WriteU32(ms, (uint)samples[i].Size);
        return WrapBox("stsz", ms.ToArray());
    }

    private static byte[] BuildChunkOffsetBox(List<OutputChunk> chunks, long mdatDataStart, bool useCo64)
    {
        using var ms = new MemoryStream(8 + chunks.Count * (useCo64 ? 8 : 4));
        WriteZeros(ms, 4);
        WriteU32(ms, (uint)chunks.Count);
        for (int i = 0; i < chunks.Count; i++)
        {
            long absOffset = mdatDataStart + chunks[i].RelativeMdatOffset;
            if (useCo64) WriteU64(ms, (ulong)absOffset);
            else WriteU32(ms, (uint)absOffset);
        }
        return WrapBox(useCo64 ? "co64" : "stco", ms.ToArray());
    }

    // =========================================================================
    // BINARY HELPERS
    // =========================================================================

    internal static byte[] WrapBox(string fourCC, byte[] payload)
    {
        byte[] result = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)result.Length);
        Encoding.ASCII.GetBytes(fourCC, result.AsSpan(4, 4));
        Buffer.BlockCopy(payload, 0, result, 8, payload.Length);
        return result;
    }

    internal static void WriteFourCC(Stream s, string fourCC)
    {
        Span<byte> b = stackalloc byte[4];
        Encoding.ASCII.GetBytes(fourCC, b);
        s.Write(b);
    }

    internal static void WriteU16(Stream s, ushort val)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, val);
        s.Write(b);
    }

    internal static void WriteU32(Stream s, uint val)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, val);
        s.Write(b);
    }

    internal static void WriteU64(Stream s, ulong val)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, val);
        s.Write(b);
    }

    internal static void WriteZeros(Stream s, int count)
    {
        for (int i = 0; i < count; i++) s.WriteByte(0);
    }

    private static void WriteIdentityMatrix(Stream s)
    {
        WriteU32(s, 0x00010000); WriteU32(s, 0); WriteU32(s, 0);
        WriteU32(s, 0); WriteU32(s, 0x00010000); WriteU32(s, 0);
        WriteU32(s, 0); WriteU32(s, 0); WriteU32(s, 0x40000000);
    }

    private static byte[] ReadBoxBytes(Stream s, BoxHeader box)
    {
        long len = box.End - box.PayloadStart;
        if (len <= 0 || len > 128 * 1024 * 1024) return Array.Empty<byte>();
        byte[] buf = new byte[len];
        s.Position = box.PayloadStart;
        return ReadExact(s, buf, (int)len) ? buf : Array.Empty<byte>();
    }

    private static bool ReadExact(Stream s, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = s.Read(buffer[total..]);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    private static bool ReadExact(Stream s, byte[] buffer, int count) =>
        ReadExact(s, buffer.AsSpan(0, count));
}
