using System;
using System.Runtime.InteropServices;
using DirectN;

namespace FluentMonitor
{
    /// <summary>
    /// Direct2D 桌面音樂條渲染引擎：
    /// <list type="bullet">
    /// <item>支援 13 種視覺風格（原版 6 種：Stereo / Mountain / Mirror / Wave / Breathe / Dots；
    /// 新增 7 種：PeakCaps / SegmentedLed / SmoothArea / Reflection / Radial / Capsule / Oscilloscope）。</item>
    /// <item>支援 9 種色彩模式（Solid / Gradient / ReactiveGradient / VerticalGradient / Rainbow / Accent / AlbumArt / DynamicAlbum / Acrylic）。</item>
    /// <item>支援可選 D2D 高斯模糊霓虹外發光（離屏目標一次渲染＋光暈合成）、背景板四角圓角／桌布模糊／內縮邊框與幀率無關阻尼物理。</item>
    /// </list>
    /// </summary>
    internal sealed class AudioVizRenderer : IDisposable
    {
        private const int MaxBars = 256;

        private readonly float[] _bands = new float[AudioSpectrumAnalyzer.BandCount];
        private readonly float[] _wave = new float[AudioSpectrumAnalyzer.WaveformPoints];
        private readonly float[] _barTarget = new float[MaxBars];
        private readonly float[] _barCurrent = new float[MaxBars];
        private readonly float[] _peakCap = new float[MaxBars];
        private readonly float[] _peakHoldSec = new float[MaxBars];
        private readonly float[] _peakVel = new float[MaxBars];
        private readonly float[] _seeds = new float[MaxBars];

        private float _breatheEnv;
        private RgbaColor _smoothAlbumPrimary = new RgbaColor(255, 255, 255, 255);
        private RgbaColor _smoothAlbumSecondary = new RgbaColor(255, 170, 170, 170);
        private bool _albumColorInited;

        // Direct2D 可重用繪圖資源（綁定於目前 DeviceContext）
        private IComObject<ID2D1SolidColorBrush> _solidBrush;
        private IComObject<ID2D1StrokeStyle> _roundStroke;
        private IComObject<ID2D1Bitmap1> _wallpaperBitmap;
        private IComObject<ID2D1Effect> _bgBlurEffect;
        private IComObject<ID2D1Bitmap1> _glowTargetBitmap;
        private IComObject<ID2D1Effect> _glowBlurEffect;
        private int _glowTargetW;
        private int _glowTargetH;
        private int _glowSourceW;
        private int _glowSourceH;
        private float _lastBrushR = -1f, _lastBrushG = -1f, _lastBrushB = -1f, _lastBrushA = -1f;

        public AudioVizRenderer()
        {
            uint state = 0x12345678u;
            for (int i = 0; i < MaxBars; i++)
            {
                state = state * 1664525u + 1013904223u;
                float t = (state >> 8) / (float)(1u << 24);
                _seeds[i] = 0.25f + t * 1.20f;
            }
        }

        public void ResetAnimationState()
        {
            Array.Clear(_barTarget, 0, _barTarget.Length);
            Array.Clear(_barCurrent, 0, _barCurrent.Length);
            Array.Clear(_peakCap, 0, _peakCap.Length);
            Array.Clear(_peakHoldSec, 0, _peakHoldSec.Length);
            Array.Clear(_peakVel, 0, _peakVel.Length);
            _breatheEnv = 0f;
        }

        public void ReleaseTransientOffscreenResources()
        {
            ReleaseCom(ref _glowBlurEffect);
            ReleaseCom(ref _glowTargetBitmap);
            _glowTargetW = 0;
            _glowTargetH = 0;
            _glowSourceW = 0;
            _glowSourceH = 0;
        }

        public void ReleaseDeviceResources()
        {
            ReleaseTransientOffscreenResources();
            ReleaseCom(ref _bgBlurEffect);
            ReleaseCom(ref _wallpaperBitmap);
            ReleaseCom(ref _roundStroke);
            ReleaseCom(ref _solidBrush);
            _lastBrushR = _lastBrushG = _lastBrushB = _lastBrushA = -1f;
        }

        public void Dispose() => ReleaseDeviceResources();

        public void EnsureDeviceResources(ID2D1Factory1 factory, ID2D1DeviceContext dc)
        {
            if (dc == null || factory == null) return;
            if (_solidBrush == null)
            {
                var c = ColorF(1f, 1f, 1f, 1f);
                dc.CreateSolidColorBrush(ref c, IntPtr.Zero, out ID2D1SolidColorBrush b).ThrowOnError();
                _solidBrush = new ComObject<ID2D1SolidColorBrush>(b);
            }
            if (_roundStroke == null)
            {
                var props = new D2D1_STROKE_STYLE_PROPERTIES
                {
                    startCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
                    endCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
                    dashCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
                    lineJoin = D2D1_LINE_JOIN.D2D1_LINE_JOIN_ROUND,
                    miterLimit = 10f,
                    dashStyle = D2D1_DASH_STYLE.D2D1_DASH_STYLE_SOLID,
                    dashOffset = 0f,
                };
                factory.CreateStrokeStyle(ref props, null, 0, out ID2D1StrokeStyle s).ThrowOnError();
                _roundStroke = new ComObject<ID2D1StrokeStyle>(s);
            }
        }

