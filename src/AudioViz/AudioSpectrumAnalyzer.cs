using System;
using System.Diagnostics;
using System.Numerics;

namespace FluentMonitor
{
    /// <summary>
    /// 即時音訊頻譜分析器：
    /// <list type="bullet">
    /// <item>2048 點 Radix-2 FFT（渲染幀對齊觸發，預設最高 60 Hz，避免 93.75 Hz 計算未呈現之冗餘幀）＋ Hann 窗（<see cref="Vector{T}"/> 向量化）。</item>
    /// <item>32 個人耳對數頻段（20 Hz – 16 kHz），附低頻連續插值避免相鄰條柱僵硬重複。</item>
    /// <item><b>雙層動態自動增減益（Dual-Layer AGC）＋軟膝蓋壓縮（Soft-Knee Headroom）＋頻譜通量瞬態增強</b>：
    /// 即使播放磚牆壓縮的大音量音樂，一般段落也靈動跳動在目標區間（預設 65%–82%），僅鼓點與重音瞬態衝至 92%–100%，絕不卡死滿條；
    /// 小音量歌曲則平順提升增益並設有雜訊門檻避免靜音亂抖。</item>
    /// <item>同步維護 128 點正規化時域波形緩衝區，供示波器（Oscilloscope）風格使用。</item>
    /// </list>
    /// </summary>
    internal sealed class AudioSpectrumAnalyzer
    {
        public const int FftSize = 2048;
        public const int HopSize = 512;
        public const int BandCount = 32;
        public const int WaveformPoints = 128;

        private const int RingCapacity = FftSize * 4;
        private const float NoiseGateGlobal = 0.00045f; // 約 -67 dBFS

        private readonly float[] _hann = new float[FftSize];
        private readonly float[] _twiddleRe = new float[FftSize / 2];
        private readonly float[] _twiddleIm = new float[FftSize / 2];

        private readonly float[] _ring = new float[RingCapacity];
        private readonly float[] _windowLinear = new float[FftSize];
        private int _ringHead;
        private int _ringCount;
        private int _samplesSinceFft;
        private volatile int _targetFps = 60;
        private long _lastActivityNotifyMs;

        /// <summary>有新音訊能量進入時觸發（已節流），供零喚醒渲染節拍器由靜音休眠即刻醒來。</summary>
        public event Action AudioActivity;

        private readonly float[] _re = new float[FftSize];
        private readonly float[] _im = new float[FftSize];
        private readonly float[] _magHalf = new float[FftSize / 2];

        // 32 頻段對數邊界（以浮點 FFT bin 表示，供精準低頻插值）
        private readonly float[] _bandBinEdges = new float[BandCount + 1];
        private readonly float[] _bandTilt = new float[BandCount];
        private uint _sampleRate = 48000;
        private int _configuredBinCount = FftSize / 2;
        private float _synthWavePhase;

        // 雙層 AGC 狀態
        private float _globalRef = 0.035f;
        private readonly float[] _bandPeak = new float[BandCount];
        private readonly float[] _prevEnergy = new float[BandCount];
        private readonly float[] _bandEnv = new float[BandCount];
        private readonly float[] _sortScratch = new float[BandCount];

        // 執行緒安全輸出快照（由擷取執行緒寫入、渲染執行緒唯讀複製）
        private readonly object _publishLock = new object();
        private readonly float[] _publishedBands = new float[BandCount];
        private readonly float[] _publishedWave = new float[WaveformPoints];
        private float _publishedMasterPeak;
        private long _lastAudibleTickMs;

        // 執行期參數（由 UI/Controller 更新，擷取執行緒無鎖讀取）
        private volatile AudioVizAgcMode _agcMode = AudioVizAgcMode.Dynamic;
        private volatile int _agcTargetLevel = 78;
        private volatile int _sensitivity = 100;
        private volatile AudioVizEqPreset _eqPreset = AudioVizEqPreset.Default;

