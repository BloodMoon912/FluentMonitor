using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace FluentMonitor
{
    /// <summary>
    /// 產生多幀 32-bit DIB 格式的工作列分隔線 <c>.ico</c>：
    /// <list type="bullet">
    /// <item>內建銳利置中垂直圓角分隔線（16 / 24 / 32 / 48 px 四幀），亦支援載入使用者自訂 <c>.ico</c>（含 PNG 與 DIB 幀）。</item>
    /// <item>支援 0–359° 旋轉（90/180/270° 無損搬移、任意角度預乘 Alpha 雙線性插值）、亮度（0–255，168 為中性）與透明度（0–255，173 為中性）。</item>
    /// <item>產生含 FNV-1a 內容雜湊的世代檔名，讓 Explorer 變更外觀時立即刷新圖示而不必沖刷全域快取。</item>
    /// </list>
    /// </summary>
    internal static class TaskbarSeparatorIconBuilder
    {
        private const int IconGenerationRevision = 1;
        private static readonly int[] BundledSizes = { 16, 24, 32, 48 };

        private sealed class PixelFrame
        {
            public int Size;
            public byte[] Bgra; // top-down, Size * Size * 4
        }

        public sealed class BuiltIconResult
        {
            public string GenerationToken { get; init; }
            public string IconFilePath { get; init; }
            public byte[] IconBytes { get; init; }
            public bool UsedCustomIcon { get; init; }
        }

        public static BuiltIconResult BuildAndWriteIcon(TaskbarSeparatorConfig cfg, string storageDir)
        {
            cfg ??= new TaskbarSeparatorConfig();
            Directory.CreateDirectory(storageDir);

            List<PixelFrame> frames = null;
            bool usedCustom = false;
            ulong customHash = 0;

            if (!string.IsNullOrEmpty(cfg.CustomIconPath) && File.Exists(cfg.CustomIconPath))
            {
                try
                {
                    byte[] raw = File.ReadAllBytes(cfg.CustomIconPath);
                    if (TryDecodeIcoFrames(raw, out List<PixelFrame> decoded) && decoded.Count > 0)
                    {
                        frames = decoded;
                        usedCustom = true;
                        customHash = ComputeFnv1a64(raw);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"自訂分隔線圖示解碼失敗，退回內建圖示（{cfg.CustomIconPath}）：{ex.Message}");
                }
            }

            if (frames == null || frames.Count == 0)
            {
                frames = BuildBundledVerticalFrames();
                usedCustom = false;
                customHash = 0;
            }

            foreach (var f in frames)
            {
                ApplyBrightnessAndAlpha(f, cfg.IconBrightness, cfg.IconAlpha, usedCustom);
                ApplyRotation(f, cfg.IconRotation);
            }

            byte[] icoBytes = EncodeMultiFrameIco(frames);
            string genToken = usedCustom
                ? $"g{IconGenerationRevision}-r{cfg.IconRotation}-b{cfg.IconBrightness}-a{cfg.IconAlpha}-c{customHash:x16}"
                : $"g{IconGenerationRevision}-r{cfg.IconRotation}-b{cfg.IconBrightness}-a{cfg.IconAlpha}";
            string iconPath = Path.Combine(storageDir, $"separator-icon-{genToken}.ico");

            WriteIfDifferentAtomically(iconPath, icoBytes);

            return new BuiltIconResult
            {
                GenerationToken = genToken,
                IconFilePath = iconPath,
                IconBytes = icoBytes,
                UsedCustomIcon = usedCustom,
            };
        }

        /// <summary>建構內建柔和垂直圓角線（基準亮度 168、基準最大不透明度 173，與原版質感一致）。</summary>
        private static List<PixelFrame> BuildBundledVerticalFrames()
        {
            var list = new List<PixelFrame>(BundledSizes.Length);
            foreach (int sz in BundledSizes)
            {
                var bgra = new byte[sz * sz * 4];
                double cx = (sz - 1) * 0.5;
                double halfThick = Math.Max(0.8, sz * 0.042); // ~1.3px @ 32px, ~2.0px @ 48px
                double padY = sz * 0.16;
                double topY = padY;
                double botY = sz - 1 - padY;
                double capR = halfThick;

                for (int y = 0; y < sz; y++)
                {
                    for (int x = 0; x < sz; x++)
                    {
                        // Signed distance to vertical rounded capsule centered at cx, [topY + capR, botY - capR]
                        double cy = Math.Clamp(y, topY + capR, botY - capR);
                        double dx = x - cx;
                        double dy = y - cy;
                        double dist = Math.Sqrt(dx * dx + dy * dy) - halfThick;
                        double coverage = Math.Clamp(0.5 - dist, 0.0, 1.0);
                        if (coverage <= 0.001) continue;

                        byte a = (byte)Math.Clamp((int)Math.Round(coverage * TaskbarSeparatorConfig.DefaultAlpha), 0, 255);
                        if (a == 0) continue;

                        int off = (y * sz + x) * 4;
                        bgra[off + 0] = TaskbarSeparatorConfig.DefaultBrightness;
                        bgra[off + 1] = TaskbarSeparatorConfig.DefaultBrightness;
                        bgra[off + 2] = TaskbarSeparatorConfig.DefaultBrightness;
                        bgra[off + 3] = a;
                    }
                }
                list.Add(new PixelFrame { Size = sz, Bgra = bgra });
            }
            return list;
        }

        /// <summary>解析標準 Windows <c>.ico</c>（支援內嵌 PNG 與 32-bit DIB 幀），回傳方形 BGRA 幀集合。</summary>
        private static bool TryDecodeIcoFrames(byte[] icoBytes, out List<PixelFrame> frames)
        {
            frames = new List<PixelFrame>();
            if (icoBytes == null || icoBytes.Length < 22 || icoBytes.Length > 32 * 1024 * 1024)
                return false;

            ushort reserved = BitConverter.ToUInt16(icoBytes, 0);
            ushort type = BitConverter.ToUInt16(icoBytes, 2);
            ushort count = BitConverter.ToUInt16(icoBytes, 4);
            if (reserved != 0 || type != 1 || count == 0 || count > 32)
                return false;

            int dirEnd = 6 + count * 16;
            if (dirEnd > icoBytes.Length) return false;

            PixelFrame deferred256 = null;
            for (int i = 0; i < count; i++)
            {
                int entry = 6 + i * 16;
                int w = icoBytes[entry] == 0 ? 256 : icoBytes[entry];
                int h = icoBytes[entry + 1] == 0 ? 256 : icoBytes[entry + 1];
                uint imgSize = BitConverter.ToUInt32(icoBytes, entry + 8);
                uint imgOffset = BitConverter.ToUInt32(icoBytes, entry + 12);
                if (w != h || w <= 0 || w > 256 || imgSize == 0 || imgOffset < dirEnd || imgOffset + imgSize > (uint)icoBytes.Length)
                    continue;

                PixelFrame decoded = TryDecodeSingleIcoFrame(icoBytes, (int)imgOffset, (int)imgSize, w);
                if (decoded == null) continue;

                if (w == 256)
                {
                    deferred256 ??= decoded;
                }
                else
                {
                    frames.Add(decoded);
                }
            }

            if (frames.Count == 0 && deferred256 != null)
                frames.Add(deferred256);

            // Fallback: use System.Drawing.Icon on full stream if custom ICO had non-32bpp palette frames
            if (frames.Count == 0)
            {
                try
                {
                    using var ms = new MemoryStream(icoBytes, writable: false);
                    using var icon = new Icon(ms, new Size(32, 32));
                    using var bmp = icon.ToBitmap();
                    var f = ExtractBgraFromBitmap(bmp);
                    if (f != null) frames.Add(f);
                }
                catch { }
            }

            return frames.Count > 0;
        }

        private static PixelFrame TryDecodeSingleIcoFrame(byte[] icoBytes, int offset, int size, int expectedSize)
        {
            // PNG signature: 89 50 4E 47 0D 0A 1A 0A
            bool isPng = size >= 8
                && icoBytes[offset] == 0x89 && icoBytes[offset + 1] == 0x50
                && icoBytes[offset + 2] == 0x4E && icoBytes[offset + 3] == 0x47;
            if (isPng)
            {
                try
                {
                    using var ms = new MemoryStream(icoBytes, offset, size, writable: false);
                    using var bmp = new Bitmap(ms);
                    if (bmp.Width == bmp.Height && bmp.Width > 0 && bmp.Width <= 256)
                        return ExtractBgraFromBitmap(bmp);
                }
                catch { }
                return null;
            }

            // 32-bit uncompressed DIB frame
            if (size >= 40)
            {
                int biSize = BitConverter.ToInt32(icoBytes, offset);
                int biW = BitConverter.ToInt32(icoBytes, offset + 4);
                int biH = BitConverter.ToInt32(icoBytes, offset + 8);
                ushort biBpp = BitConverter.ToUInt16(icoBytes, offset + 14);
                uint biComp = BitConverter.ToUInt32(icoBytes, offset + 16);
                int logicalH = Math.Abs(biH) / 2;
                if (biSize >= 40 && biW == expectedSize && logicalH == expectedSize && biBpp == 32 && biComp == 0)
                {
                    int xorOff = offset + biSize;
                    int stride = biW * 4;
                    int xorBytes = stride * logicalH;
                    if (xorOff + xorBytes <= offset + size)
                    {
                        byte[] topDown = new byte[xorBytes];
                        for (int y = 0; y < logicalH; y++)
                        {
                            int srcRow = biH > 0 ? (logicalH - 1 - y) : y;
                            Buffer.BlockCopy(icoBytes, xorOff + srcRow * stride, topDown, y * stride, stride);
                        }
                        return new PixelFrame { Size = biW, Bgra = topDown };
                    }
                }
            }

            // Wrap single frame into a 1-entry ICO stream for System.Drawing.Icon fallback (handles 8/24-bit ICOs)
            try
            {
                byte[] single = new byte[22 + size];
                single[2] = 1;
                single[4] = 1;
                single[6] = expectedSize == 256 ? (byte)0 : (byte)expectedSize;
                single[7] = expectedSize == 256 ? (byte)0 : (byte)expectedSize;
                single[10] = 1;
                single[12] = 32;
                Buffer.BlockCopy(BitConverter.GetBytes((uint)size), 0, single, 14, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(22u), 0, single, 18, 4);
                Buffer.BlockCopy(icoBytes, offset, single, 22, size);
                using var ms = new MemoryStream(single, writable: false);
                using var ic = new Icon(ms, new Size(expectedSize, expectedSize));
                using var bmp = ic.ToBitmap();
                return ExtractBgraFromBitmap(bmp);
            }
            catch
            {
                return null;
            }
        }

        private static PixelFrame ExtractBgraFromBitmap(Bitmap src)
        {
            if (src == null || src.Width <= 0 || src.Height <= 0 || src.Width != src.Height || src.Width > 256)
                return null;
            int sz = src.Width;
            using var argb = src.PixelFormat == PixelFormat.Format32bppArgb
                ? null
                : src.Clone(new Rectangle(0, 0, sz, sz), PixelFormat.Format32bppArgb);
            Bitmap target = argb ?? src;
            var data = target.LockBits(new Rectangle(0, 0, sz, sz), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] bgra = new byte[sz * sz * 4];
                int dstStride = sz * 4;
                for (int y = 0; y < sz; y++)
                {
                    IntPtr rowPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(rowPtr, bgra, y * dstStride, dstStride);
                }
                return new PixelFrame { Size = sz, Bgra = bgra };
            }
            finally
            {
                target.UnlockBits(data);
            }
        }

        private static void ApplyBrightnessAndAlpha(PixelFrame frame, int brightness, int alpha, bool isCustomIcon)
        {
            int b = Math.Clamp(brightness, 0, 255);
            int a = Math.Clamp(alpha, 0, 255);
            bool neutralB = b == TaskbarSeparatorConfig.DefaultBrightness;
            bool neutralA = a == TaskbarSeparatorConfig.DefaultAlpha;
            if (neutralB && neutralA) return;

            byte[] px = frame.Bgra;
            for (int i = 0; i < px.Length; i += 4)
            {
                byte sa = px[i + 3];
                if (sa == 0) continue;

                if (!neutralB)
                {
                    if (!isCustomIcon)
                    {
                        px[i + 0] = (byte)b;
                        px[i + 1] = (byte)b;
                        px[i + 2] = (byte)b;
                    }
                    else
                    {
                        px[i + 0] = AdjustChannel(px[i + 0], b, TaskbarSeparatorConfig.DefaultBrightness);
                        px[i + 1] = AdjustChannel(px[i + 1], b, TaskbarSeparatorConfig.DefaultBrightness);
                        px[i + 2] = AdjustChannel(px[i + 2], b, TaskbarSeparatorConfig.DefaultBrightness);
                    }
                }

                if (!neutralA)
                {
                    px[i + 3] = AdjustChannel(sa, a, TaskbarSeparatorConfig.DefaultAlpha);
                }
            }
        }

        private static byte AdjustChannel(byte src, int target, int neutral)
        {
            if (target == neutral) return src;
            if (target < neutral)
            {
                double scale = neutral > 0 ? target / (double)neutral : 0.0;
                return (byte)Math.Clamp((int)Math.Round(src * scale), 0, 255);
            }
            else
            {
                double t = (target - neutral) / (double)(255 - neutral);
                return (byte)Math.Clamp((int)Math.Round(src + (255 - src) * t), 0, 255);
            }
        }

        private static void ApplyRotation(PixelFrame frame, int rotation)
        {
            int rot = rotation % 360;
            if (rot < 0) rot += 360;
            if (rot == 0) return;

            int n = frame.Size;
            int stride = n * 4;
            byte[] src = frame.Bgra;
            byte[] dst = new byte[src.Length];

            if (rot == 90 || rot == 180 || rot == 270)
            {
                for (int y = 0; y < n; y++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        int dx = x, dy = y;
                        if (rot == 90) { dx = n - 1 - y; dy = x; }
                        else if (rot == 180) { dx = n - 1 - x; dy = n - 1 - y; }
                        else { dx = y; dy = n - 1 - x; }
                        int sOff = y * stride + x * 4;
                        int dOff = dy * stride + dx * 4;
                        dst[dOff + 0] = src[sOff + 0];
                        dst[dOff + 1] = src[sOff + 1];
                        dst[dOff + 2] = src[sOff + 2];
                        dst[dOff + 3] = src[sOff + 3];
                    }
                }
                frame.Bgra = dst;
                return;
            }

            // Premultiplied-alpha bilinear inverse rotation (no dark fringes around stroke)
            double rad = rot * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double c = (n - 1) * 0.5;

            for (int dy = 0; dy < n; dy++)
            {
                for (int dx = 0; dx < n; dx++)
                {
                    double rx = dx - c;
                    double ry = dy - c;
                    double sx = cos * rx + sin * ry + c;
                    double sy = -sin * rx + cos * ry + c;
                    int x0 = (int)Math.Floor(sx);
                    int y0 = (int)Math.Floor(sy);
                    double fx = sx - x0;
                    double fy = sy - y0;

                    double aAcc = 0.0, bAcc = 0.0, gAcc = 0.0, rAcc = 0.0;
                    for (int syi = 0; syi < 2; syi++)
                    {
                        int y = y0 + syi;
                        if (y < 0 || y >= n) continue;
                        double wy = syi == 1 ? fy : 1.0 - fy;
                        for (int sxi = 0; sxi < 2; sxi++)
                        {
                            int x = x0 + sxi;
                            if (x < 0 || x >= n) continue;
                            double w = wy * (sxi == 1 ? fx : 1.0 - fx);
                            int off = y * stride + x * 4;
                            double sa = src[off + 3];
                            aAcc += w * sa;
                            bAcc += w * src[off + 0] * sa;
                            gAcc += w * src[off + 1] * sa;
                            rAcc += w * src[off + 2] * sa;
                        }
                    }

                    if (aAcc > 0.0)
                    {
                        int dOff = dy * stride + dx * 4;
                        dst[dOff + 0] = (byte)Math.Clamp((int)Math.Round(bAcc / aAcc), 0, 255);
                        dst[dOff + 1] = (byte)Math.Clamp((int)Math.Round(gAcc / aAcc), 0, 255);
                        dst[dOff + 2] = (byte)Math.Clamp((int)Math.Round(rAcc / aAcc), 0, 255);
                        dst[dOff + 3] = (byte)Math.Clamp((int)Math.Round(aAcc), 0, 255);
                    }
                }
            }
            frame.Bgra = dst;
        }

        private static byte[] EncodeMultiFrameIco(List<PixelFrame> frames)
        {
            var dibs = new List<byte[]>(frames.Count);
            foreach (var f in frames) dibs.Add(BuildDibFrame(f));

            int count = frames.Count;
            int dirSize = 6 + count * 16;
            using var ms = new MemoryStream(dirSize + count * 4096);
            using var bw = new BinaryWriter(ms);

            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)count);

            uint offset = (uint)dirSize;
            for (int i = 0; i < count; i++)
            {
                int sz = frames[i].Size;
                bw.Write(sz == 256 ? (byte)0 : (byte)sz);
                bw.Write(sz == 256 ? (byte)0 : (byte)sz);
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write((uint)dibs[i].Length);
                bw.Write(offset);
                offset += (uint)dibs[i].Length;
            }

            for (int i = 0; i < count; i++) bw.Write(dibs[i]);
            return ms.ToArray();
        }

        private static byte[] BuildDibFrame(PixelFrame frame)
        {
            int sz = frame.Size;
            int stride = sz * 4;
            int xorSize = stride * sz;
            int maskStride = ((sz + 31) / 32) * 4;
            int maskSize = maskStride * sz;

            using var ms = new MemoryStream(40 + xorSize + maskSize);
            using var bw = new BinaryWriter(ms);

            bw.Write(40u);
            bw.Write(sz);
            bw.Write(sz * 2);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(0u);
            bw.Write((uint)xorSize);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0u);
            bw.Write(0u);

            // Bottom-up BGRA rows
            for (int y = sz - 1; y >= 0; y--)
                bw.Write(frame.Bgra, y * stride, stride);

            // Bottom-up 1-bpp AND mask
            byte[] maskRow = new byte[maskStride];
            for (int y = sz - 1; y >= 0; y--)
            {
                Array.Clear(maskRow, 0, maskRow.Length);
                int rowOff = y * stride;
                for (int x = 0; x < sz; x++)
                {
                    if (frame.Bgra[rowOff + x * 4 + 3] == 0)
                        maskRow[x / 8] |= (byte)(0x80 >> (x % 8));
                }
                bw.Write(maskRow);
            }

            return ms.ToArray();
        }

        private static void WriteIfDifferentAtomically(string path, byte[] bytes)
        {
            try
            {
                if (File.Exists(path))
                {
                    byte[] existing = File.ReadAllBytes(path);
                    if (existing.Length == bytes.Length && existing.AsSpan().SequenceEqual(bytes))
                        return;
                }
            }
            catch { }

            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }

        public static ulong ComputeFnv1a64(byte[] data)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 1099511628211UL;
            }
            return hash;
        }
    }
}
