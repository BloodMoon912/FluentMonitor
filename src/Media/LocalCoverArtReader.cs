using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace FluentMonitor
{
    /// <summary>
    /// 純 C# 高清專輯封面讀取器（零外部套件依賴）：
    /// <list type="number">
    /// <item>直接解析本機音訊檔內嵌原始高清封面（FLAC <c>METADATA_BLOCK_PICTURE</c>、MP3 ID3v2.3/v2.4 <c>APIC</c>、M4A/MP4 <c>covr</c>）。</item>
    /// <item>檢查 MusicBee 回傳的原始封面路徑（<c>artworkPath</c>）與同資料夾高解析封面檔（<c>cover/folder/front/album</c>）。</item>
    /// <item>僅讀圖檔標頭（PNG/JPEG/WebP/BMP）比對像素尺寸，永遠優先採用最高解析度原圖，避免縮圖放大模糊。</item>
    /// </list>
    /// </summary>
    internal static class LocalCoverArtReader
    {
        private const int MaxCoverBytes = 12 * 1024 * 1024; // 12 MB 防呆上限

        private static readonly string[] FolderCoverNames =
        {
            "cover.png", "cover.jpg", "cover.jpeg", "cover.webp",
            "folder.png", "folder.jpg", "folder.jpeg", "folder.webp",
            "front.png", "front.jpg", "front.jpeg", "front.webp",
            "album.png", "album.jpg", "album.jpeg", "album.webp",
        };

        /// <summary>
        /// 嘗試取得比 <paramref name="fallbackBytes"/> 更高解析度的本機原始封面；
        /// 若找不到更高解析度的封面則回傳 <c>null</c>（呼叫端沿用原有封面）。
        /// </summary>
        public static byte[] TryResolveHigherResCover(string audioFilePath, string artworkPath, byte[] fallbackBytes)
        {
            int bestPixels = MeasurePixelArea(fallbackBytes);
            int bestBytesLen = fallbackBytes?.Length ?? 0;
            byte[] best = null;

            void Consider(byte[] candidate)
            {
                if (candidate == null || candidate.Length < 64 || candidate.Length > MaxCoverBytes) return;
                int px = MeasurePixelArea(candidate);
                if (px <= 0) return;
                // 若像素面積明顯較大（> 1.05 倍），或面積相近但檔案未經過度壓縮（> 1.25 倍位元組），即採用更高畫質版本
                if (px > (long)bestPixels * 105 / 100 || (px >= bestPixels && candidate.Length > bestBytesLen * 5 / 4))
                {
                    bestPixels = px;
                    bestBytesLen = candidate.Length;
                    best = candidate;
                }
            }

            // 1. MusicBee 提供的原始封面檔案路徑（若有）
            if (!string.IsNullOrWhiteSpace(artworkPath) && File.Exists(artworkPath))
            {
                Consider(TryReadFileBytes(artworkPath));
            }

            // 2. 音訊檔案內嵌高清封面
            if (!string.IsNullOrWhiteSpace(audioFilePath) && File.Exists(audioFilePath))
            {
                string ext = Path.GetExtension(audioFilePath);
                if (string.Equals(ext, ".flac", StringComparison.OrdinalIgnoreCase))
                    Consider(TryReadFlacPicture(audioFilePath));
                else if (string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase))
                    Consider(TryReadMp3Apic(audioFilePath));
                else if (string.Equals(ext, ".m4a", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(ext, ".aac", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(ext, ".alac", StringComparison.OrdinalIgnoreCase))
                    Consider(TryReadMp4Cover(audioFilePath));

                // 3. 同專輯目錄封面圖（若內嵌圖偏小或無內嵌圖時補位）
                if (bestPixels < 800 * 800)
                {
                    string dir = Path.GetDirectoryName(audioFilePath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        foreach (string name in FolderCoverNames)
                        {
                            string p = Path.Combine(dir, name);
                            if (File.Exists(p))
                            {
                                Consider(TryReadFileBytes(p));
                                if (bestPixels >= 800 * 800) break;
                            }
                        }
                    }
                }
            }

            return best;
        }

        private static byte[] TryReadFileBytes(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 64 || fi.Length > MaxCoverBytes) return null;
                return File.ReadAllBytes(path);
            }
            catch { return null; }
        }

        // ==================== FLAC METADATA_BLOCK_PICTURE (type 6) ====================

        private static byte[] TryReadFlacPicture(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] magic = new byte[4];
                if (fs.Read(magic, 0, 4) != 4 || magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C')
                    return null;

                byte[] fallbackPic = null;
                byte[] hdr = new byte[4];
                while (fs.Read(hdr, 0, 4) == 4)
                {
                    bool isLast = (hdr[0] & 0x80) != 0;
                    int blockType = hdr[0] & 0x7F;
                    int blockLen = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];

                    if (blockType == 6 && blockLen > 32 && blockLen <= MaxCoverBytes)
                    {
                        byte[] buf = ReadExact(fs, blockLen);
                        if (buf != null && TryParseFlacPictureBlock(buf, out int picType, out byte[] imgData))
                        {
                            if (picType == 3) return imgData; // Cover (front)
                            fallbackPic ??= imgData;
                        }
                    }
                    else
                    {
                        if (fs.Position + blockLen > fs.Length) break;
                        fs.Seek(blockLen, SeekOrigin.Current);
                    }

                    if (isLast) break;
                }
                return fallbackPic;
            }
            catch { return null; }
        }

        private static bool TryParseFlacPictureBlock(byte[] buf, out int pictureType, out byte[] imgData)
        {
            pictureType = 0;
            imgData = null;
            int off = 0;
            if (buf.Length < 32) return false;

            pictureType = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)); off += 4;
            int mimeLen = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)); off += 4;
            if (mimeLen < 0 || off + mimeLen + 4 > buf.Length) return false;
            off += mimeLen;

            int descLen = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)); off += 4;
            if (descLen < 0 || off + descLen + 20 > buf.Length) return false;
            off += descLen;

            off += 16; // width, height, depth, indexedColors
            int dataLen = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)); off += 4;
            if (dataLen < 64 || off + dataLen > buf.Length) return false;

            imgData = new byte[dataLen];
            Buffer.BlockCopy(buf, off, imgData, 0, dataLen);
            return true;
        }

        // ==================== MP3 ID3v2.3 / ID3v2.4 APIC ====================

        private static byte[] TryReadMp3Apic(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] hdr = new byte[10];
                if (fs.Read(hdr, 0, 10) != 10 || hdr[0] != 'I' || hdr[1] != 'D' || hdr[2] != '3')
                    return null;

                int verMajor = hdr[3];
                if (verMajor != 3 && verMajor != 4) return null;
                byte flags = hdr[5];
                bool unsyncAll = (flags & 0x80) != 0;
                bool hasExtHeader = (flags & 0x40) != 0;
                int tagSize = ReadSyncSafe32(hdr, 6);
                if (tagSize <= 10 || tagSize > MaxCoverBytes + 1024 * 1024) return null;

                byte[] tag = ReadExact(fs, tagSize);
                if (tag == null) return null;

                int pos = 0;
                if (hasExtHeader && pos + 4 <= tag.Length)
                {
                    int extSize = verMajor == 4 ? ReadSyncSafe32(tag, pos) : BinaryPrimitives.ReadInt32BigEndian(tag.AsSpan(pos, 4));
                    pos += verMajor == 4 ? extSize : (4 + extSize);
                }

                byte[] fallbackPic = null;
                while (pos + 10 <= tag.Length)
                {
                    if (tag[pos] == 0) break;
                    string frameId = Encoding.ASCII.GetString(tag, pos, 4);
                    int frameSize = verMajor == 4 ? ReadSyncSafe32(tag, pos + 4) : BinaryPrimitives.ReadInt32BigEndian(tag.AsSpan(pos + 4, 4));
                    ushort frameFlags = BinaryPrimitives.ReadUInt16BigEndian(tag.AsSpan(pos + 8, 2));
                    pos += 10;

                    if (frameSize <= 0 || pos + frameSize > tag.Length) break;

                    if (frameId == "APIC" && frameSize > 16)
                    {
                        byte[] frame = new byte[frameSize];
                        Buffer.BlockCopy(tag, pos, frame, 0, frameSize);
                        bool frameUnsync = unsyncAll || (verMajor == 4 && (frameFlags & 0x0002) != 0);
                        if (frameUnsync) frame = RemoveUnsync(frame);
                        int dataStart = (verMajor == 4 && (frameFlags & 0x0001) != 0) ? 4 : 0; // Data Length Indicator

                        if (TryParseApicFrame(frame, dataStart, out int picType, out byte[] imgData))
                        {
                            if (picType == 3) return imgData;
                            fallbackPic ??= imgData;
                        }
                    }

                    pos += frameSize;
                }
                return fallbackPic;
            }
            catch { return null; }
        }

        private static bool TryParseApicFrame(byte[] frame, int start, out int picType, out byte[] imgData)
        {
            picType = 0;
            imgData = null;
            if (start >= frame.Length - 10) return false;

            byte encoding = frame[start++];
            // MIME type (null-terminated ISO-8859-1)
            int mimeEnd = Array.IndexOf(frame, (byte)0, start);
            if (mimeEnd < 0 || mimeEnd + 2 >= frame.Length) return false;
            int p = mimeEnd + 1;

            picType = frame[p++];

            // Description (null-terminated according to encoding: 1 or 2 = UTF-16 double-null)
            if (encoding == 1 || encoding == 2)
            {
                while (p + 1 < frame.Length && !(frame[p] == 0 && frame[p + 1] == 0)) p += 2;
                p += 2;
            }
            else
            {
                int descEnd = Array.IndexOf(frame, (byte)0, p);
                if (descEnd < 0) return false;
                p = descEnd + 1;
            }

            if (p >= frame.Length - 64) return false;
            int len = frame.Length - p;
            imgData = new byte[len];
            Buffer.BlockCopy(frame, p, imgData, 0, len);
            return true;
        }

        private static byte[] RemoveUnsync(byte[] data)
        {
            var ms = new MemoryStream(data.Length);
            for (int i = 0; i < data.Length; i++)
            {
                ms.WriteByte(data[i]);
                if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0x00)
                    i++;
            }
            return ms.ToArray();
        }

        private static int ReadSyncSafe32(byte[] buf, int off) =>
            ((buf[off] & 0x7F) << 21) | ((buf[off + 1] & 0x7F) << 14) | ((buf[off + 2] & 0x7F) << 7) | (buf[off + 3] & 0x7F);

        // ==================== M4A / MP4 covr atom ====================

        private static byte[] TryReadMp4Cover(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return FindMp4CoverInContainer(fs, 0, fs.Length, 0);
            }
            catch { return null; }
        }

        private static byte[] FindMp4CoverInContainer(FileStream fs, long start, long end, int depth)
        {
            if (depth > 8 || end - start < 8) return null;
            byte[] hdr = new byte[8];
            long pos = start;
            while (pos + 8 <= end)
            {
                fs.Position = pos;
                if (fs.Read(hdr, 0, 8) != 8) break;
                long size = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
                string type = Encoding.ASCII.GetString(hdr, 4, 4);
                long headerLen = 8;
                if (size == 1 && pos + 16 <= end)
                {
                    byte[] ext = new byte[8];
                    if (fs.Read(ext, 0, 8) != 8) break;
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(ext);
                    headerLen = 16;
                }
                else if (size == 0)
                {
                    size = end - pos;
                }
                if (size < headerLen || pos + size > end) break;

                long payloadStart = pos + headerLen;
                long payloadEnd = pos + size;

                if (type == "moov" || type == "udta" || type == "ilst")
                {
                    byte[] hit = FindMp4CoverInContainer(fs, payloadStart, payloadEnd, depth + 1);
                    if (hit != null) return hit;
                }
                else if (type == "meta" && payloadStart + 4 <= payloadEnd)
                {
                    // MP4 meta box has 4-byte version/flags header before child boxes
                    byte[] hit = FindMp4CoverInContainer(fs, payloadStart + 4, payloadEnd, depth + 1);
                    if (hit != null) return hit;
                }
                else if (type == "covr")
                {
                    // Inside covr, look for 'data' atom (8-byte box header + 8-byte data header + raw image)
                    long cPos = payloadStart;
                    while (cPos + 16 <= payloadEnd)
                    {
                        fs.Position = cPos;
                        if (fs.Read(hdr, 0, 8) != 8) break;
                        long dSize = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
                        string dType = Encoding.ASCII.GetString(hdr, 4, 4);
                        if (dSize < 16 || cPos + dSize > payloadEnd) break;
                        if (dType == "data")
                        {
                            long imgLen = dSize - 16;
                            if (imgLen >= 64 && imgLen <= MaxCoverBytes)
                            {
                                fs.Position = cPos + 16;
                                return ReadExact(fs, (int)imgLen);
                            }
                        }
                        cPos += dSize;
                    }
                }

                pos = payloadEnd;
            }
            return null;
        }

        private static byte[] ReadExact(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) return null;
                total += n;
            }
            return buf;
        }

        // ==================== 快速圖檔標頭像素尺寸量測（零解碼開銷） ====================

        public static int MeasurePixelArea(byte[] data)
        {
            if (!TryGetImagePixelSize(data, out int w, out int h) || w <= 0 || h <= 0) return 0;
            long area = (long)w * h;
            return area > int.MaxValue ? int.MaxValue : (int)area;
        }

        public static bool TryGetImagePixelSize(byte[] data, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (data == null || data.Length < 24) return false;

            // PNG: 89 50 4E 47 0D 0A 1A 0A ... IHDR at offset 16..23
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
                return width > 0 && height > 0;
            }

            // JPEG: FF D8
            if (data[0] == 0xFF && data[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < data.Length)
                {
                    if (data[i] != 0xFF) { i++; continue; }
                    while (i < data.Length && data[i] == 0xFF) i++;
                    if (i >= data.Length) break;
                    byte marker = data[i++];
                    if (marker == 0xD9 || marker == 0xDA) break; // EOI / SOS
                    if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                    if (i + 2 > data.Length) break;
                    int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i, 2));
                    if (segLen < 2 || i + segLen > data.Length) break;

                    // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
                    if ((marker >= 0xC0 && marker <= 0xC3) ||
                        (marker >= 0xC5 && marker <= 0xC7) ||
                        (marker >= 0xC9 && marker <= 0xCB) ||
                        (marker >= 0xCD && marker <= 0xCF))
                    {
                        if (i + 7 <= data.Length)
                        {
                            height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 3, 2));
                            width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 5, 2));
                            return width > 0 && height > 0;
                        }
                    }
                    i += segLen;
                }
                return false;
            }

            // WebP: RIFF....WEBP
            if (data.Length >= 30 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
                && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            {
                string chunk = Encoding.ASCII.GetString(data, 12, 4);
                if (chunk == "VP8X")
                {
                    width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
                    height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
                    return width > 0 && height > 0;
                }
                if (chunk == "VP8 " && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
                {
                    width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(26, 2)) & 0x3FFF;
                    height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28, 2)) & 0x3FFF;
                    return width > 0 && height > 0;
                }
                if (chunk == "VP8L" && data[20] == 0x2F)
                {
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(21, 4));
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                    return width > 0 && height > 0;
                }
            }

            // BMP: BM
            if (data[0] == 'B' && data[1] == 'M' && data.Length >= 26)
            {
                width = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18, 4)));
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22, 4)));
                return width > 0 && height > 0;
            }

            return false;
        }
    }
}