        public AudioSpectrumAnalyzer()
        {
            for (int i = 0; i < FftSize; i++)
                _hann[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (FftSize - 1)));

            for (int i = 0; i < FftSize / 2; i++)
            {
                float ang = -2f * MathF.PI * i / FftSize;
                _twiddleRe[i] = MathF.Cos(ang);
                _twiddleIm[i] = MathF.Sin(ang);
            }

            // 粉紅雜訊補償斜率（低頻天然能量遠大於高頻，補償曲線讓 32 段分布自然平衡）
            for (int b = 0; b < BandCount; b++)
            {
                float t = b / (float)(BandCount - 1);
                // 低頻參考約 0.24，中頻約 0.06，高頻約 0.015（對數平順過渡）
                _bandTilt[b] = 0.24f * MathF.Pow(0.062f, t);
                _bandPeak[b] = _bandTilt[b];
            }

            ConfigureSampleRate(48000);
        }

        public void UpdateParams(AudioVizAgcMode agcMode, int agcTargetLevel, int sensitivity, AudioVizEqPreset eqPreset)
        {
            _agcMode = agcMode;
            _agcTargetLevel = Math.Clamp(agcTargetLevel, 50, 95);
            _sensitivity = Math.Clamp(sensitivity, 10, 300);
            _eqPreset = eqPreset;
        }

        /// <summary>同步視覺目標幀率，讓 FFT 步進與實際呈現幀率對齊（省去未呈現之多餘 FFT）。</summary>
        public void SetTargetFps(int fps) => _targetFps = Math.Clamp(fps, 15, 144);

        public void ConfigureSampleRate(uint sampleRate) => ConfigureBandMapping(sampleRate, FftSize / 2);

        private void ConfigureBandMapping(uint sampleRate, int binCount)
        {
            uint sr = sampleRate >= 8000 ? sampleRate : 48000;
            int bins = Math.Clamp(binCount, 64, 4096);
            if (_sampleRate == sr && _configuredBinCount == bins && _bandBinEdges[BandCount] > 0f)
                return;
            _sampleRate = sr;
            _configuredBinCount = bins;

            const float minFreq = 24f;
            float maxFreq = MathF.Min(16500f, _sampleRate * 0.46f);
            float ratio = maxFreq / minFreq;
            float fftLen = bins * 2f;

            for (int b = 0; b <= BandCount; b++)
            {
                float frac = b / (float)BandCount;
                float freq = minFreq * MathF.Pow(ratio, frac);
                float bin = freq * fftLen / _sampleRate;
                _bandBinEdges[b] = Math.Clamp(bin, 1f, bins - 2f);
            }
        }

        public void Reset()
        {
            _ringHead = 0;
            _ringCount = 0;
            _samplesSinceFft = 0;
            Array.Clear(_ring, 0, _ring.Length);
            _globalRef = 0.035f;
            for (int b = 0; b < BandCount; b++)
            {
                _bandPeak[b] = _bandTilt[b] * 0.25f;
                _prevEnergy[b] = 0f;
                _bandEnv[b] = 0f;
            }

            lock (_publishLock)
            {
                Array.Clear(_publishedBands, 0, _publishedBands.Length);
                Array.Clear(_publishedWave, 0, _publishedWave.Length);
                _publishedMasterPeak = 0f;
            }
        }

