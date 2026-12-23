using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace MusicBeePlugin
{
    /// <summary>
    /// 直接從 MusicBee 內部 BASS 混音器串流擷取即時 32-bit 浮點 PCM 音訊，
    /// 支援 WASAPI 獨佔（Exclusive）、WASAPI 共用、ASIO 與 DirectSound，並依 WASAPI/ASIO 輸出佇列延遲對齊實際聽覺時間點。
    /// 設計參考開源 MIT 授權專案 VisualBee (https://github.com/Taffyex/VisualBee)。
    /// </summary>
    internal sealed class BassAudioTap
    {
        private struct BassChannelInfo
        {
            public int freq;
            public int chans;
            public int flags;
            public int ctype;
            public int origres;
            public int plugin;
            public int sample;
            public IntPtr filename;
        }

        private struct WasapiInfo
        {
            public int initflags;
            public int freq;
            public int chans;
            public int format;
            public int buflen;
            public float volmax;
            public float volmin;
            public float volstep;
        }

        private static class Bass
        {
            [DllImport("bass.dll", EntryPoint = "BASS_ErrorGetCode")]
            public static extern int ErrorGetCode();

            [DllImport("bass.dll", EntryPoint = "BASS_ChannelGetInfo")]
            public static extern bool ChannelGetInfo(int handle, ref BassChannelInfo info);

            [DllImport("bass.dll", EntryPoint = "BASS_ChannelIsActive")]
            public static extern int ChannelIsActive(int handle);

            [DllImport("bass.dll", EntryPoint = "BASS_ChannelBytes2Seconds")]
            public static extern double ChannelBytes2Seconds(int handle, long position);

            [DllImport("bassmix.dll", EntryPoint = "BASS_Mixer_ChannelFlags")]
            public static extern int MixerChannelFlags(int handle, int flags, int mask);

            [DllImport("bassmix.dll", EntryPoint = "BASS_Mixer_ChannelGetData")]
            public static extern int MixerChannelGetData(int handle, [Out] float[] buffer, int length);

            [DllImport("bassmix.dll", EntryPoint = "BASS_Mixer_ChannelGetPosition")]
            public static extern long MixerChannelGetPosition(int handle, int mode);

            [DllImport("bassmix.dll", EntryPoint = "BASS_Mixer_ChannelGetMixer")]
            public static extern int MixerChannelGetMixer(int handle);

            [DllImport("bassmix.dll", EntryPoint = "BASS_Mixer_ChannelIsActive")]
            public static extern int MixerChannelIsActive(int handle);

            [DllImport("bassmix.dll", EntryPoint = "BASS_Mixer_StreamGetChannels")]
            public static extern int MixerStreamGetChannels(int mixer, [Out] int[] channels, int count);
        }

        private static class Wasapi
        {
            [DllImport("basswasapi.dll", EntryPoint = "BASS_WASAPI_IsStarted")]
            public static extern bool IsStarted();

            [DllImport("basswasapi.dll", EntryPoint = "BASS_WASAPI_GetData")]
            public static extern int GetData(IntPtr buffer, int length);

            [DllImport("basswasapi.dll", EntryPoint = "BASS_WASAPI_GetInfo")]
            public static extern bool GetInfo(out WasapiInfo info);
        }

        private static class Asio
        {
            [DllImport("bassasio.dll", EntryPoint = "BASS_ASIO_IsStarted")]
            public static extern bool IsStarted();

            [DllImport("bassasio.dll", EntryPoint = "BASS_ASIO_GetLatency")]
            public static extern int GetLatency(bool input);

            [DllImport("bassasio.dll", EntryPoint = "BASS_ASIO_GetRate")]
            public static extern double GetRate();
        }

        private const int BassDataFloat = 0x40000000;
        private const int BassPosByte = 0;
        private const int BassStreamDecode = 0x200000;
        private const int BassActivePlaying = 1;
        private const int BassMixerChanPause = 0x20000;
        private const int RingFrames = 262144;
        private const long RingMask = RingFrames - 1L;

        private FieldInfo _playerField;
        private FieldInfo _handleField;
        private Func<int> _handleGetter;
        private bool _bindTried;
        private static bool _noMixerIsActive;
        private bool _noWasapi;
        private bool _noAsio;

        private readonly int[] _sources = new int[16];
        private float[] _interleaved = new float[0];
        private float[] _ring = new float[0];
        private float[] _monoOut = new float[4096];

        private int _handle;
        private int _srcRate;
        private int _channels;
        private bool _decoding;

        private int _ringHandle;
        private int _ringRate;
        private int _ringChans;
        private long _offset;
        private long _ringAnchor = long.MinValue;
        private long _ringStart;
        private long _ringEnd;
        private int _segment;

        private int _lastSentSegment = -1;
        private long _lastSentHeard;

        public bool IsBound => _handleField != null;
        public string Status { get; private set; } = "unbound";
        public string LastProblem { get; private set; } = "";

        public void Bind(Delegate spectrumApi)
        {
            if (_bindTried) return;
            _bindTried = true;
            try
            {
                if (spectrumApi == null || spectrumApi.Method == null)
                {
                    Status = "spectrum API missing";
                    return;
                }
                MethodInfo api = spectrumApi.Method;
                if (api.DeclaringType == null || api.Module.Assembly == typeof(BassAudioTap).Assembly)
                {
                    Status = "spectrum API unavailable";
                    return;
                }
                if (!SearchIlForMixerGetData(api, null, -1, 0))
                {
                    Status = "BASS mixer handle not found";
                }
                else
                {
                    Status = "bound:" + (_playerField != null ? _playerField.DeclaringType.Name + "." + _playerField.Name + "->" : "") + _handleField.DeclaringType.Name + "." + _handleField.Name;
                }
            }
            catch (Exception ex)
            {
                _playerField = null;
                _handleField = null;
                _handleGetter = null;
                Status = "bind exception:" + ex.GetType().Name;
            }
        }

        public void Reset()
        {
            _ringHandle = 0;
            _handle = 0;
            _srcRate = 0;
            _lastSentSegment = -1;
            _lastSentHeard = 0;
        }

        /// <summary>
        /// 讀取自上次呼叫以來新播放到揚聲器的單聲道浮點 PCM 取樣（[-1, 1]）。
        /// </summary>
        public bool TryReadMonoDelta(out float[] monoSamples, out int count, out int sampleRate, out int channels, out bool decoding)
        {
            monoSamples = _monoOut;
            count = 0;
            sampleRate = 44100;
            channels = 2;
            decoding = false;

            if (_handleField == null) return false;
            try
            {
                if (!BeginTrack()) return false;
                if (!ReadAudio(pastFrames: 4096, aheadFrames: 4096, out long heardFrame)) return false;

                sampleRate = _ringRate > 0 ? _ringRate : 44100;
                channels = _ringChans > 0 ? _ringChans : 2;
                decoding = _decoding;

                long availStart = _ringStart;
                long availEnd = _ringEnd;
                long endFrame = Math.Min(heardFrame, availEnd);
                if (endFrame <= availStart) return false;

                long startFrame;
                if (_lastSentSegment != _segment || _lastSentHeard <= 0 || endFrame < _lastSentHeard || (endFrame - _lastSentHeard) > 4096)
                {
                    // 初次連線、切歌或拖拉進度：補齊最近 2048 點，讓下游 FFT 立即出首幀
                    long initial = Math.Min(2048L, endFrame - availStart);
                    startFrame = endFrame - initial;
                }
                else
                {
                    startFrame = Math.Max(_lastSentHeard, availStart);
                }

                long delta = endFrame - startFrame;
                if (delta <= 0) return false;
                if (delta > 4096)
                {
                    startFrame = endFrame - 4096;
                    delta = 4096;
                }

                int n = (int)delta;
                if (_monoOut.Length < n)
                    _monoOut = new float[Math.Max(n, _monoOut.Length * 2)];

                CopyMono(startFrame, n, _monoOut);
                _lastSentSegment = _segment;
                _lastSentHeard = endFrame;

                monoSamples = _monoOut;
                count = n;
                return true;
            }
            catch (Exception ex)
            {
                LastProblem = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private bool BeginTrack()
        {
            int cur = CurrentHandle();
            if (cur == 0)
            {
                _handle = 0;
                LastProblem = "handle=0";
                return false;
            }
            cur = PickSource(cur);
            if (cur == _handle && _srcRate > 0)
                return true;

            BassChannelInfo info = default;
            if (!Bass.ChannelGetInfo(cur, ref info) || info.freq <= 0 || info.chans <= 0)
            {
                LastProblem = "ChannelGetInfo failed err=" + Bass.ErrorGetCode();
                return false;
            }

            _handle = cur;
            _srcRate = info.freq;
            _channels = info.chans;
            _decoding = false;

            int mixer = Bass.MixerChannelGetMixer(cur);
            BassChannelInfo mixerInfo = default;
            if (mixer != 0 && Bass.ChannelGetInfo(mixer, ref mixerInfo))
            {
                _decoding = (mixerInfo.flags & BassStreamDecode) != 0;
            }
            return true;
        }

        private bool ReadAudio(int pastFrames, int aheadFrames, out long heardFrame)
        {
            heardFrame = 0;
            int handle = _handle;
            int srcRate = _srcRate;
            int chans = _channels;
            bool decoding = _decoding;

            double queueSec = 0.0;
            long posAfter = -1L;
            int gotBytes = -1;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                long posBefore = Bass.MixerChannelGetPosition(handle, BassPosByte);
                if (decoding)
                    queueSec = OutputQueueSeconds();

                int wantFrames = decoding ? (pastFrames + (int)(queueSec * srcRate)) : aheadFrames;
                if (wantFrames < 2048) wantFrames = 2048;
                if (wantFrames > 65536) wantFrames = 65536;

                int needFloats = wantFrames * chans;
                if (_interleaved.Length < needFloats)
                    _interleaved = new float[needFloats];

                gotBytes = Bass.MixerChannelGetData(handle, _interleaved, (needFloats * 4) | BassDataFloat);
                posAfter = Bass.MixerChannelGetPosition(handle, BassPosByte);
                if (!decoding || posBefore == posAfter)
                    break;
            }

            if (gotBytes <= 0 || posAfter < 0)
            {
                LastProblem = $"MixerChannelGetData got={gotBytes} pos={posAfter} err={Bass.ErrorGetCode()}";
                return false;
            }

            LastProblem = "";
            int gotFrames = gotBytes / (4 * chans);
            long posFrames = (long)Math.Round(Bass.ChannelBytes2Seconds(handle, posAfter) * srcRate);
            long blockStart = decoding ? (posFrames - gotFrames) : posFrames;
            long heardLocal = decoding ? (posFrames - (long)Math.Round(queueSec * srcRate)) : posFrames;

            Store(handle, srcRate, chans, decoding ? posFrames : blockStart, blockStart, gotFrames);
            heardFrame = heardLocal + _offset;
            return true;
        }

        private void Store(int handle, int rate, int chans, long anchor, long blockStart, int got)
        {
            if (handle != _ringHandle)
            {
                if (_ringHandle != 0 && rate == _ringRate && chans == _ringChans && _ringEnd > _ringStart)
                {
                    _ringHandle = handle;
                    _offset = _ringEnd - blockStart;
                    _ringAnchor = long.MinValue;
                }
                else
                {
                    _ringHandle = handle;
                    _ringRate = rate;
                    _ringChans = chans;
                    if (_ring.Length != RingFrames * chans)
                        _ring = new float[RingFrames * chans];
                    _offset = 0L;
                    Restart(blockStart);
                }
            }

            long first = blockStart + _offset;
            long end = first + got;
            anchor += _offset;
            if (anchor < _ringAnchor || first > _ringEnd)
                Restart(first);

            _ringAnchor = anchor;
            long copyFrom = Math.Max(first, end - RingFrames);
            ToRing(_interleaved, (int)(copyFrom - first), copyFrom, (int)(end - copyFrom));

            if (end > _ringEnd) _ringEnd = end;
            if (copyFrom < _ringStart) _ringStart = copyFrom;
            if (_ringStart < _ringEnd - RingFrames) _ringStart = _ringEnd - RingFrames;
        }

        private void Restart(long at)
        {
            _ringStart = at;
            _ringEnd = at;
            _ringAnchor = long.MinValue;
            _segment++;
        }

        private void ToRing(float[] src, int srcFrame, long frame, int count)
        {
            int chans = _ringChans;
            while (count > 0)
            {
                int idx = (int)(frame & RingMask);
                int chunk = Math.Min(count, RingFrames - idx);
                Array.Copy(src, srcFrame * chans, _ring, idx * chans, chunk * chans);
                srcFrame += chunk;
                frame += chunk;
                count -= chunk;
            }
        }

        private void CopyMono(long start, int count, float[] dst)
        {
            int chans = _ringChans;
            float invChans = 1f / chans;
            long vStart = _ringStart;
            long vEnd = _ringEnd;
            for (int i = 0; i < count; i++)
            {
                long f = start + i;
                if (f < vStart || f >= vEnd)
                {
                    dst[i] = 0f;
                    continue;
                }
                int baseIdx = (int)(f & RingMask) * chans;
                float sum = 0f;
                for (int c = 0; c < chans; c++)
                    sum += _ring[baseIdx + c];
                dst[i] = sum * invChans;
            }
        }

        private int PickSource(int current)
        {
            int ringHandle = _ringHandle;
            if (ringHandle != 0 && ringHandle != current && Bass.MixerChannelGetPosition(current, BassPosByte) <= 0 && Mixing(ringHandle))
                return ringHandle;
            if (Mixing(current))
                return current;

            int mixer = Bass.MixerChannelGetMixer(current);
            if (mixer == 0) return current;

            int n;
            try { n = Bass.MixerStreamGetChannels(mixer, _sources, _sources.Length); }
            catch (EntryPointNotFoundException) { return current; }

            for (int i = 0; i < n && i < _sources.Length; i++)
            {
                int ch = _sources[i];
                if (ch != current && Mixing(ch) && Bass.MixerChannelGetPosition(ch, BassPosByte) > 0)
                    return ch;
            }
            return current;
        }

        private static bool Mixing(int handle)
        {
            if (!_noMixerIsActive)
            {
                try { return Bass.MixerChannelIsActive(handle) == BassActivePlaying; }
                catch (EntryPointNotFoundException) { _noMixerIsActive = true; }
            }
            if (Bass.ChannelIsActive(handle) == BassActivePlaying)
                return (Bass.MixerChannelFlags(handle, 0, 0) & BassMixerChanPause) == 0;
            return false;
        }

        private double OutputQueueSeconds()
        {
            if (!_noWasapi)
            {
                try
                {
                    if (Wasapi.IsStarted())
                    {
                        int queued = Wasapi.GetData(IntPtr.Zero, 0);
                        if (queued >= 0 && Wasapi.GetInfo(out var info) && info.freq > 0 && info.chans > 0)
                            return (double)queued / (double)(info.freq * info.chans * 4);
                    }
                }
                catch (DllNotFoundException) { _noWasapi = true; }
                catch (EntryPointNotFoundException) { _noWasapi = true; }
            }
            if (!_noAsio)
            {
                try
                {
                    if (Asio.IsStarted())
                    {
                        int latency = Asio.GetLatency(false);
                        double rate = Asio.GetRate();
                        if (latency > 0 && rate > 0.0)
                            return (double)latency / rate;
                    }
                }
                catch (DllNotFoundException) { _noAsio = true; }
                catch (EntryPointNotFoundException) { _noAsio = true; }
            }
            return 0.0;
        }

        private int CurrentHandle()
        {
            if (_handleGetter != null)
            {
                try { return _handleGetter(); }
                catch { _handleGetter = null; }
            }
            if (_handleField == null) return 0;
            try
            {
                object obj = null;
                if (_playerField != null)
                {
                    obj = _playerField.GetValue(null);
                    if (obj == null) return 0;
                }
                object val = _handleField.GetValue(obj);
                return val is int h ? h : 0;
            }
            catch { return 0; }
        }

        private bool SearchIlForMixerGetData(MethodBase method, MethodBase caller, int callOffset, int depth)
        {
            List<IlInstr> code = DecodeIl(method);
            if (code == null) return false;
            for (int i = 0; i < code.Count; i++)
            {
                IlInstr instr = code[i];
                if (instr.Op != OpCodes.Call && instr.Op != OpCodes.Callvirt) continue;
                MethodBase target = ResolveMethod(method, instr.Operand);
                if (target == null) continue;
                if (IsMixerGetData(target))
                    return BindHandle(method, code, i, caller, callOffset);
                if (depth < 3 && target.Module == method.Module && target != method && SearchIlForMixerGetData(target, method, instr.Offset, depth + 1))
                    return true;
            }
            return false;
        }

        private bool BindHandle(MethodBase wrapper, List<IlInstr> code, int callIndex, MethodBase caller, int callOffset)
        {
            FieldInfo handleField = null;
            for (int i = callIndex - 1; i >= 0 && handleField == null; i--)
            {
                IlInstr instr = code[i];
                if (instr.Op == OpCodes.Ldfld || instr.Op == OpCodes.Ldsfld)
                {
                    FieldInfo fi = ResolveField(wrapper, instr.Operand);
                    if (fi != null && fi.FieldType == typeof(int))
                        handleField = fi;
                }
            }
            if (handleField == null) return false;

            if (handleField.IsStatic)
            {
                _handleField = handleField;
                CompileHandleGetter();
                return true;
            }

            if (caller == null) return false;
            List<IlInstr> callerCode = DecodeIl(caller);
            if (callerCode == null) return false;

            Type declaringType = handleField.DeclaringType;
            for (int i = callerCode.Count - 1; i >= 0; i--)
            {
                IlInstr instr = callerCode[i];
                if (instr.Offset < callOffset && instr.Op == OpCodes.Ldsfld)
                {
                    FieldInfo pf = ResolveField(caller, instr.Operand);
                    if (pf != null && pf.IsStatic && declaringType.IsAssignableFrom(pf.FieldType))
                    {
                        _playerField = pf;
                        _handleField = handleField;
                        CompileHandleGetter();
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsMixerGetData(MethodBase m)
        {
            if ((m.Attributes & MethodAttributes.PinvokeImpl) == 0) return false;
            object[] attrs = m.GetCustomAttributes(typeof(DllImportAttribute), false);
            string entry = m.Name;
            if (attrs.Length > 0)
            {
                var di = (DllImportAttribute)attrs[0];
                if (!string.IsNullOrEmpty(di.EntryPoint)) entry = di.EntryPoint;
            }
            return entry == "BASS_Mixer_ChannelGetData";
        }

        private void CompileHandleGetter()
        {
            try
            {
                if (_handleField == null) { _handleGetter = null; return; }
                if (_playerField != null)
                {
                    var playerExpr = Expression.Field(null, _playerField);
                    var handleExpr = Expression.Field(playerExpr, _handleField);
                    Expression body = !_playerField.FieldType.IsValueType
                        ? (Expression)Expression.Condition(Expression.Equal(playerExpr, Expression.Constant(null, _playerField.FieldType)), Expression.Constant(0), handleExpr)
                        : handleExpr;
                    _handleGetter = Expression.Lambda<Func<int>>(body).Compile();
                }
                else
                {
                    _handleGetter = Expression.Lambda<Func<int>>(Expression.Field(null, _handleField)).Compile();
                }
            }
            catch { _handleGetter = null; }
        }

        private struct IlInstr
        {
            public OpCode Op;
            public int Operand;
            public int Offset;
        }

        private static readonly Dictionary<short, OpCode> OpMap = BuildOpMap();

        private static Dictionary<short, OpCode> BuildOpMap()
        {
            var dict = new Dictionary<short, OpCode>();
            foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public))
            {
                if (f.GetValue(null) is OpCode op)
                    dict[op.Value] = op;
            }
            return dict;
        }

        private static List<IlInstr> DecodeIl(MethodBase m)
        {
            MethodBody body;
            try { body = m.GetMethodBody(); } catch { return null; }
            byte[] il = body?.GetILAsByteArray();
            if (il == null) return null;

            var list = new List<IlInstr>();
            int pos = 0;
            while (pos < il.Length)
            {
                int offset = pos;
                short code = il[pos++];
                if (code == 0xFE && pos < il.Length)
                    code = (short)(0xFE00 | il[pos++]);
                if (!OpMap.TryGetValue(code, out var op))
                    return list;

                int operand = 0;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar: pos += 1; break;
                    case OperandType.InlineVar: pos += 2; break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR: pos += 8; break;
                    case OperandType.InlineSwitch:
                        int cnt = BitConverter.ToInt32(il, pos);
                        pos += 4 + 4 * cnt;
                        break;
                    default:
                        operand = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        break;
                }
                list.Add(new IlInstr { Op = op, Operand = operand, Offset = offset });
            }
            return list;
        }

        private static MethodBase ResolveMethod(MethodBase ctx, int token)
        {
            try
            {
                Type[] gt = ctx.DeclaringType != null && ctx.DeclaringType.IsGenericType ? ctx.DeclaringType.GetGenericArguments() : null;
                Type[] gm = ctx.IsGenericMethod ? ctx.GetGenericArguments() : null;
                return ctx.Module.ResolveMethod(token, gt, gm);
            }
            catch { return null; }
        }

        private static FieldInfo ResolveField(MethodBase ctx, int token)
        {
            try
            {
                Type[] gt = ctx.DeclaringType != null && ctx.DeclaringType.IsGenericType ? ctx.DeclaringType.GetGenericArguments() : null;
                Type[] gm = ctx.IsGenericMethod ? ctx.GetGenericArguments() : null;
                return ctx.Module.ResolveField(token, gt, gm);
            }
            catch { return null; }
        }
    }
}
