using System.Buffers.Binary;
using System.Text;

namespace WhatsApp.Protocol.Abstractions;

public sealed record MediaHeaderMetadata(
    uint? Width = null,
    uint? Height = null,
    uint? Seconds = null,
    string? DetectedMimeType = null);

/// <summary>
/// Pure-.NET lightweight binary header inspector extracting dimensions (PNG, JPEG, WebP) and
/// duration (OGG/Opus, MP4) without native graphics or codec dependencies.
/// </summary>
public static class MediaHeaderInspector
{
    public static MediaHeaderMetadata InspectFile(string filePath, string? mimeType = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new MediaHeaderMetadata();
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long len = fs.Length;
        if (len <= 0)
        {
            return new MediaHeaderMetadata();
        }

        // Read head (up to 128 KiB) for headers + JPEG SOF markers + MP4 moov/mvhd if early
        int headLen = (int)Math.Min(131_072, len);
        byte[] head = new byte[headLen];
        int readHead = ReadExact(fs, head, 0, headLen);
        MediaHeaderMetadata meta = Inspect(head.AsSpan(0, readHead), mimeType);
        if (meta.Seconds.HasValue || len <= headLen)
        {
            return meta;
        }

        if (IsIsoBmffContainer(head) && TryFindMp4MvhdSecondsFromStream(fs, len) is uint mp4StreamSec)
        {
            return meta with { Seconds = mp4StreamSec };
        }

        // Large OGG/Opus with trailing OggS page: scan final 64 KiB
        int tailLen = (int)Math.Min(65_536, len);
        byte[] tail = new byte[tailLen];
        fs.Seek(len - tailLen, SeekOrigin.Begin);
        int readTail = ReadExact(fs, tail, 0, tailLen);
        ReadOnlySpan<byte> tailSpan = tail.AsSpan(0, readTail);

        uint? sec = TryParseOggOpusSeconds(head.AsSpan(0, readHead), tailSpan);
        return sec.HasValue ? meta with { Seconds = sec } : meta;
    }

    public static (string Extension, string MimeType)? DetectFileType(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
            return ("jpg", "image/jpeg");
        if (d.Length >= 4 && d[0] == 0x89 && d[1] == (byte)'P' && d[2] == (byte)'N' && d[3] == (byte)'G')
            return ("png", "image/png");
        if (d.Length >= 3 && d[..3].SequenceEqual("GIF"u8))
            return ("gif", "image/gif");
        if (d.Length >= 12 && d[..4].SequenceEqual("RIFF"u8) && d.Slice(8, 4).SequenceEqual("WEBP"u8))
            return ("webp", "image/webp");
        if (d.Length >= 2 && d[0] == (byte)'B' && d[1] == (byte)'M')
            return ("bmp", "image/bmp");
        if (d.Length >= 4 && ((d[0] == 0x49 && d[1] == 0x49 && d[2] == 0x2A && d[3] == 0x00) ||
                              (d[0] == 0x4D && d[1] == 0x4D && d[2] == 0x00 && d[3] == 0x2A)))
            return ("tif", "image/tiff");
        if (d.Length >= 8 && d.Slice(4, 4).SequenceEqual("ftyp"u8))
            return ("mp4", "video/mp4");
        if (d.Length >= 4 && d[..4].SequenceEqual("OggS"u8))
            return ("ogg", "audio/ogg");
        if (d.Length >= 3 && d[..3].SequenceEqual("ID3"u8))
            return ("mp3", "audio/mpeg");
        if (d.Length >= 4 && d[..4].SequenceEqual("%PDF"u8))
            return ("pdf", "application/pdf");
        if (d.Length >= 4 && d[0] == 0x50 && d[1] == 0x4B && d[2] is 3 or 5 or 7 && d[3] is 4 or 6 or 8)
            return ("zip", "application/zip");
        return null;
    }

