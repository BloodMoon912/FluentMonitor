using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace FluentMonitor
{
    /// <summary>
    /// 純 C# 本機歌詞讀取器：
    /// 1. 同目錄同名 <c>.lrc</c> 檔案優先（自動偵測 UTF-8 / UTF-16 編碼，無 BOM 亦正確讀取）。
    /// 2. FLAC（VORBIS_COMMENT）與 MP3（ID3v2.3 / ID3v2.4 USLT）內嵌歌詞。
    /// 3. 遞迴掃描設定資料夾並以不分大小寫檔名優先評分比對（SMTC 後備）。
    /// </summary>
    internal static class LocalLyricsReader
    {
        public readonly struct LocalLyricHit
        {
            public string RawText { get; init; }
            public LyricsOrigin Origin { get; init; }
            public bool Found => !string.IsNullOrWhiteSpace(RawText);
        }

        /// <summary>直接針對精準音訊路徑讀取：先讀同目錄同名 <c>.lrc</c>，再讀 FLAC／MP3 內嵌標籤。</summary>
        public static LocalLyricHit ReadForAudioFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return default;

            string sidecar = ReadSidecarLrcForFile(filePath);
            if (!string.IsNullOrWhiteSpace(sidecar))
                return new LocalLyricHit { RawText = sidecar, Origin = LyricsOrigin.SidecarLrc };

            string embedded = ReadEmbeddedLyricsFromFile(filePath);
            if (!string.IsNullOrWhiteSpace(embedded))
                return new LocalLyricHit { RawText = embedded, Origin = LyricsOrigin.EmbeddedTag };

            return default;
        }

        public static string ReadSidecarLrcForFile(string audioFilePath)
        {
            if (string.IsNullOrWhiteSpace(audioFilePath)) return null;
            try
            {
                string dir = Path.GetDirectoryName(audioFilePath);
                string stem = Path.GetFileNameWithoutExtension(audioFilePath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem)) return null;

                string lrcPath = Path.Combine(dir, stem + ".lrc");
                if (File.Exists(lrcPath))
                    return ReadTextFileAutoEncoding(lrcPath);
            }
            catch (Exception ex)
            {
                Logger.Warn($"LocalLyricsReader 讀取同目錄 .lrc 失敗 ({audioFilePath}): {ex.Message}");
            }
            return null;
        }

        public static string ReadEmbeddedLyricsFromFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            try
            {
                if (!File.Exists(filePath)) return null;
                string ext = Path.GetExtension(filePath);
                if (string.Equals(ext, ".flac", StringComparison.OrdinalIgnoreCase))
                    return ReadFlacEmbeddedLyrics(filePath);
                if (string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase))
                    return ReadMp3EmbeddedLyrics(filePath);
            }
            catch (Exception ex)
            {
                Logger.Warn($"LocalLyricsReader 讀取內嵌標籤失敗 ({filePath}): {ex.Message}");
            }
            return null;
        }

        public static LocalLyricHit FindLyricsInDirectory(string rootDirRaw, string title, string artist, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rootDirRaw) || string.IsNullOrWhiteSpace(title)) return default;
            string rootDir = rootDirRaw.Trim().Trim('"');
            if (rootDir.Length == 0 || !Directory.Exists(rootDir)) return default;

            string titleLower = title.Trim().ToLowerInvariant();
            string cleanTitleLower = LyricsEngine.CleanTrackTitle(title).ToLowerInvariant();
            string artistLower = (artist ?? "").Trim().ToLowerInvariant();
            string leadArtistLower = LyricsEngine.LeadArtist(artist ?? "").ToLowerInvariant();

            // Kind: 0=.lrc, 1=.flac, 2=.mp3
            var candidates = new List<(int Score, int Kind, string Path)>();
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            };

            try
            {
                foreach (string path in Directory.EnumerateFiles(rootDir, "*.*", opts))
                {
                    if (ct.IsCancellationRequested) return default;
                    string ext = Path.GetExtension(path);
                    int kind;
                    if (string.Equals(ext, ".lrc", StringComparison.OrdinalIgnoreCase)) kind = 0;
                    else if (string.Equals(ext, ".flac", StringComparison.OrdinalIgnoreCase)) kind = 1;
                    else if (string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase)) kind = 2;
                    else continue;

                    string stem = Path.GetFileNameWithoutExtension(path);
                    if (string.IsNullOrEmpty(stem)) continue;
                    string stemLower = stem.ToLowerInvariant();

                    bool hasFull = titleLower.Length > 0 && stemLower.Contains(titleLower, StringComparison.Ordinal);
                    bool hasClean = cleanTitleLower.Length > 0 && stemLower.Contains(cleanTitleLower, StringComparison.Ordinal);
                    if (!hasFull && !hasClean) continue;

                    int score = hasFull ? 100 : 80;
                    if (stemLower == titleLower || (cleanTitleLower.Length > 0 && stemLower == cleanTitleLower))
                        score += 200;
                    if (artistLower.Length > 0 && stemLower.Contains(artistLower, StringComparison.Ordinal))
                        score += 150;
                    else if (leadArtistLower.Length > 0 && stemLower.Contains(leadArtistLower, StringComparison.Ordinal))
                        score += 120;
                    if (kind == 0) score += 20;
                    else if (kind == 1) score += 5;

                    int refLen = hasFull ? titleLower.Length : cleanTitleLower.Length;
                    if (stemLower.Length > refLen)
                        score -= Math.Min(50, stemLower.Length - refLen);

                    candidates.Add((score, kind, path));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"LocalLyricsReader 掃描目錄失敗 ({rootDir}): {ex.Message}");
            }

            if (candidates.Count == 0) return default;
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));

            foreach (var c in candidates)
            {
                if (ct.IsCancellationRequested) return default;
                string raw = c.Kind == 0
                    ? ReadTextFileAutoEncoding(c.Path)
                    : c.Kind == 1 ? ReadFlacEmbeddedLyrics(c.Path) : ReadMp3EmbeddedLyrics(c.Path);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return new LocalLyricHit
                    {
                        RawText = raw,
                        Origin = c.Kind == 0 ? LyricsOrigin.SidecarLrc : LyricsOrigin.EmbeddedTag,
                    };
                }
            }
            return default;
        }

        private static string ReadTextFileAutoEncoding(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length == 0 || fi.Length > 2 * 1024 * 1024) return null;
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                    return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

                // 嚴格驗證 UTF-8；若含非 UTF-8 舊檔編碼（例如 ANSI / Big5 / GBK），退回系統預設編碼
                try
                {
                    var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                    return strictUtf8.GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    return Encoding.Default.GetString(bytes);
                }
            }
            catch
            {
                return null;
            }
        }

        private static string ReadFlacEmbeddedLyrics(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> sig = stackalloc byte[4];
            if (fs.Read(sig) != 4 || sig[0] != 'f' || sig[1] != 'L' || sig[2] != 'a' || sig[3] != 'C')
                return null;

            string synced = null, lyrics = null, unsynced = null;
            Span<byte> hdr = stackalloc byte[4];

            for (int guard = 0; guard < 128; guard++)
            {
                if (fs.Read(hdr) != 4) break;
                bool isLast = (hdr[0] & 0x80) != 0;
                int blockType = hdr[0] & 0x7F;
                int blockLen = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];

                if (blockType == 4 && blockLen >= 8 && blockLen <= 16 * 1024 * 1024)
                {
                    byte[] buf = new byte[blockLen];
                    if (ReadExact(fs, buf, blockLen) != blockLen) break;

                    int pos = 0;
                    uint vendorLen = ReadLE32(buf, pos);
                    pos += 4;
                    if (vendorLen > (uint)(buf.Length - pos)) break;
                    pos += (int)vendorLen;
                    if (pos + 4 > buf.Length) break;

                    uint count = ReadLE32(buf, pos);
                    pos += 4;
                    for (uint i = 0; i < count && pos + 4 <= buf.Length; i++)
                    {
                        uint itemLen = ReadLE32(buf, pos);
                        pos += 4;
                        if (itemLen > (uint)(buf.Length - pos)) break;
                        int start = pos;
                        pos += (int)itemLen;

                        int eq = Array.IndexOf(buf, (byte)'=', start, (int)itemLen);
                        if (eq <= start) continue;
                        string key = Encoding.ASCII.GetString(buf, start, eq - start).ToLowerInvariant();
                        int valLen = (int)itemLen - (eq - start) - 1;
                        if (valLen <= 0) continue;

                        if (key == "syncedlyrics" || key == "lyrics" || key == "unsyncedlyrics" || key.StartsWith("lyrics-", StringComparison.Ordinal))
                        {
                            string val = Encoding.UTF8.GetString(buf, eq + 1, valLen);
                            if (key == "syncedlyrics")
                            {
                                synced ??= val;
                            }
                            else if (key == "lyrics" || key.StartsWith("lyrics-", StringComparison.Ordinal))
                            {
                                if (lyrics == null || (!HasLrcTimestamp(lyrics) && HasLrcTimestamp(val)))
                                    lyrics = val;
                            }
                            else
                            {
                                unsynced ??= val;
                            }
                        }
                    }
                    break;
                }
                else
                {
                    fs.Seek(blockLen, SeekOrigin.Current);
                }
                if (isLast) break;
            }

            return !string.IsNullOrWhiteSpace(synced) ? synced
                 : !string.IsNullOrWhiteSpace(lyrics) ? lyrics
                 : !string.IsNullOrWhiteSpace(unsynced) ? unsynced
                 : null;
        }

        private static string ReadMp3EmbeddedLyrics(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> hdr = stackalloc byte[10];
            if (fs.Read(hdr) != 10 || hdr[0] != 'I' || hdr[1] != 'D' || hdr[2] != '3')
                return null;

            byte verMajor = hdr[3];
            if (verMajor != 3 && verMajor != 4) return null;
            byte flags = hdr[5];
            bool tagUnsync = (flags & 0x80) != 0;
            bool hasExt = (flags & 0x40) != 0;
            int tagSize = (int)ReadSyncSafe32(hdr.Slice(6, 4));
            if (tagSize <= 0 || tagSize > 32 * 1024 * 1024) return null;

            byte[] tag = new byte[tagSize];
            if (ReadExact(fs, tag, tagSize) != tagSize) return null;

            if (verMajor == 3 && tagUnsync)
                tag = DeUnsync(tag, 0, tag.Length);

            int pos = 0;
            if (hasExt && pos + 4 <= tag.Length)
            {
                if (verMajor == 3)
                {
                    uint extSize = ReadBE32(tag, pos);
                    if (4u + extSize > (uint)(tag.Length - pos)) return null;
                    pos += 4 + (int)extSize;
                }
                else
                {
                    uint extSize = ReadSyncSafe32(tag.AsSpan(pos, 4));
                    if (extSize < 6 || extSize > (uint)(tag.Length - pos)) return null;
                    pos += (int)extSize;
                }
            }

            string fallback = null;
            while (pos + 10 <= tag.Length)
            {
                if (tag[pos] == 0) break;
                bool isUslt = tag[pos] == 'U' && tag[pos + 1] == 'S' && tag[pos + 2] == 'L' && tag[pos + 3] == 'T';
                uint frameSize;
                if (verMajor == 4)
                {
                    bool validSyncSafe = ((tag[pos + 4] | tag[pos + 5] | tag[pos + 6] | tag[pos + 7]) & 0x80) == 0;
                    frameSize = validSyncSafe ? ReadSyncSafe32(tag.AsSpan(pos + 4, 4)) : ReadBE32(tag, pos + 4);
                }
                else
                {
                    frameSize = ReadBE32(tag, pos + 4);
                }
                int frameFlags = (tag[pos + 8] << 8) | tag[pos + 9];
                pos += 10;
                if (frameSize == 0 || frameSize > (uint)(tag.Length - pos)) break;

                if (isUslt)
                {
                    byte[] payload = tag;
                    int pStart = pos;
                    int pLen = (int)frameSize;

                    if (verMajor == 4)
                    {
                        bool frameUnsync = (frameFlags & 0x0002) != 0;
                        bool hasDataLen = (frameFlags & 0x0001) != 0;
                        if (frameUnsync || tagUnsync)
                        {
                            payload = DeUnsync(tag, pStart, pLen);
                            pStart = 0;
                            pLen = payload.Length;
                        }
                        if (hasDataLen)
                        {
                            if (pLen <= 4) { pos += (int)frameSize; continue; }
                            pStart += 4;
                            pLen -= 4;
                        }
                    }

                    if (pLen > 4)
                    {
                        byte enc = payload[pStart];
                        int textOff = -1;
                        if (enc == 0 || enc == 3)
                        {
                            for (int k = 4; k < pLen; k++)
                            {
                                if (payload[pStart + k] == 0) { textOff = k + 1; break; }
                            }
                        }
                        else if (enc == 1 || enc == 2)
                        {
                            for (int k = 4; k + 1 < pLen; k += 2)
                            {
                                if (payload[pStart + k] == 0 && payload[pStart + k + 1] == 0) { textOff = k + 2; break; }
                            }
                        }

                        if (textOff >= 0 && textOff < pLen)
                        {
                            string decoded = DecodeId3Text(enc, payload, pStart + textOff, pLen - textOff);
                            if (!string.IsNullOrWhiteSpace(decoded))
                            {
                                if (HasLrcTimestamp(decoded)) return decoded;
                                fallback ??= decoded;
                            }
                        }
                    }
                }
                pos += (int)frameSize;
            }
            return fallback;
        }

        private static string DecodeId3Text(byte enc, byte[] buf, int offset, int length)
        {
            while (length > 0 && buf[offset + length - 1] == 0) length--;
            if (length <= 0) return "";

            switch (enc)
            {
                case 0: // ISO-8859-1
                    return Encoding.Latin1.GetString(buf, offset, length).TrimEnd('\0');
                case 1: // UTF-16 with BOM
                {
                    if (length < 2) return "";
                    Encoding utf16 = Encoding.Unicode;
                    if (buf[offset] == 0xFF && buf[offset + 1] == 0xFE) { utf16 = Encoding.Unicode; offset += 2; length -= 2; }
                    else if (buf[offset] == 0xFE && buf[offset + 1] == 0xFF) { utf16 = Encoding.BigEndianUnicode; offset += 2; length -= 2; }
                    return utf16.GetString(buf, offset, length & ~1).TrimEnd('\0');
                }
                case 2: // UTF-16BE without BOM
                    return Encoding.BigEndianUnicode.GetString(buf, offset, length & ~1).TrimEnd('\0');
                case 3: // UTF-8
                    return Encoding.UTF8.GetString(buf, offset, length).TrimEnd('\0');
                default:
                    return "";
            }
        }

        private static byte[] DeUnsync(byte[] src, int offset, int length)
        {
            var dst = new List<byte>(length);
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                dst.Add(src[i]);
                if (src[i] == 0xFF && i + 1 < end && src[i + 1] == 0x00) i++;
            }
            return dst.ToArray();
        }

        private static int ReadExact(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static uint ReadLE32(byte[] b, int o) =>
            (uint)b[o] | ((uint)b[o + 1] << 8) | ((uint)b[o + 2] << 16) | ((uint)b[o + 3] << 24);

        private static uint ReadBE32(byte[] b, int o) =>
            ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        private static uint ReadSyncSafe32(ReadOnlySpan<byte> b) =>
            ((uint)(b[0] & 0x7F) << 21) | ((uint)(b[1] & 0x7F) << 14) | ((uint)(b[2] & 0x7F) << 7) | (uint)(b[3] & 0x7F);

        private static bool HasLrcTimestamp(string s)
        {
            for (int i = 0; i + 5 < s.Length; i++)
            {
                if (s[i] == '[' && char.IsAsciiDigit(s[i + 1]))
                {
                    int j = i + 1;
                    while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
                    if (j + 1 < s.Length && s[j] == ':' && char.IsAsciiDigit(s[j + 1])) return true;
                }
            }
            return false;
        }
    }
}