        public void SetWallpaperBlurSource(ID2D1DeviceContext dc, byte[] bgraPixels, int width, int height, int blurRadius, float dpiScale)
        {
            ReleaseCom(ref _bgBlurEffect);
            ReleaseCom(ref _wallpaperBitmap);
            if (dc == null || bgraPixels == null || width <= 0 || height <= 0 || blurRadius <= 0) return;

            GCHandle pin = GCHandle.Alloc(bgraPixels, GCHandleType.Pinned);
            try
            {
                var props = new D2D1_BITMAP_PROPERTIES1
                {
                    pixelFormat = new D2D1_PIXEL_FORMAT
                    {
                        format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX = 96f,
                    dpiY = 96f,
                    bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_NONE,
                };
                var sz = new D2D_SIZE_U((uint)width, (uint)height);
                if (dc.CreateBitmap(sz, pin.AddrOfPinnedObject(), (uint)(width * 4), ref props, out ID2D1Bitmap1 bmp).IsSuccess && bmp != null)
                {
                    _wallpaperBitmap = new ComObject<ID2D1Bitmap1>(bmp);
                    if (dc.CreateEffect(D2D1Constants.CLSID_D2D1GaussianBlur, out ID2D1Effect eff).IsSuccess && eff != null)
                    {
                        _bgBlurEffect = new ComObject<ID2D1Effect>(eff);
                        eff.SetInput(0, bmp, true);
                        SetEffectFloat(eff, (uint)D2D1_GAUSSIANBLUR_PROP.D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION, blurRadius * dpiScale);
                        SetEffectUInt(eff, (uint)D2D1_GAUSSIANBLUR_PROP.D2D1_GAUSSIANBLUR_PROP_BORDER_MODE, (uint)D2D1_BORDER_MODE.D2D1_BORDER_MODE_HARD);
                    }
                }
            }
            catch { }
            finally { pin.Free(); }
        }

        /// <summary>
        /// 在 <c>BeginDraw()</c> 之前預備／釋放離屏光暈資源，避免在繪製區塊內頻繁建立或銷毀 D2D 位圖，
        /// 並在關閉霓虹發光時立即歸還顯存。
        /// </summary>
        public void PrepareFrameResources(ID2D1DeviceContext dc, int surfaceW, int surfaceH, AudioVizConfig cfg, float dpiScale)
        {
            if (dc == null || cfg == null) return;
            if (cfg.GlowEnabled && cfg.GlowIntensity > 0)
            {
                EnsureGlowResources(dc, surfaceW, surfaceH, cfg.GlowIntensity * dpiScale);
            }
            else if (_glowTargetBitmap != null || _glowBlurEffect != null)
            {
                ReleaseTransientOffscreenResources();
            }
        }

        public void RenderFrame(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            ID2D1Bitmap1 backBufferTarget,
            int surfaceW,
            int surfaceH,
            float contentLeft,
            float contentTop,
            float contentWidth,
            float contentHeight,
            float dpiScale,
            float dtSec,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            AudioSpectrumAnalyzer analyzer,
            uint accentArgb,
            RgbaColor albumPrimary,
            RgbaColor albumSecondary)
        {
            if (dc == null || factory == null || backBufferTarget == null || cfg == null) return;
            EnsureDeviceResources(factory, dc);

            // 1. 平滑過渡專輯封面主／副色（~400ms）
            if (!_albumColorInited)
            {
                _smoothAlbumPrimary = albumPrimary;
                _smoothAlbumSecondary = albumSecondary;
                _albumColorInited = true;
            }
            else
            {
                float colBlend = 1f - MathF.Exp(-dtSec * 6.5f);
                _smoothAlbumPrimary = RgbaColor.Lerp(_smoothAlbumPrimary, albumPrimary, colBlend);
                _smoothAlbumSecondary = RgbaColor.Lerp(_smoothAlbumSecondary, albumSecondary, colBlend);
            }

            // 2. 取得最新 32 頻段頻譜與 128 點時域波形，計算各條柱目標高度與幀率無關平滑
            analyzer.CopySnapshot(_bands, _wave, out float masterPeak, out _);
            int barCount = Math.Clamp(cfg.BarCount, 4, MaxBars);
            UpdateTargetsAndPhysics(cfg, barCount, masterPeak, dtSec, timeSec);

            if (globalAlpha <= 0.002f) return;

            // 3. 繪製背景面板（可含桌布模糊與內縮邊框）
            if (cfg.BackgroundEnabled)
            {
                DrawBackgroundPanel(factory, dc, contentLeft, contentTop, contentWidth, contentHeight, dpiScale, globalAlpha, cfg);
            }

            // 4. 決定是否走霓虹外發光離屏管線（1/2 解析度降採樣＋SPEED 最佳化＋HARD 邊界，像素量降為 1/4）
            bool useGlow = cfg.GlowEnabled && cfg.GlowIntensity > 0
                && _glowTargetBitmap != null && _glowBlurEffect != null
                && _glowSourceW == surfaceW && _glowSourceH == surfaceH;
            if (useGlow)
            {
                float sx = _glowTargetW / (float)Math.Max(1, surfaceW);
                float sy = _glowTargetH / (float)Math.Max(1, surfaceH);
                float invSx = 1f / sx;
                float invSy = 1f / sy;
                float scaledStdDev = MathF.Max(0.8f, cfg.GlowIntensity * dpiScale * ((sx + sy) * 0.5f));
                SetEffectFloat(_glowBlurEffect.Object, (uint)D2D1_GAUSSIANBLUR_PROP.D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION, scaledStdDev);

                dc.SetTarget(_glowTargetBitmap.Object);
                dc.Clear(ColorF(0f, 0f, 0f, 0f));
                var downMat = new D2D_MATRIX_3X2_F { _11 = sx, _22 = sy };
                dc.SetTransform(ref downMat);
                DrawActiveStyle(factory, dc, contentLeft, contentTop, contentWidth, contentHeight, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);

                dc.SetTarget(backBufferTarget);
                _glowBlurEffect.Object.SetInput(0, _glowTargetBitmap.Object, true);
                var upMat = new D2D_MATRIX_3X2_F { _11 = invSx, _22 = invSy };
                dc.SetTransform(ref upMat);

                _glowBlurEffect.Object.GetOutput(out ID2D1Image glowImg);
                if (glowImg != null)
                {
                    try
                    {
                        dc.DrawImage(glowImg, IntPtr.Zero, IntPtr.Zero,
                            D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_LINEAR,
                            D2D1_COMPOSITE_MODE.D2D1_COMPOSITE_MODE_SOURCE_OVER);
                    }
                    finally { Marshal.ReleaseComObject(glowImg); }
                }

                // 還原 1:1 變換後直接於原生解析度繪製銳利前景，兼顧 1/4 光暈開銷與清晰邊緣
                var ident = IdentityMatrix();
                dc.SetTransform(ref ident);
                DrawActiveStyle(factory, dc, contentLeft, contentTop, contentWidth, contentHeight, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
            }
            else
            {
                DrawActiveStyle(factory, dc, contentLeft, contentTop, contentWidth, contentHeight, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
            }
        }

        // ==================== 目標映射與幀率無關阻尼物理 ====================

        private void UpdateTargetsAndPhysics(AudioVizConfig cfg, int barCount, float masterPeak, float dtSec, float timeSec)
        {
            float SampleBand(float t)
            {
                float pos = Math.Clamp(t, 0f, 1f) * (AudioSpectrumAnalyzer.BandCount - 1);
                int lo = (int)pos;
                int hi = Math.Min(lo + 1, AudioSpectrumAnalyzer.BandCount - 1);
                float frac = pos - lo;
                return _bands[lo] * (1f - frac) + _bands[hi] * frac;
            }

            float center = (barCount - 1) * 0.5f;
            float invCenter = 1f / MathF.Max(1f, center);

            if (cfg.Shape == AudioVizShape.Breathe)
            {
                float envRate = masterPeak > _breatheEnv ? 4.2f : 1.5f;
                _breatheEnv += (masterPeak - _breatheEnv) * (1f - MathF.Exp(-dtSec * envRate));
            }

            for (int i = 0; i < barCount; i++)
            {
                float freqT = barCount > 1 ? i / (float)(barCount - 1) : 0.5f;
                float target;

                switch (cfg.Shape)
                {
                    case AudioVizShape.Mountain:
                    {
                        float dist = MathF.Abs(i - center) * invCenter;
                        float e = SampleBand(dist);
                        float taper = 1.18f - dist * 0.48f;
                        target = (e + masterPeak * (0.12f - dist * 0.08f)) * taper;
                        break;
                    }
                    case AudioVizShape.Mirror:
                    {
                        float mirT = 1f - MathF.Abs(i - center) * invCenter;
                        float e = SampleBand(mirT);
                        target = (e + masterPeak * (0.06f + mirT * 0.08f)) * 1.08f;
                        break;
                    }
                    case AudioVizShape.Wave:
                    {
                        float phase = i * (2f * MathF.PI / barCount);
                        float wave = 0.58f + 0.42f * MathF.Sin(timeSec * 3.8f - phase);
                        target = SampleBand(freqT) * wave + masterPeak * 0.12f;
                        break;
                    }
                    case AudioVizShape.Breathe:
                    {
                        float rate = 0.65f + _seeds[i] * 0.22f;
                        float inhale = 0.5f + 0.5f * MathF.Sin(timeSec * rate + _seeds[i] * 1.4f);
                        target = inhale * (0.10f + _breatheEnv * 0.90f);
                        break;
                    }
                    case AudioVizShape.Radial:
                    {
                        // 環形左右對稱映對，收尾銜接零接縫
                        float symT = MathF.Abs(freqT * 2f - 1f);
                        target = SampleBand(symT);
                        break;
                    }
                    default:
                        target = SampleBand(freqT);
                        break;
                }

                _barTarget[i] = Math.Clamp(target, 0f, 1f);
            }

            // 幀率無關阻尼（60 FPS 與 144 FPS 手感一致）
            (float tauAttack, float tauDecay) = cfg.Shape switch
            {
                AudioVizShape.Stereo => (0.022f, 0.075f),
                AudioVizShape.PeakCaps => (0.018f, 0.068f),
                AudioVizShape.SegmentedLed => (0.020f, 0.072f),
                AudioVizShape.SmoothArea => (0.032f, 0.095f),
                AudioVizShape.Wave => (0.042f, 0.095f),
                AudioVizShape.Breathe => (0.085f, 0.160f),
                AudioVizShape.Capsule => (0.025f, 0.085f),
                _ => (0.028f, 0.082f),
            };

            float aUp = 1f - MathF.Exp(-dtSec / tauAttack);
            float aDn = 1f - MathF.Exp(-dtSec / tauDecay);

            for (int i = 0; i < barCount; i++)
            {
                float tgt = _barTarget[i];
                float cur = _barCurrent[i];
                float next = cur + (tgt - cur) * (tgt > cur ? aUp : aDn);
                _barCurrent[i] = MathF.Abs(next - tgt) < 0.0005f ? tgt : next;

                // 峰值浮標物理（PeakCaps 與 SegmentedLed 共用）
                if (_barCurrent[i] >= _peakCap[i])
                {
                    _peakCap[i] = _barCurrent[i];
                    _peakHoldSec[i] = 0.18f;
                    _peakVel[i] = 0f;
                }
                else
                {
                    if (_peakHoldSec[i] > 0f)
                    {
                        _peakHoldSec[i] -= dtSec;
                    }
                    else
                    {
                        _peakVel[i] += 2.6f * dtSec;
                        _peakCap[i] = MathF.Max(_barCurrent[i], _peakCap[i] - _peakVel[i] * dtSec);
                    }
                }
            }
        }

        // ==================== 背景面板與桌布模糊 ====================

        private void DrawBackgroundPanel(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float contentLeft,
            float contentTop,
            float contentWidth,
            float contentHeight,
            float dpiScale,
            float globalAlpha,
            AudioVizConfig cfg)
        {
            float pad = cfg.BackgroundPadding * dpiScale;
            var bgRect = new D2D_RECT_F(
                contentLeft - pad,
                contentTop - pad,
                contentLeft + contentWidth + pad,
                contentTop + contentHeight + pad);

            var r = cfg.BackgroundCornerRadius;
            float rTL = r.TL * dpiScale, rTR = r.TR * dpiScale, rBR = r.BR * dpiScale, rBL = r.BL * dpiScale;

            ID2D1PathGeometry bgGeo = CreateRoundedRectPath(factory, bgRect, rTL, rTR, rBR, rBL);
            if (bgGeo == null) return;
            try
            {
                if (_bgBlurEffect != null && cfg.BackgroundBlur > 0)
                {
                    _bgBlurEffect.Object.GetOutput(out ID2D1Image blurred);
                    if (blurred != null)
                    {
                        try
                        {
                            var lp = new D2D1_LAYER_PARAMETERS1
                            {
                                contentBounds = new D2D_RECT_F(-1e6f, -1e6f, 1e6f, 1e6f),
                                geometricMask = Marshal.GetIUnknownForObject(bgGeo),
                                maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
                                maskTransform = IdentityMatrix(),
                                opacity = globalAlpha,
                                opacityBrush = IntPtr.Zero,
                                layerOptions = D2D1_LAYER_OPTIONS1.D2D1_LAYER_OPTIONS1_NONE,
                            };
                            try
                            {
                                dc.PushLayer(ref lp, null);
                                dc.DrawImage(blurred, IntPtr.Zero, IntPtr.Zero,
                                    D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_LINEAR,
                                    D2D1_COMPOSITE_MODE.D2D1_COMPOSITE_MODE_SOURCE_OVER);
                                dc.PopLayer();
                            }
                            finally
                            {
                                if (lp.geometricMask != IntPtr.Zero) Marshal.Release(lp.geometricMask);
                            }
                        }
                        finally { Marshal.ReleaseComObject(blurred); }
                    }
                }

                SetBrushRgba(cfg.BackgroundColor, globalAlpha);
                dc.FillGeometry(bgGeo, _solidBrush.Object, null);

                if (cfg.BackgroundBorderSize > 0)
                {
                    float bw = MathF.Min(cfg.BackgroundBorderSize * dpiScale, MathF.Min(bgRect.right - bgRect.left, bgRect.bottom - bgRect.top) * 0.5f);
                    var innerRect = new D2D_RECT_F(bgRect.left + bw, bgRect.top + bw, bgRect.right - bw, bgRect.bottom - bw);
                    ID2D1PathGeometry innerGeo = CreateRoundedRectPath(
                        factory, innerRect,
                        MathF.Max(0f, rTL - bw), MathF.Max(0f, rTR - bw),
                        MathF.Max(0f, rBR - bw), MathF.Max(0f, rBL - bw));
                    if (innerGeo != null)
                    {
                        try
                        {
                            var geos = new ID2D1Geometry[] { bgGeo, innerGeo };
                            if (factory.CreateGeometryGroup(D2D1_FILL_MODE.D2D1_FILL_MODE_ALTERNATE, geos, 2, out ID2D1GeometryGroup ring).IsSuccess && ring != null)
                            {
                                try
                                {
                                    SetBrushRgba(cfg.BackgroundBorderColor, globalAlpha);
                                    dc.FillGeometry(ring, _solidBrush.Object, null);
                                }
                                finally { Marshal.ReleaseComObject(ring); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(innerGeo); }
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(bgGeo);
            }
        }

        // ==================== 13 種風格主分發 ====================

        private void DrawActiveStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            switch (cfg.Shape)
            {
                case AudioVizShape.Dots:
                    DrawDotsStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
                    break;
                case AudioVizShape.PeakCaps:
                    DrawBarsStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb, drawPeakCaps: true);
                    break;
                case AudioVizShape.SegmentedLed:
                    DrawSegmentedLedStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
                    break;
                case AudioVizShape.SmoothArea:
                    DrawSmoothAreaStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
                    break;
                case AudioVizShape.Reflection:
                    DrawReflectionStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
                    break;
                case AudioVizShape.Radial:
                    DrawRadialStyle(dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
                    break;
                case AudioVizShape.Capsule:
                    DrawCapsuleStyle(dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb);
                    break;
                case AudioVizShape.Oscilloscope:
                    DrawOscilloscopeStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, accentArgb);
                    break;
                default:
                    // Stereo / Mountain / Mirror / Wave / Breathe
                    DrawBarsStyle(factory, dc, bx, by, bw, bh, dpiScale, timeSec, globalAlpha, cfg, barCount, accentArgb, drawPeakCaps: false);
                    break;
            }
        }

        // ---- 1~5 & 7. 經典柱狀（Stereo / Mountain / Mirror / Wave / Breathe / PeakCaps） ----

        private void DrawBarsStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb,
            bool drawPeakCaps)
        {
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            float barW = cfg.BarWidth * dpiScale;
            float barGap = cfg.BarGap * dpiScale;
            float maxSize = cfg.BarMaxSize * dpiScale;
            float idleSize = MathF.Min(cfg.BarIdleSize * dpiScale, maxSize);
            float step = barW + barGap;
            var r = cfg.BarCornerRadius;
            float rTL = r.TL * dpiScale, rTR = r.TR * dpiScale, rBR = r.BR * dpiScale, rBL = r.BL * dpiScale;

            ID2D1LinearGradientBrush vertGrad = null;
            if (cfg.ColorMode == AudioVizColorMode.VerticalGradient)
                vertGrad = CreateAxisGradientBrush(dc, bx, by, bw, bh, horizontal, cfg.VerticalAnchor, cfg.GradientColor1, cfg.GradientColor2, globalAlpha);

            try
            {
                for (int i = 0; i < barCount; i++)
                {
                    float fac = Math.Clamp(_barCurrent[i], 0f, 1f);
                    float size = idleSize + fac * MathF.Max(0f, maxSize - idleSize);
                    if (size < 0.5f && !drawPeakCaps) continue;

                    ID2D1Brush brush;
                    RgbaColor col = ResolveBarColor(cfg, i, barCount, fac, timeSec, accentArgb);
                    if (vertGrad != null)
                    {
                        brush = vertGrad;
                    }
                    else
                    {
                        SetBrushRgba(col, globalAlpha);
                        brush = _solidBrush.Object;
                    }

                    if (size >= 0.5f)
                    {
                        D2D_RECT_F rect = ComputeBarRect(bx, by, maxSize, i * step, barW, size, horizontal, cfg.VerticalAnchor);
                        FillRoundedRectPerCorner(dc, factory, rect, brush, rTL, rTR, rBR, rBL);
                    }

                    if (drawPeakCaps)
                    {
                        float capFac = Math.Clamp(_peakCap[i], 0f, 1f);
                        float capDist = idleSize + capFac * MathF.Max(0f, maxSize - idleSize);
                        float capThick = MathF.Max(2.2f * dpiScale, MathF.Min(4f * dpiScale, barW * 0.45f));
                        if (capDist > idleSize + 1f)
                        {
                            RgbaColor capCol = cfg.ColorMode == AudioVizColorMode.VerticalGradient
                                ? cfg.GradientColor2
                                : RgbaColor.Lerp(col, new RgbaColor(255, 255, 255, 255), 0.35f);
                            SetBrushRgba(capCol, globalAlpha);

                            if (horizontal)
                            {
                                float x = bx + i * step;
                                if (cfg.VerticalAnchor == AudioVizAnchor.Middle)
                                {
                                    float cy = by + maxSize * 0.5f;
                                    float half = capDist * 0.5f;
                                    var topCap = new D2D1_ROUNDED_RECT { rect = new D2D_RECT_F(x, cy - half - capThick, x + barW, cy - half), radiusX = capThick * 0.5f, radiusY = capThick * 0.5f };
                                    var botCap = new D2D1_ROUNDED_RECT { rect = new D2D_RECT_F(x, cy + half, x + barW, cy + half + capThick), radiusX = capThick * 0.5f, radiusY = capThick * 0.5f };
                                    dc.FillRoundedRectangle(ref topCap, _solidBrush.Object);
                                    dc.FillRoundedRectangle(ref botCap, _solidBrush.Object);
                                }
                                else
                                {
                                    float capTop = cfg.VerticalAnchor == AudioVizAnchor.Top
                                        ? by + capDist + 1.5f * dpiScale
                                        : by + maxSize - capDist - capThick - 1.5f * dpiScale;
                                    capTop = Math.Clamp(capTop, by, by + maxSize - capThick);
                                    var capRect = new D2D1_ROUNDED_RECT { rect = new D2D_RECT_F(x, capTop, x + barW, capTop + capThick), radiusX = capThick * 0.5f, radiusY = capThick * 0.5f };
                                    dc.FillRoundedRectangle(ref capRect, _solidBrush.Object);
                                }
                            }
                            else
                            {
                                float y = by + i * step;
                                if (cfg.VerticalAnchor == AudioVizAnchor.Middle)
                                {
                                    float cx = bx + maxSize * 0.5f;
                                    float half = capDist * 0.5f;
                                    var lCap = new D2D1_ROUNDED_RECT { rect = new D2D_RECT_F(cx - half - capThick, y, cx - half, y + barW), radiusX = capThick * 0.5f, radiusY = capThick * 0.5f };
                                    var rCap = new D2D1_ROUNDED_RECT { rect = new D2D_RECT_F(cx + half, y, cx + half + capThick, y + barW), radiusX = capThick * 0.5f, radiusY = capThick * 0.5f };
                                    dc.FillRoundedRectangle(ref lCap, _solidBrush.Object);
                                    dc.FillRoundedRectangle(ref rCap, _solidBrush.Object);
                                }
                                else
                                {
                                    float capLeft = cfg.VerticalAnchor == AudioVizAnchor.Top
                                        ? bx + maxSize - capDist - capThick - 1.5f * dpiScale
                                        : bx + capDist + 1.5f * dpiScale;
                                    capLeft = Math.Clamp(capLeft, bx, bx + maxSize - capThick);
                                    var capRect = new D2D1_ROUNDED_RECT { rect = new D2D_RECT_F(capLeft, y, capLeft + capThick, y + barW), radiusX = capThick * 0.5f, radiusY = capThick * 0.5f };
                                    dc.FillRoundedRectangle(ref capRect, _solidBrush.Object);
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (vertGrad != null) Marshal.ReleaseComObject(vertGrad);
            }
        }

        // ---- 6. 點陣方塊（Dots） ----

        private void DrawDotsStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            float barW = cfg.BarWidth * dpiScale;
            float barGap = cfg.BarGap * dpiScale;
            float maxSize = cfg.BarMaxSize * dpiScale;
            float idleSize = MathF.Min(cfg.BarIdleSize * dpiScale, maxSize);
            float dotR = barW * 0.5f;
            float step = MathF.Max(1f, barW + barGap);
            var r = cfg.BarCornerRadius;
            float rTL = r.TL * dpiScale, rTR = r.TR * dpiScale, rBR = r.BR * dpiScale, rBL = r.BL * dpiScale;

            ID2D1LinearGradientBrush vertGrad = cfg.ColorMode == AudioVizColorMode.VerticalGradient
                ? CreateAxisGradientBrush(dc, bx, by, bw, bh, horizontal, cfg.VerticalAnchor, cfg.GradientColor1, cfg.GradientColor2, globalAlpha)
                : null;

            try
            {
                for (int i = 0; i < barCount; i++)
                {
                    float fac = Math.Clamp(_barCurrent[i], 0f, 1f);
                    float colSize = idleSize + fac * MathF.Max(0f, maxSize - idleSize);
                    if (colSize < 0.5f) continue;

                    ID2D1Brush brush;
                    if (vertGrad != null) brush = vertGrad;
                    else { SetBrushRgba(ResolveBarColor(cfg, i, barCount, fac, timeSec, accentArgb), globalAlpha); brush = _solidBrush.Object; }

                    int numDots = Math.Max(1, (int)(colSize / step));
                    for (int d = 0; d < numDots; d++)
                    {
                        if (horizontal)
                        {
                            float cx = bx + i * step + dotR;
                            if (cfg.VerticalAnchor == AudioVizAnchor.Top)
                            {
                                float cy = by + d * step + dotR;
                                if (cy + dotR > by + maxSize + 1f) break;
                                FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, cy - dotR, cx + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                            }
                            else if (cfg.VerticalAnchor == AudioVizAnchor.Middle)
                            {
                                float midY = by + maxSize * 0.5f;
                                if (d == 0)
                                    FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, midY - dotR, cx + dotR, midY + dotR), brush, rTL, rTR, rBR, rBL);
                                else
                                {
                                    float up = midY - d * step, dn = midY + d * step;
                                    bool uOk = up - dotR >= by - 0.5f, dOk = dn + dotR <= by + maxSize + 0.5f;
                                    if (uOk) FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, up - dotR, cx + dotR, up + dotR), brush, rTL, rTR, rBR, rBL);
                                    if (dOk) FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, dn - dotR, cx + dotR, dn + dotR), brush, rTL, rTR, rBR, rBL);
                                    if (!uOk && !dOk) break;
                                }
                            }
                            else
                            {
                                float cy = by + maxSize - d * step - dotR;
                                if (cy - dotR < by - 1f) break;
                                FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, cy - dotR, cx + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                            }
                        }
                        else
                        {
                            float cy = by + i * step + dotR;
                            if (cfg.VerticalAnchor == AudioVizAnchor.Top)
                            {
                                float cx = bx + maxSize - d * step - dotR;
                                if (cx - dotR < bx - 1f) break;
                                FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, cy - dotR, cx + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                            }
                            else if (cfg.VerticalAnchor == AudioVizAnchor.Middle)
                            {
                                float midX = bx + maxSize * 0.5f;
                                if (d == 0)
                                    FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(midX - dotR, cy - dotR, midX + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                                else
                                {
                                    float lx = midX - d * step, rx = midX + d * step;
                                    bool lOk = lx - dotR >= bx - 0.5f, rOk = rx + dotR <= bx + maxSize + 0.5f;
                                    if (lOk) FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(lx - dotR, cy - dotR, lx + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                                    if (rOk) FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(rx - dotR, cy - dotR, rx + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                                    if (!lOk && !rOk) break;
                                }
                            }
                            else
                            {
                                float cx = bx + d * step + dotR;
                                if (cx + dotR > bx + maxSize + 1f) break;
                                FillRoundedRectPerCorner(dc, factory, new D2D_RECT_F(cx - dotR, cy - dotR, cx + dotR, cy + dotR), brush, rTL, rTR, rBR, rBL);
                            }
                        }
                    }
                }
            }
            finally
            {
                if (vertGrad != null) Marshal.ReleaseComObject(vertGrad);
            }
        }

        // ---- 8. 分段 LED 燈珠（SegmentedLed） ----

        private void DrawSegmentedLedStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            float barW = cfg.BarWidth * dpiScale;
            float barGap = cfg.BarGap * dpiScale;
            float maxSize = cfg.BarMaxSize * dpiScale;
            float idleSize = MathF.Min(cfg.BarIdleSize * dpiScale, maxSize);
            float step = barW + barGap;
            float segThick = MathF.Max(3f * dpiScale, MathF.Min(6f * dpiScale, maxSize / 18f));
            float segGap = MathF.Max(2f * dpiScale, segThick * 0.45f);
            float segStep = segThick + segGap;
            int maxSegs = Math.Max(1, (int)(maxSize / segStep));
            float rad = MathF.Min(segThick * 0.35f, cfg.BarCornerRadius.TL * dpiScale);

            for (int i = 0; i < barCount; i++)
            {
                float fac = Math.Clamp(_barCurrent[i], 0f, 1f);
                float size = idleSize + fac * MathF.Max(0f, maxSize - idleSize);
                float litFloat = size / segStep;
                int litCount = Math.Clamp((int)MathF.Ceiling(litFloat), size > 0.5f ? 1 : 0, maxSegs);

                int peakSeg = Math.Clamp((int)((idleSize + _peakCap[i] * MathF.Max(0f, maxSize - idleSize)) / segStep), 0, maxSegs - 1);

                for (int s = 0; s < litCount; s++)
                {
                    float segFrac = maxSegs > 1 ? s / (float)(maxSegs - 1) : 1f;
                    float edgeAlpha = (s == litCount - 1) ? Math.Clamp(litFloat - s, 0.25f, 1f) : 1f;
                    RgbaColor segCol = cfg.ColorMode == AudioVizColorMode.VerticalGradient
                        ? RgbaColor.Lerp(cfg.GradientColor1, cfg.GradientColor2, segFrac)
                        : ResolveBarColor(cfg, i, barCount, MathF.Max(fac, segFrac * 0.85f), timeSec, accentArgb);
                    SetBrushRgba(segCol, globalAlpha * edgeAlpha);
                    DrawLedBrick(dc, bx, by, maxSize, i * step, barW, s, segStep, segThick, rad, horizontal, cfg.VerticalAnchor);
                }

                // 頂端獨立發光峰值燈珠
                if (peakSeg >= litCount && _peakCap[i] > 0.04f)
                {
                    RgbaColor pCol = cfg.ColorMode == AudioVizColorMode.VerticalGradient
                        ? cfg.GradientColor2
                        : RgbaColor.Lerp(ResolveBarColor(cfg, i, barCount, 1f, timeSec, accentArgb), new RgbaColor(255, 255, 255, 255), 0.3f);
                    SetBrushRgba(pCol, globalAlpha * 0.92f);
                    DrawLedBrick(dc, bx, by, maxSize, i * step, barW, peakSeg, segStep, segThick, rad, horizontal, cfg.VerticalAnchor);
                }
            }
        }

        private void DrawLedBrick(
            ID2D1DeviceContext dc, float bx, float by, float maxSize,
            float offsetAlongBars, float barW, int segIdx, float segStep, float segThick, float rad,
            bool horizontal, AudioVizAnchor anchor)
        {
            bool flat = rad < 0.3f;
            if (horizontal)
            {
                float x = bx + offsetAlongBars;
                if (anchor == AudioVizAnchor.Middle)
                {
                    float mid = by + maxSize * 0.5f;
                    float d = segIdx * segStep * 0.5f;
                    var ru = new D2D_RECT_F(x, mid - d - segThick, x + barW, mid - d);
                    var rl = new D2D_RECT_F(x, mid + d, x + barW, mid + d + segThick);
                    if (ru.top >= by - 1f) FillLedRect(dc, ru, rad, flat);
                    if (rl.bottom <= by + maxSize + 1f) FillLedRect(dc, rl, rad, flat);
                }
                else
                {
                    float y = anchor == AudioVizAnchor.Top
                        ? by + segIdx * segStep
                        : by + maxSize - (segIdx + 1) * segStep + (segStep - segThick);
                    FillLedRect(dc, new D2D_RECT_F(x, y, x + barW, y + segThick), rad, flat);
                }
            }
            else
            {
                float y = by + offsetAlongBars;
                if (anchor == AudioVizAnchor.Middle)
                {
                    float mid = bx + maxSize * 0.5f;
                    float d = segIdx * segStep * 0.5f;
                    var rl = new D2D_RECT_F(mid - d - segThick, y, mid - d, y + barW);
                    var rr = new D2D_RECT_F(mid + d, y, mid + d + segThick, y + barW);
                    if (rl.left >= bx - 1f) FillLedRect(dc, rl, rad, flat);
                    if (rr.right <= bx + maxSize + 1f) FillLedRect(dc, rr, rad, flat);
                }
                else
                {
                    float x = anchor == AudioVizAnchor.Top
                        ? bx + maxSize - (segIdx + 1) * segStep + (segStep - segThick)
                        : bx + segIdx * segStep;
                    FillLedRect(dc, new D2D_RECT_F(x, y, x + segThick, y + barW), rad, flat);
                }
            }
        }

        private void FillLedRect(ID2D1DeviceContext dc, D2D_RECT_F rect, float rad, bool flat)
        {
            if (flat)
            {
                dc.FillRectangle(ref rect, _solidBrush.Object);
            }
            else
            {
                var rr = new D2D1_ROUNDED_RECT { rect = rect, radiusX = rad, radiusY = rad };
                dc.FillRoundedRectangle(ref rr, _solidBrush.Object);
            }
        }

        // ---- 9. 絲滑曲線山巒（SmoothArea） ----

        private void DrawSmoothAreaStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            int ptsCount = Math.Clamp(barCount, 4, MaxBars);
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            float maxSize = cfg.BarMaxSize * dpiScale;
            float idleSize = MathF.Min(cfg.BarIdleSize * dpiScale, maxSize);
            float axisLen = horizontal ? bw : bh;

            var pts = new D2D_POINT_2F[ptsCount];
            float baseCoord;
            if (horizontal)
            {
                baseCoord = cfg.VerticalAnchor == AudioVizAnchor.Top ? by : (cfg.VerticalAnchor == AudioVizAnchor.Middle ? by + maxSize * 0.5f : by + maxSize);
                for (int i = 0; i < ptsCount; i++)
                {
                    float x = bx + (ptsCount > 1 ? axisLen * i / (ptsCount - 1) : axisLen * 0.5f);
                    float sz = idleSize + Math.Clamp(_barCurrent[i], 0f, 1f) * MathF.Max(0f, maxSize - idleSize);
                    float y = cfg.VerticalAnchor == AudioVizAnchor.Top ? by + sz
                            : cfg.VerticalAnchor == AudioVizAnchor.Middle ? baseCoord - sz * 0.5f
                            : by + maxSize - sz;
                    pts[i] = new D2D_POINT_2F(x, y);
                }
            }
            else
            {
                baseCoord = cfg.VerticalAnchor == AudioVizAnchor.Top ? bx + maxSize : (cfg.VerticalAnchor == AudioVizAnchor.Middle ? bx + maxSize * 0.5f : bx);
                for (int i = 0; i < ptsCount; i++)
                {
                    float y = by + (ptsCount > 1 ? axisLen * i / (ptsCount - 1) : axisLen * 0.5f);
                    float sz = idleSize + Math.Clamp(_barCurrent[i], 0f, 1f) * MathF.Max(0f, maxSize - idleSize);
                    float x = cfg.VerticalAnchor == AudioVizAnchor.Top ? bx + maxSize - sz
                            : cfg.VerticalAnchor == AudioVizAnchor.Middle ? baseCoord + sz * 0.5f
                            : bx + sz;
                    pts[i] = new D2D_POINT_2F(x, y);
                }
            }

            RgbaColor cStart = ResolveBarColor(cfg, 0, ptsCount, 0.7f, timeSec, accentArgb);
            RgbaColor cEnd = ResolveBarColor(cfg, ptsCount - 1, ptsCount, 0.85f, timeSec, accentArgb);
            RgbaColor topCol = cfg.ColorMode == AudioVizColorMode.VerticalGradient ? cfg.GradientColor2 : RgbaColor.Lerp(cStart, cEnd, 0.5f);
            RgbaColor baseCol = cfg.ColorMode == AudioVizColorMode.VerticalGradient ? cfg.GradientColor1 : cStart;

            ID2D1PathGeometry fillGeo = BuildCatmullRomGeometry(factory, pts, closedArea: true, horizontal, baseCoord);
            ID2D1PathGeometry strokeGeo = BuildCatmullRomGeometry(factory, pts, closedArea: false, horizontal, baseCoord);
            ID2D1LinearGradientBrush fillBrush = CreateAxisGradientBrush(
                dc, bx, by, bw, bh, horizontal, cfg.VerticalAnchor,
                new RgbaColor((byte)(baseCol.A * 0.10f), baseCol.R, baseCol.G, baseCol.B),
                new RgbaColor((byte)(topCol.A * 0.62f), topCol.R, topCol.G, topCol.B),
                globalAlpha);
            ID2D1LinearGradientBrush strokeBrush = CreateSpanGradientBrush(dc, bx, by, bw, bh, horizontal, cStart, cEnd, globalAlpha);

            try
            {
                if (fillGeo != null && fillBrush != null)
                    dc.FillGeometry(fillGeo, fillBrush, null);
                if (strokeGeo != null && strokeBrush != null)
                    dc.DrawGeometry(strokeGeo, strokeBrush, 2.2f * dpiScale, _roundStroke?.Object);
            }
            finally
            {
                if (fillGeo != null) Marshal.ReleaseComObject(fillGeo);
                if (strokeGeo != null) Marshal.ReleaseComObject(strokeGeo);
                if (fillBrush != null) Marshal.ReleaseComObject(fillBrush);
                if (strokeBrush != null) Marshal.ReleaseComObject(strokeBrush);
            }
        }

        // ---- 10. 鏡面水波倒影（Reflection） ----

        private void DrawReflectionStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            float barW = cfg.BarWidth * dpiScale;
            float barGap = cfg.BarGap * dpiScale;
            float maxSize = cfg.BarMaxSize * dpiScale;
            float idleSize = MathF.Min(cfg.BarIdleSize * dpiScale, maxSize * 0.5f);
            float step = barW + barGap;
            float primaryMax = maxSize * 0.68f;
            float reflMax = maxSize * 0.30f;
            float gapMid = MathF.Max(1.5f * dpiScale, maxSize * 0.02f);
            float rad = MathF.Min(barW * 0.5f, cfg.BarCornerRadius.TL * dpiScale);

            // 中軸微光細線
            RgbaColor axisCol = ResolveBarColor(cfg, barCount / 2, barCount, 0.5f, timeSec, accentArgb);
            SetBrushRgba(axisCol, globalAlpha * 0.28f);
            if (horizontal)
            {
                float midY = by + primaryMax + gapMid * 0.5f;
                dc.DrawLine(new D2D_POINT_2F(bx, midY), new D2D_POINT_2F(bx + bw, midY), _solidBrush.Object, 1f * dpiScale, null);
            }
            else
            {
                float midX = bx + primaryMax + gapMid * 0.5f;
                dc.DrawLine(new D2D_POINT_2F(midX, by), new D2D_POINT_2F(midX, by + bh), _solidBrush.Object, 1f * dpiScale, null);
            }

            for (int i = 0; i < barCount; i++)
            {
                float fac = Math.Clamp(_barCurrent[i], 0f, 1f);
                float pSize = idleSize * 0.7f + fac * MathF.Max(0f, primaryMax - idleSize * 0.7f);
                float rSize = idleSize * 0.35f + fac * MathF.Max(0f, reflMax - idleSize * 0.35f);
                RgbaColor col = ResolveBarColor(cfg, i, barCount, fac, timeSec, accentArgb);

                if (horizontal)
                {
                    float x = bx + i * step;
                    // 上方主柱
                    SetBrushRgba(col, globalAlpha);
                    var topRect = new D2D_RECT_F(x, by + primaryMax - pSize, x + barW, by + primaryMax);
                    FillRoundedRectPerCorner(dc, factory, topRect, _solidBrush.Object, rad, rad, rad * 0.25f, rad * 0.25f);

                    // 下方半透明水波倒影
                    SetBrushRgba(col, globalAlpha * 0.34f);
                    float rTop = by + primaryMax + gapMid;
                    var botRect = new D2D_RECT_F(x, rTop, x + barW, rTop + rSize);
                    FillRoundedRectPerCorner(dc, factory, botRect, _solidBrush.Object, rad * 0.25f, rad * 0.25f, rad, rad);
                }
                else
                {
                    float y = by + i * step;
                    SetBrushRgba(col, globalAlpha);
                    var leftRect = new D2D_RECT_F(bx + primaryMax - pSize, y, bx + primaryMax, y + barW);
                    FillRoundedRectPerCorner(dc, factory, leftRect, _solidBrush.Object, rad, rad * 0.25f, rad * 0.25f, rad);

                    SetBrushRgba(col, globalAlpha * 0.34f);
                    float rLeft = bx + primaryMax + gapMid;
                    var rightRect = new D2D_RECT_F(rLeft, y, rLeft + rSize, y + barW);
                    FillRoundedRectPerCorner(dc, factory, rightRect, _solidBrush.Object, rad * 0.25f, rad, rad, rad * 0.25f);
                }
            }
        }

        // ---- 11. 環形放射音波（Radial） ----

        private void DrawRadialStyle(
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            float side = MathF.Min(bw, bh);
            float cx = bx + bw * 0.5f;
            float cy = by + bh * 0.5f;
            float outerMaxR = side * 0.49f;
            float baseR = outerMaxR * 0.44f;
            float maxSpoke = outerMaxR - baseR;
            float idleSpoke = MathF.Min(cfg.BarIdleSize * dpiScale, maxSpoke * 0.4f);
            float strokeW = MathF.Max(1.5f * dpiScale, MathF.Min(cfg.BarWidth * dpiScale, (2f * MathF.PI * baseR / Math.Max(4, barCount)) * 0.72f));

            // 內圈微光基礎圓環
            RgbaColor ringCol = ResolveBarColor(cfg, 0, barCount, 0.35f, timeSec, accentArgb);
            SetBrushRgba(ringCol, globalAlpha * 0.30f);
            var ell = new D2D1_ELLIPSE { point = new D2D_POINT_2F(cx, cy), radiusX = baseR, radiusY = baseR };
            dc.DrawEllipse(ref ell, _solidBrush.Object, 1.5f * dpiScale, null);

            float angleStep = 2f * MathF.PI / barCount;
            for (int i = 0; i < barCount; i++)
            {
                float fac = Math.Clamp(_barCurrent[i], 0f, 1f);
                float len = idleSpoke + fac * MathF.Max(0f, maxSpoke - idleSpoke);
                if (len < 0.5f) continue;

                float ang = i * angleStep - MathF.PI * 0.5f;
                float cos = MathF.Cos(ang);
                float sin = MathF.Sin(ang);

                float r0, r1;
                if (cfg.VerticalAnchor == AudioVizAnchor.Top)
                {
                    r1 = baseR;
                    r0 = MathF.Max(6f * dpiScale, baseR - len * 0.8f);
                }
                else if (cfg.VerticalAnchor == AudioVizAnchor.Middle)
                {
                    r0 = MathF.Max(6f * dpiScale, baseR - len * 0.38f);
                    r1 = baseR + len * 0.62f;
                }
                else
                {
                    r0 = baseR;
                    r1 = baseR + len;
                }

                RgbaColor col = cfg.ColorMode == AudioVizColorMode.VerticalGradient
                    ? RgbaColor.Lerp(cfg.GradientColor1, cfg.GradientColor2, fac)
                    : ResolveBarColor(cfg, i, barCount, fac, timeSec, accentArgb);
                SetBrushRgba(col, globalAlpha);

                dc.DrawLine(
                    new D2D_POINT_2F(cx + cos * r0, cy + sin * r0),
                    new D2D_POINT_2F(cx + cos * r1, cy + sin * r1),
                    _solidBrush.Object,
                    strokeW,
                    _roundStroke?.Object);
            }
        }

        // ---- 12. 懸浮膠囊柱（Capsule） ----

        private void DrawCapsuleStyle(
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            int barCount,
            uint accentArgb)
        {
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            float barW = cfg.BarWidth * dpiScale;
            float barGap = cfg.BarGap * dpiScale;
            float maxSize = cfg.BarMaxSize * dpiScale;
            float idleSize = MathF.Max(barW, MathF.Min(cfg.BarIdleSize * dpiScale, maxSize));
            float step = barW + barGap;
            float pillRad = barW * 0.5f;

            for (int i = 0; i < barCount; i++)
            {
                float fac = Math.Clamp(_barCurrent[i], 0f, 1f);
                float peakFac = Math.Clamp(_peakCap[i], 0f, 1f);
                float size = idleSize + fac * MathF.Max(0f, maxSize - idleSize);
                float haloSize = idleSize + peakFac * MathF.Max(0f, maxSize - idleSize);

                RgbaColor col = cfg.ColorMode == AudioVizColorMode.VerticalGradient
                    ? RgbaColor.Lerp(cfg.GradientColor1, cfg.GradientColor2, fac)
                    : ResolveBarColor(cfg, i, barCount, fac, timeSec, accentArgb);

                if (horizontal)
                {
                    float x = bx + i * step;
                    float cy = by + maxSize * 0.5f;
                    // 外層微光殘影膠囊
                    if (haloSize > size + 2f * dpiScale)
                    {
                        SetBrushRgba(col, globalAlpha * 0.24f);
                        var halo = new D2D1_ROUNDED_RECT
                        {
                            rect = new D2D_RECT_F(x, cy - haloSize * 0.5f, x + barW, cy + haloSize * 0.5f),
                            radiusX = pillRad,
                            radiusY = pillRad,
                        };
                        dc.FillRoundedRectangle(ref halo, _solidBrush.Object);
                    }
                    // 核心膠囊
                    SetBrushRgba(col, globalAlpha);
                    var pill = new D2D1_ROUNDED_RECT
                    {
                        rect = new D2D_RECT_F(x, cy - size * 0.5f, x + barW, cy + size * 0.5f),
                        radiusX = pillRad,
                        radiusY = pillRad,
                    };
                    dc.FillRoundedRectangle(ref pill, _solidBrush.Object);
                }
                else
                {
                    float y = by + i * step;
                    float cx = bx + maxSize * 0.5f;
                    if (haloSize > size + 2f * dpiScale)
                    {
                        SetBrushRgba(col, globalAlpha * 0.24f);
                        var halo = new D2D1_ROUNDED_RECT
                        {
                            rect = new D2D_RECT_F(cx - haloSize * 0.5f, y, cx + haloSize * 0.5f, y + barW),
                            radiusX = pillRad,
                            radiusY = pillRad,
                        };
                        dc.FillRoundedRectangle(ref halo, _solidBrush.Object);
                    }
                    SetBrushRgba(col, globalAlpha);
                    var pill = new D2D1_ROUNDED_RECT
                    {
                        rect = new D2D_RECT_F(cx - size * 0.5f, y, cx + size * 0.5f, y + barW),
                        radiusX = pillRad,
                        radiusY = pillRad,
                    };
                    dc.FillRoundedRectangle(ref pill, _solidBrush.Object);
                }
            }
        }

        // ---- 13. 即時時域波形示波器（Oscilloscope） ----

        private void DrawOscilloscopeStyle(
            ID2D1Factory1 factory,
            ID2D1DeviceContext dc,
            float bx,
            float by,
            float bw,
            float bh,
            float dpiScale,
            float timeSec,
            float globalAlpha,
            AudioVizConfig cfg,
            uint accentArgb)
        {
            bool horizontal = cfg.Orientation == AudioVizOrientation.Horizontal;
            int n = AudioSpectrumAnalyzer.WaveformPoints;
            var pts = new D2D_POINT_2F[n];

            if (horizontal)
            {
                float cy = by + bh * 0.5f;
                float amp = bh * 0.46f;
                for (int i = 0; i < n; i++)
                {
                    float t = i / (float)(n - 1);
                    // 兩端平緩視窗收束至中線，呈現優雅的絲帶感
                    float env = MathF.Sin(t * MathF.PI);
                    float envSmooth = MathF.Pow(env, 0.45f);
                    pts[i] = new D2D_POINT_2F(bx + t * bw, cy - _wave[i] * amp * envSmooth);
                }
            }
            else
            {
                float cx = bx + bw * 0.5f;
                float amp = bw * 0.46f;
                for (int i = 0; i < n; i++)
                {
                    float t = i / (float)(n - 1);
                    float envSmooth = MathF.Pow(MathF.Sin(t * MathF.PI), 0.45f);
                    pts[i] = new D2D_POINT_2F(cx + _wave[i] * amp * envSmooth, by + t * bh);
                }
            }

            ID2D1PathGeometry geo = BuildCatmullRomGeometry(factory, pts, closedArea: false, horizontal, 0f);
            if (geo == null) return;

            RgbaColor c0 = ResolveBarColor(cfg, 0, 10, 0.75f, timeSec, accentArgb);
            RgbaColor c1 = ResolveBarColor(cfg, 9, 10, 0.85f, timeSec, accentArgb);
            ID2D1LinearGradientBrush haloBrush = CreateSpanGradientBrush(dc, bx, by, bw, bh, horizontal, c0, c1, globalAlpha * 0.30f);
            ID2D1LinearGradientBrush coreBrush = CreateSpanGradientBrush(dc, bx, by, bw, bh, horizontal, c0, c1, globalAlpha);

            try
            {
                float coreW = MathF.Max(2.0f * dpiScale, MathF.Min(5.0f * dpiScale, cfg.BarWidth * 0.38f * dpiScale));
                if (haloBrush != null) dc.DrawGeometry(geo, haloBrush, coreW * 2.6f, _roundStroke?.Object);
                if (coreBrush != null) dc.DrawGeometry(geo, coreBrush, coreW, _roundStroke?.Object);
            }
            finally
            {
                Marshal.ReleaseComObject(geo);
                if (haloBrush != null) Marshal.ReleaseComObject(haloBrush);
                if (coreBrush != null) Marshal.ReleaseComObject(coreBrush);
            }
        }

        // ==================== 色彩解析與幾何輔助 ====================

        private RgbaColor ResolveBarColor(AudioVizConfig cfg, int idx, int count, float fac, float timeSec, uint accentArgb)
        {
            float t = count > 1 ? idx / (float)(count - 1) : 0f;
            switch (cfg.ColorMode)
            {
                case AudioVizColorMode.Gradient:
                    return RgbaColor.Lerp(cfg.GradientColor1, cfg.GradientColor2, t);

                case AudioVizColorMode.ReactiveGradient:
                    return RgbaColor.Lerp(cfg.GradientColor1, cfg.GradientColor2, fac);

                case AudioVizColorMode.VerticalGradient:
                    return RgbaColor.Lerp(cfg.GradientColor1, cfg.GradientColor2, fac);

                case AudioVizColorMode.Rainbow:
                {
                    float hue = (t * 320f + timeSec * 28f) % 360f;
                    float val = 0.84f + 0.16f * fac;
                    return RgbaColor.FromHsv(hue, 0.82f, val, cfg.Color.A);
                }

                case AudioVizColorMode.Accent:
                    return RgbaColor.FromArgb(accentArgb);

                case AudioVizColorMode.AlbumArt:
                    return _smoothAlbumPrimary;

                case AudioVizColorMode.DynamicAlbum:
                {
                    float mix = Math.Clamp(t * 0.58f + fac * 0.42f, 0f, 1f);
                    return RgbaColor.Lerp(_smoothAlbumPrimary, _smoothAlbumSecondary, mix);
                }

                case AudioVizColorMode.Acrylic:
                {
                    byte aa = (byte)Math.Clamp((int)(160f * fac + 32f), 32, 205);
                    return new RgbaColor(aa, cfg.Color.R, cfg.Color.G, cfg.Color.B);
                }

                default:
                    return cfg.Color;
            }
        }

        private void SetBrushRgba(RgbaColor c, float alphaMul)
        {
            float r = c.R / 255f;
            float g = c.G / 255f;
            float b = c.B / 255f;
            float a = Math.Clamp((c.A / 255f) * alphaMul, 0f, 1f);
            if (r == _lastBrushR && g == _lastBrushG && b == _lastBrushB && a == _lastBrushA)
                return;
            _lastBrushR = r;
            _lastBrushG = g;
            _lastBrushB = b;
            _lastBrushA = a;
            _solidBrush.Object.SetColor(ColorF(r, g, b, a));
        }

        private static D2D_RECT_F ComputeBarRect(
            float bx, float by, float maxSize, float offset, float barW, float size,
            bool horizontal, AudioVizAnchor anchor)
        {
            if (horizontal)
            {
                float x = bx + offset;
                float y0, y1;
                switch (anchor)
                {
                    case AudioVizAnchor.Top: y0 = by; y1 = by + size; break;
                    case AudioVizAnchor.Middle: y0 = by + (maxSize - size) * 0.5f; y1 = y0 + size; break;
                    default: y0 = by + maxSize - size; y1 = by + maxSize; break;
                }
                return new D2D_RECT_F(x, y0, x + barW, y1);
            }
            else
            {
                float y = by + offset;
                float x0, x1;
                switch (anchor)
                {
                    case AudioVizAnchor.Top: x1 = bx + maxSize; x0 = x1 - size; break;
                    case AudioVizAnchor.Middle: x0 = bx + (maxSize - size) * 0.5f; x1 = x0 + size; break;
                    default: x0 = bx; x1 = bx + size; break;
                }
                return new D2D_RECT_F(x0, y, x1, y + barW);
            }
        }

        private static void FillRoundedRectPerCorner(
            ID2D1DeviceContext dc, ID2D1Factory1 factory, D2D_RECT_F r, ID2D1Brush brush,
            float rTL, float rTR, float rBR, float rBL)
        {
            float w = r.right - r.left;
            float h = r.bottom - r.top;
            if (w <= 0.1f || h <= 0.1f) return;

            if (MathF.Abs(rTL - rTR) < 0.01f && MathF.Abs(rTR - rBR) < 0.01f && MathF.Abs(rBR - rBL) < 0.01f)
            {
                float cr = MathF.Min(rTL, MathF.Min(w, h) * 0.5f);
                var rr = new D2D1_ROUNDED_RECT { rect = r, radiusX = cr, radiusY = cr };
                dc.FillRoundedRectangle(ref rr, brush);
                return;
            }

            ID2D1PathGeometry geo = CreateRoundedRectPath(factory, r, rTL, rTR, rBR, rBL);
            if (geo == null) return;
            try { dc.FillGeometry(geo, brush, null); }
            finally { Marshal.ReleaseComObject(geo); }
        }

        private static ID2D1PathGeometry CreateRoundedRectPath(
            ID2D1Factory1 factory, D2D_RECT_F r,
            float rTL, float rTR, float rBR, float rBL)
        {
            float w = r.right - r.left, h = r.bottom - r.top;
            if (w <= 0.1f || h <= 0.1f) return null;
            float maxR = MathF.Min(w, h) * 0.5f;
            rTL = Math.Clamp(rTL, 0f, maxR);
            rTR = Math.Clamp(rTR, 0f, maxR);
            rBR = Math.Clamp(rBR, 0f, maxR);
            rBL = Math.Clamp(rBL, 0f, maxR);

            if (!factory.CreatePathGeometry(out ID2D1PathGeometry geo).IsSuccess || geo == null) return null;
            if (!geo.Open(out ID2D1GeometrySink sink).IsSuccess || sink == null)
            {
                Marshal.ReleaseComObject(geo);
                return null;
            }
            try
            {
                sink.SetFillMode(D2D1_FILL_MODE.D2D1_FILL_MODE_WINDING);
                sink.BeginFigure(new D2D_POINT_2F(r.left + rTL, r.top), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
                sink.AddLine(new D2D_POINT_2F(r.right - rTR, r.top));
                if (rTR > 0.05f)
                {
                    var arc = new D2D1_ARC_SEGMENT
                    {
                        point = new D2D_POINT_2F(r.right, r.top + rTR),
                        size = new D2D_SIZE_F(rTR, rTR),
                        rotationAngle = 0f,
                        sweepDirection = D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE,
                        arcSize = D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL,
                    };
                    sink.AddArc(ref arc);
                }
                sink.AddLine(new D2D_POINT_2F(r.right, r.bottom - rBR));
                if (rBR > 0.05f)
                {
                    var arc = new D2D1_ARC_SEGMENT
                    {
                        point = new D2D_POINT_2F(r.right - rBR, r.bottom),
                        size = new D2D_SIZE_F(rBR, rBR),
                        rotationAngle = 0f,
                        sweepDirection = D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE,
                        arcSize = D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL,
                    };
                    sink.AddArc(ref arc);
                }
                sink.AddLine(new D2D_POINT_2F(r.left + rBL, r.bottom));
                if (rBL > 0.05f)
                {
                    var arc = new D2D1_ARC_SEGMENT
                    {
                        point = new D2D_POINT_2F(r.left, r.bottom - rBL),
                        size = new D2D_SIZE_F(rBL, rBL),
                        rotationAngle = 0f,
                        sweepDirection = D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE,
                        arcSize = D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL,
                    };
                    sink.AddArc(ref arc);
                }
                sink.AddLine(new D2D_POINT_2F(r.left, r.top + rTL));
                if (rTL > 0.05f)
                {
                    var arc = new D2D1_ARC_SEGMENT
                    {
                        point = new D2D_POINT_2F(r.left + rTL, r.top),
                        size = new D2D_SIZE_F(rTL, rTL),
                        rotationAngle = 0f,
                        sweepDirection = D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE,
                        arcSize = D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL,
                    };
                    sink.AddArc(ref arc);
                }
                sink.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
                sink.Close();
                return geo;
            }
            catch
            {
                Marshal.ReleaseComObject(geo);
                return null;
            }
            finally
            {
                Marshal.ReleaseComObject(sink);
            }
        }

        private static ID2D1PathGeometry BuildCatmullRomGeometry(
            ID2D1Factory1 factory, D2D_POINT_2F[] pts, bool closedArea, bool horizontal, float baseCoord)
        {
            if (pts == null || pts.Length < 2) return null;
            if (!factory.CreatePathGeometry(out ID2D1PathGeometry geo).IsSuccess || geo == null) return null;
            if (!geo.Open(out ID2D1GeometrySink sink).IsSuccess || sink == null)
            {
                Marshal.ReleaseComObject(geo);
                return null;
            }

            try
            {
                sink.SetFillMode(D2D1_FILL_MODE.D2D1_FILL_MODE_WINDING);
                sink.BeginFigure(pts[0], closedArea ? D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED : D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_HOLLOW);
                int n = pts.Length;
                for (int i = 0; i < n - 1; i++)
                {
                    D2D_POINT_2F p0 = pts[Math.Max(0, i - 1)];
                    D2D_POINT_2F p1 = pts[i];
                    D2D_POINT_2F p2 = pts[i + 1];
                    D2D_POINT_2F p3 = pts[Math.Min(n - 1, i + 2)];

                    var seg = new D2D1_BEZIER_SEGMENT
                    {
                        point1 = new D2D_POINT_2F(p1.x + (p2.x - p0.x) / 6f, p1.y + (p2.y - p0.y) / 6f),
                        point2 = new D2D_POINT_2F(p2.x - (p3.x - p1.x) / 6f, p2.y - (p3.y - p1.y) / 6f),
                        point3 = p2,
                    };
                    sink.AddBezier(ref seg);
                }

                if (closedArea)
                {
                    if (horizontal)
                    {
                        sink.AddLine(new D2D_POINT_2F(pts[n - 1].x, baseCoord));
                        sink.AddLine(new D2D_POINT_2F(pts[0].x, baseCoord));
                    }
                    else
                    {
                        sink.AddLine(new D2D_POINT_2F(baseCoord, pts[n - 1].y));
                        sink.AddLine(new D2D_POINT_2F(baseCoord, pts[0].y));
                    }
                    sink.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
                }
                else
                {
                    sink.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
                }

                sink.Close();
                return geo;
            }
            catch
            {
                Marshal.ReleaseComObject(geo);
                return null;
            }
            finally
            {
                Marshal.ReleaseComObject(sink);
            }
        }

        private static ID2D1LinearGradientBrush CreateAxisGradientBrush(
            ID2D1DeviceContext dc, float bx, float by, float bw, float bh,
            bool horizontal, AudioVizAnchor anchor, RgbaColor baseCol, RgbaColor peakCol, float alphaMul)
        {
            D2D_POINT_2F p0, p1;
            if (horizontal)
            {
                p0 = anchor == AudioVizAnchor.Top ? new D2D_POINT_2F(0f, by) : new D2D_POINT_2F(0f, by + bh);
                p1 = anchor == AudioVizAnchor.Top ? new D2D_POINT_2F(0f, by + bh) : new D2D_POINT_2F(0f, by);
            }
            else
            {
                p0 = anchor == AudioVizAnchor.Top ? new D2D_POINT_2F(bx + bw, 0f) : new D2D_POINT_2F(bx, 0f);
                p1 = anchor == AudioVizAnchor.Top ? new D2D_POINT_2F(bx, 0f) : new D2D_POINT_2F(bx + bw, 0f);
            }
            return CreateTwoStopLinearBrush(dc, p0, p1, baseCol, peakCol, alphaMul);
        }

        private static ID2D1LinearGradientBrush CreateSpanGradientBrush(
            ID2D1DeviceContext dc, float bx, float by, float bw, float bh,
            bool horizontal, RgbaColor c0, RgbaColor c1, float alphaMul)
        {
            D2D_POINT_2F p0 = horizontal ? new D2D_POINT_2F(bx, 0f) : new D2D_POINT_2F(0f, by);
            D2D_POINT_2F p1 = horizontal ? new D2D_POINT_2F(bx + bw, 0f) : new D2D_POINT_2F(0f, by + bh);
            return CreateTwoStopLinearBrush(dc, p0, p1, c0, c1, alphaMul);
        }

        private static ID2D1LinearGradientBrush CreateTwoStopLinearBrush(
            ID2D1DeviceContext dc, D2D_POINT_2F p0, D2D_POINT_2F p1, RgbaColor c0, RgbaColor c1, float alphaMul)
        {
            var stops = new[]
            {
                new D2D1_GRADIENT_STOP { position = 0f, color = ColorF(c0.R / 255f, c0.G / 255f, c0.B / 255f, Math.Clamp(c0.A / 255f * alphaMul, 0f, 1f)) },
                new D2D1_GRADIENT_STOP { position = 1f, color = ColorF(c1.R / 255f, c1.G / 255f, c1.B / 255f, Math.Clamp(c1.A / 255f * alphaMul, 0f, 1f)) },
            };
            if (!dc.CreateGradientStopCollection(stops, 2, D2D1_GAMMA.D2D1_GAMMA_2_2, D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP, out ID2D1GradientStopCollection col).IsSuccess || col == null)
                return null;
            try
            {
                var props = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES { startPoint = p0, endPoint = p1 };
                if (dc.CreateLinearGradientBrush(ref props, IntPtr.Zero, col, out ID2D1LinearGradientBrush brush).IsSuccess)
                    return brush;
                return null;
            }
            finally { Marshal.ReleaseComObject(col); }
        }

        private bool EnsureGlowResources(ID2D1DeviceContext dc, int w, int h, float stdDev)
        {
            if (w <= 0 || h <= 0) return false;
            int gw = Math.Max(4, (w + 1) / 2);
            int gh = Math.Max(4, (h + 1) / 2);
            if (_glowTargetBitmap == null || _glowTargetW != gw || _glowTargetH != gh || _glowSourceW != w || _glowSourceH != h)
            {
                ReleaseCom(ref _glowBlurEffect);
                ReleaseCom(ref _glowTargetBitmap);

                var props = new D2D1_BITMAP_PROPERTIES1
                {
                    pixelFormat = new D2D1_PIXEL_FORMAT
                    {
                        format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX = 96f,
                    dpiY = 96f,
                    bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET,
                };
                if (!dc.CreateBitmap(new D2D_SIZE_U((uint)gw, (uint)gh), IntPtr.Zero, 0, ref props, out ID2D1Bitmap1 bmp).IsSuccess || bmp == null)
                    return false;
                _glowTargetBitmap = new ComObject<ID2D1Bitmap1>(bmp);
                _glowTargetW = gw;
                _glowTargetH = gh;
                _glowSourceW = w;
                _glowSourceH = h;
            }

            if (_glowBlurEffect == null)
            {
                if (!dc.CreateEffect(D2D1Constants.CLSID_D2D1GaussianBlur, out ID2D1Effect eff).IsSuccess || eff == null)
                    return false;
                _glowBlurEffect = new ComObject<ID2D1Effect>(eff);
                // 官方建議：SPEED 啟用激進預縮放＋線性濾波，HARD 避免邊界像素額外膨脹
                SetEffectUInt(eff, (uint)D2D1_GAUSSIANBLUR_PROP.D2D1_GAUSSIANBLUR_PROP_OPTIMIZATION, (uint)D2D1_GAUSSIANBLUR_OPTIMIZATION.D2D1_GAUSSIANBLUR_OPTIMIZATION_SPEED);
                SetEffectUInt(eff, (uint)D2D1_GAUSSIANBLUR_PROP.D2D1_GAUSSIANBLUR_PROP_BORDER_MODE, (uint)D2D1_BORDER_MODE.D2D1_BORDER_MODE_HARD);
            }

            SetEffectFloat(_glowBlurEffect.Object, (uint)D2D1_GAUSSIANBLUR_PROP.D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION, MathF.Max(0.8f, stdDev * 0.5f));
            return true;
        }

        private static void SetEffectFloat(ID2D1Effect eff, uint index, float val)
        {
            byte[] bytes = BitConverter.GetBytes(val);
            eff.SetValue(index, D2D1_PROPERTY_TYPE.D2D1_PROPERTY_TYPE_FLOAT, bytes, bytes.Length);
        }

        private static void SetEffectUInt(ID2D1Effect eff, uint index, uint val)
        {
            byte[] bytes = BitConverter.GetBytes(val);
            eff.SetValue(index, D2D1_PROPERTY_TYPE.D2D1_PROPERTY_TYPE_UINT32, bytes, bytes.Length);
        }

        private static _D3DCOLORVALUE ColorF(float r, float g, float b, float a)
            => new _D3DCOLORVALUE { r = r, g = g, b = b, a = a };

        private static D2D_MATRIX_3X2_F IdentityMatrix()
            => new D2D_MATRIX_3X2_F { _11 = 1f, _22 = 1f };

        private static void ReleaseCom<T>(ref IComObject<T> com)
        {
            if (com != null)
            {
                try { com.Dispose(); } catch { }
                com = null;
            }
        }
    }
}