        /// <summary>將一批單聲道浮點取樣（範圍 [-1, 1]）寫入環形緩衝區，並依視覺目標幀率對齊推進最新一次 FFT／AGC 分析。</summary>
        public void PushMonoSamples(float[] samples, int count)
        {
            if (samples == null || count <= 0) return;

            // 分最多兩段區塊複製進環形緩衝（取代逐元素取模迴圈）
            int offset = 0;
            if (count >= RingCapacity)
            {
                offset = count - RingCapacity;
                count = RingCapacity;
            }
            int first = Math.Min(count, RingCapacity - _ringHead);
            Array.Copy(samples, offset, _ring, _ringHead, first);
            int second = count - first;
            if (second > 0)
                Array.Copy(samples, offset + first, _ring, 0, second);
            _ringHead = (_ringHead + count) % RingCapacity;
            _ringCount = Math.Min(RingCapacity, _ringCount + count);
            _samplesSinceFft += count;

            // 依目標 FPS 對齊步進（例如 48 kHz @ 60 FPS → 800 取樣一次；每批最多只分析最新視窗一次，
            // 絕不連續重算即將被覆蓋的中間幀）
            int fps = Math.Clamp(_targetFps, 15, 90);
            int minHop = Math.Clamp((int)(_sampleRate / (uint)fps), HopSize, FftSize);
            if (_ringCount >= FftSize && _samplesSinceFft >= minHop)
            {
                float frameSec = Math.Clamp(_samplesSinceFft / (float)_sampleRate, 0.006f, 0.08f);
                _samplesSinceFft = 0;
                AnalyzeLatestWindow(frameSec);
                PublishFrame();
            }
        }

        private float[] _extScaledBuf = new float[4096];

        /// <summary>
        /// 直接輸入外部已計算好的線性 FFT 幅度譜（例如 MusicBee 外掛於 WASAPI Exclusive / ASIO 獨佔模式下透過
        /// <c>NowPlaying_GetSpectrumData</c> 提供的即時頻譜），完整沿用 32 頻段對數映射、雙層 AGC 與軟膝蓋壓縮。
        /// </summary>
        public void PushExternalFftMagnitudes(float[] magnitudes, int binCount, uint sampleRate, float dtSec)
        {
            if (magnitudes == null || binCount < 32) return;
            ConfigureBandMapping(sampleRate, binCount);
            float frameSec = Math.Clamp(dtSec, 0.005f, 0.08f);

            // MusicBee 的 NowPlaying_GetSpectrumData 回傳幅度可能比本地 FFT 小 1–2 個數量級（實測起播 maxMag≈0.00035），
            // 若直接套用本地 FFT 寫死的 0.0045f × _bandTilt 下限，低頻（tilt=0.24）與中頻會被壓死，只剩高頻（tilt=0.015）會動。
            // 先依目前幀的峰值比例映射至本地 AGC 基準尺度，讓全頻段皆能均勻驅動。
            float rawMax = 0f;
            for (int i = 1; i < binCount; i++)
            {
                float v = magnitudes[i];
                if (v > rawMax) rawMax = v;
            }

            bool isAudible;
            if (rawMax > 1e-6f)
            {
                if (_extScaledBuf.Length < binCount)
                    _extScaledBuf = new float[binCount];
                float scale = Math.Clamp(0.25f / rawMax, 1f, 400f);
                for (int i = 0; i < binCount; i++)
                    _extScaledBuf[i] = magnitudes[i] * scale;
                isAudible = ProcessMagnitudeBands(_extScaledBuf, binCount, frameSec, hasTimeRms: false, timeRms: 0f);
            }
            else
            {
                isAudible = ProcessMagnitudeBands(magnitudes, binCount, frameSec, hasTimeRms: false, timeRms: 0f);
            }

            SynthesizeWaveformFromBands(isAudible, frameSec);
            PublishFrame();
        }