    public static MediaHeaderMetadata Inspect(ReadOnlySpan<byte> data, string? mimeType = null)
    {
        if (data.Length < 4)
        {
            return new MediaHeaderMetadata();
        }

        string? detectedMime = DetectFileType(data)?.MimeType ?? mimeType;

        if (TryParsePng(data, out uint pw, out uint ph))
        {
            return new MediaHeaderMetadata(Width: pw, Height: ph, DetectedMimeType: detectedMime);
        }
        if (TryParseWebP(data, out uint ww, out uint wh))
        {
            return new MediaHeaderMetadata(Width: ww, Height: wh, DetectedMimeType: detectedMime);
        }
        if (TryParseJpeg(data, out uint jw, out uint jh))
        {
            return new MediaHeaderMetadata(Width: jw, Height: jh, DetectedMimeType: detectedMime);
        }
        if (TryParseOggOpusSeconds(data, data) is uint oggSec)
        {
            return new MediaHeaderMetadata(Seconds: oggSec, DetectedMimeType: detectedMime);
        }
        if (TryFindMp4MvhdSeconds(data) is uint mp4Sec)
        {
            return new MediaHeaderMetadata(Seconds: mp4Sec, DetectedMimeType: detectedMime);
        }

        return new MediaHeaderMetadata(DetectedMimeType: detectedMime);
    }

