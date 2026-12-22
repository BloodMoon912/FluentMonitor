using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FluentMonitor
{
    /// <summary>
    /// 專輯封面主色與互補副色提取器（直接對接 <see cref="MediaController"/> 的高清封面位元組，
    /// 同時支援 MusicBee 與所有 Windows SMTC 來源，沿用原版 16×16×16 RGB 飽和度加權分群演算法）。
    /// </summary>
    internal sealed class AlbumColorExtractor
    {
        private readonly object _sync = new object();
        private string _lastKey = "";
        private uint _primaryArgb = 0xFFFFFFFFu;
        private uint _secondaryArgb = 0xFFAAAAAAu;
        private int _extractVersion;

        public RgbaColor Primary => RgbaColor.FromArgb(Volatile.Read(ref _primaryArgb));
        public RgbaColor Secondary => RgbaColor.FromArgb(Volatile.Read(ref _secondaryArgb));

        public void UpdateFromSnapshot(MediaSnapshot snap)
        {
            if (snap == null || !snap.HasMedia || snap.CoverArtBytes == null || snap.CoverArtBytes.Length == 0)
                return;

            string key = string.IsNullOrEmpty(snap.CoverArtKey) ? snap.TrackKey : snap.CoverArtKey;
            if (string.IsNullOrEmpty(key)) return;

            int ver;
            lock (_sync)
            {
                if (string.Equals(_lastKey, key, StringComparison.Ordinal)) return;
                _lastKey = key;
                ver = ++_extractVersion;
            }

            byte[] bytes = snap.CoverArtBytes;
            _ = Task.Run(() =>
            {
                try
                {
                    if (!TryExtractPalette(bytes, out RgbaColor primary, out RgbaColor secondary))
                        return;
                    lock (_sync)
                    {
                        if (_extractVersion != ver) return;
                    }
                    Volatile.Write(ref _primaryArgb, primary.ToArgb());
                    Volatile.Write(ref _secondaryArgb, secondary.ToArgb());
                }
                catch { }
            });
        }

        private struct Bucket
        {
            public uint R, G, B, Count;
        }

        private readonly struct Candidate
        {
            public readonly float Weight;
            public readonly byte R, G, B;
            public Candidate(float w, byte r, byte g, byte b) { Weight = w; R = r; G = g; B = b; }
        }

        private static bool TryExtractPalette(byte[] imageBytes, out RgbaColor primary, out RgbaColor secondary)
        {
            primary = new RgbaColor(255, 255, 255, 255);
            secondary = new RgbaColor(255, 170, 170, 170);

            using var ms = new MemoryStream(imageBytes);
            using var src = Image.FromStream(ms);
            int w = Math.Min(src.Width, 128);
            int h = Math.Min(src.Height, 128);
            if (w <= 0 || h <= 0) return false;

            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.DrawImage(src, 0, 0, w, h);
            }

            var buckets = new Bucket[4096]; // 16 x 16 x 16
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] pixels;
            int stride = Math.Abs(data.Stride);
            try
            {
                pixels = new byte[stride * h];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            for (int y = 0; y < h; y += 2)
            {
                int rowOff = y * stride;
                for (int x = 0; x < w; x += 2)
                {
                    int off = rowOff + x * 4;
                    if (off + 3 >= pixels.Length) continue;
                    byte pb = pixels[off];
                    byte pg = pixels[off + 1];
                    byte pr = pixels[off + 2];
                    int luma = (pr * 299 + pg * 587 + pb * 114) / 1000;
                    if (luma < 24 || luma > 235) continue;

                    int bi = ((pr >> 4) << 8) | ((pg >> 4) << 4) | (pb >> 4);
                    ref Bucket bk = ref buckets[bi];
                    bk.R += pr;
                    bk.G += pg;
                    bk.B += pb;
                    bk.Count++;
                }
            }

            var cands = new List<Candidate>(64);
            for (int i = 0; i < 4096; i++)
            {
                ref Bucket bk = ref buckets[i];
                if (bk.Count < 4) continue;
                float fr = bk.R / (float)bk.Count / 255f;
                float fg = bk.G / (float)bk.Count / 255f;
                float fb = bk.B / (float)bk.Count / 255f;
                float mx = MathF.Max(fr, MathF.Max(fg, fb));
                float mn = MathF.Min(fr, MathF.Min(fg, fb));
                float sat = mx > 0f ? (mx - mn) / mx : 0f;
                cands.Add(new Candidate(
                    bk.Count * (0.3f + sat * 1.15f),
                    (byte)Math.Clamp((int)(fr * 255f), 0, 255),
                    (byte)Math.Clamp((int)(fg * 255f), 0, 255),
                    (byte)Math.Clamp((int)(fb * 255f), 0, 255)));
            }

            if (cands.Count == 0) return false;
            cands.Sort((a, b) => b.Weight.CompareTo(a.Weight));

            byte pR = cands[0].R, pG = cands[0].G, pB = cands[0].B;
            byte sR = pR, sG = pG, sB = pB;
            for (int i = 1; i < cands.Count; i++)
            {
                int dr = cands[i].R - pR;
                int dg = cands[i].G - pG;
                int db = cands[i].B - pB;
                if (dr * dr + dg * dg + db * db > 3264)
                {
                    sR = cands[i].R;
                    sG = cands[i].G;
                    sB = cands[i].B;
                    break;
                }
            }

            primary = new RgbaColor(255, pR, pG, pB);
            secondary = new RgbaColor(255, sR, sG, sB);
            return true;
        }
    }
}