        /// <summary>當本輪無音訊封包或目標軟體靜音時，以自然重力讓頻譜平滑回落至零。</summary>
        public void DecayOnSilence(float dtSec)
        {
            float step = Math.Clamp(dtSec, 0.005f, 0.1f);
            float factor = MathF.Exp(-step * 10.5f);
            float maxBand = 0f;

            for (int b = 0; b < BandCount; b++)
            {
                _bandEnv[b] *= factor;
                if (_bandEnv[b] < 0.0008f) _bandEnv[b] = 0f;
                if (_bandEnv[b] > maxBand) maxBand = _bandEnv[b];
                _prevEnergy[b] *= 0.85f;
            }

            // 靜音時緩慢讓 AGC 基準回歸舒適預設值（不縮到過小，避免下首歌開頭爆條）
            _globalRef += (0.035f - _globalRef) * Math.Clamp(step * 0.6f, 0f, 0.2f);
            for (int b = 0; b < BandCount; b++)
                _bandPeak[b] += (_bandTilt[b] * 0.25f - _bandPeak[b]) * Math.Clamp(step * 0.6f, 0f, 0.2f);

            lock (_publishLock)
            {
                Array.Copy(_bandEnv, _publishedBands, BandCount);
                for (int i = 0; i < WaveformPoints; i++)
                    _publishedWave[i] *= factor;
                _publishedMasterPeak = maxBand;
            }
        }

        public void CopySnapshot(float[] bandsOut, float[] waveOut, out float masterPeak, out long lastAudibleTickMs)
        {
            lock (_publishLock)
            {
                if (bandsOut != null && bandsOut.Length >= BandCount)
                    Array.Copy(_publishedBands, bandsOut, BandCount);
                if (waveOut != null && waveOut.Length >= WaveformPoints)
                    Array.Copy(_publishedWave, waveOut, WaveformPoints);
                masterPeak = _publishedMasterPeak;
                lastAudibleTickMs = _lastAudibleTickMs;
            }
        }

        private void AnalyzeLatestWindow(float frameSec)
        {
            ConfigureBandMapping(_sampleRate, FftSize / 2);
            // 取環形緩衝尾端最新 FftSize 個連續取樣（最多 2 段 Array.Copy，消除內層迴圈取模）
            int readStart = (_ringHead - FftSize + RingCapacity) % RingCapacity;
            int tail = Math.Min(FftSize, RingCapacity - readStart);
            Array.Copy(_ring, readStart, _windowLinear, 0, tail);
            if (tail < FftSize)
                Array.Copy(_ring, 0, _windowLinear, tail, FftSize - tail);

            // SIMD 向量化計算 RMS 能量與 Hann 加窗
            float rmsTimeSq = 0f;
            int vecLen = Vector<float>.Count;
            int i = 0;
            if (Vector.IsHardwareAccelerated && FftSize >= vecLen)
            {
                var vSum = Vector<float>.Zero;
                for (; i <= FftSize - vecLen; i += vecLen)
                {
                    var vs = new Vector<float>(_windowLinear, i);
                    var vh = new Vector<float>(_hann, i);
                    vSum += vs * vs;
                    (vs * vh).CopyTo(_re, i);
                }
                for (int lane = 0; lane < vecLen; lane++) rmsTimeSq += vSum[lane];
            }
            for (; i < FftSize; i++)
            {
                float s = _windowLinear[i];
                rmsTimeSq += s * s;
                _re[i] = s * _hann[i];
            }
            Array.Clear(_im, 0, FftSize);
            float timeRms = MathF.Sqrt(rmsTimeSq / FftSize);

            RunRadix2Fft();

            float invNorm = 1f / (FftSize * 0.5f);
            for (int k = 0; k < FftSize / 2; k++)
                _magHalf[k] = MathF.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) * invNorm;

            bool isAudible = ProcessMagnitudeBands(_magHalf, FftSize / 2, frameSec, hasTimeRms: true, timeRms);
            AudioVizAgcMode mode = _agcMode;
            float sensMul = ComputeSensitivityMultiplier(_sensitivity, mode);

            // 4. 下採樣時域波形（供示波器風格使用，同樣經過全域 AGC 正規化）
            float waveGain = mode == AudioVizAgcMode.Off
                ? sensMul * 1.4f
                : Math.Clamp(0.65f / MathF.Max(0.03f, _globalRef * 0.5f), 0.6f, 6.5f) * sensMul;