    private static int ReadExact(Stream s, byte[] buf, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static bool TryParsePng(ReadOnlySpan<byte> d, out uint width, out uint height)
    {
        width = height = 0;
        if (d.Length < 24 || d[0] != 0x89 || d[1] != (byte)'P' || d[2] != (byte)'N' || d[3] != (byte)'G')
        {
            return false;
        }
        if (d[12] != (byte)'I' || d[13] != (byte)'H' || d[14] != (byte)'D' || d[15] != (byte)'R')
        {
            return false;
        }
        width = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(16, 4));
        height = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(20, 4));
        return width > 0 && height > 0;
    }

    private static bool TryParseWebP(ReadOnlySpan<byte> d, out uint width, out uint height)
    {
        width = height = 0;
        if (d.Length < 30 || !d[..4].SequenceEqual("RIFF"u8) || !d.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return false;
        }
        ReadOnlySpan<byte> chunk = d.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            width = (uint)(1 + (d[24] | (d[25] << 8) | (d[26] << 16)));
            height = (uint)(1 + (d[27] | (d[28] << 8) | (d[29] << 16)));
            return true;
        }
        if (chunk.SequenceEqual("VP8L"u8) && d.Length >= 25 && d[20] == 0x2F)
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(21, 4));
            width = (bits & 0x3FFF) + 1;
            height = ((bits >> 14) & 0x3FFF) + 1;
            return true;
        }
        if (chunk.SequenceEqual("VP8 "u8) && d[23] == 0x9D && d[24] == 0x01 && d[25] == 0x2A)
        {
            width = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(26, 2)) & 0x3FFF);
            height = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(28, 2)) & 0x3FFF);
            return width > 0 && height > 0;
        }
        return false;
    }

    private static bool TryParseJpeg(ReadOnlySpan<byte> d, out uint width, out uint height)
    {
        width = height = 0;
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8)
        {
            return false;
        }

        int i = 2;
        while (i + 4 < d.Length)
        {
            if (d[i] != 0xFF) { i++; continue; }
            while (i < d.Length && d[i] == 0xFF) i++;
            if (i >= d.Length) break;

            byte marker = d[i++];
            if (marker is 0xD9 or 0xDA) break; // EOI or SOS ends header metadata
            if (marker is 0x00 or 0x01 || (marker >= 0xD0 && marker <= 0xD8)) continue;
            if (i + 2 > d.Length) break;

            int segLen = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(i, 2));
            bool isSof = marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);
            if (isSof && i + 7 <= d.Length)
            {
                height = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(i + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(i + 5, 2));
                return width > 0 && height > 0;
            }
            if (segLen < 2) break;
            i += segLen;
        }
        return false;
    }

    /// <summary>
    /// Extracts cumulative byte lengths for progressive JPEG (<c>SOF2</c>) <c>SOS</c> scans (<c>ScanLengths</c>).
    /// Returns an empty list for baseline (<c>SOF0</c>) or single-scan JPEGs.
    /// </summary>
    public static IReadOnlyList<uint> ExtractJpegScanLengths(ReadOnlySpan<byte> d)
    {
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8)
        {
            return [];
        }

        bool isProgressive = false;
        var scanOffsets = new List<uint>();
        int i = 2;
        while (i + 1 < d.Length)
        {
            if (d[i] != 0xFF)
            {
                i++;
                continue;
            }
            while (i < d.Length && d[i] == 0xFF) i++;
            if (i >= d.Length) break;

            byte marker = d[i++];
            if (marker == 0xD9) // EOI ends last active scan
            {
                if (scanOffsets.Count > 0)
                {
                    scanOffsets.Add((uint)i);
                }
                break;
            }
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue;
            }
            if (i + 2 > d.Length) break;

            int segLen = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(i, 2));
            if (segLen < 2 || i + segLen > d.Length) break;

            if (marker == 0xC2)
            {
                isProgressive = true;
            }
            else if (marker == 0xDA) // SOS
            {
                if (scanOffsets.Count > 0)
                {
                    scanOffsets.Add((uint)(i - 2));
                }
                else
                {
                    scanOffsets.Add(0); // sentinel marking start of scan 0
                }
                i += segLen;
                // Walk entropy-coded data until next real marker (ignoring 0xFF 0x00 byte stuffing and RST0..7)
                while (i + 1 < d.Length)
                {
                    if (d[i] == 0xFF)
                    {
                        byte next = d[i + 1];
                        if (next == 0x00 || (next >= 0xD0 && next <= 0xD7) || next == 0xFF)
                        {
                            i += next == 0xFF ? 1 : 2;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                continue;
            }
            i += segLen;
        }

        if (!isProgressive || scanOffsets.Count <= 2)
        {
            return [];
        }
        // Remove initial sentinel (0), returning cumulative end byte offsets for each scan.
        scanOffsets.RemoveAt(0);
        return scanOffsets;
    }

    private static uint? TryParseOggOpusSeconds(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        if (head.Length < 36 || !head[..4].SequenceEqual("OggS"u8))
        {
            return null;
        }

        ushort preSkip = 0;
        int opusIdx = head.IndexOf("OpusHead"u8);
        if (opusIdx >= 0 && opusIdx + 12 <= head.Length)
        {
            preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(opusIdx + 10, 2));
        }

        ulong? lastGranule = null;
        int pos = 0;
        while (pos + 27 <= tail.Length)
        {
            int rel = tail[pos..].IndexOf("OggS"u8);
            if (rel < 0) break;
            pos += rel;
            if (pos + 27 > tail.Length) break;
            long g = BinaryPrimitives.ReadInt64LittleEndian(tail.Slice(pos + 6, 8));
            if (g > 0)
            {
                lastGranule = (ulong)g;
            }
            byte segments = tail[pos + 26];
            pos += 27 + segments;
        }

        if (lastGranule is ulong totalSamples && totalSamples > preSkip)
        {
            return Math.Max(1u, (uint)Math.Round((totalSamples - preSkip) / 48000.0));
        }
        return null;
    }

    private static bool IsIsoBmffContainer(ReadOnlySpan<byte> data) =>
        data.Length >= 8 &&
        (data.Slice(4, 4).SequenceEqual("ftyp"u8) ||
         data.Slice(4, 4).SequenceEqual("moov"u8) ||
         data.Slice(4, 4).SequenceEqual("mdat"u8));

    private static uint? TryFindMp4MvhdSeconds(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data.Slice(4, 4).SequenceEqual("mvhd"u8))
        {
            return ParseMvhdBoxPayload(data[8..]);
        }
        if (!IsIsoBmffContainer(data))
        {
            return null;
        }

        int offset = 0;
        while (offset + 8 <= data.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            ReadOnlySpan<byte> boxType = data.Slice(offset + 4, 4);
            int headerSize = 8;
            long boxSize = size32;
            if (size32 == 1)
            {
                if (offset + 16 > data.Length) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                boxSize = data.Length - offset;
            }

            if (boxSize < headerSize) break;
            int availEnd = (int)Math.Min(data.Length, offset + boxSize);

            if (boxType.SequenceEqual("moov"u8))
            {
                return TryParseMvhdInsideMoov(data.Slice(offset + headerSize, availEnd - (offset + headerSize)));
            }

            if (offset + boxSize > data.Length) break;
            offset += (int)boxSize;
        }
        return null;
    }

    private static uint? TryFindMp4MvhdSecondsFromStream(FileStream fs, long fileLen)
    {
        long offset = 0;
        byte[] hdr = new byte[16];
        while (offset + 8 <= fileLen)
        {
            fs.Seek(offset, SeekOrigin.Begin);
            if (ReadExact(fs, hdr, 0, 8) < 8) break;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            ReadOnlySpan<byte> boxType = hdr.AsSpan(4, 4);
            int headerSize = 8;
            long boxSize = size32;
            if (size32 == 1)
            {
                if (ReadExact(fs, hdr, 8, 8) < 8) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8, 8));
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                boxSize = fileLen - offset;
            }

            if (boxSize < headerSize) break;

            if (boxType.SequenceEqual("moov"u8))
            {
                int payloadLen = (int)Math.Min(262_144, boxSize - headerSize);
                byte[] moovBuf = new byte[payloadLen];
                int read = ReadExact(fs, moovBuf, 0, payloadLen);
                return TryParseMvhdInsideMoov(moovBuf.AsSpan(0, read));
            }

            offset += boxSize;
        }
        return null;
    }

    private static uint? TryParseMvhdInsideMoov(ReadOnlySpan<byte> moovPayload)
    {
        int offset = 0;
        while (offset + 8 <= moovPayload.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(moovPayload.Slice(offset, 4));
            ReadOnlySpan<byte> boxType = moovPayload.Slice(offset + 4, 4);
            int headerSize = 8;
            long boxSize = size32;
            if (size32 == 1)
            {
                if (offset + 16 > moovPayload.Length) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(moovPayload.Slice(offset + 8, 8));
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                boxSize = moovPayload.Length - offset;
            }

            if (boxSize < headerSize) break;
            if (boxType.SequenceEqual("mvhd"u8))
            {
                return ParseMvhdBoxPayload(moovPayload.Slice(offset + headerSize, Math.Min(moovPayload.Length - (offset + headerSize), (int)(boxSize - headerSize))));
            }
            if (offset + boxSize > moovPayload.Length) break;
            offset += (int)boxSize;
        }
        return null;
    }

    private static uint? ParseMvhdBoxPayload(ReadOnlySpan<byte> mvhd)
    {
        if (mvhd.Length < 20)
        {
            return null;
        }

        byte version = mvhd[0];
        if (version == 0 && mvhd.Length >= 20)
        {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(12, 4));
            uint duration = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(16, 4));
            if (timescale > 0 && duration > 0)
            {
                return Math.Max(1u, (uint)Math.Round((double)duration / timescale));
            }
        }
        else if (version == 1 && mvhd.Length >= 32)
        {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(20, 4));
            ulong duration = BinaryPrimitives.ReadUInt64BigEndian(mvhd.Slice(24, 8));
            if (timescale > 0 && duration > 0)
            {
                return Math.Max(1u, (uint)Math.Round((double)duration / timescale));
            }
        }
        return null;
    }
}