            int stride = FftSize / WaveformPoints;
            lock (_publishLock)
            {
                for (int w = 0; w < WaveformPoints; w++)
                {
                    float s = _windowLinear[w * stride];
                    float normalized = isAudible ? MathF.Tanh(s * waveGain) : 0f;
                    _publishedWave[w] = _publishedWave[w] * 0.35f + normalized * 0.65f;
                }
            }
        }

        private bool ProcessMagnitudeBands(float[] magHalf, int binCount, float frameSec, bool hasTimeRms, float timeRms)
        {
            // 1. 計算 32 頻段原始能量（對低頻窄區間採雙線性插值，對寬區間採 RMS）
            Span<float> rawBand = stackalloc float[BandCount];
            int maxBinLo = Math.Max(1, binCount - 2);
            int maxBinHi = Math.Max(2, binCount - 1);
            for (int b = 0; b < BandCount; b++)
            {
                float fStart = _bandBinEdges[b];
                float fEnd = _bandBinEdges[b + 1];
                float energy;

                if (fEnd - fStart < 1.25f)
                {
                    float mid = (fStart + fEnd) * 0.5f;
                    int lo = Math.Clamp((int)MathF.Floor(mid), 1, maxBinLo);
                    float frac = mid - lo;
                    energy = magHalf[lo] * (1f - frac) + magHalf[lo + 1] * frac;
                }
                else
                {
                    int k0 = Math.Clamp((int)MathF.Floor(fStart), 1, maxBinLo);
                    int k1 = Math.Clamp((int)MathF.Ceiling(fEnd), k0 + 1, maxBinHi);
                    float sumSq = 0f;
                    int cnt = 0;
                    for (int k = k0; k < k1; k++)
                    {
                        float m = magHalf[k];
                        sumSq += m * m;
                        cnt++;
                    }
                    energy = cnt > 0 ? MathF.Sqrt(sumSq / cnt) : 0f;
                }

                rawBand[b] = energy;
                _sortScratch[b] = energy / MathF.Max(0.004f, _bandTilt[b]);
            }

            // 2. 計算 85 百分位全域正規化響度（避免單一頻率尖峰拉偏整體基準）
            Array.Sort(_sortScratch);
            float globalLevel = _sortScratch[(int)(BandCount * 0.84f)];
            float peakBandWeighted = _sortScratch[BandCount - 1];

            // 3. 參數與模式設定
            AudioVizAgcMode mode = _agcMode;
            float targetSteady = _agcTargetLevel / 100f; // 預設 0.78
            float sensMul = ComputeSensitivityMultiplier(_sensitivity, mode);
            GetEqMultipliers(_eqPreset, out float eqLow, out float eqMid, out float eqHigh);

            bool isAudible = hasTimeRms
                ? (timeRms > NoiseGateGlobal || peakBandWeighted > 0.008f)
                : (peakBandWeighted > 0.0008f);

            // 雙層 AGC 追蹤（僅在有聲時動態追蹤，靜音時不盲目壓低參考值）
            if (isAudible)
            {
                (float attackTau, float releaseTau, float bandBalance, float transientBoost) = mode switch
                {
                    AudioVizAgcMode.Gentle => (0.28f, 2.2f, 0.22f, 0.12f),
                    AudioVizAgcMode.Punchy => (0.09f, 1.0f, 0.36f, 0.48f),
                    _ => (0.15f, 1.4f, 0.32f, 0.28f), // Dynamic（預設）
                };

                float gAlphaUp = 1f - MathF.Exp(-frameSec / attackTau);
                float gAlphaDn = 1f - MathF.Exp(-frameSec / releaseTau);
                float globalObs = MathF.Max(0.0045f, globalLevel * 0.72f + peakBandWeighted * 0.28f);
                _globalRef += (globalObs - _globalRef) * (globalObs > _globalRef ? gAlphaUp : gAlphaDn);
                _globalRef = Math.Clamp(_globalRef, 0.0045f, 4.0f);

                float bAlphaUp = 1f - MathF.Exp(-frameSec / (attackTau * 1.3f));
                float bAlphaDn = 1f - MathF.Exp(-frameSec / (releaseTau * 1.3f));
                for (int b = 0; b < BandCount; b++)
                {
                    float e = rawBand[b];
                    float floor = _bandTilt[b] * 0.008f;
                    float obs = MathF.Max(floor, e);
                    _bandPeak[b] += (obs - _bandPeak[b]) * (obs > _bandPeak[b] ? bAlphaUp : bAlphaDn);
                }

                float maxOut = 0f;
                for (int b = 0; b < BandCount; b++)
                {
                    float t = b / (float)(BandCount - 1);
                    float eqMul = t < 0.30f ? eqLow : (t < 0.65f ? eqMid : eqHigh);
                    float e = rawBand[b];

                    float drive;
                    if (mode == AudioVizAgcMode.Off)
                    {
                        drive = (e / MathF.Max(0.005f, _bandTilt[b])) * sensMul * eqMul * 0.75f;
                    }
                    else
                    {
                        float globalBandRef = _globalRef * _bandTilt[b];
                        float refLevel = globalBandRef * (1f - bandBalance) + _bandPeak[b] * bandBalance;
                        refLevel = MathF.Max(refLevel, _bandTilt[b] * 0.0045f);

                        float normVal = (e / refLevel) * targetSteady * sensMul * eqMul;
                        float flux = MathF.Max(0f, e - _prevEnergy[b]) / refLevel;
                        float transient = MathF.Min(0.45f, flux * transientBoost * sensMul);
                        drive = normVal + transient;
                    }

                    float mag = SoftKneeCompress(drive, targetSteady);

                    float fallRate = (2.8f + t * 2.4f) * frameSec;
                    if (mag >= _bandEnv[b])
                    {
                        float riseBlend = mode == AudioVizAgcMode.Punchy ? 0.88f : 0.78f;
                        _bandEnv[b] += (mag - _bandEnv[b]) * riseBlend;
                    }
                    else
                    {
                        _bandEnv[b] = MathF.Max(mag, _bandEnv[b] - fallRate);
                    }

                    _prevEnergy[b] = e;
                    if (_bandEnv[b] > maxOut) maxOut = _bandEnv[b];
                }

                if (maxOut > 0.025f)
                    _lastAudibleTickMs = Environment.TickCount64;
            }
            else
            {
                float fall = MathF.Exp(-frameSec * 12f);
                for (int b = 0; b < BandCount; b++)
                {
                    _bandEnv[b] *= fall;
                    if (_bandEnv[b] < 0.0008f) _bandEnv[b] = 0f;
                    _prevEnergy[b] *= 0.8f;
                }
            }

            return isAudible;
        }

        /// <summary>外部僅提供 FFT 幅度譜時（如獨佔模式），以 8 組諧波合成流暢時域波形供示波器風格使用。</summary>
        private void SynthesizeWaveformFromBands(bool isAudible, float frameSec)
        {
            _synthWavePhase += frameSec * 14f;
            if (_synthWavePhase > MathF.PI * 200f) _synthWavePhase -= MathF.PI * 200f;

            lock (_publishLock)
            {
                if (!isAudible)
                {
                    float decay = MathF.Exp(-frameSec * 12f);
                    for (int i = 0; i < WaveformPoints; i++) _publishedWave[i] *= decay;
                    return;
                }

                for (int i = 0; i < WaveformPoints; i++)
                {
                    float x = i / (float)(WaveformPoints - 1);
                    float sum = 0f;
                    for (int h = 0; h < 8; h++)
                    {
                        float amp = _bandEnv[h * 4 + 1];
                        float freq = (h + 1) * 1.5f;
                        sum += amp * MathF.Sin(x * MathF.PI * 2f * freq + _synthWavePhase * (1f + h * 0.35f));
                    }
                    float normalized = MathF.Tanh(sum * 0.42f);
                    _publishedWave[i] = _publishedWave[i] * 0.35f + normalized * 0.65f;
                }
            }
        }

        private void PublishFrame()
        {
            float maxBand = 0f;
            for (int b = 0; b < BandCount; b++)
            {
                if (_bandEnv[b] > maxBand) maxBand = _bandEnv[b];
            }

            lock (_publishLock)
            {
                Array.Copy(_bandEnv, _publishedBands, BandCount);
                _publishedMasterPeak = maxBand;
            }

            if (maxBand > 0.01f)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs - _lastActivityNotifyMs >= 150)
                {
                    _lastActivityNotifyMs = nowMs;
                    AudioActivity?.Invoke();
                }
            }
        }

        /// <summary>
        /// 軟膝蓋壓縮曲線：低於膝蓋點線性展現細節，高於膝蓋點平滑漸近至 1.0，保留 18%–35% 瞬態 Headroom。
        /// </summary>
        internal static float SoftKneeCompress(float x, float targetSteady)
        {
            if (x <= 0f) return 0f;
            float knee = Math.Clamp(targetSteady * 0.76f, 0.38f, 0.74f);
            if (x <= knee) return x;
            float headroom = 1f - knee;
            float excess = (x - knee) / MathF.Max(0.05f, headroom * 1.35f);
            return Math.Clamp(knee + headroom * MathF.Tanh(excess), 0f, 1f);
        }

        private static float ComputeSensitivityMultiplier(int sensitivity, AudioVizAgcMode mode)
        {
            float t = Math.Clamp(sensitivity, 10, 300) / 100f;
            if (mode == AudioVizAgcMode.Off)
            {
                // 手動模式提供較寬廣增益範圍
                return t <= 1f ? 0.25f + t * t * 1.25f : 1.5f + (t - 1f) * 2.2f;
            }
            // AGC 啟用時，靈敏度作為 0.45x ~ 1.75x 柔和微調（不再像原版直接乘 5 倍硬爆滿條）
            return Math.Clamp(0.45f + t * 0.55f, 0.45f, 1.85f);
        }

        private static void GetEqMultipliers(AudioVizEqPreset eq, out float low, out float mid, out float high)
        {
            switch (eq)
            {
                case AudioVizEqPreset.Bass: low = 1.45f; mid = 0.85f; high = 0.72f; break;
                case AudioVizEqPreset.Rock: low = 1.18f; mid = 1.22f; high = 1.12f; break;
                case AudioVizEqPreset.Pop: low = 0.90f; mid = 1.12f; high = 1.32f; break;
                case AudioVizEqPreset.Jazz: low = 1.08f; mid = 0.95f; high = 0.84f; break;
                case AudioVizEqPreset.Electronic: low = 1.35f; mid = 0.82f; high = 1.32f; break;
                default: low = 1.0f; mid = 1.0f; high = 1.0f; break;
            }
        }

        private void RunRadix2Fft()
        {
            const int n = FftSize;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (_re[i], _re[j]) = (_re[j], _re[i]);
                    (_im[i], _im[j]) = (_im[j], _im[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1;
                int stride = n / len;
                for (int i = 0; i < n; i += len)
                {
                    for (int j = 0; j < half; j++)
                    {
                        float wRe = _twiddleRe[j * stride];
                        float wIm = _twiddleIm[j * stride];
                        int idx1 = i + j;
                        int idx2 = idx1 + half;
                        float uRe = _re[idx1];
                        float uIm = _im[idx1];
                        float vRe = _re[idx2] * wRe - _im[idx2] * wIm;
                        float vIm = _re[idx2] * wIm + _im[idx2] * wRe;
                        _re[idx1] = uRe + vRe;
                        _im[idx1] = uIm + vIm;
                        _re[idx2] = uRe - vRe;
                        _im[idx2] = uIm - vIm;
                    }
                }
            }
        }
    }
}
