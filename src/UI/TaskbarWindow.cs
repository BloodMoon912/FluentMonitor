using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using DirectN;

namespace FluentMonitor
{
    /// <summary>
    /// Renders a small transparent overlay onto the Windows taskbar showing
    /// live CPU / RAM / Disk / Net usage. Ported 1:1 from FluentMonitor_3's
    /// <c>native/hub/src/taskbar.rs</c>: a Win32 popup window (created with
    /// <c>WS_EX_NOREDIRECTIONBITMAP</c> and reparented into Shell_TrayWnd via
    /// <c>SetParent</c>) driven by a DirectComposition surface backed by a
    /// D3D11 + D2D1 + DirectWrite pipeline. Refreshes every 1s; tracks DPI and the
    /// system taskbar theme (light/dark — the overlay must match the surface it sits on).
    ///
    /// Two taskbar families are supported (detection mirrors TrafficMonitor's
    /// CheckWindows11Taskbar — Win11 version AND the XAML DesktopWindowContentBridge
    /// child window): the WIN11 taskbar (parent = Shell_TrayWnd, anchored left of
    /// TrayNotifyWnd / near Start) and the CLASSICAL one (Windows 10, or an
    /// ExplorerPatcher-restored classic taskbar on Win11 — parent = ReBarWindow32,
    /// docked by shrinking the MSTaskSwWClass task-buttons band; TrafficMonitor's
    /// CClassicalTaskbarDlg path). The family is fixed per <see cref="Start"/> run.
    /// ORTHOGONAL to the family is the taskbar's ORIENTATION: a side-docked (vertical)
    /// taskbar — the classical one since Win10, and on Win11 26H2 the native 左侧/右侧
    /// 任务栏位置 — transposes both families' overlay into a COLUMN GRID whose column count
    /// follows the bar's thickness (see the StripH block below).
    ///
    /// Runs on whatever thread calls <see cref="Start"/> — TaskbarOverlayManager gives each
    /// selected display its own STA/message loop and RenderState, all fed by one SamplingController.
    ///
    /// TWO FORMS, one window class, one drawing, shared snapshots (设置 → 外观 → 悬浮模式):
    /// the taskbar-embedded overlay above, and the FLOATING one — the same metric grid
    /// standing on the desktop, never reparented, drawn on its own self-painted card
    /// (the detail popup's tint, no blur) with a rounded window region and NO system window
    /// frame (its rounding opt-in would bring a drop shadow), draggable, topmost by default.
    /// The form is fixed for a window's lifetime (parent/ex-style/shell are creation-time
    /// state), so flipping the switch destroys the window and the manager's rebuild loop builds the
    /// other form — see <see cref="SetFloatingMode"/> and the floating-form section below.
    /// The taskbar keeps NO copy while the floating form is up.
    /// </summary>
    public sealed class TaskbarWindow
    {
        private readonly SamplingController _sampling;

        internal TaskbarWindow(SamplingController sampling)
        {
            _sampling = sampling ?? throw new ArgumentNullException(nameof(sampling));
        }

        // The overlay is a fixed-width-cell grid of up to four two-row groups. A visible ITEM is
        // one row; its VISUAL order is _itemOrder, shared by the taskbar and floating forms.
        // 网络 owns a whole two-row cell; every other item occupies one row. A sampling-disabled
        // item leaves no hole, and empty groups shrink away. A two-row item that would start on
        // a horizontal cell's bottom row moves to the next cell, leaving an intentional
        // alignment hole. ComputeLayout derives drawing, hit-testing and popup anchors from the
        // same geometry.
        private const float ITEM_GAP = 0f;                 // groups sit flush against each other
        // FLOOR widths only (DIPs at 96 DPI) — a measured column never goes below these, so a
        // row whose value is "--" (no sensor yet) or whose label is a single glyph cannot make
        // the strip collapse. The real width is measured from the drawn text (see ColumnWidth).
        private static readonly float[] GroupWidths = { 76f, 76f, 76f, 90f, 76f }; // stacked cell ×3, 网络
        private const int GroupCount = 5;                  // up to five two-row cells
        // 8 ITEM slots (0..7) — 0=CPU使用率 1=内存 2=磁盘 3=GPU使用率 4=网络 5=CPU温度
        // 6=GPU温度 7=GPU显存 — each ONE row on the taskbar and each independently orderable.
        // A "slot" is the unit the user orders and the draw pass paints; a "detail column" is
        // the popup page a click opens (DetailWindow's five pages) — the two only coincide
        // for slots 0..4 (DetailColumn maps the rest).
        internal const int SlotCount = 8;
        private const int DetailColumnCount = 5;           // CPU/内存/磁盘/GPU/网络 detail pages
        private const int PackedPositionCount = 10;         // 4 two-row cells' worth of rows: 7 items + 网络's second row, or holes
        // The DEFAULT tile order (外观 → 项目顺序 → 恢复默认). One entry per TILE's first slot:
        // CPU(0, 使用率+溫度), 内存(1), 磁盘(2), GPU(3, 使用率+溫度), 显存(7), 网络(4) — listed in
        // the order PairWithAnchors produces, so the settings page and the taskbar agree, and
        // 显存 is part of the default set (a 恢复默认 that dropped it made the row vanish;
        // user report 2026-11-18). 5/6 are still never listed: they are the second row of tiles
        // 0/3 and always ride along with their anchor.
        internal static readonly int[] StandardItemOrder = { 0, 1, 2, 3, 7, 4 };

        /// <summary>
        /// Localised name of a metric TILE, for the 设置 page's 取樣項目 list. A tile is named after
        /// its FIRST slot (0 CPU, 1 内存, 2 磁盘, 3 GPU, 4 网络, 7 显存); 5/6 are the second rows of
        /// 0/3 and have no name of their own.
        /// </summary>
        internal static string MetricTileName(int slot)
            => slot == 0 ? "CPU"
                : slot == 1 ? Loc.T("overlay.label.ram")
                : slot == 2 ? Loc.T("overlay.label.disk")
                : slot == 3 ? "GPU"
                : slot == 4 ? Loc.T("overlay.label.net")
                : slot == 7 ? Loc.T("menu.metric.gpu-vram")
                : "";

        // A slot's SAMPLING mask bit (SystemSampler.Mask*): the temperature and 显存 rows ride
        // on their metric's own switch — there is no separate CPU-温度/GPU-温度 sampling toggle.
        private static int SampleBit(int slot)
            => slot == 0 || slot == 5 ? 0
                : slot == 1 ? 1
                : slot == 2 ? 2
                : slot == 3 || slot == 6 || slot == 7 ? 3
                : 4;

        // The DetailWindow page a slot's click opens: 温度/显存 belong to their metric's page.
        // Same values as SampleBit — deliberately, since a row shows exactly what its metric's
        // page shows — but a different question, so it keeps its own name and its own callers.
        internal static int DetailColumn(int slot)
            => slot >= 0 && slot < DetailColumnCount ? slot : SampleBit(slot);

        // Drop duplicates and out-of-range entries, then keep the rest VERBATIM: the list is the
        // user's choice of which tiles the bar shows (a switched-off tile is simply absent), so
        // nothing may be appended here. Re-adding a missing default would silently switch a metric
        // back on — that is how 显存 kept reappearing after 恢复默认 (user report 2026-11-18).
        internal static int[] NormalizeItemOrder(IEnumerable<int> order)
        {
            var result = new List<int>(SlotCount);
            var seen = new bool[SlotCount];
            if (order != null)
            {
                foreach (int slot in order)
                {
                    if (slot < 0 || slot >= SlotCount || seen[slot]) continue;
                    seen[slot] = true;
                    result.Add(slot);
                }
            }
            return result.ToArray();
        }

        // "Default" = StandardItemOrder, in order — the state PERSISTED as null
        // (App.OnItemOrderChanged). The order the settings page reports carries each tile's
        // SECOND row (5/6) right after its anchor, so those are dropped before comparing;
        // 恢复默认 must round-trip back to null, not to an explicit copy of the default.
        internal static bool IsDefaultItemOrder(IReadOnlyList<int> order)
        {
            if (order == null) return true;
            var tiles = new List<int>(order.Count);
            foreach (int slot in order)
                if (slot != 5 && slot != 6) tiles.Add(slot);
            if (tiles.Count != StandardItemOrder.Length) return false;
            for (int i = 0; i < StandardItemOrder.Length; i++)
                if (tiles[i] != StandardItemOrder[i]) return false;
            return true;
        }

        // VERTICAL taskbar (a SIDE-docked taskbar of EITHER family — Start()'s orientation
        // probe is about the taskbar's shape, never about which family it is): the grid
        // transposes into a COLUMN GRID of rows. Text stays horizontal (TrafficMonitor's
        // vertical mode; no rotated text). How many COLUMNS depends on the bar's THICKNESS:
        //
        //   • ~48 DIP (a stock side taskbar, incl. the Win11 26H2 left bar): one strip column,
        //     and a single-line "label … value" pair does not fit — every metric becomes a
        //     TWO-LINE BLOCK (label over value; DrawVertical's two-line form / DrawStripLines).
        //   • ≥ 72 DIP: one strip column, roomy enough for one-line rows across it.
        //   • ≥ ~140 DIP (26H2's WIDENED vertical taskbar — a 320px bar @200% is 160 DIP):
        //     the packed ROWS flow into as many columns as the width holds (up to 4), each
        //     column a contiguous run of rows with 网络's ↑/↓ pair kept together. The
        //     2026-10-17 「根据宽度自适应列数」 report: two columns turn a 160-DIP bar's
        //     seven compact rows into four.
        //
        // The narrow form's block is STRIP_BLOCK_H tall = 2 lines + the gap between them +
        // STRIP_BLOCK_PAD above and below. The padding is NOT optional: at the first, tight
        // version (2×StripH = 32 DIP, no padding) the label and its value read as one
        // collided lump and the hairline between blocks looked like it belonged to neither
        // (the 2026-09-30 布局不合理 report); 48 DIP was the roomy answer, 44 the "稍微紧凑一点"
        // follow-up — the block height is the one knob, everything inside it is derived
        // (DrawStripLines).
        //
        // ROW PITCH: the COMPACT 16-DIP line is the single-column strip's form (it is the
        // whole point of a narrow bar — see the 48-DIP block above). The multi-column GRID is
        // not compact: it exists because a WIDE bar has room, and at 16 DIP the 13px line box
        // (~17 DIP) has no breathing space above/below (the 2026-10-17 "多列时边距不用这么
        // 紧凑，单列才紧凑" follow-up). So a grid row is 24 DIP — 1.5× the strip line, the
        // vertical room the width-adaptive form gets for free.
        // 字體大小 (设置 → 外观 / right-click menu): every geometry value below is the 13 px
        // measurement, and the overlay's whole grid is derived from it — so scaling the type
        // without scaling these would collide the label with its value. `_layoutScale`
        // multiplies them all together (see LayoutScale), and the accessors below are the ONE
        // place the multiplication happens for pitch values.
        //
        // The ceiling is 1.15 on purpose: a two-line block is 2×line(17.29) + gap(1) + 2×pad(4)
        // = 43.6 DIP inside a ~48 DIP taskbar band, so beyond ~1.15 the band physically cannot
        // hold the pair — text would be clipped, not merely tighter. The floating widget has
        // the same cap because the overlay is drawn by the same code path.
        private static volatile float _layoutScale = 1f;
        internal const float MaxLayoutScale = 1.15f;
        internal const float MinLayoutScale = 0.85f;

        private static float S(float dip) => dip * _layoutScale;

        private static float StripH => S(16f);                 // ONE-LINE single-column strip (compact form; DIPs at 96 DPI)
        private const float GRID_ROW_H = 24f;              // one MULTI-COLUMN grid row (roomy form)
        private static float StripTwoLineMinW => S(72f);    // one-line pairs need this much; a 70-DIP cell (stacked only) already fits
        private const float STRIP_BLOCK_H = 44f;           // one two-line metric BLOCK (DIPs at 96 DPI)
        private const float STRIP_BLOCK_PAD = 4f;          // …of which this much sits above and below the pair
        private const float STRIP_LINE_GAP = 1f;           // …and this much between a label and its value
                                                           // (the pair's own gap — ~17px at 200% here, against
                                                           // ~27px of block separation; the 2026-09-30
                                                           // "文案和数值再近一点点" trim, 4 → 1 DIP)
        private const float LAYOUT_FIT_EPSILON = 1e-4f;    // float slack for "do this many columns fit"

        // 紧凑模式 (设置 → 外观): one switch that tightens EVERY form's item pitch — the
        // horizontal grid's cells (and with them the whole overlay/floating width), the
        // vertical multi-column grid's row pitch, the two-line block's height and its
        // padding, and the one-line rows' horizontal inset. The FLOORS here are text-fit
        // measurements at 13px Segoe UI (FormattedText, 2026-10-17), not taste: the widest
        // stacked row is 内存 + 100% = 57.7 DIP → cell 65 with inset 3 keeps a 1.3-DIP gap
        // between the label and its value; the widest 网络 value is a 10-Gbit NIC's
        // "1192.1 MB/s" ≈ 71.3 DIP → column 78 with inset 3 keeps 0.7. Cells are NO_WRAP —
        // below those floors the label and the value collide instead of truncating. The
        // grid row drops only to 18 (not the strip's 16): 18 still centres the ~17.3-DIP
        // line box without grazing the row boundaries, which is the "仍保持美观" half of
        // the ask; the two-line block keeps ≥1 DIP of derived line slack at 40. The
        // one-line strip's own 16-DIP pitch is ALREADY the compact form — untouched.
        private static readonly float[] CompactGroupWidths = { 70f, 70f, 70f, 82f, 70f };
        // 圖示化精簡標籤（设置 → 外观）：以 12px Fluent 小圖示取代 CPU/RAM/GPU/磁碟 文字標籤，
        // 降低欄寬下限約 35%，讓系統監控退居輔助、把工作列視覺中心讓給音樂與歌詞。
        private static readonly float[] IconGroupWidths = { 48f, 48f, 48f, 78f, 48f };
        private static readonly float[] CompactIconGroupWidths = { 44f, 44f, 44f, 74f, 44f };
        private static volatile bool _iconLabels;
        private static float GroupW(int g, bool compact)
        {
            var table = _iconLabels
                ? (compact ? CompactIconGroupWidths : IconGroupWidths)
                : (compact ? CompactGroupWidths : GroupWidths);
            return S(table[g]);
        }

        // ---------------------------------------------------------------
        // A COLUMN IS AS WIDE AS ITS TEXT NEEDS — measured, not hand-tuned (the
        // 「排列方式非常之不好」 report, and LiteMonitor does exactly this: its
        // HorizontalLayout.Build sets col.ColumnWidth = Max(widthTop, widthBottom) from
        // TextRenderer.MeasureText). A fixed 76-DIP cell is right for one language at one font
        // scale; 記憶體/顯示記憶體/VRAM want different room, and so do 100% / 100°C / 999.9 MB/s.
        // We measure with DWrite — the very IDWriteTextFormats that draw — and reserve the
        // WIDEST value a row can ever show instead of the live one: the overlay is embedded in
        // the taskbar band, so a width that followed 9% → 10% would resize and re-embed the
        // window every second.
        // Taskbar thread only (the formats and factory are per-HWND, §46). Static because the
        // layout maths and the draw pass both read them and they depend only on the global font
        // scale and the UI language.
        private static readonly float[] _slotNeed = new float[SlotCount];
        private static readonly Dictionary<string, float> _labelWidths = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> _valueWidths = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> _netWidths = new Dictionary<string, float>(StringComparer.Ordinal);
        private static int _slotNeedGen;                // bumped whenever the text formats change
        private static int _slotNeedMeasuredGen = -1;   // the generation _slotNeed was filled at
        private const float LABEL_VALUE_GAP = 6f;       // minimum air between a label and its value
        private const float ICON_LABEL_VALUE_GAP = 4f;  // tighter air beside a 12px icon glyph
        private const float MaxColumnDip = 150f;        // a custom name may not eat the taskbar

        // The widest value a slot can ever show: the width reserve, never the live reading.
        private static string SlotReserveText(int slot)
        {
            switch (slot)
            {
                case 4: return "999.9 MB/s";
                case 5:
                case 6: return "212°F";   // wider than 100°C, and °F is a setting
                default: return "100%";
            }
        }

        private static void InvalidateColumnMetrics()
        {
            _slotNeedGen++;
            _slotNeedMeasuredGen = -1;
            _labelWidths.Clear();
            _valueWidths.Clear();
            _netWidths.Clear();
            for (int slot = 0; slot < SlotCount; slot++) _slotNeed[slot] = 0f;
        }

        private static float MeasureText(RenderState s, Dictionary<string, float> cache,
            IComObject<IDWriteTextFormat> format, string text)
        {
            if (string.IsNullOrEmpty(text) || format == null) return 0f;
            float w;
            if (cache.TryGetValue(text, out w)) return w;
            try
            {
                using (var layout = s.DWriteFactory.CreateTextLayout(format, text, text.Length, 4096f, 64f))
                {
                    layout.Object.GetMetrics(out DWRITE_TEXT_METRICS m);
                    w = m.width;
                }
            }
            catch (Exception)
            {
                // A measurement failure must never take the overlay down — estimate and draw on.
                w = text.Length * 8f;
            }
            cache[text] = w;
            return w;
        }

        // Fill _slotNeed for the current formats — at most once per font-scale change (the text
        // cache is keyed by the string, the generation by the formats).
        private static void MeasureColumnNeeds(RenderState s)
        {
            if (_slotNeedMeasuredGen == _slotNeedGen) return;
            if (s.LabelFormat == null || s.ValueFormat == null || s.NetFormat == null) return;
            bool compact = s.Owner != null && s.Owner._compactLayout;
            bool iconMode = _iconLabels;
            float pad = RowInset(compact);
            for (int slot = 0; slot < SlotCount; slot++)
            {
                bool net = slot == 4;
                var lblFmt = (iconMode && !net && s.IconLabelFormat != null) ? s.IconLabelFormat : s.LabelFormat;
                float gap = (iconMode && !net) ? ICON_LABEL_VALUE_GAP : LABEL_VALUE_GAP;
                _slotNeed[slot] = pad * 2f
                    + MeasureText(s, _labelWidths, lblFmt, SlotLabelText(slot))
                    + gap
                    + MeasureText(s, net ? _netWidths : _valueWidths, net ? s.NetFormat : s.ValueFormat,
                        SlotReserveText(slot));
            }
            _slotNeedMeasuredGen = _slotNeedGen;
            // The window size derives from these numbers, so the tick resizes once the draw that
            // filled them has returned (never from inside the draw — the target is in use).
            s.ColumnNeedsDirty = true;
        }

        // One column's width: the WIDER of its two rows (LiteMonitor's rule), floored by the
        // hand-tuned minimum so a "--" row cannot shrink the strip, capped so a long custom name
        // cannot eat the taskbar. Until the first measurement the floor IS the width, so a
        // startup frame looks exactly like the old fixed grid.
        private static float ColumnWidth(int top, int bottom, bool compact)
        {
            float need = 0f;
            if (top >= 0 && top < SlotCount) need = _slotNeed[top];
            if (bottom >= 0 && bottom < SlotCount && _slotNeed[bottom] > need) need = _slotNeed[bottom];
            float floor = GroupW(top == 4 || bottom == 4 ? 3 : 0, compact);
            if (need < floor) need = floor;
            float cap = S(MaxColumnDip);
            return need > cap ? cap : need;
        }
        private static float GridRowH(bool compact) => S(compact ? 18f : GRID_ROW_H);
        private static float StripBlockH(bool compact) => S(compact ? 40f : STRIP_BLOCK_H);
        private static float StripBlockPad(bool compact) => S(compact ? 2f : STRIP_BLOCK_PAD);
        private static float RowInset(bool compact) => S(compact ? 3f : 5f);

        // 网络's four-line strip block height. BOTH modes shrink it to the block's own content
        // + the mode's regular pads, so every block keeps the same outer rhythm (4+4 DIP
        // between blocks by default, 2+2 in 紧凑模式). The default originally spanned two
        // regular blocks (88) and spread the leftover BETWEEN its lines — its internal gaps
        // (~10 DIP) ended up LARGER than the 8-DIP block gaps, breaking the "tighter inside
        // than outside" grouping (the 2026-10-19 "非紧凑模式下 GPU、网络那里间距大了" report);
        // every other form (horizontal cells, the multi-column grid, the one-line strip) gives
        // these rows no extra separation at all. Derivations: default = the strip's regular
        // 17.5-DIP pitch — 网络 4 + 4×17.5+3×1 + 4 = 81 (the span-derived bands then land
        // exactly ON that pitch); compact = the natural bands below — 网络
        // 2×(15+1+17.5)+1 + 2×2 = 72.
        private static float NetStripBlockH(bool compact) => S(compact ? 72f : 81f);

        // 紧凑模式's inside-block line bands: the NATURAL line heights of the strip pair
        // (FormattedText, 2026-10-17: 11px ≈ 14.63, 13px ≈ 17.29). 紧凑模式's multi-row block
        // stacks these as ONE tight cluster (~1-DIP row gaps) in a block shrunk to fit them
        // (NetStripBlockH); the DEFAULT's multi-row block span-derives its bands, which its
        // regular-pitch sizing lands exactly on 17.5 — either way the block keeps the mode's
        // regular pads and no leftover is spread between the rows or parked at the edges (the
        // 2026-10-17/2026-10-19 follow-ups). A band below the text box is harmless
        // (PARAGRAPH_CENTER text just centres on it); these stay a hair above it. The plain
        // two-line blocks (every single-row metric) keep the span-derived pair — their label
        // sits 2.5 DIP off its value already.
        private static float StripLabelBandH => S(15f);   // the 11px label line's box ≈ 14.63
        private static float StripValueBandH => S(17.5f); // the 13px value line's box ≈ 17.29

        // The geometry of one visibility mask. Flat fields (no arrays) — computed per
        // Draw/HitTest call, incl. per mouse-move, so it must not allocate.
        private struct OverlayLayout
        {
            public bool Vertical;
            public bool TwoLine;
            public float Width;
            public float Height;
            public float Left0, Left1, Left2, Left3, Left4;
            // Every item occupies one row, except 网络, whose two positions stay together.
            // Empty positions are cell-alignment holes or the final odd row.
            public int Pos0, Pos1, Pos2, Pos3, Pos4, Pos5, Pos6, Pos7, Pos8, Pos9;
            public int NetPos;
            public int SlotMask;
            public bool Compact;

            public int Columns;
            public float RowH;
            public int ColRows0, ColRows1, ColRows2, ColRows3, ColRows4;
            public int PosCol0, PosCol1, PosCol2, PosCol3, PosCol4, PosCol5, PosCol6, PosCol7, PosCol8, PosCol9;
            public int PosRow0, PosRow1, PosRow2, PosRow3, PosRow4, PosRow5, PosRow6, PosRow7, PosRow8, PosRow9;
            public int NetCol, NetRow;

            public bool GroupVisible(int g) => GroupLeft(g) >= 0f;
            public float GroupLeft(int g) => g == 0 ? Left0 : g == 1 ? Left1 : g == 2 ? Left2 : g == 3 ? Left3 : Left4;
            // A column's width comes from the rows it actually holds — the WIDER of the two
            // (ColumnWidth measures the drawn text; the old form picked a constant by column
            // index, which is why 網路's column had a different fixed width from the rest).
            public float GroupW(int g) => TaskbarWindow.ColumnWidth(SlotAt(g * 2), SlotAt(g * 2 + 1), Compact);
            public bool SlotVisible(int slot) => (SlotMask & (1 << SampleBit(slot))) != 0;
            public int SlotAt(int pos) => pos == 0 ? Pos0 : pos == 1 ? Pos1 : pos == 2 ? Pos2 : pos == 3 ? Pos3 : pos == 4 ? Pos4 : pos == 5 ? Pos5 : pos == 6 ? Pos6 : pos == 7 ? Pos7 : pos == 8 ? Pos8 : Pos9;
            public int PositionOf(int slot) => Pos0 == slot ? 0 : Pos1 == slot ? 1 : Pos2 == slot ? 2 : Pos3 == slot ? 3 : Pos4 == slot ? 4 : Pos5 == slot ? 5 : Pos6 == slot ? 6 : Pos7 == slot ? 7 : Pos8 == slot ? 8 : Pos9 == slot ? 9 : -1;
            public bool NetVisible => NetPos >= 0;
            public int PosCol(int pos) => pos == 0 ? PosCol0 : pos == 1 ? PosCol1 : pos == 2 ? PosCol2 : pos == 3 ? PosCol3 : pos == 4 ? PosCol4 : pos == 5 ? PosCol5 : pos == 6 ? PosCol6 : pos == 7 ? PosCol7 : pos == 8 ? PosCol8 : PosCol9;
            public int PosRow(int pos) => pos == 0 ? PosRow0 : pos == 1 ? PosRow1 : pos == 2 ? PosRow2 : pos == 3 ? PosRow3 : pos == 4 ? PosRow4 : pos == 5 ? PosRow5 : pos == 6 ? PosRow6 : pos == 7 ? PosRow7 : pos == 8 ? PosRow8 : PosRow9;
            public int ColRows(int c) => c == 0 ? ColRows0 : c == 1 ? ColRows1 : c == 2 ? ColRows2 : c == 3 ? ColRows3 : ColRows4;
            public float ColumnLeft(int c)
            {
                float x = 0f;
                for (int i = 0; i < c; i++) x += ColumnWidth(i);
                return x;
            }
            public float ColumnWidth(int c) => Columns > 1
                ? TaskbarWindow.GroupW(NetCol == c ? 3 : 0, Compact)
                : Width;
            public void SetPosCell(int pos, int col, int row)
            {
                if (pos == 0) { PosCol0 = col; PosRow0 = row; }
                else if (pos == 1) { PosCol1 = col; PosRow1 = row; }
                else if (pos == 2) { PosCol2 = col; PosRow2 = row; }
                else if (pos == 3) { PosCol3 = col; PosRow3 = row; }
                else if (pos == 4) { PosCol4 = col; PosRow4 = row; }
                else if (pos == 5) { PosCol5 = col; PosRow5 = row; }
                else if (pos == 6) { PosCol6 = col; PosRow6 = row; }
                else if (pos == 7) { PosCol7 = col; PosRow7 = row; }
                else if (pos == 8) { PosCol8 = col; PosRow8 = row; }
                else { PosCol9 = col; PosRow9 = row; }
            }
            public void AddColRows(int col, int rows)
            {
                if (col == 0) ColRows0 += rows;
                else if (col == 1) ColRows1 += rows;
                else if (col == 2) ColRows2 += rows;
                else if (col == 3) ColRows3 += rows;
                else ColRows4 += rows;
            }
        }

        // The two-line strip's PER-ITEM heights: a regular block is StripBlockH, but 网络 has
        // its own (NetStripBlockH) — 紧凑模式 shrinks it to the natural line stack — so a
        // position's top is the CUMULATIVE sum of the items before it, never pos × RowH.
        // 网络's second position is a zero-height marker at its block's bottom (the FIRST
        // 网络 position owns the whole block's rect; drawing, hit-testing and the popup
        // anchors all reach it there).
        private static float StripPosH(OverlayLayout l, int pos)
        {
            if (l.SlotAt(pos) == 4)
                return pos == l.NetPos + 1 ? 0f : NetStripBlockH(l.Compact);
            return StripBlockH(l.Compact);
        }

        private static float StripPosTop(OverlayLayout l, int pos)
        {
            float y = 0f;
            for (int p = 0; p < pos; p++) y += StripPosH(l, p);
            return y;
        }

        private static bool VerticalSlotRect(OverlayLayout l, int slot,
            out float left, out float top, out float right, out float bottom)
        {
            left = top = right = bottom = 0f;
            if (!VerticalPosRect(l, l.PositionOf(slot), out left, out top, out right, out bottom))
                return false;
            // Two-line strips already give the FIRST position the whole block's height.
            if (!l.TwoLine && slot == 4)
                bottom += l.RowH;
            return true;
        }

        private static bool VerticalPosRect(OverlayLayout l, int pos,
            out float left, out float top, out float right, out float bottom)
        {
            left = top = right = bottom = 0f;
            if (pos < 0 || pos >= PackedPositionCount || l.SlotAt(pos) < 0) return false;
            int col = l.PosCol(pos);
            left = l.ColumnLeft(col);
            right = left + l.ColumnWidth(col);
            if (l.TwoLine)
            {
                top = StripPosTop(l, pos);
                bottom = top + StripPosH(l, pos);
            }
            else
            {
                top = l.PosRow(pos) * l.RowH;
                bottom = top + l.RowH;
            }
            return true;
        }

        // Derive all geometry from the sampling mask (bit per METRIC, SystemSampler.Mask* —
        // SampleBit maps a slot onto its metric), the visual order (itemOrder, up to the 8
        // slots; 网络 is the only two-row item) and 紧凑模式 (the item pitch — row heights,
        // insets, and the column width FLOOR). HORIZONTAL: each column is as wide as the measured
        // text of its two rows needs (ColumnWidth), falling back to the floor constants until the
        // first measurement lands, and the total width follows. VERTICAL: the available THICKNESS
        // decides the form and the column count, so the window's size and the layout are mutually
        // dependent — ComputeTargetSize is the one caller that has to solve that circularity
        // (band clamp first, layout second); pass 0 for "not measured yet" → natural width.
        private static OverlayLayout ComputeLayout(int mask, bool vertical, float availableWidthDip, bool compact, int[] itemOrder)
        {
            // A normalized order is between 5 and SlotCount long (the extras are opt-in), so
            // the length alone is not a validity test — a longer one can only be foreign.
            if (itemOrder == null || itemOrder.Length == 0 || itemOrder.Length > SlotCount)
                itemOrder = StandardItemOrder;
            var l = new OverlayLayout
            {
                // EVERY slot-position and group-left must start at -1 ("absent"), not 0
                // ("present, x=0"): with fewer than PackedPositionCount visible items the
                // last group's Pos8/Pos9 stayed 0 (= slot 0 = CPU) and Left4 stayed 0, so
                // GroupVisible(4) said yes and DrawHorizontal's fused-tile pass painted a
                // second "CPU" title at x=0, straight over the real first cell
                // (「CPU 標籤看起來重疊」, 2026-11-24).
                Left0 = -1f, Left1 = -1f, Left2 = -1f, Left3 = -1f, Left4 = -1f,
                Pos0 = -1, Pos1 = -1, Pos2 = -1, Pos3 = -1, Pos4 = -1, Pos5 = -1, Pos6 = -1, Pos7 = -1,
                Pos8 = -1, Pos9 = -1,
                PosCol0 = -1, PosCol1 = -1, PosCol2 = -1, PosCol3 = -1, PosCol4 = -1, PosCol5 = -1, PosCol6 = -1, PosCol7 = -1,
                PosCol8 = -1, PosCol9 = -1,
                PosRow0 = -1, PosRow1 = -1, PosRow2 = -1, PosRow3 = -1, PosRow4 = -1, PosRow5 = -1, PosRow6 = -1, PosRow7 = -1,
                PosRow8 = -1, PosRow9 = -1,
                NetCol = -1,
                NetPos = -1,
                SlotMask = mask,
                Compact = compact,
            };
            void SetPos(int position, int slot)
            {
                if (position == 0) l.Pos0 = slot; else if (position == 1) l.Pos1 = slot;
                else if (position == 2) l.Pos2 = slot; else if (position == 3) l.Pos3 = slot;
                else if (position == 4) l.Pos4 = slot; else if (position == 5) l.Pos5 = slot;
                else if (position == 6) l.Pos6 = slot; else if (position == 7) l.Pos7 = slot; else if (position == 8) l.Pos8 = slot; else l.Pos9 = slot;
            }
            int pos = 0;
            for (int i = 0; i < itemOrder.Length; i++)
            {
                int slot = itemOrder[i];
                // A slot's visibility is its METRIC's sampling bit (SampleBit): 5 rides on
                // CPU, 6/7 on GPU, so a temperature/显存 row disappears with its metric.
                if ((mask & (1 << SampleBit(slot))) == 0) continue;
                int rows = slot == 4 ? 2 : 1;
                // A horizontal two-row item owns its whole cell and starts on its top row.
                if (rows == 2 && !vertical && (pos & 1) == 1) pos++;
                if (pos + rows > PackedPositionCount) break;
                if (slot == 4)
                {
                    l.NetPos = pos;
                    SetPos(pos++, slot);
                    SetPos(pos++, slot);
                }
                else SetPos(pos++, slot);
            }
            if (vertical) return ComputeVerticalLayout(l, pos, availableWidthDip);
            float x = 0f;
            int groups = (pos + 1) / 2;
            for (int g = 0; g < groups; g++)
            {
                if (g > 0) x += ITEM_GAP;
                float left = x;
                if (g == 0) l.Left0 = left; else if (g == 1) l.Left1 = left; else if (g == 2) l.Left2 = left; else if (g == 3) l.Left3 = left; else l.Left4 = left;
                x += l.GroupW(g);
            }
            l.Width = x;
            return l;
        }

        private static OverlayLayout ComputeVerticalLayout(OverlayLayout l, int packed, float availableWidthDip)
        {
            l.Vertical = true;
            bool net = l.NetVisible;
            float w0 = GroupW(0, l.Compact), w3 = GroupW(3, l.Compact);
            float natural = packed > 0 ? w0 + (net ? w3 - w0 : 0f) : 0f;
            if (natural <= 0f) return l;

            float avail = availableWidthDip > 0f ? availableWidthDip : natural;
            int items = packed - (net ? 1 : 0);
            int maxCols = (int)((avail - (net ? w3 - w0 : 0f)) / w0 + LAYOUT_FIT_EPSILON);
            maxCols = Math.Min(Math.Min(Math.Max(maxCols, 1), items), GroupCount);

            if (maxCols == 1)
            {
                l.Columns = 1;
                l.Width = Math.Min(natural, avail);
                l.TwoLine = l.Width < Math.Min(StripTwoLineMinW, natural);
                l.RowH = l.TwoLine ? StripBlockH(l.Compact) : StripH;
                l.ColRows0 = packed;
                for (int p = 0; p < packed; p++) l.SetPosCell(p, 0, p);
                if (net) { l.NetCol = 0; l.NetRow = l.NetPos; }
                l.Height = l.TwoLine ? StripPosTop(l, packed) : packed * l.RowH;
                return l;
            }

            // Fill each column up to the even share without splitting the two-row item.
            l.RowH = GridRowH(l.Compact);
            int target = (packed + maxCols - 1) / maxCols;
            int col = 0, row = 0, item = 0;
            for (int p = 0; p < packed; p++, item++)
            {
                bool secondNetRow = net && p == l.NetPos + 1;
                int rowSpan = net && p == l.NetPos ? 2 : 1;
                if (!secondNetRow && row > 0 && col + 1 < maxCols
                    && (row + rowSpan > target || items - item - 1 < maxCols - 1 - col))
                { col++; row = 0; }
                l.SetPosCell(p, col, row);
                l.AddColRows(col, 1);
                row++;
            }
            if (net) { l.NetCol = l.PosCol(l.NetPos); l.NetRow = l.PosRow(l.NetPos); }
            l.Columns = col + 1;
            l.Width = l.Columns * w0 + (net ? w3 - w0 : 0f);
            int maxRows = Math.Max(Math.Max(Math.Max(l.ColRows0, l.ColRows1), Math.Max(l.ColRows2, l.ColRows3)), l.ColRows4);
            l.Height = maxRows * l.RowH;
            return l;
        }

        // The layout's form as the log states it — the single thing to check when the same
        // taskbar shows the wrong shape after a width/DPI change.
        private static string VerticalFormName(OverlayLayout l)
            => l.Columns > 1 ? $"{l.Columns} 列网格"
                : l.TwoLine ? "双行条带"
                : "单行条带";

        // Logical rect of a hit slot under a layout, or false when the slot is hidden.
        // Horizontal: a stacked slot's row comes from its PACKED position (positions 0/2/4
        // = the top row of their cell, 1/3/5 = the bottom row); slot 4 (网络) spans the whole
        // height. Vertical: the column grid's cell (VerticalSlotRect) — 网络's two-row block.
        // 网络's two value rows reach their own rects through TryPosRect with the slot's two
        // packed positions.
        private static bool TrySlotRect(OverlayLayout l, float top, float mid, float bottom, int slot, out D2D_RECT_F r)
        {
            r = default;
            if (l.Vertical)
            {
                if (!VerticalSlotRect(l, slot, out float left, out float vtop, out float right, out float vbottom))
                    return false;
                r = new D2D_RECT_F { left = left, top = vtop, right = right, bottom = vbottom };
                return true;
            }
            int pos = l.PositionOf(slot);
            if (!TryPosRect(l, top, mid, bottom, pos, out r)) return false;
            if (slot == 4)
                r.bottom = bottom;
            return true;
        }

        // The rect of one packed row position — the position twin of TrySlotRect (which
        // resolves a slot to its FIRST position); both rows of 网络 are included.
        private static bool TryPosRect(OverlayLayout l, float top, float mid, float bottom, int pos, out D2D_RECT_F r)
        {
            r = default;
            if (l.Vertical)
            {
                if (!VerticalPosRect(l, pos, out float left, out float vtop, out float right, out float vbottom))
                    return false;
                r = new D2D_RECT_F { left = left, top = vtop, right = right, bottom = vbottom };
                return true;
            }
            if (pos < 0 || pos >= PackedPositionCount || l.SlotAt(pos) < 0) return false;
            float gx0 = l.GroupLeft(pos / 2);
            if (gx0 < 0f) return false;
            float gx1 = gx0 + l.GroupW(pos / 2);
            r = (pos % 2 == 0)
                ? new D2D_RECT_F { left = gx0, top = top, right = gx1, bottom = mid }
                : new D2D_RECT_F { left = gx0, top = mid, right = gx1, bottom = bottom };
            return true;
        }

        private const uint USER_DEFAULT_SCREEN_DPI = 96;
        private const uint TIMER_ID = 1;                   // refresh + DPI poll
        private const uint TIMER_ID_POS = 2;               // classical family only: band re-dock poll
        private const uint TIMER_ID_COLOR_ANIM = 4;        // 250ms linear alert-color transition (auto-killed at rest)
        private const int DEFAULT_INTERVAL_MS = 1000;      // default sampling cadence
        // TrafficMonitor re-checks the task-buttons band every 100ms: explorer re-expands
        // it as windows open/close, and the (configurable, up to 2s) sample tick would
        // leave it overlapping the overlay for a whole interval.
        private const int POS_INTERVAL_MS = 100;
        // 贴边隐藏's slide animation (hide/peek): armed only while a slide is in flight.
        // 10ms = USER_TIMER_MINIMUM; the ease-out step (StepFloatSlide) makes a typical
        // slide run ~100-150ms, well under the eye's flicker-fusion for small moves.
        private const uint TIMER_ID_FLOAT_SLIDE = 3;
        private const int FLOAT_SLIDE_MS = 10;
        // The taskbar-embed retry. SetParent into explorer's window is CROSS-THREAD and
        // fails transiently with err=87 while explorer is still unwinding the removal of a
        // just-destroyed previous child (the 2026-10-06 report: toggling 悬浮模式 back and
        // forth stranded the top-level overlay at the top-left of the screen roughly every
        // third flip). 5 × 250ms spans explorer's cleanup without slowing the flip in the
        // common case — attempt 1 normally succeeds; only failures pay the delays.
        private const int SetParentMaxAttempts = 5;
        private const int SetParentRetryDelayMs = 250;

        // Sampling/refresh cadence in ms (settings 采样间隔; 500/1000/2000 from the combo,
        // clamped for hand-edited yaml). Same volatile contract as _onLeft: written by the
        // UI thread, read on the taskbar thread when (re)arming the WM_TIMER and stamped
        // onto every published snapshot (the detail views' "N 秒前" tooltips need it).
        private volatile int _sampleIntervalMs = DEFAULT_INTERVAL_MS;

        // Process-lifetime, created ONCE. RegisterClassW keeps the FIRST lpfnWndProc when a
        // re-entered Start() hits ERROR_CLASS_ALREADY_EXISTS, so a per-Start() delegate would
        // orphan the thunk the class still points at — once GC collects the old delegate, the
        // next dispatched message jumps into freed memory and AVs inside the reverse-pinvoke
        // stub (surfaces as a stack-less NullReferenceException; the 2026-07-30 crash).
        private static readonly WindowInterop.WndProc _wndProc = new WindowInterop.WndProc(WndProc);
        private GCHandle _stateHandle;

        /// <summary>
        /// Invoked on the taskbar thread whenever a hit slot is clicked. The argument
        /// is the new selected slot (0–4: CPU/内存/磁盘/GPU/网络), or -1 when the selection
        /// was toggled off. The owner (App) marshals this onto the WPF UI thread to show/hide
        /// the detail popup. Set by App before <see cref="Start"/> runs.
        /// </summary>
        public Action<int> ToggleCallback;

        /// <summary>
        /// Invoked on the taskbar thread when the overlay is right-clicked, with the cursor in
        /// SCREEN pixels. The coordinates travel with the event on purpose: the owner (App)
        /// marshals this onto the UI thread, and a cursor read there would be taken one or more
        /// message hops late — the menu would then open wherever the mouse had drifted to.
        /// </summary>
        public Action<int, int> RightClickRequested;

        /// <summary>Screen HWND of the embedded overlay, once <see cref="Start"/> created it.</summary>
        public IntPtr OverlayHwnd;

        internal bool TryGetOverlayBounds(out WindowInterop.RECT bounds)
        {
            IntPtr hwnd = OverlayHwnd;
            WindowInterop.RECT current = default;
            bool read = false;
            bool completed = hwnd != IntPtr.Zero && RunOnNativeWorker(() =>
            {
                read = WindowInterop.GetWindowRect(hwnd, out current);
            }, 300);
            bounds = current;
            return completed && read && current.right > current.left && current.bottom > current.top;
        }

        internal bool TryGetFloatingHome(out int x, out int y)
        {
            x = _floatingX;
            y = _floatingY;
            return _floatingHomeValid;
        }

        internal int GetFloatingDockEdge(WindowInterop.RECT bounds)
        {
            if (!_floatingEdgeHide || !_floatingHomeValid
                || !FloatingWorkAreaAtPoint(_floatingX, _floatingY, out var work)) return 0;
            uint dpi = OverlayHwnd == IntPtr.Zero ? 96 : WindowInterop.GetDpiForWindow(OverlayHwnd);
            if (dpi == 0) dpi = 96;
            return FloatEdgeOf(_floatingX, _floatingY, bounds.right - bounds.left,
                bounds.bottom - bounds.top, work, dpi);
        }

        /// <summary>
        /// <c>GetTickCount64</c> (ms since boot, via <see cref="SystemInfo"/>) of the last tick
        /// the taskbar thread STARTED, stamped before the tick does any work. App's UI-thread
        /// watchdog reads it (see <c>App.CheckOverlayHealth</c>): a stalled tick is the one
        /// failure this thread cannot report itself — it is the thread that is stuck. Written
        /// once per tick, read for a coarse age, so a plain field is enough (x64: an aligned
        /// 64-bit store does not tear).
        /// </summary>
        public long LastTickTickCount;

        /// <summary>The latest shared snapshot. The controller publishes one reference;
        /// every overlay applies it to its own RenderState on its own HWND thread.</summary>
        private volatile SystemSnapshot _latestShared;
        internal SystemSnapshot LatestSnapshot => _latestShared;

        internal void PublishSnapshot(SystemSnapshot snapshot)
        {
            if (snapshot == null) return;
            _latestShared = snapshot;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SNAPSHOT, IntPtr.Zero, IntPtr.Zero);
        }

        // Placement settings: single source of truth via TaskbarAnchorZone (5 zones).
        // Derived _onLeft / _snapToStart stay for vertical & classical taskbar compatibility.
        private volatile TaskbarAnchorZone _monitorZone = TaskbarAnchorZone.LeftOfTray;
        private bool _onLeft => TaskbarLayoutCoordinator.IsLeftWing(_monitorZone);
        private bool _snapToStart => _monitorZone == TaskbarAnchorZone.LeftOfStart;

        /// <summary>
        /// Thread-safe: set the overlay's placement (right of the tray vs left side, and
        /// the left-side anchor) and ask the taskbar thread to re-position. Called by App
        /// once before <see cref="Start"/> (HWND still zero → flags only, the initial
        /// CalcPosition picks them up) and whenever the settings page changes the values.
        /// </summary>
        private volatile int _mediaReserveLeftDip;
        private volatile int _mediaReserveRightDip;
        private volatile int _mediaOffsetDip;

        /// <summary>
        /// Thread-safe: reserve horizontal space (DIPs) on the left/right of the primary monitor
        /// overlay (plus optional user fine-tuning offset) so adjacent media/lyrics surfaces never
        /// overlap the monitor, Start button, Widgets button, or system tray.
        /// </summary>
        internal void SetMediaHorizontalReserve(int leftDip, int rightDip, int offsetDip = 0)
        {
            int l = Math.Max(0, leftDip);
            int r = Math.Max(0, rightDip);
            int o = Math.Clamp(offsetDip, TaskbarLayoutCoordinator.MinOffsetDip, TaskbarLayoutCoordinator.MaxOffsetDip);
            if (_mediaReserveLeftDip == l && _mediaReserveRightDip == r && _mediaOffsetDip == o) return;
            _mediaReserveLeftDip = l;
            _mediaReserveRightDip = r;
            _mediaOffsetDip = o;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_REPOSITION, IntPtr.Zero, IntPtr.Zero);
        }

        public void SetMonitorZone(TaskbarAnchorZone zone)
        {
            _monitorZone = zone;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_REPOSITION, IntPtr.Zero, IntPtr.Zero);
        }

        public void SetPlacement(bool onLeft, bool snapToStart)
            => SetMonitorZone(TaskbarLayoutCoordinator.MonitorZoneFromFlags(onLeft, snapToStart));

        /// <summary>
        /// Thread-safe: set the sampling cadence (settings 采样间隔) and ask the taskbar
        /// thread to re-arm its WM_TIMER. Called by App once before <see cref="Start"/>
        /// (HWND still zero → field only; the initial SetTimer picks it up) and whenever
        /// the settings page changes the value. SetTimer requires the window-owning
        /// thread, hence the posted message.
        /// </summary>
        public void SetSampleInterval(int ms)
        {
            _sampleIntervalMs = Math.Max(250, Math.Min(10000, ms));
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_INTERVAL, IntPtr.Zero, IntPtr.Zero);
        }

        // Per-metric sampling switches (设置 → 采样): one bit per hit slot (SystemSampler's
        // Mask constants, in slot order). A cleared bit = sampling off: the slot is HIDDEN
        // (the later metrics shift forward to fill its row position — ComputeLayout; an
        // emptied group frees its width — ResizeForLayout) and its left-click press is
        // suppressed (hover retained). Same volatile single-writer contract as
        // _clickDisabledMask.
        private volatile int _samplingEnabledMask = SystemSampler.MaskAll;

        /// <summary>Thread-safe: replace the per-metric sampling mask and ask the taskbar
        /// thread to re-layout + re-sample immediately (hidden slots vanish without waiting
        /// a tick). Called by App once before <see cref="Start"/> (HWND still zero → field
        /// only; Start picks it up for the initial layout and applies it to the fresh
        /// sampler) and whenever the settings page toggles a metric. Kept separate from
        /// _clickDisabledMask so unpinning a window can't re-enable a sampling-disabled
        /// slot's press.</summary>
        public void SetMetricSamplingMask(int mask)
        {
            _sampling.SetEnabledMask(mask);
            SetOverlayMetricSamplingMask(mask);
        }

        internal void SetOverlayMetricSamplingMask(int mask)
        {
            // Change-gated: App re-applies the WHOLE settings object on every save, and a
            // repost with the same mask rebuilt the five text formats (and so zeroed the
            // measured column widths) once a second — which is what made the strip
            // oscillate 374↔366px and squeeze its cells. A no-op post is not free.
            if (_samplingEnabledMask == mask) return;
            _samplingEnabledMask = mask;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_METRICS, IntPtr.Zero, IntPtr.Zero);
        }

        // 设置 → 外观 → 紧凑模式: tighten the item pitch of EVERY form (horizontal cells,
        // vertical row pitch, insets). LAYOUT, not a value — like 项目顺序 and 字體大小
        // beside it, a flip POSTS WM_APP_SET_METRICS so the window resizes to the new layout
        // and redraws at once. Same volatile single-writer contract as the rest.
        private volatile bool _compactLayout;

        /// <summary>Thread-safe: switch 紧凑模式 on/off. Called by App once before
        /// <see cref="Start"/> (HWND still zero → field only; Start's ComputeLayout calls
        /// read it, so a re-entered Start keeps the user's pick) and whenever the settings
        /// page or the right-click menu flips the switch.</summary>
        public void SetCompactLayout(bool on)
        {
            if (_compactLayout == on) return;   // change-gated — see SetOverlayMetricSamplingMask
            _compactLayout = on;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_METRICS, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Thread-safe: 圖示化精簡標籤（以 12px Fluent 圖示取代文字標籤，縮減欄寬）。</summary>
        public void SetIconLabels(bool on)
        {
            if (_iconLabels == on) return;
            _iconLabels = on;
            InvalidateColumnMetrics();
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_METRICS, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>
        /// Thread-safe: 字體大小 — scale the overlay's whole type-derived grid at once
        /// (see <see cref="_layoutScale"/>: the pitch constants are the 13px measurements
        /// multiplied by S(), so the type and the geometry must move together or a label
        /// collides with its value). The scale is process-wide (the constants are static),
        /// hence static, and the UI thread calls it once per overlay through
        /// TaskbarOverlayManager. The text formats are rebuilt on the OWNING thread in the
        /// WM_APP_SET_METRICS handler (RebuildTextFormats) — this window's DWrite factory is
        /// ISOLATED per HWND, so touching its formats from the UI thread would cross an STA
        /// (§46), and DWrite has no per-format font-size setter anyway.
        /// </summary>
        internal void SetOverlayLayoutScale(float scale)
        {
            float clamped = Math.Max(MinLayoutScale, Math.Min(MaxLayoutScale, scale));
            if (Math.Abs(_layoutScale - clamped) < 0.0005f) return;   // change-gated — see SetOverlayMetricSamplingMask
            _layoutScale = clamped;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_METRICS, IntPtr.Zero, IntPtr.Zero);
        }

        private volatile bool _showSeparators;   // 默认不画分割线（App 启动后按 settings.yaml 覆写）

        internal void SetShowSeparators(bool on)
        {
            _showSeparators = on;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SNAPSHOT, IntPtr.Zero, IntPtr.Zero);
        }

        // An immutable array is swapped as one reference; Draw/HitTest never copy it.
        private volatile int[] _itemOrder = StandardItemOrder;

        internal void SetItemOrder(IEnumerable<int> order)
        {
            var next = NormalizeItemOrder(order);
            var current = _itemOrder;
            // Change-gated — see SetOverlayMetricSamplingMask: App re-applies the settings
            // object on every save, and an identical order must not rebuild the formats.
            if (current != null && current.Length == next.Length)
            {
                bool same = true;
                for (int i = 0; i < next.Length; i++)
                    if (current[i] != next[i]) { same = false; break; }
                if (same) return;
            }
            _itemOrder = next;
            UpdateCpuTempDemand();
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_METRICS, IntPtr.Zero, IntPtr.Zero);
        }

        // 温度 is ITS OWN item (slot 5) now, so 项目顺序 — not the old CPU 任务栏显示 switch —
        // is what keeps the on-demand CPU sensor pack loaded when no detail window is open
        // (gotcha §49). The order is the single source of truth: SetCpuTaskbarContent still
        // records its setting but no longer decides the demand.
        private void UpdateCpuTempDemand()
            => _sampling.SetCpuTaskbarTemperature(OrderContains(5));

        private bool OrderContains(int slot)
        {
            var order = _itemOrder;
            return order != null && Array.IndexOf(order, slot) >= 0;
        }

        public void SetMergeSamePathProcesses(bool on) => _sampling.SetMergeByPath(on);
        public void SetDiskDisplay(int mode, int index) => _sampling.SetDiskDisplay(mode, index);
        public void SetGpuDisplay(int mode, int index) => _sampling.SetGpuDisplay(mode, index);

        // 任务栏显示 (使用率/温度/两者/显存) is superseded by the 8-slot 项目顺序 — GPU 使用率,
        // 温度 and 显存 are three independent rows now. The settings are still RECORDED (the
        // 设置 page still drives them, and 温度单位 still applies to the 温度 row), so the
        // values stay as the change-detection baseline instead of being dropped.
        private volatile GpuTaskbarContent _gpuTaskbarContent = GpuTaskbarContent.Usage;
        private volatile bool _gpuTempFahrenheit;

        /// <summary>CPU 任务栏显示 (设置 → 采样项目 → CPU，右键菜单亦可): recorded, but the
        /// overlay no longer swaps slot 0 for a temperature — 温度 is slot 5.</summary>
        private volatile CpuTaskbarContent _cpuTaskbarContent = CpuTaskbarContent.Usage;

        public void SetGpuTempDisplay(GpuTaskbarContent content, int tempIndex, bool fahrenheit)
        {
            _sampling.SetGpuTempConfig(tempIndex, fahrenheit);
            SetOverlayGpuTempDisplay(content, fahrenheit);
        }

        internal void SetOverlayGpuTempDisplay(GpuTaskbarContent content, bool fahrenheit)
        {
            bool changed = _gpuTaskbarContent != content || _gpuTempFahrenheit != fahrenheit;
            _gpuTaskbarContent = content;
            _gpuTempFahrenheit = fahrenheit;
            if (changed && OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SNAPSHOT, IntPtr.Zero, IntPtr.Zero);
        }

        public void SetNetAdapter(string id) => _sampling.SetNetAdapter(id);
        public void SetClashApi(bool enabled, string address, string secret) => _sampling.SetClashApi(enabled, address, secret);
        public void SetPublicIpLookup(bool enabled) => _sampling.SetPublicIpLookup(enabled);

        /// <summary>CPU 任务栏显示 (使用率 / 温度). Recorded only — 温度 has its own slot (5),
        /// so its whole effect is the redraw below plus the demand re-derived from 项目顺序
        /// (UpdateCpuTempDemand).</summary>
        public void SetCpuTaskbarContent(CpuTaskbarContent content)
        {
            bool changed = _cpuTaskbarContent != content;
            _cpuTaskbarContent = content;
            UpdateCpuTempDemand();
            if (changed && OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SNAPSHOT, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Repaint with the latest snapshot — no relayout, no resample. Used by the
        /// manager after a runtime language switch (the labels live in the draw pass).</summary>
        internal void RequestRedraw()
        {
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SNAPSHOT, IntPtr.Zero, IntPtr.Zero);
        }

        // ---------- 悬浮模式 (floating form) ----------
        // top-level WS_POPUP standing on the desktop — the SAME window class, layout, drawing,
        // hit-testing and shared snapshot as the taskbar form, plus its own card background and a
        // rounded window region (WindowBackdropInterop) — and the taskbar keeps no copy of it.
        // The form is creation-time state (parent + ex-style + shell), so a flip destroys the
        // window and the manager's rebuild loop immediately builds the other form (ConsumeQuickRestart).
        private volatile bool _floating;

        // 置顶显示 (settings.yaml null = on). WS_EX_TOPMOST rides in WS_EX_COMPOSITE_EX, so
        // the floating window is CREATED in the topmost band — the reliable way (gotcha §7:
        // promoting an existing window needs the foreground). Flipping it live is a plain
        // SetWindowPos (demotion is unconditional, promotion is verified + re-asserted by the
        // tick).
        private volatile bool _floatingTopmost = true;

        // The APP theme (设置 → 主题 / 跟随系统), pushed by App via SetFloatingDark — NOT the
        // taskbar's system theme (IsTaskbarLightThemed): the floating widget doesn't sit on the
        // taskbar, and its card is painted in the DETAIL POPUP's tint, so its card colour and
        // text colour must follow the app exactly like DetailWindow.ApplyTheme does.
        private volatile bool _floatingDark;

        // 透明度 (settings.yaml null = 1): the BACKGROUND's opacity — ApplyTaskbarTheme sets
        // the card's alpha to it (100% = fully opaque) and scales the card's outline by it;
        // text, labels and interaction fills keep their fixed alphas (文字不要有透明度 —
        // the user's rule). Done in the brushes, NOT via
        // WS_EX_LAYERED/SetLayeredWindowAttributes: the widget is a DComp-bound flip-model
        // swap chain, where DWM's layered-window alpha is not a supported combination —
        // the drawn path is deterministic and also survives device recovery for free
        // (ApplyTaskbarTheme re-runs there). Floor 0.2: keeps a hint of card grounding the
        // solid text (and the widget never approaches an invisible click target).
        private volatile float _floatingOpacity = 1f;

        // 贴边隐藏 (settings.yaml null = off): a floating widget dropped within
        // EdgeSnapDip of an eligible work-area edge (left/right/top — never the bottom,
        // the taskbar's home) docks there and slides out, leaving EdgeStripDip exposed;
        // hovering the strip pulls it back out (peek), the mouse leaving pushes it back
        // in. Runtime state derived from the home position — see the FloatEdge* helpers.
        private volatile bool _floatingEdgeHide;

        // 全屏时隐藏 (settings.yaml null = on): a fullscreen app in the FOREGROUND on the
        // widget's own monitor (game, F11 video, slideshow — NOT a maximized window) hides
        // the widget via SW_HIDE until the foreground stops being fullscreen. The probe
        // (FullscreenAppOnScreen) runs on the tick and owns VISIBILITY only — never the
        // position; see the 全屏时隐藏 section below the edge-hide one.
        private volatile bool _floatingFullscreenHide = true;
        private volatile bool _floatingAllowOutOfBounds;

        private volatile int _floatingX;
        private volatile int _floatingY;
        private volatile bool _floatingHomeValid;
        private volatile bool _quickRestart;

        public void SetFloatingMode(bool on, int? x, int? y)
        {
            _floating = on;
            _floatingHomeValid = x.HasValue && y.HasValue;
            _floatingX = x ?? 0;
            _floatingY = y ?? 0;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_FLOATING, IntPtr.Zero, IntPtr.Zero);
        }

        public void SetFloatingAllowOutOfBounds(bool on)
        {
            _floatingAllowOutOfBounds = on;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_FLOAT_OUT_OF_BOUNDS, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Thread-safe: 置顶显示 (设置 → 外观 → 悬浮模式), floating form only.
        /// Applied live — the widget changes z-order band, nothing is rebuilt.</summary>
        public void SetFloatingTopmost(bool on)
        {
            _floatingTopmost = on;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_UPDATE_FLOATING, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Thread-safe: the effective app theme flipped — re-tint the floating
        /// widget's card background (its own D2D brush) and its text (App's theme hook does the
        /// same for every open DetailWindow). A no-op in taskbar form, which follows the
        /// taskbar's theme.</summary>
        public void SetFloatingDark(bool dark)
        {
            _floatingDark = dark;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_UPDATE_FLOATING, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Thread-safe: 透明度 (设置 → 外观 → 悬浮模式), floating form only. Applied
        /// live like the theme — it is just another alpha on the same brushes
        /// (ApplyTaskbarTheme scales them by <see cref="_floatingOpacity"/>), so the update
        /// handler re-tints and redraws, nothing is rebuilt. A no-op in taskbar form.
        /// Clamped to 0.2–1.0 here: settings.yaml is hand-editable.</summary>
        public void SetFloatingOpacity(double opacity)
        {
            _floatingOpacity = (float)Math.Min(1.0, Math.Max(0.2, opacity));
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_UPDATE_FLOATING, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Thread-safe: 贴边隐藏 (设置 → 外观 → 悬浮模式), floating form only.
        /// Applied live like 置顶显示 — the taskbar thread re-derives the dock from the
        /// home position: turning it on with the home at an edge slides the widget out
        /// immediately, turning it off slides it back home. A no-op in taskbar form.</summary>
        public void SetFloatingEdgeHide(bool on)
        {
            _floatingEdgeHide = on;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_FLOAT_EDGE_HIDE, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Thread-safe: 全屏时隐藏 (设置 → 外观 → 悬浮模式), floating form only.
        /// Applied live — the handler probes at once: ON with a fullscreen foreground hides
        /// the widget immediately, OFF restores it no matter what is on screen; afterwards
        /// the tick re-probes every interval. A no-op in taskbar form.</summary>
        public void SetFloatingFullscreenHide(bool on)
        {
            _floatingFullscreenHide = on;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_FLOAT_FULLSCREEN_HIDE, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Invoked on the taskbar thread when a floating-widget drag ends, with the
        /// widget's new screen position. App marshals it onto the UI thread and persists it to
        /// settings.yaml.</summary>
        public Action<int, int> FloatingPositionChanged;

        /// <summary>Invoked on the taskbar thread for EVERY step of a floating-widget drag, with
        /// the displacement since the previous step (physical px — the same numbers the window
        /// itself was moved by, clamp included). App hands it to every open detail window
        /// (<see cref="DetailWindow.FollowFloatingDrag"/>) so the windows anchored to the widget
        /// travel with it: dragging the widget drags the group. Never fires for a dodge — that
        /// move exists to SEPARATE the two.</summary>
        public Action<int, int> FloatingDragged;

        // HWNDs of the detail windows (popups) currently on screen — the floating widget's
        // keep-out. A popup whose rect covers the widget's home makes it step aside
        // (<see cref="ComputeFloatTarget"/>); an empty list sends it home again. App owns the
        // window lists, so it publishes them; the RECTS are read here, on the taskbar thread,
        // so "the open set did not change but a window moved/resized" needs no separate
        // notification — App re-pushes on those too, and the tick re-derives regardless.
        private volatile IntPtr[] _keepOutHwnds = Array.Empty<IntPtr>();

        /// <summary>Thread-safe: publish the detail windows the floating widget must not sit
        /// under (a full-state push — call it on open, close, pin/unpin and any bounds change).
        /// A no-op unless 悬浮模式 is on, which the handler checks.</summary>
        public void SetFloatingKeepOut(IntPtr[] hwnds)
        {
            _keepOutHwnds = hwnds ?? Array.Empty<IntPtr>();
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SET_FLOAT_KEEPOUT, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>the manager's rebuild loop: true when the last <see cref="Start"/> return was a
        /// deliberate 悬浮模式 rebuild (re-enter at once), false for the ordinary
        /// explorer-restart / init-failure case (2s backoff). Clears the flag.</summary>
        public bool ConsumeQuickRestart()
        {
            if (!_quickRestart) return false;
            _quickRestart = false;
            return true;
        }

        // Taskbar-thread mirrors of RenderState.Vertical / AvailWidthDip for the UI-thread
        // layout accessors below (they can't touch the HWND-bound state). The WIDTH is part
        // of it because in vertical mode it picks the form — one line vs two, or how many
        // columns — and with it the height, none of which the accessors can derive from the
        // mask alone. It is the BAND's thickness, never the rounded window width, so the
        // accessors rebuild exactly the layout Draw does (see RenderState.AvailWidthDip).
        // Both are written together by PublishLayout — Start, every resize, an orientation
        // flip; read on the WPF UI thread.
        private volatile bool _layoutVertical;
        private volatile float _layoutAvailWidth;

        // Mirror the taskbar thread's layout basis for the accessors below.
        private void PublishLayout(bool vertical, float availWidthDip)
        {
            _layoutAvailWidth = availWidthDip;
            _layoutVertical = vertical;
        }

        // Current layout's logical width (hidden slots are gone, not blank) — read by
        // DetailWindow to centre its popup over a column.
        internal float LogicalWidth
            => ComputeLayout(_samplingEnabledMask, _layoutVertical, _layoutAvailWidth, _compactLayout, _itemOrder).Width;

        // Total layout height in DIPs — meaningful only in VERTICAL mode (horizontal
        // layouts take the band's height; the layout owns none). DetailWindow reads it
        // for the centre ratio when the taskbar is docked left/right.
        internal float LogicalHeight => _layoutVertical
            ? ComputeLayout(_samplingEnabledMask, true, _layoutAvailWidth, _compactLayout, _itemOrder).Height
            : 0f;

        // X centre of a DETAIL COLUMN — used to centre the detail popup over its item. A
        // column is anchored on its canonical slot (the slot of the same number: 0=CPU使用率…),
        // so the extra rows (温度/显存) never move the page's own anchor. A stacked slot's centre is
        // its PACKED cell's centre (the cell it shifted into); slot 4 is the 网络 group's. A slot the
        // bar does not show has no centre (0) — it can never be clicked or pinned into existence.
        // Vertical mode: the cell's column centre (the width-adaptive grid can put the slots in
        // different columns).
        internal float ColumnCenter(int column)
        {
            if (_layoutVertical)
            {
                var lv = ComputeLayout(_samplingEnabledMask, true, _layoutAvailWidth, _compactLayout, _itemOrder);
                return VerticalSlotRect(lv, column, out float left, out _, out float right, out _)
                    ? (left + right) / 2f
                    : 0f;
            }
            var l = ComputeLayout(_samplingEnabledMask, false, 0f, _compactLayout, _itemOrder);
            int pos = l.PositionOf(column);
            return pos >= 0 ? l.GroupLeft(pos / 2) + l.GroupW(pos / 2) / 2f : 0f;
        }

        // Y centre of a DETAIL COLUMN — VERTICAL mode only (0 otherwise, unused there): the
        // cell's vertical centre; slot 4 (网络) centres over its two-row ↑/↓ block. Same
        // hidden-slot-returns-0 contract as ColumnCenter.
        internal float ColumnCenterY(int column)
        {
            if (!_layoutVertical) return 0f;
            var l = ComputeLayout(_samplingEnabledMask, true, _layoutAvailWidth, _compactLayout, _itemOrder);
            return VerticalSlotRect(l, column, out _, out float top, out _, out float bottom)
                ? (top + bottom) / 2f
                : 0f;
        }

        /// <summary>
        /// Thread-safe: clears the selected-column highlight and redraws — but only if
        /// <paramref name="column"/> is still the selected one. Called by the WPF UI
        /// thread when a detail popup closes itself (focus loss / its ✕ button); the
        /// column guard keeps a closing pinned window from clearing a newer selection.
        /// </summary>
        public void RequestDeselect(int column)
        {
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_DESELECT, new IntPtr(column), IntPtr.Zero);
        }

        /// <summary>
        /// Bitmask of DETAIL COLUMNS (bit 0–4) whose left-click press is suppressed — set while
        /// that column's window is pinned (the pinned window owns it until unpinned or closed).
        /// Hover is unaffected. Single writer (the WPF UI thread), read on the taskbar thread
        /// in WndProc.
        /// </summary>
        private volatile int _clickDisabledMask;

        /// <summary>Thread-safe: suppress or restore a detail column's press. Idempotent.</summary>
        public void SetColumnClickEnabled(int column, bool enabled)
        {
            if (column < 0 || column >= DetailColumnCount) return;
            int bit = 1 << column;
            _clickDisabledMask = enabled ? (_clickDisabledMask & ~bit) : (_clickDisabledMask | bit);
        }

        /// <summary>
        /// Thread-safe: mark a column as selected (highlight on) and redraw. Called by
        /// the WPF UI thread when a flyout becomes the selected popup again — i.e. a
        /// window was unpinned back to flyout form (pinning had cleared the highlight,
        /// so without this the open flyout would show no selected column and the next
        /// click would tear down + reopen it instead of toggling it closed).
        /// </summary>
        public void RequestSelect(int column)
        {
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_APP_SELECT, new IntPtr(column), IntPtr.Zero);
        }

        /// <summary>UI thread: the Network detail panel just opened. Forwarded to
        /// SamplingController, which refreshes Wi-Fi only when its cache is stale.</summary>
        public void RequestWifiDetails() => _sampling.RequestWifiDetails();

        /// <summary>The taskbar thread's NATIVE id, stamped at the top of Start() — the
        /// stall watchdog needs it for CrashTrace.CaptureStackOf (a native context grab).</summary>
        public int NativeThreadId;
        private volatile bool _stopRequested;

        public void RequestStop()
        {
            _stopRequested = true;
            if (OverlayHwnd != IntPtr.Zero)
                WindowInterop.PostMessageW(OverlayHwnd, WindowInterop.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            else if (NativeThreadId > 0)
                WindowInterop.PostThreadMessageW((uint)NativeThreadId, WindowInterop.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        internal void AbortStart()
        {
            if (OverlayHwnd == IntPtr.Zero) return;
            WindowInterop.DestroyWindow(OverlayHwnd);
            DrainThreadQueue();
            OverlayHwnd = IntPtr.Zero;
        }

        internal void Start(TaskbarDisplayInfo target = null)
        {
            // This native window owns physical-pixel D2D geometry. Its whole message loop
            // explicitly uses PerMonitorV2 so DPI queries and virtual-desktop rects always
            // reflect the actual monitor, regardless of the calling thread's former context.
            IntPtr previousDpiContext = WindowInterop.SetThreadDpiAwarenessContext(
                WindowInterop.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            if (previousDpiContext == IntPtr.Zero)
                Logger.WarnOnce("overlay-dpi-context", "原生覆盖层无法启用 PerMonitorV2——回退进程 DPI 上下文");
            try { StartCore(target); }
            finally
            {
                if (previousDpiContext != IntPtr.Zero)
                    WindowInterop.SetThreadDpiAwarenessContext(previousDpiContext);
            }
        }

        private void StartCore(TaskbarDisplayInfo target)
        {
            NativeThreadId = (int)CrashTrace.CurrentNativeThreadId();
            if (_stopRequested) return;
            string displayId = target?.Id;
            string displayName = target?.Name ?? "主显示器";
            OverlayHwnd = IntPtr.Zero;   // a re-entered Start() must not post to the previous run's dead HWND
            IntPtr taskbar = IntPtr.Zero;
            WindowInterop.RECT taskbarRect = default;
            int probeWaits = 0;
            while (!_stopRequested)
            {
                // Re-resolve on every wait/rebuild: taskbar HWNDs and HMONITORs are runtime
                // handles, and a selected secondary display must never fall back to primary.
                target = displayId == null
                    ? TaskbarDisplayCatalog.GetPrimaryDisplay()
                    : TaskbarDisplayCatalog.FindDisplay(displayId);
                LastTickTickCount = (long)SystemInfo.GetTickCount64();
                taskbar = target?.TaskbarHwnd ?? IntPtr.Zero;
                if (taskbar != IntPtr.Zero
                    && TryGetWindowRectGuarded(taskbar, 500, out taskbarRect)
                    && taskbarRect.right - taskbarRect.left > 0
                    && taskbarRect.bottom - taskbarRect.top > 0)
                    break;
                if (probeWaits++ == 0)
                    Logger.Info($"显示器 {displayName} 的任务栏尚未就绪——每秒重试，等待可取消");
                Thread.Sleep(1000);
            }
            if (_stopRequested) return;
            if (probeWaits > 0)
                Logger.Info($"显示器 {displayName} 的任务栏已就绪（等待 {probeWaits}s），rect=({taskbarRect.left},{taskbarRect.top})-({taskbarRect.right},{taskbarRect.bottom})");

            // Taskbar family (TrafficMonitor's CheckWindows11Taskbar): the OS says Win11
            // AND the XAML taskbar's DesktopWindowContentBridge child exists → the Win11
            // path. Anything else — Windows 10, or an ExplorerPatcher-restored classic
            // taskbar on Win11 — takes the CLASSICAL path (ReBarWindow32 parent +
            // MSTaskSwWClass band shrink). Both probes retry: at boot the bridge child
            // (Win11) or the ReBar (Win10) can lag Shell_TrayWnd itself. After 10s with
            // neither, fall back to the Win11-style anchors (TrayNotifyWnd exists on both
            // families, so that positioning degrades gracefully anywhere).
            bool classical = false;
            IntPtr hBar = IntPtr.Zero, hMin = IntPtr.Zero;
            WindowInterop.RECT rcBar = default, rcMin = default;
            if (!IsWindows11Taskbar(taskbar))
            {
                for (int i = 0; i < 10; i++)
                {
                    if (_stopRequested) break;
                    if (IsWindows11Taskbar(taskbar)) break;   // the bridge child appeared meanwhile
                    if (TryFindClassicalChain(taskbar, out hBar, out hMin, out rcBar, out rcMin))
                    {
                        classical = true;
                        break;
                }
                    Thread.Sleep(1000);
                    TryGetWindowRectGuarded(taskbar, 500, out taskbarRect);   // boot layout still settling (guarded, gotchas §43)
                }
            }
            if (_stopRequested) return;
            if (!classical && !IsWindows11Taskbar(taskbar))
            Logger.Warn("任务栏族探测 10s 超时：既无 Win11 XAML 桥（DesktopWindowContentBridge）也无经典 ReBar 链——回退 Win11 锚点定位（TrayNotifyWnd 两族均有，优雅降级）");

            // Which FORM this window takes (悬浮模式 ⟷ taskbar-embedded). A snapshot: a
            // settings flip destroys this window and re-enters Start() with the new value
            // (WM_APP_SET_FLOATING), so it cannot change under us here.
            bool floating = _floating;

            // Vertical = a SIDE-docked taskbar, EITHER family (TrafficMonitor's
            // CheckTaskbarOnTopOrBottom: width >= height → horizontal). Windows 11 26H2
            // ships a native left/right taskbar whose XAML taskbar is still the Win11
            // family, and the classical family has been side-dockable since Win10 — the
            // probe is about the taskbar's SHAPE, so gating it on the family is wrong. The
            // mistake is not cosmetic: the horizontal grid is ~200 DIP wide, so in a
            // 48-DIP column it covers the whole taskbar AND eats its clicks (the
            // 2026-09-30 report: 任务栏整个点不了了). A side taskbar transposes the overlay
            // into the column grid. The FLOATING form has no taskbar surface to transpose
            // into, so it is always the horizontal grid.
            bool vertical = !floating && (taskbarRect.right - taskbarRect.left) < (taskbarRect.bottom - taskbarRect.top);

            uint dpi = WindowInterop.GetDpiForWindow(taskbar);
            if (dpi == 0) dpi = USER_DEFAULT_SCREEN_DPI;
            // Win11: size to the taskbar band explorer actually RESERVES (work-area
            // strip), bottom-aligned inside the window — a taskbar-height mod can
            // leave Shell_TrayWnd taller than the reservation (TaskbarBand remarks).
            // A side-docked taskbar has the same reservation along its own axis
            // (TaskbarBandCross), and the classical family carves the band itself.
            TaskbarBand(taskbar, taskbarRect, out int taskbarBandH, out int taskbarBandY);
            if (floating && _floatingHomeValid
                && DisplayInterop.TryGetDpiAtPoint(_floatingX, _floatingY, out uint homeDpi))
            {
                // A saved floating home can be on another monitor before its HWND exists.
                // Preserve the card's logical height, but derive its first frame from the
                // HOME monitor's DPI rather than briefly creating a primary-sized clipped card.
                taskbarBandH = DpiScaleCeil(
                    taskbarBandH * (float)USER_DEFAULT_SCREEN_DPI / dpi, homeDpi);
                dpi = homeDpi;
            }
            int taskbarBandW = TaskbarBandCross(taskbar, taskbarRect, out int taskbarBandX);
            int verticalBandW = vertical ? (classical ? rcMin.right - rcMin.left : taskbarBandW) : 0;
            // The width the vertical layout is built against (band minus the breathing margin);
            // every later Draw/HitTest rebuilds the SAME layout from this, never from the
            // rounded window width (see RenderState.AvailWidthDip).
            float verticalAvail = vertical ? VerticalAvailWidth(verticalBandW, dpi) : 0f;
            ComputeTargetSize(_samplingEnabledMask, vertical, dpi,
                verticalBandW, classical ? rcBar.bottom - rcBar.top : taskbarBandH, _compactLayout, _itemOrder,
                out int physicalWidth, out int physicalHeight);
            var startupLayout = ComputeLayout(_samplingEnabledMask, vertical, verticalAvail, _compactLayout, _itemOrder);
            Logger.Info($"显示器={displayName} 任务栏族={(classical ? "经典(Win10/ExplorerPatcher)" : "Win11")} 竖直={vertical}"
                + (vertical ? $"（任务栏 {taskbarRect.right - taskbarRect.left}x{taskbarRect.bottom - taskbarRect.top}px，条带宽 {taskbarBandW}px，{VerticalFormName(startupLayout)}）" : "")
                + $" DPI={dpi} 覆盖层={physicalWidth}x{physicalHeight}px 采样掩码=0x{_samplingEnabledMask:X2} 间隔={_sampleIntervalMs}ms 紧凑={_compactLayout} 分割线={_showSeparators}{AnchorDiag(dpi)}");
            // DXGI can't create 0-sized buffers — a 1px stub draws nothing (Draw skips
            // an empty layout) and resizes out the moment a metric comes back.
            physicalWidth = Math.Max(1, physicalWidth);
            physicalHeight = Math.Max(1, physicalHeight);
            float logicalHeight = physicalHeight * (float)USER_DEFAULT_SCREEN_DPI / dpi;
            // Mirror for the UI-thread layout accessors (DetailWindow's popup placement) —
            // the taskbar thread re-publishes it on every later resize/flip.
            PublishLayout(vertical, verticalAvail);

            // Start's phase markers for the native-crash tracer: the name only. The per-step
            // MILLISECOND timings that used to live here were dropped (the numbers they produced
            // are in the baseline comment at window creation below).
            Action<string> step = name => CrashTrace.NoteStep("启动:" + name);

            // Creation coords are screen-absolute (the window starts top-level; the exact
            // dock is applied relative to the parent after SetParent in step 11). The
            // Win11 path computes its anchor now; the classical path lands anywhere sane
            // and lets the forced RepositionOverlay in step 11 place it precisely.
            int xScreen, xRelative = 0, yScreen = taskbarRect.top + (classical ? 0 : taskbarBandY), yRelative = 0;
            // 贴边隐藏: the dock is re-derived from the home at creation. A home saved at
            // an edge reopens HIDDEN — the creation coords are the hidden position itself,
            // so the widget is born docked with no flash and no visible slide (the strip is
            // then hover-peeked like any other docked session). 0 = not docked.
            int floatDockEdge = 0;
            if (floating)
            {
                (int anchorX, _) = CalcPosition(taskbar, taskbarRect, taskbarRect.right - taskbarRect.left,
                    physicalWidth, dpi, _monitorZone);
                xScreen = _floatingHomeValid ? _floatingX : anchorX;
                yScreen = _floatingHomeValid ? _floatingY : FloatingDefaultY(taskbar, taskbarRect, physicalHeight, dpi);
                WindowInterop.RECT dockWork = default;
                bool hasDockWork = _floatingHomeValid
                    && FloatingWorkAreaAtPoint(_floatingX, _floatingY, out dockWork);
                if (!hasDockWork) hasDockWork = FloatingWorkArea(taskbar, out dockWork);
                if (!_floatingAllowOutOfBounds)
                {
                    if (hasDockWork)
                        ClampFloatingToWorkArea(dockWork, ref xScreen, ref yScreen, physicalWidth, physicalHeight);
                    else
                        ClampFloatingToWorkArea(taskbar, ref xScreen, ref yScreen, physicalWidth, physicalHeight);
                }
                _floatingX = xScreen;
                _floatingY = yScreen;
                _floatingHomeValid = true;
                if (_floatingEdgeHide && hasDockWork)
                {
                    floatDockEdge = FloatEdgeOf(xScreen, yScreen, physicalWidth, physicalHeight, dockWork, dpi);
                    if (floatDockEdge != 0)
                        FloatHiddenPos(floatDockEdge, dockWork, xScreen, yScreen,
                            physicalWidth, physicalHeight, dpi, out xScreen, out yScreen);
                }
            }
            else if (!classical)
            {
                if (vertical)
                {
                    // Side taskbar: the anchor runs along the taskbar's own axis (tray end /
                    // top corner), the column grid is centred across the band.
                    (yScreen, yRelative, xRelative) = CalcPositionVertical(taskbar, taskbarRect,
                        taskbarBandW, taskbarBandX, physicalWidth, physicalHeight, dpi, _onLeft, _snapToStart);
                    xScreen = taskbarRect.left + xRelative;
                }
                else
                    (xScreen, xRelative) = CalcPosition(taskbar, taskbarRect, taskbarRect.right - taskbarRect.left, physicalWidth, dpi, _monitorZone, _mediaReserveLeftDip, _mediaReserveRightDip, _mediaOffsetDip);
            }
            else
                xScreen = taskbarRect.left;
            step("坐标(CalcPosition)");

            // === Step 2: register window class ===
            IntPtr hInstance = WindowInterop.GetModuleHandleW(null);
            var wc = new WindowInterop.WNDCLASSW
            {
                lpfnWndProc = _wndProc,
                hInstance = hInstance,
                lpszClassName = "FluentMonitorTaskbar",
                hCursor = WindowInterop.LoadCursorW(IntPtr.Zero, WindowInterop.IDC_ARROW),
            };
            // ERROR_CLASS_ALREADY_EXISTS is fine: a re-entered Start() (the overlay is
            // recreated after an explorer restart) finds the class already registered
            // from the previous run — reuse it.
            if (WindowInterop.RegisterClassW(ref wc) == 0
                && Marshal.GetLastWin32Error() != WindowInterop.ERROR_CLASS_ALREADY_EXISTS)
            {
                Logger.Error($"RegisterClassW(FluentMonitorTaskbar) 失败 err={Marshal.GetLastWin32Error()}——本轮 Start() 放弃，等待重建");
                return;
            }

            // === Step 3: create top-level popup (NOREDIRECTIONBITMAP|TOPMOST|TOOLWINDOW|NOACTIVATE) ===
            // 悬浮模式 creates it HIDDEN and shows it in step 11, once the shell (frame off +
            // rounded region) and the theme-tinted card brush are in place: a visible frame
            // without them would flash square corners and the raw desktop through the widget's
            // body (the same "born finished" rule that makes DetailWindow create a fresh window
            // per open instead of reusing a hidden one).
            // WS_EX_TOPMOST rides in WS_EX_COMPOSITE_EX, which is what puts the window in the
            // band at CREATION (the reliable direction — gotcha §7). 设置 → 悬浮模式 → 置顶显示
            // off must therefore drop the bit HERE: demoting on the first tick instead would
            // show the widget above every window for up to a second first.
            // 置顶 off ALSO drops WS_EX_NOACTIVATE — a non-topmost widget is an ordinary window
            // and has to behave like one: Windows keeps the FOREGROUND window at the top of the
            // non-topmost band, so a click can only bring the widget back above the app the user
            // has since activated by ACTIVATING it (MA_ACTIVATE below). Keeping NOACTIVATE there
                // was the reported "取消置顶后窗口始终在最下面，点击也不会盖到上面的窗口" — an
            // explicit HWND_TOP is silently clamped while another window holds the foreground
            // (verified with a cover window laid over half the widget).
            uint exStyle = WindowInterop.WS_EX_COMPOSITE_EX | WindowInterop.WS_EX_NOACTIVATE;
            if (floating && !_floatingTopmost)
                exStyle &= ~(WindowInterop.WS_EX_TOPMOST | WindowInterop.WS_EX_NOACTIVATE);
            if (_stopRequested) return;
            IntPtr hwnd = WindowInterop.CreateWindowExW(
                exStyle,
                "FluentMonitorTaskbar",
                    "FluentMonitor",
                WindowInterop.WS_POPUP | (floating ? 0u : WindowInterop.WS_VISIBLE),
                xScreen, yScreen, physicalWidth, physicalHeight,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                Logger.Error($"CreateWindowExW 失败 err={Marshal.GetLastWin32Error()}——本轮 Start() 放弃，等待重建");
                return;
            }
            // Baseline from the 2026-09-22 stall hunt (measured with the per-step timings that
            // used to sit in this method): CreateWindowExW ≈ 8ms, the D3D/D2D/DComp pipeline
            // ≈ 500ms, everything else single-digit ms — a slow START is the pipeline, not the window.
            OverlayHwnd = hwnd;
            step("创建窗口(CreateWindowExW)");

            // === Step 4: render state — the device pipeline is built INTO it ===
            // The pipeline lives on RenderState, never in Start() locals: the message loop
            // below never returns, so a local wrapper would stay rooted for the whole run
            // (the 2026-07-30 flood — ResizeBackBuffer's remark) — and RecoverDevice must be
            // able to dispose and rebuild it in place after a device loss.
            if (_latestShared == null)
                _latestShared = _sampling.LatestSnapshot ?? new SystemSnapshot { NetInfo = NetInfo.Empty };
            var state = new RenderState
            {
                TaskbarHwnd = taskbar,
                Classical = classical,
                Vertical = vertical,
                Floating = floating,
                FloatX = xScreen,
                FloatY = yScreen,
                BarHwnd = hBar,
                MinHwnd = hMin,
                LastMinLength = -1,          // no band measurement yet — the first reposition always applies
                PhysicalWidth = physicalWidth,
                PhysicalHeight = physicalHeight,
                AvailWidthDip = verticalAvail,
                LogicalHeight = logicalHeight,
                FloatingHeightDip = floating ? logicalHeight : 0f,
                Dpi = dpi,
                Hovered = -1,
                TrackingMouse = false,
                Snapshot = _latestShared,
            };
            state.Selected = -1;
            state.ToggleCallback = ToggleCallback;
            // 贴边隐藏: a home docked at an edge reopens already slid out (the creation
            // coords above are the hidden position); the tick's FloatingReposition keeps
            // it there, and the strip peeks the widget back out on hover.
            state.FloatDockEdge = floatDockEdge;
            state.RightClickRequested = RightClickRequested;
            state.Owner = this;
            state.Snapshot.SampleIntervalMs = _sampleIntervalMs;   // the views' tooltips read it
            _latestShared = state.Snapshot;   // publish the initial snapshot
            // Stash the state on the HWND BEFORE the pipeline exists: an init failure then
            // still unwinds through WM_DESTROY, which releases whatever the half-built
            // pipeline left behind (ReleaseDeviceResources).
            _stateHandle = GCHandle.Alloc(state);
            WindowInterop.SetWindowLongPtr(hwnd, WindowInterop.GWLP_USERDATA, GCHandle.ToIntPtr(_stateHandle));

            // === Step 5: DirectWrite text formats (font size in DIPs) ===
            // One ISOLATED factory per HWND: shared factories caused cross-STA RCW failures
            // with multiple overlays. RenderState roots it until final teardown.
            // Stacked-group rows are "label … value": label flush-LEFT, value flush-RIGHT, so
            // every value lines up on the group's right edge (one right-aligned numeric column,
            // easy to scan across rows) and every label on its left. All three formats are
            // NO_WRAP: a taskbar cell is ONE line — text that overflows its cell must never
            // wrap to two lines. Labels/values are visually distinguished: labels draw at
            // reduced alpha (LabelBrush below) so they recede and the eye lands on the
            // full-alpha value first.
            var dwrite = DWriteFunctions.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_ISOLATED);
            state.DWriteFactory = dwrite;
            CreateTextFormats(state, dwrite);

            // === Step 6: the device pipeline (D3D11 → DXGI swap chain → D2D1 → DComp) ===
            // CreateDeviceResources is the SAME method the post-device-loss recovery runs
            // (RecoverDevice) — one construction site, so the two can never drift.
            // A failure here is not fatal and not reportable-as-crash material: a driver
            // update/reset leaves the adapter unavailable for a while, so latch the loss and
            // enter the message loop anyway — the tick rebuilds the pipeline the moment the
            // device answers again. The window stays put; nothing but the drawing depends on
            // the device.
            try
            {
                CreateDeviceResources(state, hwnd, physicalWidth, physicalHeight, dpi);
            }
            catch (Exception ex)
            {
                Logger.Error("D3D/D2D/DComp 管线初始化失败——覆盖层暂不绘制，待设备可用后自动重建", ex);
                OnDeviceLost(state, "启动初始化", default(HRESULT));
            }
            step("D3D/D2D/DComp 管线");

            // === Step 7: first frame ===
            if (!state.DeviceLost)
            {
                // Text tint: the taskbar's system theme in taskbar form, the APP theme in
                // 悬浮模式 (whose background is its own card, not a taskbar).
                ApplyTaskbarTheme(state, floating ? !_floatingDark : IsTaskbarLightThemed());
                Draw(state);
            }
            step("首帧");

            // === Step 11: embed into the taskbar + position relative to parent, OR stand
            // alone on the desktop (悬浮模式) ===
            if (floating)
            {
                // No SetParent at all: the window stays top-level, the taskbar keeps its own
                // layout untouched, and there is no classical band to carve out. The frame goes
                // off and the rounded region on while the window is still hidden, then it is
                // shown without activation — so the first visible frame is already the card:
                ApplyFloatingFrame(hwnd);
                EnsureFloatingRegion(hwnd, state);
                // Creation already set the band (see the ex-style above); this only has to act
                // when they disagree — which cannot happen today, but keeps one code path for
                // "the widget's z-order band is X" (the tick re-asserts the same call).
                ApplyFloatingTopmost(hwnd, _floatingTopmost);
                // 全屏时隐藏: born finished the same way a docked home is — if a fullscreen
                // app is already in the foreground (the flip happened mid-game, explorer
                // restarted mid-game), the window simply stays in its created-hidden state
                // instead of flashing one frame over the game and hiding on the first tick.
                // The tick's UpdateFullscreenHide takes it from here (state pre-matched → no
                // transition, no second log line).
                bool bornFullscreenHidden = _floatingFullscreenHide && FullscreenAppOnScreen(hwnd);
                if (bornFullscreenHidden)
                    state.FloatFullscreenHidden = true;
                else
                    WindowInterop.ShowWindow(hwnd, WindowInterop.SW_SHOWNOACTIVATE);
                // Re-assert the shell: showing the window is one moment DWM may evaluate its
                // frame again, and both calls are idempotent (the region one is change-gated).
                ApplyFloatingFrame(hwnd);
                Logger.Info($"悬浮模式：窗口 ({xScreen},{yScreen}) {physicalWidth}x{physicalHeight}px，置顶={_floatingTopmost}，透明度={_floatingOpacity:0%}，背景={(_floatingDark ? "深色" : "浅色")}自绘卡片（未嵌入任务栏）"
                    + (floatDockEdge != 0 ? $"，贴边隐藏=停靠{FloatEdgeName(floatDockEdge)}（收起）" : "")
                    + (bornFullscreenHidden ? "，全屏时隐藏=前台全屏（已隐藏）" : (_floatingFullscreenHide ? "，全屏时隐藏=开启" : "")));
            }
            else
            {
                // Parent: the Win11 taskbar takes us directly; the classical one docks us in
                // the ReBar (the band container), whose task-buttons toolbar is then shrunk
                // to make room (TrafficMonitor's GetParentHwnd split). SetParent stays ON
                // this thread — it delivers messages to OUR window mid-call, so the caller
                // must be able to pump (from the worker it deadlocks by construction:
                // worker waits for us to pump, we're waiting for the worker — verified
                // 2026-09-30, gotchas §43). Its dying-explorer risk is covered by the
                // probe seconds above + the 45s zombie self-restart.
                //
                // A failure here is TRANSIENT (err=87 while explorer unwinds the previous
                // child's removal — see the constants above), so retry in place. And if it
                // stays broken, DESTROY this window and let App's loop rebuild: falling
                // through as "embedded anyway" is the one thing this path must never do —
                // every later MoveWindow would write parent-relative coords into a TOP-LEVEL
                // window, landing it at the top-left of the screen, and the tick (which only
                // checks IsWindow(taskbar)) would keep re-writing it there forever (the
                // stranded (569,0) overlay in the 2026-10-06 log sat there for 49s+).
                IntPtr embedTarget = classical ? hBar : taskbar;
                bool embedded = false;
                for (int attempt = 1; attempt <= SetParentMaxAttempts; attempt++)
                {
                    IntPtr prevParent = WindowInterop.SetParent(hwnd, embedTarget);
                    // A NULL return alone is ambiguous — it is "failed" but also
                    // "succeeded, no previous parent" for a born-top-level window. The
                    // actual parent is the ground truth.
                    embedded = prevParent != IntPtr.Zero
                        || WindowInterop.GetAncestor(hwnd, WindowInterop.GA_PARENT) == embedTarget;
                    if (embedded)
                    {
                        Logger.Info(attempt == 1
                            ? $"已嵌入任务栏（父={(classical ? "ReBarWindow32" : "Shell_TrayWnd")}）"
                            : $"已嵌入任务栏（父={(classical ? "ReBarWindow32" : "Shell_TrayWnd")}，第 {attempt} 次尝试成功）");
                        break;
                    }
                    int err = Marshal.GetLastWin32Error();
                    if (!WindowInterop.IsWindow(embedTarget))
                    {
                        Logger.Error($"SetParent 目标窗口已失效（{(classical ? "ReBarWindow32" : "Shell_TrayWnd")}）——放弃本轮，等待重建");
                        break;
                    }
                    if (attempt < SetParentMaxAttempts)
                    {
                        Logger.Warn($"SetParent 嵌入任务栏失败 err={err}（第 {attempt}/{SetParentMaxAttempts} 次）——{SetParentRetryDelayMs}ms 后重试");
                        // The window is top-level and VISIBLE here (embedded form is created
                        // with WS_VISIBLE) at the taskbar's rect — hide it for the retry
                        // window or the transparent slab eats the taskbar's clicks.
                        WindowInterop.ShowWindow(hwnd, WindowInterop.SW_HIDE);
                        Thread.Sleep(SetParentRetryDelayMs);
                    }
                    else
                        Logger.Error($"SetParent 嵌入任务栏失败 err={err}（共 {SetParentMaxAttempts} 次尝试）——销毁本轮窗口，由重建循环稍后全新重试");
                }
                if (!embedded)
                {
                    // The synchronous WM_DESTROY runs the SAME once-guarded teardown as a
                    // 悬浮模式 flip (band restore, SRUM unregister, pipeline release); the
                    // WM_QUIT it posts must then be drained, or the NEXT Start()'s first
                    // GetMessage would return 0 at once — an instant-return hot loop.
                    CrashTrace.NoteStep("嵌入失败自毁(DestroyWindow)");
                    WindowInterop.DestroyWindow(hwnd);
                    DrainThreadQueue();
                    OverlayHwnd = IntPtr.Zero;
                    return;
                }
                if (classical)
                {
                    RepositionOverlay(hwnd, state, force: true);
                    // Match the opaque backdrop to the real taskbar colour at the final dock
                    // rect NOW (the step-7 first frame still carried the fixed tint) and
                    // repaint — the first visible frame is already seamless, and the tick
                    // keeps it matched from here.
                    if (!state.DeviceLost)
                    {
                        SampleTaskbarBackdropColor(hwnd, state);
                        Draw(state);
                    }
                }
                else
                {
                    // Parent-relative dock: the horizontal form bottom-aligns into the
                    // reserved band, the side form takes the anchor's (x, y).
                    int placeX = xRelative, placeY = vertical ? yRelative : taskbarBandY;
                    WindowInterop.MoveWindow(hwnd, placeX, placeY, physicalWidth, physicalHeight, true);
                    state.LastPlaceX = placeX;
                    state.LastPlaceY = placeY;
                    state.LastPlaceW = physicalWidth;
                    state.LastPlaceH = physicalHeight;
                }
            }
            WindowInterop.SetWindowPos(hwnd, WindowInterop.HWND_TOP, 0, 0, 0, 0,
                WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE | WindowInterop.SWP_SHOWWINDOW | WindowInterop.SWP_NOACTIVATE);
            WindowInterop.ShowWindow(hwnd, WindowInterop.SW_SHOWNOACTIVATE);

            // Baseline placement-geometry dump (see LogGeometry) — later per-tick
            // dumps are change-gated against these rects.
            LogGeometry(taskbar, hwnd, floating ? "悬浮" : "嵌入");
            if (TryGetWindowRectGuarded(taskbar, 300, out var diagTb)) state.DiagTaskbarRect = diagTb;   // foreign window (gotchas §43)
            if (WindowInterop.GetWindowRect(hwnd, out var diagOv)) state.DiagOverlayRect = diagOv;
            state.DiagLogged = true;

            // Start is the one place that logs every step: the 2026-09-22 stall hunt found a
            // 22s SILENT gap between the family line and the sampler — the wait sat in
            // window-manager calls that can block while the shell (or the UAC secure desktop, a
            // second launch's prompt) is busy. Start is one-shot, so the extra lines cost
            // nothing (the per-tick silence rule does not apply here).
            step("嵌入/显示");

            PowerInterop.SetCoalescableTimerOrFallback(hwnd, (IntPtr)TIMER_ID, (uint)_sampleIntervalMs, 50);
            // Classical only: the 100ms band re-dock poll (explorer re-expands the band
            // as windows open/close — see TIMER_ID_POS).
            if (classical)
                WindowInterop.SetTimer(hwnd, (IntPtr)TIMER_ID_POS, POS_INTERVAL_MS, IntPtr.Zero);

            if (_stopRequested)
            {
                WindowInterop.DestroyWindow(hwnd);
                DrainThreadQueue();
                OverlayHwnd = IntPtr.Zero;
                return;
            }

            // === Step 12: message loop ===
            while (WindowInterop.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                WindowInterop.TranslateMessage(ref msg);
                WindowInterop.DispatchMessageW(ref msg);
            }
            if (_stopRequested && WindowInterop.IsWindow(hwnd))
            {
                WindowInterop.DestroyWindow(hwnd);
                DrainThreadQueue();
            }

            // The window is gone (its taskbar parent died, or we self-destructed) —
            // clear the HWND so nothing posts to a dead window while the owner sleeps
            // before re-entering Start().
            Logger.Info("覆盖层消息循环结束（窗口已销毁）——Start() 返回");
            OverlayHwnd = IntPtr.Zero;
        }

        // --------------------------------------------------------------------
        // Rendering: the visible groups per the current layout (ComputeLayout — a metric
        // with its sampling off is GONE, not blank: the later metrics shift forward to
        // fill its row position, an emptied group vanishes and the window narrows; the
        // grid keeps its two-row structure everywhere). Rows are "value flush-right under the
        // cell's title" — a fused tile (CPU/GPU 使用率+溫度) titles its cell once; 网络 keeps its
        // ↑/↓ column. Hover/selection fills the tile's whole cell (TryHighlightRect).
        // --------------------------------------------------------------------
        private static void Draw(RenderState s)
        {
            // No usable device: the rebuild belongs to RecoverDevice (the tick calls it), and
            // a dead context can only fail again — this is also what keeps the per-mouse-move
            // Draw calls harmless while the device is down.
            if (s == null || s.DeviceLost || s.D2dContext == null) return;

            // Column widths are MEASURED text, so the measurement has to run before the layout
            // that consumes it (first draw after a font-scale change: one frame at the floor
            // widths, then the tick resizes — see ColumnNeedsDirty).
            MeasureColumnNeeds(s);
            var layout = ComputeLayout(s.Owner._samplingEnabledMask, s.Vertical,
                s.AvailWidthDip, s.Owner._compactLayout, s.Owner._itemOrder);
            if (layout.Width <= 0f) return;   // every metric off — the overlay is a stub

            // 推進警戒狀態機（3s 持續進入 / -3 遲滯退出）與 250ms 線性色值過渡
            bool anyColorAnimating = UpdateAlertStates(s);
            SyncColorAnimTimer(s, anyColorAnimating);

            // P2 靜止零重繪：所有可見數值字串、警戒色、互動狀態與尺寸未變時跳過 BeginDraw / Present
            int drawHash = ComputeDrawStateHash(s, layout);
            if (!s.ForceNextDraw && drawHash == s.LastDrawHash)
                return;
            s.LastDrawHash = drawHash;
            s.ForceNextDraw = false;

            var ctx = s.D2dContext;
            ctx.BeginDraw();
            ctx.Clear();   // IntPtr.Zero → transparent

            if (layout.Vertical) DrawVertical(s, layout);
            else DrawHorizontal(s, layout);

            // EndDraw/Present report a LOST DEVICE as an HRESULT — read it instead of letting
            // DirectN's throwing helper turn it into a Win32Exception whose HResult is the
            // useless E_FAIL (see OnDeviceLost). A device-loss code is a recoverable condition,
            // not a crash; anything else still throws (the WndProc guard reports real bugs).
            var endHr = ctx.Object.EndDraw(IntPtr.Zero, IntPtr.Zero);   // NULL tags
            if (IsDeviceLost(s, endHr)) { OnDeviceLost(s, "EndDraw", endHr); return; }
            endHr.ThrowOnError();

            var presentHr = s.SwapChain.Object.Present(0, 0);   // DXGI_STATUS_OCCLUDED is success
            if (IsDeviceLost(s, presentHr)) { OnDeviceLost(s, "Present", presentHr); return; }
            presentHr.ThrowOnError();
        }

        // The two-row grid (the Win11 taskbar + horizontal classical taskbars).
        private static void DrawHorizontal(RenderState s, OverlayLayout layout)
        {
            var ctx = s.D2dContext;
            // Vertical inset of the drawn content (hover/selection fill, separators, rows)
            // inside the window. Taskbar forms: the window IS the whole taskbar band, taller
            // than the two text rows need, so 4 DIP of breathing room keeps the fill off the
            // band's own edges (the padding the Win11 taskbar's items have). 悬浮模式 has no
            // taskbar surface under it — its window edge IS the content edge — so the same
            // 4 DIP showed up as the reported 上下明显间隙（hover 的变色覆盖不到）: the fill
            // already runs edge-to-edge HORIZONTALLY (a group's left/right edges are the
            // window's) and stopped 4 DIP short top and bottom. The widget therefore draws
            // pad = 0: hover/selection/separators reach every edge. Row heights grow by the
            // same 4 DIP; mid stays at LogicalHeight/2, still what HitTestSlot halves by.
            float pad = s.Floating ? 0f : 4f;
            float top = pad;
            float bottom = s.LogicalHeight - pad;
            float mid = (top + bottom) / 2f;

            // 经典任务栏(Win10): the OPAQUE BACKDROP — the form paints its own background
            // instead of letting the taskbar show through. Beneath us sit the ReBar's and
            // Shell_TrayWnd's surfaces, and both carry WS_CLIPCHILDREN: the region our
            // child window covers can never be repainted again, so whatever those surfaces
            // happen to hold there — recycled pixels from an explorer restart's freed
            // surfaces, e.g. a task button's or flyout's ICON — stays FROZEN and shows
            // through the transparent body as a permanent 残影 (no repaint can ever reach
            // the clipped region to clean it; only a surface recreate changes it — and the
            // recreate is exactly what brings the next batch of garbage). The only cure is
            // to occlude: a fully opaque fill, full-bleed and square (the window IS a
            // taskbar segment). The fill colour is SAMPLED from the live taskbar every tick
            // (SampleTaskbarBackdropColor — TrafficMonitor's auto_set_background_color),
            // so the strip reads as the taskbar itself rather than a fixed dark block;
            // until the first sample it is the shared tint. Win11 keeps true transparency
            // — its taskbar paints under us.
            if (!s.Floating && s.Classical && s.CardBrush != null)
                ctx.FillRectangle(
                    new D2D_RECT_F { left = 0f, top = 0f, right = layout.Width, bottom = s.LogicalHeight },
                    s.CardBrush);

            // 悬浮模式: the CARD — the widget's own background, because it has no material and
            // no system frame any more (WindowBackdropInterop carries the why). Drawn as a
            // ROUNDED rect so its corners are antialiased; the window region clips the hard
            // edge just outside them. Everything below paints on top of it — hover fills,
            // separators, text — exactly as the taskbar forms paint on the taskbar's surface.
            if (s.Floating && s.CardBrush != null)
            {
                ctx.FillRoundedRectangle(new D2D1_ROUNDED_RECT
                {
                    rect = new D2D_RECT_F { left = 0f, top = 0f, right = layout.Width, bottom = s.LogicalHeight },
                    radiusX = CardCornerRadiusDip,
                    radiusY = CardCornerRadiusDip,
                }, s.CardBrush);
            }

            // Highlight (selected) / hover fill, per hit slot. Hidden slots have no rect.
            for (int i = 0; i < SlotCount; i++)
            {
                IComObject<ID2D1Brush> brush = null;
                if (i == s.Selected) brush = s.HighlightBrush;
                else if (i == s.Hovered) brush = s.HoverBrush;
                if (brush == null) continue;
                if (!TryHighlightRect(layout, top, mid, bottom, i, out var hlRect)) continue;

                // 悬浮模式: a plain rect, no radius. Its fill runs to the widget's edges, and a
                // radius there carves arcs out of the fill exactly where it meets the edge (the
                // top row's top corners, the bottom row's bottom ones) — the reported
                // "hover 还是有圆角". The widget's own corners still read as rounded: the window
                // REGION (EnsureFloatingRegion, the same radius as the card) clips the fill at
                // the window, so the outer corners follow the widget, not a 6 DIP arc. Taskbar
                // forms keep the radius — their fill floats inside the band, where it is what
                // makes the highlight read as a taskbar item.
                if (s.Floating)
                    ctx.FillRectangle(hlRect, brush);
                else
                    ctx.FillRoundedRectangle(
                        new D2D1_ROUNDED_RECT { rect = hlRect, radiusX = 4f, radiusY = 4f },
                        brush);
            }

            // Grid separators, framing each metric cell. 1px hairlines centred on the
            // boundary (FillRectangle, not DrawLine, so they stay crisp integer pixels).
            // Vertical lines sit at the left edge of every visible group except the first.
            // The horizontal mid line spans every visible STACKED cell that holds TWO items —
            // 网络's column is a single two-row item, no divider cuts it (the 2026-10-17
            // request), and neither is a lone item nor a fused device TILE (use+temp of one
            // device): their two rows are one block, not two items.
            if (s.Owner._showSeparators)
            {
                const float lineHalf = 0.5f;
                int netBlockGroup = layout.NetVisible ? layout.NetPos / 2 : -1;
                bool boundaryBefore = false;
                for (int g = 0; g < GroupCount; g++)
                {
                    if (!layout.GroupVisible(g)) continue;
                    float gx0 = layout.GroupLeft(g);
                    float gx1 = gx0 + layout.GroupW(g);
                    if (boundaryBefore)
                    {
                        float sepTop = s.Floating ? top : Math.Max(top, mid - 8f);
                        float sepBottom = s.Floating ? bottom : Math.Min(bottom, mid + 8f);
                        ctx.FillRectangle(new D2D_RECT_F { left = gx0 - lineHalf, top = sepTop, right = gx0 + lineHalf, bottom = sepBottom }, s.SeparatorBrush);
                    }
                    // The mid line separates the two ITEMS of a shared cell. A lone item has no
                    // second item under it (it draws as one two-band block — GroupIsLone), so a
                    // line there would cut its own label off its value. A FUSED TILE (one device
                    // title over its own two values) is the same case: the line would slice the
                    // title in half between 使用率 and 溫度 — 「cpu同gpu不應該有橫線應該像磁碟一樣」
                    // (user report 2026-11-18). A cell shared by two DIFFERENT metrics (显存 over
                    // 内存) keeps it, because there the line really does separate two items.
                    if (g != netBlockGroup && !GroupIsLone(layout, g) && !TryColumnLabel(layout, g, out _))
                        ctx.FillRectangle(new D2D_RECT_F { left = gx0, top = mid - lineHalf, right = gx1, bottom = mid + lineHalf }, s.SeparatorBrush);
                    boundaryBefore = true;
                }
            }

            // A fused TILE names its device ONCE and stacks its two values under that title —
            // 「cpu gpu溫度佔用應該像磁碟一樣只顯示一個標題然後上下兩個數值」. Painted over the whole
            // cell so the title centres between the values instead of reading as the upper row's
            // own label; the rows below then draw their VALUE only (DrawSingleSlot).
            for (int g = 0; g < GroupCount; g++)
            {
                if (!TryColumnRect(layout, top, bottom, g, out var tileRect)) continue;
                if (GroupIsLone(layout, g) || !TryColumnLabel(layout, g, out string tileLabel)) continue;
                float tileInset = RowInset(layout.Compact);
                var titleRect = new D2D_RECT_F
                {
                    left = tileRect.left + tileInset,
                    top = top,
                    right = tileRect.right - tileInset,
                    bottom = bottom,
                };
                ctx.DrawText(tileLabel, ActiveLabelFormat(s), titleRect, ActiveLabelBrush(s));
            }

            // One row per visible slot, in SLOT order — each single-row metric owns exactly one
            // packed position, so the draw order never matters. A metric whose sampling is off
            // has no position and paints nothing (DrawSlotRow's TryPosRect).
            for (int slot = 0; slot < SlotCount; slot++)
                DrawSingleSlot(ctx, s, layout, top, mid, bottom, slot);

            // 网络 column: ↑/↓ is the "label" (flush-left), the rate is the "value" (flush-right)
            // — same label/value split as the stacked groups, just stacked ↑ over ↓.
            if (TrySlotRect(layout, top, mid, bottom, 4, out var netRect))
            {
                float netInset = RowInset(layout.Compact);
                var netUp   = new D2D_RECT_F { left = netRect.left + netInset, top = top, right = netRect.right - netInset, bottom = mid };
                var netDown = new D2D_RECT_F { left = netRect.left + netInset, top = mid, right = netRect.right - netInset, bottom = bottom };
                ctx.DrawText("↑", s.LabelFormat, netUp, s.LabelBrush);
                DrawTabularValue(ctx, s, NetRateFormatter.Format(s.Snapshot.NetUpBytesPerSec), s.NetFormat, netUp, s.TextBrush);
                ctx.DrawText("↓", s.LabelFormat, netDown, s.LabelBrush);
                DrawTabularValue(ctx, s, NetRateFormatter.Format(s.Snapshot.NetDownBytesPerSec), s.NetFormat, netDown, s.TextBrush);
            }

            // 悬浮模式: the card's own 1px outline, drawn LAST so the fills above cannot cover it —
            // they run edge-to-edge here (pad = 0), which is exactly what would eat it. This is
            // the edge DWM's window border used to paint and took with it when the frame was
            // switched off to kill the drop shadow (WindowBackdropInterop carries that story), so
            // the widget now draws its own instead of giving the frame back. Half the stroke lies
            // outside the path, hence the half-width inset: the line then covers the outermost
            // pixel(s) of the window, where the system's border sat.
            if (s.Floating && s.CardBorderBrush != null)
            {
                float half = CardBorderWidthDip / 2f;
                ctx.DrawRoundedRectangle(new D2D1_ROUNDED_RECT
                {
                    rect = new D2D_RECT_F
                    {
                        left = half, top = half,
                        right = layout.Width - half, bottom = s.LogicalHeight - half,
                    },
                    radiusX = CardCornerRadiusDip,
                    radiusY = CardCornerRadiusDip,
                }, s.CardBorderBrush, CardBorderWidthDip);
            }

            DiagLayout(s, layout);
        }

        // TEMPORARY diagnosis (removed once the 项目顺序 layout report is closed): one DEBUG
        // line per CHANGED layout — the runtime order, the mask, the measured needs and what
        // each group decided (fused title / lone / two different metrics). Change-gated, so a
        // steady overlay writes nothing.
        private static string _diagSig;

        private static void DiagLayout(RenderState s, OverlayLayout layout)
        {
            var order = s.Owner != null ? s.Owner._itemOrder : null;
            string sig = "order=" + (order == null ? "null" : string.Join(",", order))
                + " mask=0x" + (s.Owner != null ? s.Owner._samplingEnabledMask.ToString("X2") : "??")
                + " width=" + layout.Width.ToString("F1") + " window=" + s.PhysicalWidth
                + " scale=" + _layoutScale.ToString("F2");
            for (int g = 0; g < GroupCount; g++)
            {
                int a = layout.SlotAt(g * 2);
                int b = layout.SlotAt(g * 2 + 1);
                sig += " | g" + g + "=(" + a + "," + b + ") x=" + layout.GroupLeft(g).ToString("F1")
                    + " w=" + layout.GroupW(g).ToString("F1")
                    + " need=" + (a >= 0 && a < SlotCount ? _slotNeed[a].ToString("F1") : "-")
                    + "/" + (b >= 0 && b < SlotCount ? _slotNeed[b].ToString("F1") : "-")
                    + " fused=" + (TryColumnLabel(layout, g, out string lbl) ? lbl : "no")
                    + " lone=" + (GroupIsLone(layout, g) ? "yes" : "no")
                    + " label=" + (a >= 0 ? SlotLabelText(a) : "-") + "/" + (b >= 0 ? SlotLabelText(b) : "-");
            }
            if (sig == _diagSig) return;
            _diagSig = sig;
            Logger.Debug("布局诊断 " + sig);
        }

        // The vertical layout for a SIDE-docked taskbar (either family): a COLUMN GRID — one
        // row per visible stacked metric (two for 网络: ↑ over ↓), flowed into as many 70/84-DIP
        // columns as the bar's thickness holds (ComputeVerticalLayout). Text stays horizontal
        // (TrafficMonitor's vertical mode). A NARROW bar (one ~48-DIP column: the stock 26H2
        // left taskbar) cannot hold the single-line "label … value" pair, so layout.TwoLine
        // turns every metric into a padded label-over-value BLOCK (DrawStripLines) — one
        // block per metric (per-item heights: StripPosH), the multi-row 网络 block shrinking
        // to its content (NetStripBlockH) and its ↑/↓ cluster carrying the compact rate form
        // (NetRateFormatter.FormatCompact). A GRID column is only 70/84 DIP wide, so its rows
        // use the single-line form (label left, value right — the horizontal cells' proven
        // look), not the two-line one.
        private static void DrawVertical(RenderState s, OverlayLayout layout)
        {
            var ctx = s.D2dContext;

            // The classical opaque backdrop (the 残影 cure — see DrawHorizontal). Win11 keeps
            // true transparency (its taskbar paints under us) in this orientation too. Paint
            // the whole WINDOW, not layout.Width: the ceil-rounded window is up to a pixel
            // wider at fractional DPI scaling.
            if (!s.Floating && s.Classical && s.CardBrush != null)
                ctx.FillRectangle(
                    new D2D_RECT_F
                    {
                        left = 0f, top = 0f,
                        right = s.PhysicalWidth * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi,
                        bottom = s.LogicalHeight,
                    },
                    s.CardBrush);

            for (int i = 0; i < SlotCount; i++)
            {
                IComObject<ID2D1Brush> brush = null;
                if (i == s.Selected) brush = s.HighlightBrush;
                else if (i == s.Hovered) brush = s.HoverBrush;
                if (brush == null) continue;
                if (!TrySlotRect(layout, 0f, 0f, 0f, i, out var hlRect)) continue;

                ctx.FillRoundedRectangle(
                    new D2D1_ROUNDED_RECT { rect = hlRect, radiusX = 4f, radiusY = 4f },
                    brush);
            }

            // Hairlines on every row boundary and between columns — except INSIDE a
            // multi-row item: 网络's ↑/↓ pair is one visual unit, no divider cuts it (the
            // same rule the horizontal grid applies to 网络's column). A row IS the unit here
            // otherwise — a single-line strip, or a whole two-line block — so no line ever
            // cuts a metric's label off its own value. Columns can end at different heights;
            // the column separator runs the full grid height, a column's last row simply has
            // no line under it.
            if (s.Owner._showSeparators)
            {
                const float lineHalf = 0.5f;
                if (layout.TwoLine)
                {
                    // Item boundaries only; the second position of a two-row block has zero height.
                    for (int p = 1; p < PackedPositionCount && layout.SlotAt(p) >= 0; p++)
                    {
                        if (layout.NetVisible && p == layout.NetPos + 1) continue;
                        float y = StripPosTop(layout, p);
                        ctx.FillRectangle(
                            new D2D_RECT_F { left = 0f, top = y - lineHalf, right = layout.Width, bottom = y + lineHalf },
                            s.SeparatorBrush);
                    }
                }
                else
                {
                    for (int c = 0; c < layout.Columns; c++)
                    {
                        float x0 = layout.ColumnLeft(c);
                        float x1 = x0 + layout.ColumnWidth(c);
                        if (c > 0)
                            ctx.FillRectangle(
                                new D2D_RECT_F { left = x0 - lineHalf, top = 0f, right = x0 + lineHalf, bottom = layout.Height },
                                s.SeparatorBrush);
                        for (int r = 1; r < layout.ColRows(c); r++)
                        {
                            if (layout.NetCol == c && layout.NetRow == r - 1) continue;
                            float y = r * layout.RowH;
                            ctx.FillRectangle(
                                new D2D_RECT_F { left = x0, top = y - lineHalf, right = x1, bottom = y + lineHalf },
                                s.SeparatorBrush);
                        }
                    }
                }
            }

            // Every single-row metric, in whichever form this layout selected: the grid's
            // one-line row, or the narrow bar's label-over-value block (DrawSingleSlot picks).
            for (int slot = 0; slot < SlotCount; slot++)
                DrawSingleSlot(ctx, s, layout, 0f, 0f, 0f, slot);

            if (!layout.TwoLine)
            {
                // 网络's two rows: ↑/↓ flush-left labels, rates flush-right — the same split as
                // the horizontal column, stacked instead of side by side.
                if (TrySlotRect(layout, 0f, 0f, 0f, 4, out var netRect))
                {
                    float netInset = RowInset(layout.Compact);
                    float midY = netRect.top + layout.RowH;
                    var netUp   = new D2D_RECT_F { left = netRect.left + netInset, top = netRect.top, right = netRect.right - netInset, bottom = midY };
                    var netDown = new D2D_RECT_F { left = netRect.left + netInset, top = midY, right = netRect.right - netInset, bottom = netRect.bottom };
                    ctx.DrawText("↑", s.LabelFormat, netUp, s.LabelBrush);
                    DrawTabularValue(ctx, s, NetRateFormatter.Format(s.Snapshot.NetUpBytesPerSec), s.NetFormat, netUp, s.TextBrush);
                    ctx.DrawText("↓", s.LabelFormat, netDown, s.LabelBrush);
                    DrawTabularValue(ctx, s, NetRateFormatter.Format(s.Snapshot.NetDownBytesPerSec), s.NetFormat, netDown, s.TextBrush);
                }
                return;
            }

            // The narrow bar's 网络 block: BOTH modes draw the whole ↑/↓ pair as one four-line
            // cluster (DrawNetStripCluster) — the pair is ONE hit slot with no separator inside
            // it, and no other form separates the two rows either. 紧凑模式 gets the tight
            // natural bands, the default the regular strip pitch.
            if (TrySlotRect(layout, 0f, 0f, 0f, 4, out var netBlock))
            {
                string upText = NetRateFormatter.FormatCompact(s.Snapshot.NetUpBytesPerSec);
                string downText = NetRateFormatter.FormatCompact(s.Snapshot.NetDownBytesPerSec);
                DrawNetStripCluster(ctx, s, netBlock.left, netBlock.top, netBlock.right, netBlock.bottom,
                    upText, downText);
            }
        }

        // One single-row metric, in the form the layout chose: the two-line strip BLOCK on a
        // narrow side taskbar (label over value), else the one-line "label … value" row. The
        // label/value pair is the only per-slot part (SlotLabelValue), so every single-row
        // metric reaches the pixels through this one path. 网络 is the one TWO-row item and
        // its own cluster draws it — callers can keep passing every slot.
        private static void DrawSingleSlot(
            IComObject<ID2D1DeviceContext> ctx, RenderState s, OverlayLayout layout,
            float top, float mid, float bottom, int slot)
        {
            if (slot == 4) return;   // 网络: ↑/↓ cluster, drawn by DrawHorizontal/DrawVertical
            SlotLabelValue(s, slot, out string label, out string value);
            var valueBrush = GetSlotValueBrush(s, slot);
            if (layout.Vertical && layout.TwoLine)
            {
                DrawStripBlock(ctx, s, layout, slot, label, value, valueBrush);
                return;
            }
            int pos = layout.PositionOf(slot);
            // A fused TILE draws its two VALUES under one title, which DrawHorizontal paints
            // over the whole cell — the row must not repeat the device name under it.
            if (!layout.Vertical && pos >= 0 && !GroupIsLone(layout, pos / 2)
                && TryColumnLabel(layout, pos / 2, out _))
            {
                DrawPosValue(ctx, s, layout, top, mid, bottom, pos, value, valueBrush);
                return;
            }
            // An item packed ALONE in its two-row cell (the visible item count is odd) fills the
            // whole cell — label band on top, value band below — instead of drawing on the upper
            // row and leaving a blank row under it. The report was 「所有格都有東西，不會空一格
            // 出來」: 显存 was the odd item and left exactly that hole beside 网络's column.
            if (!layout.Vertical && pos >= 0 && GroupIsLone(layout, pos / 2))
            {
                if (TrySlotRect(layout, top, mid, bottom, slot, out var lone))
                    DrawLoneCell(ctx, s, lone.left, top, lone.right, bottom, label, value, valueBrush);
                return;
            }
            DrawSlotRow(ctx, s, layout, top, mid, bottom, slot, label, value, valueBrush);
        }

        // True when a two-row cell holds exactly one item, i.e. its lower row is a HOLE (only
        // 网络 legally owns both rows of a cell). Such a cell draws as one two-band block.
        private static bool GroupIsLone(OverlayLayout layout, int group)
        {
            int top = group * 2;
            if (top < 0 || top >= PackedPositionCount) return false;
            if (layout.SlotAt(top) < 0) return false;
            int bottom = top + 1;
            return bottom >= PackedPositionCount || layout.SlotAt(bottom) < 0;
        }

        // The title a TILE shows once: the columns whose two rows are the SAME device's two
        // quantities (CPU 使用率 + CPU 溫度, GPU 使用率 + GPU 溫度). False when the two rows are
        // different metrics (显存 beside 記憶體) — those keep their own per-row labels, because a
        // shared title would be a lie about what the second row is.
        private static bool TryColumnLabel(OverlayLayout layout, int group, out string label)
        {
            label = null;
            int top = group * 2;
            if (top < 0 || top >= PackedPositionCount) return false;
            int first = layout.SlotAt(top);
            if (first < 0 || first == 4) return false;
            label = SlotLabelText(first);
            int bottom = top + 1;
            int second = bottom < PackedPositionCount ? layout.SlotAt(bottom) : -1;
            if (second < 0 || second == 4) return false;
            return SlotLabelText(second) == label;
        }

        // The whole-cell rect of one horizontal group, both rows included. The tile title and a
        // tile's hover/selection fill use it — a tile is ONE region, not two rows.
        private static bool TryColumnRect(OverlayLayout layout, float top, float bottom, int group, out D2D_RECT_F r)
        {
            r = default;
            if (!layout.GroupVisible(group)) return false;
            float gx0 = layout.GroupLeft(group);
            r = new D2D_RECT_F { left = gx0, top = top, right = gx0 + layout.GroupW(group), bottom = bottom };
            return true;
        }

        // The rect a hover/selection fills. Horizontal TILES — a lone row, or a fused
        // 使用率+溫度 pair — are one metric owning its whole cell, so the fill covers the WHOLE
        // cell (「磁碟也應該將可按地方整欄高光」); a cell shared by two DIFFERENT metrics keeps
        // per-row fills so each stays individually addressable. A vertical row is already one
        // metric per line, so its row rect stands.
        private static bool TryHighlightRect(OverlayLayout l, float top, float mid, float bottom, int slot, out D2D_RECT_F r)
        {
            r = default;
            if (!l.Vertical)
            {
                int pos = l.PositionOf(slot);
                if (pos < 0) return false;
                int group = pos / 2;
                if (GroupIsLone(l, group) || TryColumnLabel(l, group, out _))
                    return TryColumnRect(l, top, bottom, group, out r);
            }
            return TrySlotRect(l, top, mid, bottom, slot, out r);
        }

        private static IComObject<IDWriteTextFormat> ActiveLabelFormat(RenderState s)
            => (_iconLabels && s.IconLabelFormat != null) ? s.IconLabelFormat : s.LabelFormat;

        private static IComObject<IDWriteTextFormat> ActiveStripLabelFormat(RenderState s)
            => (_iconLabels && s.StripIconLabelFormat != null) ? s.StripIconLabelFormat : s.StripLabelFormat;

        private static IComObject<ID2D1Brush> ActiveLabelBrush(RenderState s)
            => (_iconLabels && s.IconLabelBrush != null) ? s.IconLabelBrush : s.LabelBrush;

        private static string SlotIconGlyph(int slot)
        {
            switch (slot)
            {
                case 1: return "\uE964"; // RAM（與詳情頁一致）
                case 2: return "\uEDA2"; // 硬碟（與詳情頁一致）
                case 3:
                case 6: return "\uE7F4"; // GPU 使用率 / GPU 溫度（同圖示自動融合磚）
                case 4: return "↑";      // 網路保留極簡箭頭
                case 7: return "\uE7F1"; // VRAM 顯存（區分 GPU 避免誤融合）
                case 5:
                default: return "\uE950"; // CPU 使用率 / CPU 溫度（與詳情頁一致，自動融合磚）
            }
        }

        // What one single-row slot is LABELLED (the width measurement's left half, and the draw
        // pass's label — one source, so a measured column can never disagree with what it draws).
        private static string SlotLabelText(int slot)
        {
            if (_iconLabels) return SlotIconGlyph(slot);
            switch (slot)
            {
                case 1: return OverlayLabel("overlay.label.ram");
                case 2: return OverlayLabel("overlay.label.disk");
                case 3: return "GPU";
                case 4: return "↑";     // 网络's label band; ↓ is drawn beneath it by DrawNetStripCluster
                // The temperature rows name the DEVICE, not the quantity: two rows both labelled
                // 「溫度」 (CPU and GPU) were indistinguishable at a glance — the report was
                // "cpu溫度和gpu溫度都顯示溫度根本不知道哪個跟哪個". The °C in the value already says
                // "this is a temperature", and "CPU"/"GPU" fit the narrowest cell without eating
                // the number's room, which 「CPU 溫度」 would.
                case 5: return "CPU";
                case 6: return "GPU";
                case 7: return OverlayLabel("overlay.label.vram");
                default: return "CPU";   // 0 = CPU 使用率, and the fallback for an unknown slot
            }
        }

        // What one single-row slot SAYS: its label and its formatted value. "--" is the shared
        // "no data" form — a missing adapter, a sensor pack that is still warming up or
        // absent, or a device with no dedicated memory. Unrelated to the sampling switches
        // (those decide whether the row EXISTS, in ComputeLayout).
        private static void SlotLabelValue(RenderState s, int slot, out string label, out string value)
        {
            var snapshot = s.Snapshot;
            label = SlotLabelText(slot);
            switch (slot)
            {
                case 1:
                    value = $"{snapshot.RamPercent:F0}%";
                    return;
                case 2:
                    value = $"{snapshot.DiskPercent:F0}%";
                    return;
                case 3:
                    value = snapshot.GpuAvailable ? $"{snapshot.GpuPercent:F0}%" : "--";
                    return;
                case 5:
                    value = snapshot.CpuTempValid ? $"{snapshot.CpuTempCelsius:F0}°C" : "--";
                    return;
                case 6:
                    value = GpuTempText.Format(
                        snapshot.GpuTempValid ? snapshot.GpuTempCelsius : double.NaN,
                        s.Owner?._gpuTempFahrenheit ?? false);
                    return;
                case 7:
                    value = snapshot.GpuVramValid ? $"{snapshot.GpuVramPercent:F0}%" : "--";
                    return;
                default:   // 0 = CPU 使用率
                    value = $"{snapshot.CpuPercent:F0}%";
                    return;
            }
        }

        // One metric's two-line block (the narrow side-taskbar form): its whole block rect —
        // DrawStripLines owns the label/value split and the padding around it.
        private static void DrawStripBlock(
            IComObject<ID2D1DeviceContext> ctx, RenderState s, OverlayLayout layout,
            int slot, string label, string value, IComObject<ID2D1Brush> valueBrush)
            => DrawStripPosBlock(ctx, s, layout, layout.PositionOf(slot), label, value, valueBrush);

        private static void DrawStripPosBlock(
            IComObject<ID2D1DeviceContext> ctx, RenderState s, OverlayLayout layout,
            int pos, string label, string value, IComObject<ID2D1Brush> valueBrush)
        {
            if (!TryPosRect(layout, 0f, 0f, 0f, pos, out var r)) return;
            DrawStripLines(ctx, s, r.left, r.top, r.right, r.bottom, label, value, valueBrush);
        }

        // The 网络 strip block in BOTH modes: ↑/↓ with their rates as ONE four-line cluster.
        // The pair is ONE hit slot with no separator inside it, and every other form draws
        // the two rows at the plain row pitch with no extra separation — the default's old
        // two-half-blocks split (an 8-DIP gap mid-unit with no hairline) was the anomaly
        // (the 2026-10-19 "网络那里间距大了" report). 紧凑模式 stacks the natural 15/17.5
        // bands in its shrunk-to-fit block; the default span-derives uniform bands, which
        // its regular-pitch block (NetStripBlockH) makes exactly 17.5 — the strip's pitch.
        // Explicit rects, no per-line lambda — the strip form allocates nothing per draw.
        private static void DrawNetStripCluster(
            IComObject<ID2D1DeviceContext> ctx, RenderState s,
            float left, float top, float right, float bottom, string upValue, string downValue)
        {
            const float inset = 2f;
            bool compact = s.Owner._compactLayout;
            float contentTop = top + StripBlockPad(compact);
            float contentBottom = bottom - StripBlockPad(compact);
            float labelBand, valueBand;
            if (compact) { labelBand = StripLabelBandH; valueBand = StripValueBandH; }
            else labelBand = valueBand = (contentBottom - contentTop - 3f * STRIP_LINE_GAP) / 4f;
            float stack = 2f * (labelBand + valueBand) + 3f * STRIP_LINE_GAP;
            float y = contentTop + Math.Max(0f, (contentBottom - contentTop - stack) / 2f);
            var upLabel = new D2D_RECT_F { left = left + inset, top = y, right = right - inset, bottom = y + labelBand };
            y += labelBand + STRIP_LINE_GAP;
            var upRect = new D2D_RECT_F { left = left + inset, top = y, right = right - inset, bottom = y + valueBand };
            y += valueBand + STRIP_LINE_GAP;
            var downLabel = new D2D_RECT_F { left = left + inset, top = y, right = right - inset, bottom = y + labelBand };
            y += labelBand + STRIP_LINE_GAP;
            var downRect = new D2D_RECT_F { left = left + inset, top = y, right = right - inset, bottom = y + valueBand };
            ctx.DrawText("↑", s.StripLabelFormat, upLabel, s.LabelBrush);
            DrawTabularValue(ctx, s, upValue, s.StripValueFormat, upRect, s.TextBrush);
            ctx.DrawText("↓", s.StripLabelFormat, downLabel, s.LabelBrush);
            DrawTabularValue(ctx, s, downValue, s.StripValueFormat, downRect, s.TextBrush);
        }

        // One row's VALUE only — the rows of a fused tile carry no label of their own (the
        // column title is painted once, centred over the whole cell).
        private static void DrawPosValue(
            IComObject<ID2D1DeviceContext> ctx, RenderState s, OverlayLayout layout,
            float top, float mid, float bottom, int pos, string value, IComObject<ID2D1Brush> valueBrush)
        {
            if (!TryPosRect(layout, top, mid, bottom, pos, out var r)) return;
            float inset = RowInset(layout.Compact);
            var cell = new D2D_RECT_F { left = r.left + inset, top = r.top, right = r.right - inset, bottom = r.bottom };
            DrawTabularValue(ctx, s, value, s.ValueFormat, cell, valueBrush);
        }

        private static void DrawLoneCell(
            IComObject<ID2D1DeviceContext> ctx, RenderState s,
            float left, float top, float right, float bottom, string label, string value, IComObject<ID2D1Brush> valueBrush)
        {
            float inset = RowInset(s.Owner._compactLayout);
            var cell = new D2D_RECT_F { left = left + inset, top = top, right = right - inset, bottom = bottom };
            ctx.DrawText(label, ActiveLabelFormat(s), cell, ActiveLabelBrush(s));
            DrawTabularValue(ctx, s, value, s.ValueFormat, cell, valueBrush);
        }

        private static void DrawStripLines(
            IComObject<ID2D1DeviceContext> ctx, RenderState s,
            float left, float top, float right, float bottom, string label, string value, IComObject<ID2D1Brush> valueBrush)
        {
            const float inset = 2f;
            float pad = StripBlockPad(s.Owner._compactLayout);
            float contentTop = top + pad;
            float contentBottom = bottom - pad;
            float lineH = (contentBottom - contentTop - STRIP_LINE_GAP) / 2f;
            var labelRect = new D2D_RECT_F { left = left + inset, top = contentTop, right = right - inset, bottom = contentTop + lineH };
            var valueRect = new D2D_RECT_F { left = left + inset, top = contentTop + lineH + STRIP_LINE_GAP, right = right - inset, bottom = contentBottom };
            ctx.DrawText(label, ActiveStripLabelFormat(s), labelRect, ActiveLabelBrush(s));
            DrawTabularValue(ctx, s, value, s.StripValueFormat, valueRect, valueBrush);
        }

        private static void DrawSlotRow(
            IComObject<ID2D1DeviceContext> ctx, RenderState s, OverlayLayout layout,
            float top, float mid, float bottom, int slot, string label, string value, IComObject<ID2D1Brush> valueBrush)
            => DrawPosRow(ctx, s, layout, top, mid, bottom, layout.PositionOf(slot), label, value, valueBrush);

        private static void DrawPosRow(
            IComObject<ID2D1DeviceContext> ctx, RenderState s, OverlayLayout layout,
            float top, float mid, float bottom, int pos, string label, string value, IComObject<ID2D1Brush> valueBrush)
        {
            if (!TryPosRect(layout, top, mid, bottom, pos, out var r)) return;
            float inset = RowInset(layout.Compact);
            var cell = new D2D_RECT_F { left = r.left + inset, top = r.top, right = r.right - inset, bottom = r.bottom };
            ctx.DrawText(label, ActiveLabelFormat(s), cell, ActiveLabelBrush(s));
            DrawTabularValue(ctx, s, value, s.ValueFormat, cell, valueBrush);
        }

        /// <summary>套用 OpenType <c>tnum</c> 等寬數字特性並對齊整數裝置像素繪製數值文字。</summary>
        private static void DrawTabularValue(
            IComObject<ID2D1DeviceContext> ctx,
            RenderState s,
            string text,
            IComObject<IDWriteTextFormat> format,
            D2D_RECT_F rect,
            IComObject<ID2D1Brush> brush)
        {
            if (string.IsNullOrEmpty(text) || format == null || brush == null) return;
            if (s.DWriteFactory == null || s.TabularTypography == null)
            {
                ctx.DrawText(text, format, rect, brush);
                return;
            }
            float w = Math.Max(1f, rect.right - rect.left);
            float h = Math.Max(1f, rect.bottom - rect.top);
            using (var layout = s.DWriteFactory.CreateTextLayout(format, text, text.Length, w, h))
            {
                layout.Object.SetTypography(s.TabularTypography, new DWRITE_TEXT_RANGE { startPosition = 0, length = (uint)text.Length });
                float scale = s.Dpi > 0 ? s.Dpi / (float)USER_DEFAULT_SCREEN_DPI : 1f;
                float px = (float)(Math.Round(rect.left * scale) / scale);
                float py = (float)(Math.Round(rect.top * scale) / scale);
                ctx.Object.DrawTextLayout(new D2D_POINT_2F(px, py), layout.Object, brush.Object, D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP);
            }
        }

        private static _D3DCOLORVALUE AlertColorOf(bool light, int level)
        {
            if (level == 2) // Critical: Dark #FF99A4 / Light #C42B1C
                return light
                    ? new _D3DCOLORVALUE { r = 0xC4 / 255f, g = 0x2B / 255f, b = 0x1C / 255f, a = 1f }
                    : new _D3DCOLORVALUE { r = 0xFF / 255f, g = 0x99 / 255f, b = 0xA4 / 255f, a = 1f };
            if (level == 1) // Warning: Dark #FCE100 / Light #9D5D00
                return light
                    ? new _D3DCOLORVALUE { r = 0x9D / 255f, g = 0x5D / 255f, b = 0x00 / 255f, a = 1f }
                    : new _D3DCOLORVALUE { r = 0xFC / 255f, g = 0xE1 / 255f, b = 0x00 / 255f, a = 1f };
            return light
                ? new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0.894f }
                : new _D3DCOLORVALUE { r = 1f, g = 1f, b = 1f, a = 1f };
        }

        private static bool TryGetSlotMetricReading(SystemSnapshot snap, int slot, out double val, out double warnIn, out double warnOut, out double critIn, out double critOut)
        {
            val = 0; warnIn = 80; warnOut = 77; critIn = 95; critOut = 92;
            if (snap == null) return false;
            switch (slot)
            {
                case 0: val = snap.CpuPercent; return true;
                case 1: val = snap.RamPercent; return true;
                case 2: val = snap.DiskPercent; return true;
                case 3: val = snap.GpuPercent; return snap.GpuAvailable;
                case 5: val = snap.CpuTempCelsius; warnIn = 85; warnOut = 82; critIn = 95; critOut = 92; return snap.CpuTempValid;
                case 6: val = snap.GpuTempCelsius; warnIn = 85; warnOut = 82; critIn = 95; critOut = 92; return snap.GpuTempValid;
                case 7: val = snap.GpuVramPercent; return snap.GpuVramValid;
                default: return false;
            }
        }

        private static bool UpdateAlertStates(RenderState s)
        {
            long now = Stopwatch.GetTimestamp();
            long sustainTicks = 3L * Stopwatch.Frequency; // 持續 3s 進入
            bool anyAnimating = false;
            bool themeFlipped = s.AlertColorThemeLight != s.LightTaskbar || !s.AlertStatesInit;
            s.AlertColorThemeLight = s.LightTaskbar;
            s.AlertStatesInit = true;

            for (int slot = 0; slot < SlotCount; slot++)
            {
                ref var st = ref s.Alerts[slot];
                int curLevel = st.Level;
                int wantLevel = 0;
                if (TryGetSlotMetricReading(s.Snapshot, slot, out double v, out double wIn, out double wOut, out double cIn, out double cOut))
                {
                    if (curLevel == 2)
                        wantLevel = v >= cOut ? 2 : (v >= wOut ? 1 : 0);
                    else if (curLevel == 1)
                        wantLevel = v >= cIn ? 2 : (v >= wOut ? 1 : 0);
                    else
                        wantLevel = v >= cIn ? 2 : (v >= wIn ? 1 : 0);
                }

                bool immediateExit = wantLevel < curLevel;
                if (wantLevel != curLevel)
                {
                    if (immediateExit)
                    {
                        st.Level = wantLevel;
                        st.PendingLevel = wantLevel;
                        st.PendingSinceTicks = 0;
                        BeginAlertColorLerp(ref st, s.LightTaskbar, wantLevel, now);
                    }
                    else
                    {
                        if (st.PendingLevel != wantLevel || st.PendingSinceTicks == 0)
                        {
                            st.PendingLevel = wantLevel;
                            st.PendingSinceTicks = now;
                        }
                        else if (now - st.PendingSinceTicks >= sustainTicks)
                        {
                            st.Level = wantLevel;
                            st.PendingSinceTicks = 0;
                            BeginAlertColorLerp(ref st, s.LightTaskbar, wantLevel, now);
                        }
                    }
                }
                else
                {
                    st.PendingLevel = curLevel;
                    st.PendingSinceTicks = 0;
                }

                if (themeFlipped)
                {
                    var target = AlertColorOf(s.LightTaskbar, st.Level);
                    st.FromColor = target;
                    st.CurColor = target;
                    st.TargetColor = target;
                    st.Animating = false;
                }
                else if (st.Animating)
                {
                    double t = Math.Clamp((now - st.AnimStartTicks) * 1000.0 / (Stopwatch.Frequency * 250.0), 0.0, 1.0);
                    float ft = (float)t;
                    st.CurColor = new _D3DCOLORVALUE
                    {
                        r = st.FromColor.r + (st.TargetColor.r - st.FromColor.r) * ft,
                        g = st.FromColor.g + (st.TargetColor.g - st.FromColor.g) * ft,
                        b = st.FromColor.b + (st.TargetColor.b - st.FromColor.b) * ft,
                        a = st.FromColor.a + (st.TargetColor.a - st.FromColor.a) * ft,
                    };
                    if (t >= 1.0)
                    {
                        st.CurColor = st.TargetColor;
                        st.Animating = false;
                    }
                    else
                    {
                        anyAnimating = true;
                    }
                }
            }
            return anyAnimating;
        }

        private static void BeginAlertColorLerp(ref SlotAlertState st, bool light, int newLevel, long now)
        {
            st.FromColor = st.CurColor;
            st.TargetColor = AlertColorOf(light, newLevel);
            st.AnimStartTicks = now;
            st.Animating = true;
        }

        private static void SyncColorAnimTimer(RenderState s, bool anyAnimating)
        {
            IntPtr hwnd = s.Owner?.OverlayHwnd ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            if (anyAnimating && !s.ColorAnimTimerActive)
            {
                WindowInterop.SetTimer(hwnd, (IntPtr)TIMER_ID_COLOR_ANIM, 16, IntPtr.Zero);
                s.ColorAnimTimerActive = true;
            }
            else if (!anyAnimating && s.ColorAnimTimerActive)
            {
                WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_COLOR_ANIM);
                s.ColorAnimTimerActive = false;
            }
        }

        private static IComObject<ID2D1Brush> GetSlotValueBrush(RenderState s, int slot)
        {
            if (slot < 0 || slot >= SlotCount || s.AlertValueBrush == null) return s.TextBrush;
            ref var st = ref s.Alerts[slot];
            if (st.Level == 0 && !st.Animating) return s.TextBrush;
            var col = st.CurColor;
            s.AlertValueBrush.As<ID2D1SolidColorBrush>().SetColor(ref col);
            return s.AlertValueBrush;
        }

        private static int ComputeDrawStateHash(RenderState s, OverlayLayout layout)
        {
            var hc = new HashCode();
            hc.Add(s.PhysicalWidth);
            hc.Add(s.PhysicalHeight);
            hc.Add(s.Dpi);
            hc.Add(s.LightTaskbar);
            hc.Add(s.Hovered);
            hc.Add(s.Selected);
            hc.Add(s.Owner._showSeparators);
            hc.Add(s.Owner._compactLayout);
            hc.Add(_iconLabels);
            hc.Add(s.Owner._samplingEnabledMask);
            hc.Add(s.LastBackdropColor);
            hc.Add(s.Floating);
            if (s.Floating) hc.Add((int)Math.Round(s.Owner._floatingOpacity * 100f));
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (!layout.SlotVisible(slot)) continue;
                if (slot == 4)
                {
                    hc.Add(NetRateFormatter.Format(s.Snapshot.NetUpBytesPerSec));
                    hc.Add(NetRateFormatter.Format(s.Snapshot.NetDownBytesPerSec));
                }
                else
                {
                    SlotLabelValue(s, slot, out string lbl, out string val);
                    hc.Add(lbl);
                    hc.Add(val);
                    var c = s.Alerts[slot].CurColor;
                    hc.Add((int)Math.Round(c.r * 255f));
                    hc.Add((int)Math.Round(c.g * 255f));
                    hc.Add((int)Math.Round(c.b * 255f));
                    hc.Add((int)Math.Round(c.a * 255f));
                }
            }
            return hc.ToHashCode();
        }

        // Overlay label with the user-override applied and a hard length cap: the stacked cell
        // is 76 DIP, so a label wider than ~6 CJK glyphs would squeeze the value into nothing.
        // Over-long custom names are truncated rather than allowed to break the row (the full
        // name is still what the user typed — this is a draw-time clamp only).
        private static string OverlayLabel(string source)
        {
            string text = Loc.L(source);
            if (string.IsNullOrEmpty(text)) return text;
            return text.Length <= 6 ? text : text.Substring(0, 5) + "…";
        }

        // Apply the controller's latest publication on this HWND's own thread. Sampling
        // never runs here: every overlay draws the same snapshot independently.
        private static void DrawPublishedSnapshot(RenderState s)
        {
            var snapshot = s.Owner?._latestShared;
            if (snapshot != null) s.Snapshot = snapshot;
            CrashTrace.NoteStep("绘制阶段");
            Draw(s);
        }

        // --------------------------------------------------------------------
        // Device loss: the D3D device can vanish under us at any moment — a GPU driver
        // update/reset (the reported case), a TDR, a laptop GPU switch or a remote-session
        // handover. The whole pipeline then has to be rebuilt, which is exactly what the
        // D2D error message says ("recreate, rerender the entire frame and reattempt
        // present").
        //
        // Two rules, both learned from the 2026-08-08 report (崩溃报告 #1..#25, one per tick,
        // WndProc msg=0x113):
        //   1. NEVER let it reach the crash channel. `ctx.EndDraw()` is DirectN's THROWING
        //      helper: it raises a Win32Exception whose HResult is E_FAIL — the real code
        //      (D2DERR_RECREATE_TARGET) is already lost by then, so a handler cannot tell a
        //      driver update from a genuine bug. Read the HRESULT instead (Draw,
        //      ResizeBackBuffer).
        //   2. Rebuild in place. The overlay window, its taskbar embed, the shared snapshot and
        //      geometry all stay; only the pipeline is recreated, so recovery costs one
        //      frozen frame and needs no re-embed (the expensive/fragile part of the
        //      explorer-restart path).
        // --------------------------------------------------------------------

        // The classic "recreate the target" codes. D2D can also answer something generic once
        // BeginDraw has already failed on a removed device (WRONG_STATE), which is why the
        // classification falls back to asking D3D directly (DeviceGone).
        private const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);
        private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        private const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);
        private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
        private const int DXGI_ERROR_DRIVER_INTERNAL_ERROR = unchecked((int)0x887A0020);

        private static bool IsDeviceLost(RenderState s, HRESULT hr)
        {
            if (!hr.IsError) return false;
            switch (hr.Value)
            {
                case D2DERR_RECREATE_TARGET:
                case DXGI_ERROR_DEVICE_REMOVED:
                case DXGI_ERROR_DEVICE_HUNG:
                case DXGI_ERROR_DEVICE_RESET:
                case DXGI_ERROR_DRIVER_INTERNAL_ERROR:
                    return true;
                default:
                    return DeviceGone(s);
            }
        }

        // D3D's own verdict (S_OK = alive) — the catch-all for a loss reported under an
        // unrecognized HRESULT, and the only check available when a failure arrives as an
        // exception (DirectN's throwing helpers) rather than a return value.
        private static bool DeviceGone(RenderState s)
        {
            try
            {
                var hr = s.D3dDevice?.Object?.GetDeviceRemovedReason();
                return hr.HasValue && hr.Value.IsError;
            }
            catch { return false; }
        }
        // Latch the loss: drawing stops (Draw early-returns) until RecoverDevice succeeds.
        // Logged once per loss — the latch is what makes a driver update ONE line instead of
        // one per tick.
        private static void OnDeviceLost(RenderState s, string stage, HRESULT hr)
        {
            if (s.DeviceLost) return;
            s.DeviceLost = true;
            s.DeviceLostTicks = 0;
            string code = hr.Value != 0 ? $"{hr.Name} 0x{(uint)hr.Value:X8}" : "设备已移除";
            Logger.Warn($"D3D 设备丢失（{stage}：{code}）——通常是显卡驱动更新/重置或 TDR；暂停绘制，待设备可用后自动重建管线（窗口与任务栏嵌入保持不变）");
        }

        // Build the whole device pipeline (D3D11 → DXGI swap chain → D2D1 → DComp) for the
        // given physical size/DPI and point the context at the swap chain's back buffer.
        // Called from Start() and from RecoverDevice — keep it the ONLY construction site.
        // On entry the pipeline fields must be empty (ReleaseDeviceResources ran); a throw
        // midway leaves them partially filled, and the next attempt cleans up first.
        private static void CreateDeviceResources(RenderState s, IntPtr hwnd, int width, int height, uint dpi)
        {
            // DXGI can't create 0-sized buffers: with every metric's sampling off the layout
            // collapses to a stub (0-width), which the window floors at 1px.
            width = Math.Max(1, width);
            height = Math.Max(1, height);

            try
            {
                // WARP software D3D11 device: a 1 FPS taskbar text overlay never needs to pull
                // the ~40 MB hardware GPU driver DLLs (nvwgf2umx/nvgpucomp64) and driver worker
                // threads into the resident process, and WARP survives GPU driver resets/sleep.
                // Fall back to HARDWARE if WARP fails to initialize.
                IComObject<ID3D11DeviceContext> deviceContext = null;
                try
                {
                    // 1 Hz 純文字覆蓋層加上 PREVENT_INTERNAL_THREADING_OPTIMIZATIONS，
                    // 禁止 WARP 建立 16 條背景光柵化執行緒（Microsoft Learn 官方旗標），
                    // 在呼叫 STA 上同步繪製 <0.3ms，大幅壓低進程執行緒數與背景喚醒。
                    s.D3dDevice = D3D11Functions.D3D11CreateDevice(
                        null,
                        D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
                        D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT
                            | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_PREVENT_INTERNAL_THREADING_OPTIMIZATIONS,
                        out deviceContext);
                }
                catch (Exception warpEx)
                {
                    Logger.WarnOnce("d3d-warp-fallback", "WARP D3D11 初始化失敗，改用硬體裝置", warpEx);
                    deviceContext?.Dispose();
                    deviceContext = null;
                    s.D3dDevice = D3D11Functions.D3D11CreateDevice(
                        null,
                        D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                        D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        out deviceContext);
                }
                finally
                {
                    deviceContext?.Dispose();
                }

                s.DxgiDevice = s.D3dDevice.As<IDXGIDevice>();      // for D2D device + DComposition
                s.DxgiDevice1 = s.D3dDevice.As<IDXGIDevice1>();    // for swap chain

                s.DxgiFactory = DXGIFunctions.CreateDXGIFactory2<IDXGIFactory2>();
                s.SwapChain = s.DxgiFactory.Object.CreateSwapChainForComposition<IDXGISwapChain1>(s.DxgiDevice1, new DXGI_SWAP_CHAIN_DESC1
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    Stereo = false,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    BufferUsage = Constants.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                    BufferCount = 2,
                    Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                    SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                    AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
                    Flags = 0,
                });

                s.D2dFactory = D2D1Functions.D2D1CreateFactory1(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED);
                s.D2dDevice = s.D2dFactory.Object.CreateDevice<ID2D1Device>(s.DxgiDevice);
                s.D2dContext = s.D2dDevice.CreateDeviceContext<ID2D1DeviceContext>(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE);
                s.D2dContext.Object.SetDpi(dpi, dpi);
                s.D2dContext.Object.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE.D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
                if (s.TextRenderingParams != null)
                {
                    try { s.D2dContext.Object.SetTextRenderingParams(s.TextRenderingParams); } catch { }
                }
                // The back-buffer wrappers live on the state, NOT in locals: DXGI rejects a
                // ResizeBuffers while ANY reference to a back buffer is alive, and a DirectN
                // wrapper only releases on Dispose/finalization (ResizeBackBuffer's remark).
                s.BackBufferSurface = s.SwapChain.GetBuffer<IDXGISurface>(0);
                s.BackBufferBitmap = s.D2dContext.CreateBitmapFromDxgiSurface<ID2D1Bitmap1>(s.BackBufferSurface, BitmapProps(dpi));
                s.D2dContext.SetTarget(s.BackBufferBitmap);
                s.ForceNextDraw = true;

                // Brushes (varying alpha; colour re-tinted by ApplyTaskbarTheme). LabelBrush is
                // the dimmed companion of TextBrush: labels recede, values pop. Created
                // black-on-light; the CALLER re-tints them (ApplyTaskbarTheme) before drawing.
                s.TextBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 1f });
                s.AlertValueBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 1f });
                s.LabelBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0.606f });
                s.IconLabelBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0.82f });
                s.HighlightBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0.08f });
                s.HoverBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0.0373f });
                s.SeparatorBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 0.0578f });
                // 悬浮模式's card fill — the widget's own background. The Win11 taskbar form never
                // draws it (its surface IS the taskbar); the 经典任务栏(Win10) form draws it as the
                // opaque backdrop (the 残影 cure — DrawHorizontal). Created black like the rest
                // and re-tinted by ApplyTaskbarTheme, which is the live theme flip.
                s.CardBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 1f });
                // The card's outline brush — the edge DWM's window border used to draw (it left with
                // the frame), re-tinted by ApplyTaskbarTheme with the rest.
                s.CardBorderBrush = s.D2dContext.CreateSolidColorBrush(new _D3DCOLORVALUE { r = 0f, g = 0f, b = 0f, a = 1f });

                // DirectComposition → bind the swap chain to the window. The target and the visual
                // are kept so ReleaseDeviceResources can UNBIND them before a rebuilt pipeline
                // binds its own target to the same HWND (the old ones are still alive as RCWs).
                // GetTypedObjectForIUnknown AddRefs the raw pointer, so the original dcompPtr
                // must be Marshal.Release'd here — otherwise the IDCompositionDevice (and its
                // underlying DXGI/D3D11 device + driver threads) stays alive forever after teardown.
                IntPtr dcompPtr = IntPtr.Zero;
                try
                {
                    Functions.DCompositionCreateDevice(s.DxgiDevice, typeof(IDCompositionDevice).GUID, out dcompPtr).ThrowOnError();
                    s.DComp = new ComObject<IDCompositionDevice>(
                        (IDCompositionDevice)Marshal.GetTypedObjectForIUnknown(dcompPtr, typeof(IDCompositionDevice)));
                }
                finally
                {
                    if (dcompPtr != IntPtr.Zero) Marshal.Release(dcompPtr);
                }
                // Stored the moment they exist (not after the wiring below): a throw mid-wiring must
                // still leave teardown able to unbind them.
                s.DComp.Object.CreateTargetForHwnd(hwnd, true, out var target).ThrowOnError();
                s.DCompTarget = target;
                s.DComp.Object.CreateVisual(out var visual).ThrowOnError();
                s.DCompVisual = visual;
                visual.SetContent(s.SwapChain.Object).ThrowOnError();
                target.SetRoot(visual).ThrowOnError();
                s.DComp.Object.Commit().ThrowOnError();
            }
            catch
            {
                ReleaseDeviceResources(s);
                throw;
            }
        }

        // Tear the pipeline down — every step best-effort: a REMOVED device answers calls with
        // an error HRESULT (or DirectN's throwing helper) and must not stop the teardown, and
        // WM_DESTROY runs this on the way out too. Order matters: composition first (it holds
        // the swap chain and the HWND binding), then the D2D target/brushes/context, then
        // DXGI, and the D3D device last. Every field is nulled, which is also what makes the
        // `?.` guards at the Commit/SetDpi call sites safe while the pipeline is down.
        private static void ReleaseDeviceResources(RenderState s)
        {
            try { s.DCompVisual?.SetContent(null); } catch { }
            try { s.DCompTarget?.SetRoot(null); } catch { }
            try { s.DComp?.Object?.Commit(); } catch { }
            // Release the target/visual RCWs NOW, not at GC time. DirectComposition keeps the
            // HWND bound to its target until the target object is destroyed, and the rebuilt
            // pipeline's CreateTargetForHwnd then fails with
            // DCOMPOSITION_ERROR_WINDOW_ALREADY_COMPOSED (0x889B0011) — verified against a
            // forced loss: nulling the fields (RCWs are only collectable, not released) is NOT
            // enough. These two are separate objects handed out by the DComp device, so the
            // final release cannot disturb anything else we hold.
            ReleaseRcw(s.DCompTarget);
            ReleaseRcw(s.DCompVisual);
            s.DCompVisual = null;
            s.DCompTarget = null;
            s.DComp?.Dispose();
            s.DComp = null;

            try { s.D2dContext?.SetTarget(null); } catch { }
            s.BackBufferBitmap?.Dispose();
            s.BackBufferBitmap = null;
            s.BackBufferSurface?.Dispose();
            s.BackBufferSurface = null;
            s.TextBrush?.Dispose();
            s.TextBrush = null;
            s.AlertValueBrush?.Dispose();
            s.AlertValueBrush = null;
            s.LabelBrush?.Dispose();
            s.LabelBrush = null;
            s.IconLabelBrush?.Dispose();
            s.IconLabelBrush = null;
            s.HighlightBrush?.Dispose();
            s.HighlightBrush = null;
            s.HoverBrush?.Dispose();
            s.HoverBrush = null;
            s.SeparatorBrush?.Dispose();
            s.SeparatorBrush = null;
            s.CardBrush?.Dispose();
            s.CardBrush = null;
            s.CardBorderBrush?.Dispose();
            s.CardBorderBrush = null;
            s.D2dContext?.Dispose();
            s.D2dContext = null;
            s.SwapChain?.Dispose();
            s.SwapChain = null;
            s.D2dDevice?.Dispose();
            s.D2dDevice = null;
            s.D2dFactory?.Dispose();
            s.D2dFactory = null;
            s.DxgiFactory?.Dispose();
            s.DxgiFactory = null;
            s.DxgiDevice1 = null;    // raw QI'd RCWs (DirectN generated no wrapper here):
            s.DxgiDevice = null;     // dropping the last field reference is what releases them
            s.D3dDevice?.Dispose();
            s.D3dDevice = null;
        }

        // The overlay's five text formats, at whatever `_layoutScale` is NOW — one construction
        // site for Start's step 5 and for a 字體大小 change (RebuildTextFormats). All of them
        // are NO_WRAP: a taskbar cell is ONE line, so text that overflows its cell must never
        // wrap to two. Labels draw at reduced alpha (LabelBrush) so they recede and the eye
        // lands on the full-alpha value first.
        private static void CreateTextFormats(RenderState s, IComObject<IDWriteFactory> dwrite)
        {
            string family = !s.Classical ? "Segoe UI Variable Text" : "Segoe UI";
            float valSz = s.Floating ? S(12f) : 12f;
            float lblSz = s.Floating ? S(12f) : 12f;
            float stripLblSz = s.Floating ? S(11f) : 11f;

            // 啟用 OpenType tnum 等寬數字特性與 NATURAL_SYMMETRIC 渲染參數
            if (s.TabularTypography == null)
            {
                try
                {
                    dwrite.Object.CreateTypography(out IDWriteTypography typo).ThrowOnError();
                    typo.AddFontFeature(new DWRITE_FONT_FEATURE
                    {
                        nameTag = DWRITE_FONT_FEATURE_TAG.DWRITE_FONT_FEATURE_TAG_TABULAR_FIGURES,
                        parameter = 1,
                    }).ThrowOnError();
                    s.TabularTypography = typo;
                }
                catch { }
            }
            if (s.TextRenderingParams == null)
            {
                try
                {
                    dwrite.Object.CreateRenderingParams(out IDWriteRenderingParams defP).ThrowOnError();
                    try
                    {
                        dwrite.Object.CreateCustomRenderingParams(
                            defP.GetGamma(), defP.GetEnhancedContrast(), 0f,
                            DWRITE_PIXEL_GEOMETRY.DWRITE_PIXEL_GEOMETRY_FLAT,
                            DWRITE_RENDERING_MODE.DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC,
                            out IDWriteRenderingParams customP).ThrowOnError();
                        s.TextRenderingParams = customP;
                    }
                    finally { ReleaseRcw(defP); }
                }
                catch { }
            }

            IComObject<IDWriteTextFormat> MakeFmt(string fam, float sz, DWRITE_FONT_WEIGHT weight, DWRITE_TEXT_ALIGNMENT align)
            {
                dwrite.Object.CreateTextFormat(
                    fam, null, weight,
                    DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL,
                    DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL,
                    sz, "", out IDWriteTextFormat raw).ThrowOnError();
                var f = new ComObject<IDWriteTextFormat>(raw);
                raw.SetTextAlignment(align);
                raw.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                raw.SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP);
                return f;
            }

            string iconFamily = !s.Classical ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            s.LabelFormat = MakeFmt(family, lblSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING);
            s.IconLabelFormat = MakeFmt(iconFamily, lblSz + 1f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING);
            s.ValueFormat = MakeFmt(family, valSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_TRAILING);
            s.NetFormat = MakeFmt(family, valSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_TRAILING);
            s.StripLabelFormat = MakeFmt(family, stripLblSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER);
            s.StripIconLabelFormat = MakeFmt(iconFamily, stripLblSz + 1f, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER);
            s.StripValueFormat = MakeFmt(family, valSz, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER);
            s.ForceNextDraw = true;
            InvalidateColumnMetrics();
        }

        // Re-create the five formats at the current `_layoutScale`. DWrite has no
        // IDWriteTextFormat::SetFontSize (the font size is fixed when the format is created),
        // so a 字體大小 change means new formats — but NOT a new factory: it is the isolated
        // per-HWND one and stays valid. Taskbar thread only.
        private static void RebuildTextFormats(RenderState s)
        {
            if (s.DWriteFactory == null) return;   // pipeline not built yet — Start creates them
            ReleaseCom(ref s.StripValueFormat);
            ReleaseCom(ref s.StripIconLabelFormat);
            ReleaseCom(ref s.StripLabelFormat);
            ReleaseCom(ref s.NetFormat);
            ReleaseCom(ref s.ValueFormat);
            ReleaseCom(ref s.IconLabelFormat);
            ReleaseCom(ref s.LabelFormat);
            CreateTextFormats(s, s.DWriteFactory);
        }

        private static void ReleaseTextResources(RenderState s)
        {
            ReleaseCom(ref s.StripValueFormat);
            ReleaseCom(ref s.StripIconLabelFormat);
            ReleaseCom(ref s.StripLabelFormat);
            ReleaseCom(ref s.NetFormat);
            ReleaseCom(ref s.ValueFormat);
            ReleaseCom(ref s.IconLabelFormat);
            ReleaseCom(ref s.LabelFormat);
            ReleaseRcw(s.TabularTypography);
            s.TabularTypography = null;
            ReleaseRcw(s.TextRenderingParams);
            s.TextRenderingParams = null;
            ReleaseCom(ref s.DWriteFactory);
        }

        private static void ReleaseCom<T>(ref IComObject<T> obj)
        {
            try { obj?.Dispose(); }
            catch { }
            finally { obj = null; }
        }

        // Deterministically drop a raw (un-wrapped) COM reference — DirectN generates no
        // IDisposable wrapper for IDCompositionTarget/IDCompositionVisual, and for the
        // composition target the release timing is semantically load-bearing (above).
        private static void ReleaseRcw(object rcw)
        {
            try { if (rcw != null) Marshal.FinalReleaseComObject(rcw); }
            catch { /* already released / not a COM object — nothing to do */ }
        }

        // Rebuild the pipeline after a device loss, in place. Called from the tick while
        // DeviceLost is set; failure is NOT fatal and NOT crash material — a driver update
        // leaves the adapter unavailable for a while (mid-install the machine may even sit on
        // the basic display driver), so the caller just retries on the next tick. The swap
        // chain is created from the CURRENT size/DPI fields, so a DPI or layout change that
        // landed during the outage is applied by the rebuild itself (ResizeBackBuffer's
        // early-return keeps those fields current while the device is down).
        private static bool RecoverDevice(IntPtr hwnd, RenderState s)
        {
            try
            {
                ReleaseDeviceResources(s);
                CreateDeviceResources(s, hwnd, s.PhysicalWidth, s.PhysicalHeight, s.Dpi);
                s.DeviceLost = false;
                s.DeviceLostTicks = 0;
                ApplyTaskbarTheme(s, IsTaskbarLightThemed());   // fresh brushes are black-on-light
                Draw(s);
                if (s.DeviceLost) return false;   // the redraw lost it again (repeated TDR) — retry
                Logger.Info("D3D 设备已重建——覆盖层恢复绘制（窗口与任务栏嵌入未变）");
                return true;
            }
            catch (Exception ex)
            {
                s.DeviceLostTicks++;
                // Full detail on the first failure, then every 30th attempt: a driver swap can
                // keep the device unavailable for a minute and a per-tick WARN would flood.
                if (s.DeviceLostTicks == 1 || s.DeviceLostTicks % 30 == 0)
                    Logger.Warn($"D3D 设备重建失败（第 {s.DeviceLostTicks} 次尝试，设备可能仍不可用）——下一 tick 继续重试", ex);
                return false;
            }
        }

        // Retarget the D2D context at a fresh swap-chain back buffer of the given size.
        // The OLD surface/bitmap wrappers are DISPOSED before ResizeBuffers: DXGI rejects
        // it with DXGI_ERROR_INVALID_CALL while ANY reference to a back buffer is still
        // alive — and a DirectN wrapper only releases its reference on Dispose (or GC
        // finalization, whose timing can't be depended on; the 2026-07-30 crash.log flood
        // came from a Start()-local wrapper pinned alive forever by the never-returning
        // message loop under Debug JIT). SetTarget(null) alone is NOT enough — that drops
        // only the context's reference, not the wrapper's.
        private static void ResizeBackBuffer(RenderState s, int width, int height, uint dpi)
        {
            // Device down: nothing to resize. Deliberately a silent no-op rather than a bounce
            // to the caller — the callers still record the new size/DPI fields, and
            // RecoverDevice builds its swap chain from exactly those (a DPI or layout change
            // during the outage is therefore not lost, just deferred).
            if (s.DeviceLost) return;

            s.D2dContext.SetTarget(null);
            s.BackBufferBitmap?.Dispose();
            s.BackBufferSurface?.Dispose();
            s.BackBufferBitmap = null;
            s.BackBufferSurface = null;

            // HRESULT, not the throwing extension: a device loss surfaces HERE too (the driver
            // usually dies between two ticks, and a taskbar-height/DPI change is a resize).
            var resizeHr = s.SwapChain.Object.ResizeBuffers(
                2, (uint)width, (uint)height,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, 0);
            if (IsDeviceLost(s, resizeHr)) { OnDeviceLost(s, "ResizeBuffers", resizeHr); return; }
            resizeHr.ThrowOnError();

            try
            {
                s.BackBufferSurface = s.SwapChain.GetBuffer<IDXGISurface>(0);
                s.BackBufferBitmap = s.D2dContext.CreateBitmapFromDxgiSurface<ID2D1Bitmap1>(s.BackBufferSurface, BitmapProps(dpi));
                s.D2dContext.SetTarget(s.BackBufferBitmap);
                s.ForceNextDraw = true;
            }
            catch (Exception) when (DeviceGone(s))
            {
                // GetBuffer/CreateBitmapFromDxgiSurface go through DirectN's throwing helpers,
                // so the code is already lost — ask D3D instead (classification catch-all).
                OnDeviceLost(s, "GetBuffer/CreateBitmapFromDxgiSurface", default(HRESULT));
            }
        }

        private static void ComputeFloatingTargetSize(RenderState s, uint dpi, out int width, out int height)
        {
            var layout = ComputeLayout(s.Owner._samplingEnabledMask,
                false, 0f, s.Owner._compactLayout, s.Owner._itemOrder);
            width = layout.Width > 0f ? DpiScaleCeil(layout.Width, dpi) : 0;
            height = layout.Width > 0f ? DpiScaleCeil(s.FloatingHeightDip, dpi) : 0;
        }

        private static uint FloatingEffectiveDpi(RenderState s, uint actualDpi)
        {
            // Windows follows the monitor holding most of the LIVE rect. A seam hide moves that
            // rect onto the neighbour, but the dock (and its strip) still belongs to the HOME
            // monitor. Only a real drag or an undocked window follows the live monitor's DPI.
            if (s.FloatDockEdge != 0 && !s.FloatDragging && s.Owner._floatingHomeValid
                && DisplayInterop.TryGetDpiAtPoint(s.Owner._floatingX, s.Owner._floatingY, out uint homeDpi))
                return homeDpi;
            return actualDpi;
        }

        private static void HandleDpiChange(IntPtr hwnd, uint newDpi, RenderState s)
        {
            if (s == null || newDpi == s.Dpi) return;
            int newPhysicalWidth, newPhysicalHeight;
            if (s.Floating)
            {
                ComputeFloatingTargetSize(s, newDpi, out newPhysicalWidth, out newPhysicalHeight);
            }
            else
            {
                GetBandSize(s, out int bandW, out int bandH);
                if (!s.Vertical && bandH <= 0) return;   // the band isn't laid out yet
                if (s.Vertical && bandW <= 0) return;
                if (s.Vertical) s.AvailWidthDip = VerticalAvailWidth(bandW, newDpi);
                ComputeTargetSize(s.Owner._samplingEnabledMask, s.Vertical, newDpi, bandW, bandH,
                    s.Owner._compactLayout, s.Owner._itemOrder, out newPhysicalWidth, out newPhysicalHeight);
            }
            Logger.Info($"DPI 变化 {s.Dpi}→{newDpi}——覆盖层重设 {newPhysicalWidth}x{newPhysicalHeight}px");

            // Empty layout (every metric's sampling off): no buffers to resize — just
            // track the new dpi/size and collapse the window to a stub (the size fields
            // must stay current: a later re-enable draws against them).
            if (newPhysicalWidth <= 0 || newPhysicalHeight <= 0)
            {
                s.Dpi = newDpi;
                s.PhysicalWidth = Math.Max(0, newPhysicalWidth);
                s.PhysicalHeight = Math.Max(0, newPhysicalHeight);
                s.LogicalHeight = s.PhysicalHeight * (float)USER_DEFAULT_SCREEN_DPI / newDpi;
                RepositionOverlay(hwnd, s, force: true);
                return;
            }

            // Null-while-down safe (ReleaseDeviceResources nulls the context; a dead device
            // answers SetDpi with an ignored error): the new DPI still lands in s.Dpi below and
            // the rebuilt context picks it up through CreateDeviceResources.
            s.D2dContext?.Object?.SetDpi(newDpi, newDpi);
            ResizeBackBuffer(s, newPhysicalWidth, newPhysicalHeight, newDpi);

            s.PhysicalWidth = newPhysicalWidth;
            s.PhysicalHeight = newPhysicalHeight;
            s.LogicalHeight = newPhysicalHeight * (float)USER_DEFAULT_SCREEN_DPI / newDpi;
            s.Dpi = newDpi;

            RepositionOverlay(hwnd, s, force: true);   // the anchor depends on our size

            s.DComp?.Object?.Commit();   // null while the device is down (ReleaseDeviceResources)
            Draw(s);
        }

        // --------------------------------------------------------------------
        // Resize the overlay to the current layout's size (a 设置 → 采样 toggle hid or
        // revealed slots). The HandleDpiChange dance driven by ComputeTargetSize: the
        // swap chain must be resized with the window, and the anchor recomputed (it
        // depends on our size). Horizontal modes only ever change width; a vertical
        // classical taskbar changes height. A no-op when nothing actually changed —
        // e.g. toggling CPU↔内存 inside a group keeps the window the same size.
        // --------------------------------------------------------------------
        private static void ResizeForLayout(IntPtr hwnd, RenderState s)
        {
            int newWidth, newHeight;
            if (s.Floating)
            {
                ComputeFloatingTargetSize(s, s.Dpi, out newWidth, out newHeight);
            }
            else
            {
                GetBandSize(s, out int bandW, out int bandH);
                if (s.Vertical) s.AvailWidthDip = VerticalAvailWidth(bandW, s.Dpi);
                ComputeTargetSize(s.Owner._samplingEnabledMask, s.Vertical, s.Dpi, bandW, bandH,
                    s.Owner._compactLayout, s.Owner._itemOrder, out newWidth, out newHeight);
            }
            if (newWidth == s.PhysicalWidth && newHeight == s.PhysicalHeight) return;
            Logger.Debug($"采样布局变化——覆盖层重设 {s.PhysicalWidth}x{s.PhysicalHeight}→{newWidth}x{newHeight}px"
                + $"（需要值 {_slotNeed[0]:F1}/{_slotNeed[1]:F1}/{_slotNeed[2]:F1}/{_slotNeed[3]:F1}/{_slotNeed[4]:F1}"
                + $"，代 {_slotNeedMeasuredGen}/{_slotNeedGen}，紧凑={s.Owner?._compactLayout}）");

            // Every metric off: collapse to a 0-sized stub. DXGI can't resize to 0, so
            // the old buffers stay until a metric comes back; Draw no-ops meanwhile.
            if (newWidth <= 0 || newHeight <= 0)
            {
                s.PhysicalWidth = Math.Max(0, newWidth);
                s.PhysicalHeight = Math.Max(0, newHeight);
                RepositionOverlay(hwnd, s, force: true);
                return;
            }

            ResizeBackBuffer(s, newWidth, newHeight, s.Dpi);

            s.PhysicalWidth = newWidth;
            s.PhysicalHeight = newHeight;
            s.LogicalHeight = newHeight * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi;
            RepositionOverlay(hwnd, s, force: true);   // the anchor depends on our size
            s.DComp?.Object?.Commit();   // null while the device is down (ReleaseDeviceResources)
        }

        // --------------------------------------------------------------------
        // Position — WIN11 taskbar family only (the classical family docks via
        // ClassicalReposition). Right (the default): just left of the system tray.
        // Left (opt-in via the settings page → settings.yaml): the taskbar's far-left
        // corner, or snapped just left of the Start button — honored only while the
        // Windows taskbar is CENTRE-aligned; a left-aligned taskbar has no room left of
        // Start, so left placement silently falls back to the right side. Ported
        // from TrafficMonitor's Win11 path (Win11TaskbarDlg::AdjustTaskbarWndPos),
        // including its Widgets-button reserve: with the Widgets button shown, the
        // far-left anchor shifts right by 160px, and the right-side position on a
        // left-aligned taskbar shifts left by the same reserve.
        //
        // A SIDE taskbar runs on the same rule turned 90° (CalcPositionVertical below),
        // which is the only anchor the Win11 family has there — the classical one carves
        // its slot out of the task-buttons band instead (ClassicalReposition).
        // --------------------------------------------------------------------
        private static (int screen, int relative) CalcPosition(IntPtr taskbar, WindowInterop.RECT taskbarRect, int taskbarWidth, int windowWidth, uint dpi, TaskbarAnchorZone zone, int reserveLeftDip = 0, int reserveRightDip = 0, int offsetDip = 0)
        {
            int taskbarLeft = taskbarRect.left;
            int spacing = DpiScaleInt(2, dpi);
            int reserveLeftPx = reserveLeftDip > 0 ? DpiScaleInt(reserveLeftDip, dpi) : 0;
            int reserveRightPx = reserveRightDip > 0 ? DpiScaleInt(reserveRightDip, dpi) : 0;
            int offsetPx = offsetDip != 0 ? DpiScaleInt(offsetDip, dpi) : 0;
            bool centered = IsTaskbarCenterAligned();

            if (zone == TaskbarAnchorZone.RightOfStart)
            {
                // 直接緊貼 Start 按鈕右緣（由 FluentMonitor.TaskbarTap.dll 原生推開 App 圖示）
                IntPtr start = FindClassChild(taskbar, "Start");
                if (start != IntPtr.Zero && TryGetWindowRectGuarded(start, 300, out var startRect) && startRect.right > startRect.left)
                {
                    int startW = startRect.right - startRect.left;
                    int startH = Math.Max(32, startRect.bottom - startRect.top);
                    int effectiveRight = startW > startH + 12 ? (startRect.left + startH) : startRect.right;
                    int startRightRel = effectiveRight - taskbarLeft + DpiScaleInt(4, dpi);
                    int xrel = startRightRel + reserveLeftPx + offsetPx;
                    int maxRight = taskbarWidth - DpiScaleInt(88, dpi);
                    IntPtr trayRight = WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (trayRight != IntPtr.Zero && TryGetWindowRectGuarded(trayRight, 300, out var tr))
                        maxRight = tr.left - taskbarLeft - spacing;
                    xrel = Math.Max(0, Math.Min(xrel, Math.Max(0, maxRight - windowWidth)));
                    if (xrel + windowWidth <= taskbarWidth)
                        return (taskbarLeft + xrel, xrel);
                }
            }
            else if (TaskbarLayoutCoordinator.IsLeftWing(zone) && centered)
            {
                int xrel = -1;
                if (zone == TaskbarAnchorZone.LeftOfStart)
                {
                    // Snap just left of the Start button — follows the centred icon
                    // group as icons come and go (tracked by the per-tick poll).
                    IntPtr start = FindClassChild(taskbar, "Start");
                    if (start != IntPtr.Zero && TryGetWindowRectGuarded(start, 300, out var startRect))
                        xrel = startRect.left - taskbarLeft - windowWidth - spacing - reserveRightPx + offsetPx;
                }
                else
                {
                    // Far-left corner; reserve 160px for the Widgets button when it is
                    // shown (TrafficMonitor's taskbar_left_space_win11), else we'd
                    // render underneath it.
                    xrel = spacing + (IsWidgetsButtonShown() ? WidgetsReserve(dpi) : 0) + reserveLeftPx + offsetPx;
                }
                // Start not found / no room on the left → fall through to the right side.
                if (xrel >= 0 && xrel + windowWidth <= taskbarWidth)
                    return (taskbarLeft + xrel, xrel);
            }
            else if (zone == TaskbarAnchorZone.RightOfIcons && centered)
            {
                // 優先實測 ReBarWindow32（所有 App 圖示真實右緣），無則回退對稱計算
                int iconsRightRel = -1;
                IntPtr rebar = FindClassChild(taskbar, "ReBarWindow32");
                if (rebar != IntPtr.Zero && TryGetWindowRectGuarded(rebar, 300, out var rebarRect) && rebarRect.right > rebarRect.left)
                {
                    iconsRightRel = rebarRect.right - taskbarLeft + DpiScaleInt(6, dpi);
                }
                else
                {
                    IntPtr start = FindClassChild(taskbar, "Start");
                    if (start != IntPtr.Zero && TryGetWindowRectGuarded(start, 300, out var startRect))
                    {
                        int startLeftRel = startRect.left - taskbarLeft;
                        iconsRightRel = Math.Max(taskbarWidth / 2, taskbarWidth - startLeftRel) + DpiScaleInt(8, dpi);
                    }
                }
                if (iconsRightRel > 0)
                {
                    int xrel = iconsRightRel + reserveLeftPx + offsetPx;
                    int maxRight = taskbarWidth - DpiScaleInt(88, dpi);
                    IntPtr trayRight = WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (trayRight != IntPtr.Zero && TryGetWindowRectGuarded(trayRight, 300, out var tr))
                        maxRight = tr.left - taskbarLeft - spacing;
                    xrel = Math.Max(0, Math.Min(xrel, Math.Max(0, maxRight - windowWidth)));
                    if (xrel + windowWidth <= taskbarWidth)
                        return (taskbarLeft + xrel, xrel);
                }
            }
            // Fall-through: the caller asked for the right side, the taskbar is
            // left-aligned, or the left request could not be honoured (Start missing / no
            // room) — anchor right of the tray. (This used to assign `onLeft = false` here
            // so a later guard could ask "did we fall through?"; the assignment was dead
            // because nothing below read it except that guard.)

            int xs;
            int xr;
            IntPtr tray = WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (tray != IntPtr.Zero && TryGetWindowRectGuarded(tray, 300, out var trayRect))
            {
                xs = trayRect.left - windowWidth - spacing - reserveRightPx + offsetPx;
                xr = trayRect.left - taskbarLeft - windowWidth - spacing - reserveRightPx + offsetPx;
            }
            else
            {
                int fallback = DpiScaleInt(88, dpi);
                xs = taskbarRect.right - windowWidth - fallback - reserveRightPx + offsetPx;
                xr = taskbarWidth - windowWidth - fallback - reserveRightPx + offsetPx;
            }
            // TrafficMonitor's avoid_overlap_with_widgets: on a LEFT-aligned Win11 taskbar
            // with the Widgets button shown the icon group lays out from the far left, so the
            // 160px reserve applies to this anchor too (see the port note at the top of
            // CalcPosition). The condition used to be `IsWidgetsButtonShown() && !onLeft &&
            // !IsTaskbarCenterAligned()` — the middle conjunct was dead (every path reaching
            // here has onLeft false), and its comment described a case the guard therefore did
            // not cover. Keeping a narrow taskbar from stranding the overlay off-screen is the
            // clamp's job below, which is where the reported x=-1199 was actually fixed.
            if (IsWidgetsButtonShown() && !IsTaskbarCenterAligned())
            {
                int reserve = WidgetsReserve(dpi);
                xs -= reserve;
                xr -= reserve;
            }
            // The tray-based anchor can land outside the taskbar (narrow taskbar, tray
            // read failure, the reserve above) and an off-screen overlay renders
            // nothing — keep it inside, degraded rather than invisible.
            xr = Math.Max(0, Math.Min(xr, taskbarWidth - windowWidth));
            xs = Math.Max(taskbarRect.left, Math.Min(xs, taskbarRect.right - windowWidth));
            return (xs, xr);
        }

        // The vertical (side-docked taskbar) anchor: CalcPosition turned 90°, for the Win11
        // family — a side taskbar there offers no band to shrink, only free space, and this
        // is where it is. 靠左显示 OFF (the default, and the same "next to the notification
        // area" end as the horizontal one): just ABOVE the tray. ON: the taskbar's far
        // corner — its TOP on a side bar — or, with 贴靠开始按钮, just above the Start button.
        // The user's top anchor is NOT withdrawn when icons occupy that space: overlapping
        // them is visible and can be corrected in 设置, whereas silently moving to the tray
        // end makes the selected placement appear broken. Widgets have no vertical reserve.
        // Returns SCREEN y and the parent-relative (y, x); x centres the column grid in the
        // band, whose left edge is already bandX inside the taskbar window.
        private static (int screenY, int relativeY, int relativeX) CalcPositionVertical(
            IntPtr taskbar, WindowInterop.RECT taskbarRect, int bandW, int bandX,
            int windowW, int windowH, uint dpi, bool onLeft, bool snapToStart)
        {
            int bandTop = taskbarRect.top;
            int bandH = taskbarRect.bottom - taskbarRect.top;
            int spacing = DpiScaleInt(2, dpi);
            int xrel = bandX + Math.Max(0, (bandW - windowW) / 2);   // the grid centres in the band

            if (onLeft && IsTaskbarCenterAligned())
            {
                int yrel = spacing;
                if (snapToStart)
                {
                    int clusterTop = ClusterTop(taskbar, bandTop, bandH);
                    yrel = Math.Max(spacing, clusterTop - bandTop - windowH - spacing);
                }
                return (bandTop + yrel, yrel, xrel);
            }
            // Tray end: our bottom edge just above the notification area (a missing tray
            // falls back to a fixed reserve from the band's end, like CalcPosition's 88 DIP).
            int y;
            IntPtr tray = WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (tray != IntPtr.Zero && TryGetWindowRectGuarded(tray, 300, out var trayRect))
                y = trayRect.top - bandTop - windowH - spacing;
            else
                y = bandH - windowH - DpiScaleInt(88, dpi);
            y = Math.Max(0, Math.Min(y, Math.Max(0, bandH - windowH)));
            return (bandTop + y, y, xrel);
        }

        // The top edge of a side taskbar's VISIBLE icon cluster — Start, the app-buttons
        // ReBar and the search host, whichever are visible and have a non-empty rect; the
        // band's bottom end when none does. Hidden legacy skeleton HWNDs (notably Start on
        // 26H2) and zero-sized search placeholders are not visual obstacles and must not
        // participate. GetWindowRect stays guarded like every other foreign-window read.
        private static readonly string[] _clusterClasses = { "Start", "ReBarWindow32", "TrayDummySearchControl" };

        private static int ClusterTop(IntPtr taskbar, int bandTop, int bandH)
        {
            int top = bandTop + bandH;
            foreach (string cls in _clusterClasses)
            {
                IntPtr h = FindClassChild(taskbar, cls);
                if (h == IntPtr.Zero || !WindowInterop.IsWindowVisible(h)) continue;
                if (TryGetWindowRectGuarded(h, 300, out var r) && r.bottom > r.top && r.right > r.left)
                    top = Math.Min(top, r.top);
            }
            return top;
        }

        // A taskbar child window looked up by CLASS. FindWindowEx with a class and NO title
        // is not reliable for every one of explorer's taskbar skeleton windows on 26H2:
        // measured 2026-09-30 on a left-docked 26300 taskbar, "Start" is missed (it IS found
        // when its localized title is passed) while TrayNotifyWnd / ReBarWindow32 /
        // TrayDummySearchControl are found — the same class-only lookup also fails for our own
        // reparented child. This walk asks the question without depending on a localized
        // title. It never blocks: GetWindow/GetClassNameW are USER-lock reads, not the
        // cross-thread sends gotchas §43 is about.
        private static IntPtr FindClassChild(IntPtr parent, string className)
        {
            IntPtr h = WindowInterop.FindWindowExW(parent, IntPtr.Zero, className, null);
            if (h != IntPtr.Zero || parent == IntPtr.Zero) return h;
            var sb = new System.Text.StringBuilder(64);
            for (IntPtr c = WindowInterop.GetWindow(parent, WindowInterop.GW_CHILD); c != IntPtr.Zero;
                 c = WindowInterop.GetWindow(c, WindowInterop.GW_HWNDNEXT))
            {
                if (WindowInterop.GetClassNameW(c, sb, sb.Capacity) <= 0) continue;
                if (string.Equals(sb.ToString(), className, StringComparison.OrdinalIgnoreCase)) return c;
            }
            return IntPtr.Zero;
        }

        // TrafficMonitor's registry checks (WindowsSettingHelper.cpp), same key and same
        // missing-value defaults: TaskbarAl absent = centre-aligned, TaskbarDa absent =
        // Widgets button shown. Read per CalcPosition call (startup / DPI change / 1s
        // poll) — a Registry.GetValue is sub-millisecond.
        // The widgets check carries one extra guard on top of the value, and it is NOT
        // optional (TrafficMonitor's IsTaskbarWidgetsBtnShown): without the Windows Web
        // Experience Pack the widgets button cannot exist at all, so the "absent = shown"
        // default must not apply. Windows only writes TaskbarDa once the user has touched
        // 任务栏设置 → 小组件, so on a machine where it was never set the value is absent
        // AND the pack may well not be installed — reading the default alone reserves
        // 160px for a button that can never appear. That is the reported symptom
        // （未开启小组件却空出小组件的位置）; upstream fixed the same thing in
        // TrafficMonitor issue #1958.
        private static bool IsTaskbarCenterAligned() => ReadExplorerAdvancedDword("TaskbarAl", 1) != 0;
        private static bool IsWidgetsButtonShown() =>
            IsWebExperiencePackDetected() && ReadExplorerAdvancedDword("TaskbarDa", 1) != 0;

        private static int WidgetsReserve(uint dpi) => DpiScaleInt(160, dpi);

        // Widgets-reserve diagnostics for the startup log (AnchorDiag) — resolved once and
        // remembered, so that line states the same value CalcPosition acts on instead of
        // re-deriving it. A plain bool, not Lazy<T>: the startup log asks from the taskbar
        // thread while the UI thread may hold the accessors, and the lock also protects the
        // reason string. See EvaluateWidgetsReserve.
        private static readonly object _widgetsReserveSync = new object();
        private static bool _widgetsReserveShown;
        private static bool _widgetsReserveEvaluated;
        private static string _widgetsReserveReason = "";
        private static bool? _webExperiencePackDetected;

        private static string AnchorDiag(uint dpi)
        {
            bool shown = EvaluateWidgetsReserve();
            string align = IsTaskbarCenterAligned() ? "居中" : "靠左";
            if (!shown)
                return $"，任务栏对齐={align}，小组件预留=无（{_widgetsReserveReason}）";
            return $"，任务栏对齐={align}，小组件预留={WidgetsReserve(dpi)}px";
        }

        private static bool EvaluateWidgetsReserve()
        {
            lock (_widgetsReserveSync)
            {
                if (!_widgetsReserveEvaluated)
                {
                    bool pack = IsWebExperiencePackDetected();
                    _widgetsReserveShown = pack && ReadExplorerAdvancedDword("TaskbarDa", 1) != 0;
                    _widgetsReserveReason = !pack
                        ? "未安装 Web Experience 包"        // the widgets button cannot exist here
                        : _widgetsReserveShown ? "TaskbarDa≠0" : "TaskbarDa=0";
                    _widgetsReserveEvaluated = true;
                }
                return _widgetsReserveShown;
            }
        }

        // "Is the Windows Web Experience Pack installed for the current user?" —
        // TrafficMonitor's WindowsWebExperienceDetector::IsDetected, which asks the WinRT
        // PackageManager for the package family name + the Microsoft Windows publisher
        // subject. net48 has no WinRT projection, so the same question goes to the user's
        // AppX package repository, which is what PackageManager itself reads: one subkey
        // per package registered for this user, named <full package name>. Asked once, and
        // only from EvaluateWidgetsReserve.
        //
        // The path is the CLASSES route, not Software\Microsoft\Windows\...\AppModel:
        // HKCU\Software\Classes\Local Settings is a junction and the repository is
        // reachable ONLY through it — the direct Software\Microsoft\... spelling of the
        // same path opens as null (verified on 26200). A null key just means "no pack".
        //
        // Conservative on failure: a package this user cannot see counts as absent, and
        // absent means NO reserve — i.e. exactly today's behaviour when TaskbarDa is 0.
        private static bool IsWebExperiencePackDetected()
        {
            lock (_widgetsReserveSync)
            {
                if (_webExperiencePackDetected == null)
                {
                    const string PackagePrefix = "MicrosoftWindows.Client.WebExperience_";
                    bool detected = false;
                    try
                    {
                        using (var repo = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                        {
                            detected = HasSubKeyWithPrefix(repo, PackagePrefix);
                        }
                    }
                    catch { detected = false; }
                    _webExperiencePackDetected = detected;
                }
                return _webExperiencePackDetected.Value;
            }
        }

        private static bool HasSubKeyWithPrefix(Microsoft.Win32.RegistryKey key, string prefix)
        {
            if (key == null) return false;      // no repository at all (not Windows 11?)
            string[] names;
            try { names = key.GetSubKeyNames(); } catch { return false; }
            if (names == null) return false;
            foreach (string name in names)
                if (name != null && name.StartsWith(prefix, StringComparison.Ordinal)) return true;
            return false;
        }

        private static int ReadExplorerAdvancedDword(string valueName, int defaultValue)
        {
            try
            {
                object v = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    valueName, defaultValue);
                return v is int i ? i : defaultValue;
            }
            catch { return defaultValue; }
        }

        // The taskbar follows the SYSTEM theme, not the in-app 主题 setting — the overlay
        // must match the surface it sits on. HKCU\...\Themes\Personalize\SystemUsesLightTheme:
        // 1 = light taskbar, 0 = dark, absent = dark (Win10's default; Win11 always writes
        // it). Read at startup and on the 1s tick, same sub-millisecond pattern as the
        // Explorer anchors above; accent-coloured/high-contrast taskbars are out of scope.
        private static bool IsTaskbarLightThemed() => TaskbarLayoutCoordinator.IsTaskbarLightSurface();

        // Fluent 2 全域 Token：嚴格依工作列底色（含 ColorPrevalence=1 Accent 亮度）上色
        private static void ApplyTaskbarTheme(RenderState s, bool light)
        {
            s.LightTaskbar = light;
            s.ForceNextDraw = true;
            float c = light ? 0f : 1f;
            float k = s.Floating ? s.Owner._floatingOpacity : 1f;
            SetBrushColor(s.TextBrush, c, light ? 0.894f : 1.0f);
            SetBrushColor(s.LabelBrush, c, light ? 0.606f : 0.786f);
            if (s.IconLabelBrush != null) SetBrushColor(s.IconLabelBrush, c, light ? 0.82f : 0.90f);
            SetBrushColor(s.HighlightBrush, c, light ? 0.08f : 0.11f);
            SetBrushColor(s.HoverBrush, c, light ? 0.0373f : 0.0605f);
            SetBrushColor(s.SeparatorBrush, c, light ? 0.0578f : 0.0837f);
            SetBrushColor(s.CardBrush, light ? WindowBackdropInterop.CardRgbLight : WindowBackdropInterop.CardRgbDark,
                k);
            SetBrushColor(s.CardBorderBrush, c,
                (light ? WindowBackdropInterop.CardBorderAlphaLight : WindowBackdropInterop.CardBorderAlphaDark) * k);
        }

        private static void SetBrushColor(IComObject<ID2D1Brush> brush, float rgb, float a)
        {
            // Every brush is solid-colour (Start's step 8), so the As<> QI is a same-object
            // cast and SetColor mutates in place — a theme flip needs no brush recreation.
            var color = new _D3DCOLORVALUE { r = rgb, g = rgb, b = rgb, a = a };
            brush.As<ID2D1SolidColorBrush>().SetColor(ref color);
        }

        // Same mutation from a GDI COLORREF (0x00BBGGRR — what GetPixel returns), opaque.
        private static void SetBrushColor(IComObject<ID2D1Brush> brush, uint colorref)
        {
            var color = new _D3DCOLORVALUE
            {
                r = (colorref & 0xFF) / 255f,
                g = ((colorref >> 8) & 0xFF) / 255f,
                b = ((colorref >> 16) & 0xFF) / 255f,
                a = 1f,
            };
            brush.As<ID2D1SolidColorBrush>().SetColor(ref color);
        }

        // --------------------------------------------------------------------
        // 悬浮模式 (the floating form). Everything here is shared by the creation path
        // (Start) and the live-update path (WM_APP_UPDATE_FLOATING); the drawing, layout,
        // hit-testing and sampling are the taskbar form's, untouched.
        // --------------------------------------------------------------------

        /// <summary>
        /// The widget's SHELL, applied once at creation: the system window frame off (its
        /// rounding opt-in is what dragged a drop shadow in — see
        /// <see cref="WindowBackdropInterop"/>), so the widget is a plain frameless popup whose
        /// own card drawing provides the background and the region the corners. A shell
        /// property, not a tint — nothing here belongs to a theme flip.
        /// </summary>
        private static void ApplyFloatingFrame(IntPtr hwnd) => WindowBackdropInterop.SetCardFrame(hwnd);

        // The card's drawn corner radius in DIPs — 8 is the Win11 window radius the widget used
        // to get from DWM, so the shape reads the same as before it became self-drawn.
        private const float CardCornerRadiusDip = 8f;

        // The card's outline width in DIPs. 1 DIP is what the system's window border reads as at
        // this machine's 200% scaling (2 device px) — a hairline at 100%, a visible edge at 200%,
        // and never a "frame". Paired with CardBorderAlpha* (WindowBackdropInterop).
        private const float CardBorderWidthDip = 1f;

        private static WindowInterop.RECT FloatingVisibleClip(IntPtr hwnd, RenderState s)
        {
            int w = s.PhysicalWidth, h = s.PhysicalHeight;
            var clip = new WindowInterop.RECT { right = w, bottom = h };
            if (s.FloatDockEdge == 0 || s.FloatPressed || !FloatingHomeWorkArea(hwnd, s, out var work))
                return clip;

            // Intersect the LIVE rect with the HOME work area in window-relative coordinates.
            // A seam dock still moves its HWND across the seam, but only the home-side strip
            // is visible or clickable. A held button drops the clip so a drag can cross freely.
            clip.left = Math.Max(0, Math.Min(w, work.left - s.FloatX));
            clip.top = Math.Max(0, Math.Min(h, work.top - s.FloatY));
            clip.right = Math.Max(clip.left, Math.Min(w, work.right - s.FloatX));
            clip.bottom = Math.Max(clip.top, Math.Min(h, work.bottom - s.FloatY));
            return clip;
        }

        /// <summary>
        /// Keeps the widget's rounded WINDOW REGION in step with its size, DPI and dock clip —
        /// the region is what actually cuts the corners, and its radius is deliberately the DRAWN
        /// radius plus a little slack (the card's corners are antialiased in D2D; a region is a
        /// hard mask, so it must land outside that edge rather than shave it).
        ///
        /// <para>Change-gated on the state: every resize and slide lands here instead of each
        /// caller owning a separate region. A collapsed stub (every metric off) drops the region,
        /// since a 0-sized region would clip the window away entirely.</para>
        /// </summary>
        private static void EnsureFloatingRegion(IntPtr hwnd, RenderState s)
        {
            if (!s.Floating) return;
            int w = s.PhysicalWidth, h = s.PhysicalHeight;
            if (w <= 0 || h <= 0)
            {
                if (s.RegionW != 0)
                {
                    WindowBackdropInterop.ClearRegion(hwnd);
                    s.RegionW = s.RegionH = 0;
                    s.RegionClip = default;
                }
                return;
            }
            var clip = FloatingVisibleClip(hwnd, s);
            if (w == s.RegionW && h == s.RegionH && s.Dpi == s.RegionDpi
                && clip.left == s.RegionClip.left && clip.top == s.RegionClip.top
                && clip.right == s.RegionClip.right && clip.bottom == s.RegionClip.bottom) return;

            int radius = (int)Math.Round(CardCornerRadiusDip * s.Dpi / (double)USER_DEFAULT_SCREEN_DPI) + 2;
            WindowBackdropInterop.SetRoundedRegion(hwnd, w, h, radius, clip);
            s.RegionW = w;
            s.RegionH = h;
            s.RegionDpi = s.Dpi;
            s.RegionClip = clip;
        }

        /// <summary>
        /// Keep the widget's z-order band in step with 置顶显示. Creation already puts it in
        /// the band (WS_EX_TOPMOST rides in WS_EX_COMPOSITE_EX — the reliable direction);
        /// demoting always works, while PROMOTING an existing window can silently no-op under
        /// the foreground lock (gotcha §7) — so the result is verified here and the tick
        /// re-asserts it (idempotent: one GetWindowLongPtr when nothing changed).
        ///
        /// <para><c>WS_EX_NOACTIVATE</c> travels with the band: 置顶显示 off makes the widget an
        /// ORDINARY window (it must be activatable for a click to raise it above the foreground
        /// window — the reported "取消置顶后窗口始终在最下面"), 置顶显示 on keeps the no-activate
        /// overlay behaviour. Both bits are part of the ex-style, hence the same call site.</para>
        /// </summary>
        private static void ApplyFloatingTopmost(IntPtr hwnd, bool topmost)
        {
            long ex = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWL_EXSTYLE).ToInt64();
            bool isTopmost = (ex & WindowInterop.WS_EX_TOPMOST) != 0;
            bool isNoActivate = (ex & WindowInterop.WS_EX_NOACTIVATE) != 0;
            if (isTopmost == topmost && isNoActivate == topmost) return;

            long want = ex & ~(long)(WindowInterop.WS_EX_TOPMOST | WindowInterop.WS_EX_NOACTIVATE);
            if (topmost) want |= WindowInterop.WS_EX_TOPMOST | WindowInterop.WS_EX_NOACTIVATE;
            WindowInterop.SetWindowLongPtr(hwnd, WindowInterop.GWL_EXSTYLE, new IntPtr(want));

            // The band itself is moved by SetWindowPos (never by the bit alone): HWND_TOPMOST is
            // foreground-gated, HWND_NOTOPMOST also lifts it to the top of the non-topmost band.
            WindowInterop.SetWindowPos(hwnd, topmost ? WindowInterop.HWND_TOPMOST : WindowInterop.HWND_NOTOPMOST,
                0, 0, 0, 0, WindowInterop.SWP_NOMOVE | WindowInterop.SWP_NOSIZE
                    | WindowInterop.SWP_NOACTIVATE | WindowInterop.SWP_FRAMECHANGED);

            ex = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWL_EXSTYLE).ToInt64();
            isTopmost = (ex & WindowInterop.WS_EX_TOPMOST) != 0;
            if (isTopmost != topmost)
                Logger.Warn($"悬浮模式：{(topmost ? "置顶" : "取消置顶")}显示未生效（SetWindowPos 未改到 WS_EX_TOPMOST）——下一 tick 重试");
        }

        /// <summary>Where an un-dragged floating widget opens: 8px clear of the taskbar, on
        /// the side that is on screen (below a top-docked taskbar, above anything else).</summary>
        private static int FloatingDefaultY(IntPtr taskbar, WindowInterop.RECT taskbarRect, int height, uint dpi)
        {
            int gap = DpiScaleInt(8, dpi);
            IntPtr mon = WindowInterop.MonitorFromWindow(taskbar, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            bool topDocked = mon != IntPtr.Zero && WindowInterop.GetMonitorInfoW(mon, ref mi)
                && taskbarRect.top <= mi.rcMonitor.top + 4;
            return topDocked ? taskbarRect.bottom + gap : taskbarRect.top - height - gap;
        }

        /// <summary>The monitor work area <paramref name="reference"/> sits on — the floating
        /// form's bounds for both its clamp and its popup dodge. False when the monitor can't
        /// be queried, in which case the caller leaves the widget's position alone.</summary>
        private static bool FloatingWorkArea(IntPtr reference, out WindowInterop.RECT work)
        {
            work = default;
            IntPtr mon = WindowInterop.MonitorFromWindow(reference, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return false;
            work = mi.rcWork;
            return true;
        }

        private static bool FloatingWorkAreaAtPoint(int x, int y, out WindowInterop.RECT work)
        {
            work = default;
            var point = new WindowInterop.POINT { x = x, y = y };
            IntPtr mon = WindowInterop.MonitorFromPoint(point, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return false;
            work = mi.rcWork;
            return true;
        }

        private static bool FloatingHomeWorkArea(IntPtr hwnd, RenderState s, out WindowInterop.RECT work)
        {
            if (s.Owner._floatingHomeValid
                && FloatingWorkAreaAtPoint(s.Owner._floatingX, s.Owner._floatingY, out work))
                return true;
            return FloatingWorkArea(hwnd, out work);
        }

        private static void ClampFloatingToWorkArea(IntPtr reference, ref int x, ref int y, int width, int height)
        {
            if (FloatingWorkArea(reference, out var work))
                ClampFloatingToWorkArea(work, ref x, ref y, width, height);
        }

        private static void ClampFloatingToWorkArea(in WindowInterop.RECT work, ref int x, ref int y, int width, int height)
        {
            int maxX = Math.Max(work.left, work.right - width);
            int maxY = Math.Max(work.top, work.bottom - height);
            x = Math.Max(work.left, Math.Min(x, maxX));
            y = Math.Max(work.top, Math.Min(y, maxY));
        }

        // --------------------------------------------------------------------
        // 贴边隐藏 (设置 → 外观 → 悬浮模式). The dock is DERIVED state, never stored:
        // a home within EdgeSnapDip of an eligible work-area edge (left/right/top — the
        // bottom is the taskbar's home and stays excluded) means docked. Three
        // evaluation sites, one rule: the drag end, the settings toggle, and Start()
        // (a docked home reopens already slid out). The hidden rest position is
        // edge-relative, so it self-heals across resizes/DPI changes via the tick.
        // --------------------------------------------------------------------

        // How close (DIP) a drop must land to an edge to dock there. The drag clamps the
        // widget INSIDE the work area, so "flush against the edge" (distance 0) is easy to
        // hit deliberately and a hand-width gap stays undocked.
        private const int EdgeSnapDip = 8;

        // How much of the widget (DIP) stays on screen while hidden — the hover target
        // that peeks it back out.
        private const int EdgeStripDip = 8;

        /// <summary>The 贴边隐藏 edge a home position is docked to: 0 = none, 1 = left,
        /// 2 = right, 3 = top. Left/right win over top (a corner drop docks horizontally —
        /// the primary shape for a wide widget).</summary>
        private static int FloatEdgeOf(int homeX, int homeY, int width, int height, in WindowInterop.RECT work, uint dpi)
        {
            int thr = DpiScaleInt(EdgeSnapDip, dpi);
            if (Math.Abs(homeX - work.left) <= thr) return 1;
            if (Math.Abs(work.right - (homeX + width)) <= thr) return 2;
            if (Math.Abs(homeY - work.top) <= thr) return 3;
            return 0;
        }

        private static string FloatEdgeName(int edge) => edge == 1 ? "左" : edge == 2 ? "右" : "上";

        /// <summary>The hidden rest position for a docked edge: only EdgeStripDip of the
        /// widget stays inside the work area, hugging the docked edge; the other axis keeps
        /// the (work-area-clamped) home coordinate.</summary>
        private static void FloatHiddenPos(int edge, in WindowInterop.RECT work, int homeX, int homeY,
            int width, int height, uint dpi, out int x, out int y)
        {
            x = homeX;
            y = homeY;
            int strip = DpiScaleInt(EdgeStripDip, dpi);
            if (edge == 1) x = work.left + strip - width;
            else if (edge == 2) x = work.right - strip;
            else y = work.top + strip - height;
        }

        /// <summary>Arm (or re-target) the slide animation toward
        /// (<paramref name="tx"/>,<paramref name="ty"/>). A slide is the widget's OWN move —
        /// it never reports <see cref="FloatingDragged"/> (the detail windows must NOT
        /// follow a hide/peek; that report is drag-only, same rule as the dodge) and never
        /// writes the home.</summary>
        private static void StartFloatSlide(IntPtr hwnd, RenderState s, int tx, int ty)
        {
            EnsureFloatingRegion(hwnd, s);
            if (tx == s.FloatX && ty == s.FloatY)
            {
                s.FloatSliding = false;
                WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_FLOAT_SLIDE);
                return;
            }
            s.FloatSlideX = tx;
            s.FloatSlideY = ty;
            s.FloatSliding = true;
            WindowInterop.SetTimer(hwnd, (IntPtr)TIMER_ID_FLOAT_SLIDE, FLOAT_SLIDE_MS, IntPtr.Zero);
        }

        /// <summary>One FLOAT_SLIDE timer step: ease-out (a third of the remaining
        /// distance, 2px floor), until the target is reached.</summary>
        private static void StepFloatSlide(IntPtr hwnd, RenderState s)
        {
            if (s == null || !s.Floating || !s.FloatSliding)
            {
                if (s != null) s.FloatSliding = false;
                WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_FLOAT_SLIDE);
                return;
            }
            int dx = s.FloatSlideX - s.FloatX, dy = s.FloatSlideY - s.FloatY;
            s.FloatX += Math.Sign(dx) * Math.Min(Math.Abs(dx), Math.Max(2, Math.Abs(dx) / 3));
            s.FloatY += Math.Sign(dy) * Math.Min(Math.Abs(dy), Math.Max(2, Math.Abs(dy) / 3));
            WindowInterop.SetWindowPos(hwnd, IntPtr.Zero, s.FloatX, s.FloatY, 0, 0,
                WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE);
            EnsureFloatingRegion(hwnd, s);
            if (s.FloatX == s.FloatSlideX && s.FloatY == s.FloatSlideY)
            {
                s.FloatSliding = false;
                WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_FLOAT_SLIDE);
                // A finished HIDE slide arms the peek only when the cursor is not sitting
                // on the widget: docking is done with the cursor INSIDE the widget, and it
                // can easily land on the exposed strip — the first stray move there would
                // pop the widget straight back out. Such a cursor disarms until it leaves
                // once (WM_MOUSELEAVE re-arms); a cursor elsewhere (the settings toggle
                // path) is already a "fresh hover pending" and stays armed.
                if (!s.FloatPeekOpen) s.FloatPeekArmed = !CursorOnFloat(hwnd, s);
            }
        }

        /// <summary>Snap an in-flight slide to its target — a press needs a stable position
        /// (the drag math reads the live one), and 100ms of animation is not worth a
        /// mid-press jump.</summary>
        private static void FinishFloatSlide(IntPtr hwnd, RenderState s)
        {
            s.FloatSliding = false;
            WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_FLOAT_SLIDE);
            s.FloatX = s.FloatSlideX;
            s.FloatY = s.FloatSlideY;
            WindowInterop.SetWindowPos(hwnd, IntPtr.Zero, s.FloatX, s.FloatY, 0, 0,
                WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE);
        }

        /// <summary>Slide a docked widget back out to its hidden rest position (from the
        /// home — edge-relative, work-area-clamped on the free axis).</summary>
        private static void SlideFloatHidden(IntPtr hwnd, RenderState s)
        {
            if (!FloatingHomeWorkArea(hwnd, s, out var work)) return;
            int hx = s.Owner._floatingX, hy = s.Owner._floatingY;
            ClampFloatingToWorkArea(work, ref hx, ref hy, s.PhysicalWidth, s.PhysicalHeight);
            FloatHiddenPos(s.FloatDockEdge, work, hx, hy, s.PhysicalWidth, s.PhysicalHeight, s.Dpi, out hx, out hy);
            s.FloatPeekOpen = false;
            StartFloatSlide(hwnd, s, hx, hy);
        }

        /// <summary>Whether the cursor is over the VISIBLE part of the widget — a seam-clipped
        /// rect on the neighbour is neither drawn nor clickable and must not disarm the peek.</summary>
        private static bool CursorOnFloat(IntPtr hwnd, RenderState s)
        {
            if (!WindowInterop.GetCursorPos(out var cur) || !WindowInterop.GetWindowRect(hwnd, out var rc))
                return false;
            var clip = FloatingVisibleClip(hwnd, s);
            return cur.x >= rc.left + clip.left && cur.x < rc.left + clip.right
                && cur.y >= rc.top + clip.top && cur.y < rc.top + clip.bottom;
        }

        /// <summary>Re-hide a peeked widget whose flyout just closed — but only when the
        /// cursor is no longer on it (closing the flyout by clicking the widget's own column
        /// leaves the mouse on the widget; the eventual WM_MOUSELEAVE owns that case).</summary>
        private static void TryRehideFloat(IntPtr hwnd, RenderState s)
        {
            if (s.FloatDockEdge == 0 || !s.FloatPeekOpen || s.FloatPressed || s.Selected >= 0) return;
            if (CursorOnFloat(hwnd, s)) return;
            Logger.Info("悬浮模式：贴边隐藏——detail 关闭且鼠标已移开，收起");
            SlideFloatHidden(hwnd, s);
        }

        // --------------------------------------------------------------------
        // 全屏时隐藏 (设置 → 外观 → 悬浮模式). The probe owns VISIBILITY only — never the
        // position: hiding is a plain SW_HIDE and recovery a SW_SHOWNOACTIVATE, both applied
        // on the state TRANSITION alone (a hidden window's timers, tick, sampling, heartbeat
        // and FloatingReposition all keep running — App's watchdog keys on IsWindow, not
        // visibility, and the charts come back with continuous history). The widget is never
        // MOVED by any of this: no slide (a slide to some edge would crawl across the screen
        // during the game's opening frames), no dodge while hidden (same suppression as the
        // docked hidden rest — recovery must land on the home), no home write-back ever.
        // --------------------------------------------------------------------

        /// <summary>
        /// Whether a fullscreen application is in the FOREGROUND on the widget's own monitor.
        /// A window counts when its VISIBLE bounds (DWMWA_EXTENDED_FRAME_BOUNDS — GetWindowRect
        /// includes the invisible resize borders, so a MAXIMIZED window would falsely read as
        /// covering its monitor) cover the whole <c>rcMonitor</c> (± a few px of DPI slack) —
        /// the borderless-windowed game / F11 video / slideshow shape. Exclusive-D3D fullscreen
        /// is the one case where that rect probe is unreliable (the swapchain bypasses DWM),
        /// so <c>SHQueryUserNotificationState</c>'s QUNS_RUNNING_D3D_FULL_SCREEN counts as well,
        /// gated to the same monitor so a game on another screen leaves this one's widget alone.
        /// Excluded: our own process's windows (detail popups, 设置, the menu host) and the
        /// desktop — clicking it makes Progman/WorkerW the foreground window with a rect that
        /// IS the monitor. False on any query failure (the widget errs on staying visible).
        /// </summary>
        private static bool FullscreenAppOnScreen(IntPtr hwnd)
        {
            IntPtr fg = WindowInterop.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == hwnd) return false;
            // Own windows first: the pinned detail popups are topmost and often edge-to-edge
            // adjacent to the widget, and 设置 maximized must not read as fullscreen either.
            WindowInterop.GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == WindowInterop.GetCurrentProcessId()) return false;
            var classBuf = new System.Text.StringBuilder(64);
            if (WindowInterop.GetClassNameW(fg, classBuf, classBuf.Capacity) > 0)
            {
                string cls = classBuf.ToString();
                if (cls == "Progman" || cls == "WorkerW") return false;
            }
            IntPtr mon = WindowInterop.MonitorFromWindow(hwnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return false;
            if (ShellInterop.SHQueryUserNotificationState(out int quns) == 0
                && quns == ShellInterop.QUNS_RUNNING_D3D_FULL_SCREEN
                && WindowInterop.MonitorFromWindow(fg, WindowInterop.MONITOR_DEFAULTTONEAREST) == mon)
                return true;
            if (WindowBackdropInterop.DwmGetWindowAttribute(fg, WindowBackdropInterop.DWMWA_EXTENDED_FRAME_BOUNDS,
                    out WindowInterop.RECT bounds, Marshal.SizeOf(typeof(WindowInterop.RECT))) != 0)
            {
                // No DWM answer (dead handle, pre-DWM path): raw rect, but a maximized window
                // would overshoot its monitor by the invisible border — skip those. Guarded:
                // the raw rect read is a foreign-window call (gotchas §43).
                if (WindowInterop.IsZoomed(fg)) return false;
                if (!TryGetWindowRectGuarded(fg, 100, out bounds)) return false;
            }
            const int slack = 4;   // physical px — DPI rounding, not a real gap
            return bounds.left <= mi.rcMonitor.left + slack && bounds.top <= mi.rcMonitor.top + slack
                && bounds.right >= mi.rcMonitor.right - slack && bounds.bottom >= mi.rcMonitor.bottom - slack;
        }

        /// <summary>
        /// Probe once and apply the 全屏时隐藏 visibility — called by the tick (and by the
        /// toggle's WM_APP handler, so a flip takes effect at once). ShowWindow fires on the
        /// TRANSITION only; everything else the tick does is untouched. A HELD button defers
        /// the hide (the drag keeps writing the position from the cursor — the widget must
        /// not vanish out from under an in-progress press; the next tick re-probes).
        /// </summary>
        private static void UpdateFullscreenHide(IntPtr hwnd, RenderState s)
        {
            bool want = s.Owner._floatingFullscreenHide && FullscreenAppOnScreen(hwnd);
            if (want == s.FloatFullscreenHidden) return;
            if (want && s.FloatPressed) return;
            s.FloatFullscreenHidden = want;
            WindowInterop.ShowWindow(hwnd, want ? WindowInterop.SW_HIDE : WindowInterop.SW_SHOWNOACTIVATE);
            Logger.Info(want
                ? "悬浮模式：全屏时隐藏——前台为全屏应用，悬浮窗隐藏（采样与位置维护继续）"
                : "悬浮模式：全屏时隐藏——前台不再是全屏应用，悬浮窗恢复显示");
        }

        // Clear space kept between the widget and a detail popup when the widget steps aside —
        // the same 8 DIP the popup itself leaves against the taskbar / widget edge.
        private const int FloatDetailGap = 8;

        /// <summary>
        /// Where the widget belongs right now, in priority order:
        /// <list type="number">
        /// <item>its HOME — where the user dragged it — whenever no open detail window covers
        /// that spot (this is the "窗口关闭/取消固定后自动归位" half);</item>
        /// <item>OTHERWISE exactly where it already is, as long as no window covers its CURRENT
        /// spot — the normal case once it has stepped aside;</item>
        /// <item>otherwise step VERTICALLY (X never moves) clear of the windows covering either
        /// spot, 8 DIP of daylight, into the nearest side that fits the work area.</item>
        /// </list>
        ///
        /// <para>Rule 2 is not a shortcut, it is what makes repeated opens stable — and it is
        /// what the first cut of this got wrong (the reported 反复切换 detail 后悬浮窗不停向一侧
        /// 移动): the popup is placed against the widget's LIVE rect (DetailWindow.
        /// PositionNearTaskbar: 8px clear of it, then clamped into the work area), while the
        /// home stays put. Deriving every open from the home alone therefore re-reads a popup
        /// that still clips a few px off the home (it was placed clear of the DISPLACED widget,
        /// not of the home), and each column switch walks the widget one step further. A widget
        /// that is already clear of every window must not move at all.</para>
        ///
        /// <para>The popup's own placement stays untouched — it is still anchored to the
        /// widget's column, and when the screen is too short to hold it beside the widget the
        /// POPUP is what gets clamped into the work area; the widget is the one that gives way.
        /// A pinned window dragged over the widget lands here as well (App re-pushes on a bounds
        /// change), so the widget is never encroached on, not merely at open time. A dodge is
        /// never written back as a home (that is the caller's <c>_floatingX/_floatingY</c>, only
        /// ever moved by a drag), so the way back needs no bookkeeping.</para>
        /// </summary>
        private static void ComputeFloatTarget(IntPtr hwnd, RenderState s, out int x, out int y, out bool dodged)
        {
            int homeX = s.Owner._floatingX, homeY = s.Owner._floatingY;
            // Default: stay put (rule 2). No home recorded at all is the fallback case —
            // Start() writes the spot it opens at as the home, so this should not happen.
            x = s.FloatX;
            y = s.FloatY;
            dodged = false;
            if (!s.Owner._floatingHomeValid) return;

            if (!CoveringRect(s, homeX, homeY, out var overHome))   // rule 1: nothing covers home
            {
                x = homeX;
                y = homeY;
                return;
            }
            dodged = true;
            if (!CoveringRect(s, s.FloatX, s.FloatY, out var overHere)) return;   // rule 2: already clear — don't move
            WindowInterop.RECT work;
            if (s.FloatDockEdge != 0)
            {
                if (!FloatingHomeWorkArea(hwnd, s, out work)) return;
            }
            else if (!FloatingWorkArea(hwnd, out work)) return;

            // Rule 3: encroached where we are too (a popup clamped onto us, a pinned window
            // dragged over us) — step clear of everything that covers either spot.
            var blocked = overHome;
            if (overHere.top < blocked.top) blocked.top = overHere.top;
            if (overHere.bottom > blocked.bottom) blocked.bottom = overHere.bottom;

            int gap = DpiScaleInt(FloatDetailGap, s.Dpi);
            int above = blocked.top - gap - s.PhysicalHeight;        // clear above the window—
            int below = blocked.bottom + gap;                        // …or below it
            bool fitsAbove = above >= work.top;
            bool fitsBelow = below + s.PhysicalHeight <= work.bottom;
            if (fitsAbove && fitsBelow) y = Math.Abs(above - y) <= Math.Abs(below - y) ? above : below;
            else if (fitsAbove) y = above;
            else if (fitsBelow) y = below;
            else y = blocked.top - work.top > work.bottom - blocked.bottom ? above : below;   // nowhere fits: the roomier side
        }

        /// <summary>
        /// The rect covered by the open detail windows at the widget-sized spot
        /// (<paramref name="x"/>,<paramref name="y"/>) — or false when none is in the way. Only
        /// the windows that COVER that spot are unioned: a union over all of them would push
        /// the widget past a window that was never in its way (two pinned windows, one at the
        /// top and one at the bottom of the screen, would wall off everything between them).
        /// </summary>
        private static bool CoveringRect(RenderState s, int x, int y, out WindowInterop.RECT covered)
        {
            covered = default;
            var hwnds = s.Owner._keepOutHwnds;
            if (hwnds == null || hwnds.Length == 0) return false;
            int right = x + s.PhysicalWidth, bottom = y + s.PhysicalHeight;
            bool any = false;
            foreach (var h in hwnds)
            {
                // The HWNDs are captured on the UI thread; one may already be destroyed by the
                // time this runs (GetWindowRect on a dead handle just fails). Guarded all the
                // same (gotchas §43): they're ANOTHER thread's windows while that thread
                // (the WPF UI) may itself be mid-teardown on exit.
                if (h == IntPtr.Zero || !WindowInterop.IsWindow(h)) continue;
                if (!TryGetWindowRectGuarded(h, 100, out var r)) continue;
                if (r.right <= x || r.left >= right || r.bottom <= y || r.top >= bottom) continue;
                if (!any) { covered = r; any = true; continue; }
                if (r.left < covered.left) covered.left = r.left;
                if (r.top < covered.top) covered.top = r.top;
                if (r.right > covered.right) covered.right = r.right;
                if (r.bottom > covered.bottom) covered.bottom = r.bottom;
            }
            return any;
        }

        /// <summary>
        /// The floating form's stand-in for RepositionOverlay: there is no taskbar anchor to
        /// track — the widget stays where the user dragged it, steps aside for an open detail
        /// window (ComputeFloatTarget) and goes back home once none covers it. The 1s poll
        /// re-derives and re-clamps it (moving/resizing only when the result changed), so the
        /// steady-state per-tick cost is a monitor query plus one GetWindowRect per open detail
        /// window.
        /// </summary>
        private static void FloatingReposition(IntPtr hwnd, RenderState s, bool force)
        {
            // Position and SIZE are separate: a slide/held button owns the former, but a DPI
            // or layout change must still resize the real HWND. Resizing only the swap chain
            // leaves the old window clipping the new frame (notably half a card after cross-DPI
            // drags), exactly like the embedded form's LastPlaceW/H rule.
            bool resize = s.LastPlaceW != s.PhysicalWidth || s.LastPlaceH != s.PhysicalHeight;
            // An in-flight 贴边隐藏 slide owns the position (its target was derived when it
            // started; re-deriving mid-slide would teleport the widget). The tick re-derives
            // the moment the slide ends. A HELD button owns it too, press-through: a press
            // on the hidden strip sits OUTSIDE the work area until the drag threshold passes,
            // and this clamp would yank the widget in from under the pointer mid-press.
            if (s.FloatSliding || s.FloatPressed)
            {
                if (resize) ApplyFloatingBounds(hwnd, s, s.FloatX, s.FloatY, resize: true);
                return;
            }
            // While resting HIDDEN the dodge is suppressed: an invisible widget (docked and
            // not peeked, or hidden by 全屏时隐藏) has nothing to keep clear of, and a pinned
            // window parked on its spot must not walk it along — the home is the whole
            // answer, so recovery lands where the user left the widget. Only the DOCKED case
            // also re-derives the edge-relative hidden position below (FloatHiddenPos's
            // edge-0 fallthrough would wrongly treat it as a top dock).
            bool dockedRest = s.FloatDockEdge != 0 && !s.FloatPeekOpen;
            bool hiddenRest = dockedRest || s.FloatFullscreenHidden;
            // Hiding across a monitor seam puts most of the LIVE rect on the neighbour.
            // The home still owns the dock, or the next tick re-docks to that neighbour's far edge.
            WindowInterop.RECT dockWork = default;
            bool hasDockWork = s.FloatDockEdge != 0 && FloatingHomeWorkArea(hwnd, s, out dockWork);
            int x = s.FloatX, y = s.FloatY;
            bool dodged = s.FloatAvoiding;
            // Derive the target. A HELD button never reaches here — the FloatPressed return
            // above owns the position while the drag handler writes FloatX/FloatY straight
            // from the cursor. This was an `if (!s.FloatPressed)` wrapper, which could never
            // be false at this point and only hid that the case was already handled.
            if (hiddenRest)
            {
                x = s.Owner._floatingX;
                y = s.Owner._floatingY;
                dodged = false;
            }
            else ComputeFloatTarget(hwnd, s, out x, out y, out dodged);
            if (!s.Owner._floatingAllowOutOfBounds)
            {
                if (hasDockWork)
                    ClampFloatingToWorkArea(dockWork, ref x, ref y, s.PhysicalWidth, s.PhysicalHeight);
                else
                    ClampFloatingToWorkArea(hwnd, ref x, ref y, s.PhysicalWidth, s.PhysicalHeight);
            }
            if (dockedRest && hasDockWork)
                FloatHiddenPos(s.FloatDockEdge, dockWork, x, y, s.PhysicalWidth, s.PhysicalHeight, s.Dpi, out x, out y);
            if (x == s.FloatX && y == s.FloatY)
            {
                s.FloatAvoiding = dodged;
                if (resize) ApplyFloatingBounds(hwnd, s, x, y, resize: true);
                return;
            }
            if (dodged != s.FloatAvoiding)
                Logger.Info(dodged
                    ? $"悬浮模式：detail 窗口侵占悬浮口 ({s.FloatX},{s.FloatY})——自动让位到 ({x},{y})"
                    : $"悬浮模式：detail 窗口已关闭/取消固定或让开——悬浮窗归位 ({s.FloatX},{s.FloatY})→({x},{y})");
            else if (dockedRest)
                Logger.Debug($"悬浮模式：贴边隐藏收起位置重算 ({s.FloatX},{s.FloatY})→({x},{y})");
            else
                Logger.Debug($"悬浮模式：窗口越界 ({s.FloatX},{s.FloatY})→({x},{y})，拉回工作区{(force ? "（强制）" : "")}");
            s.FloatAvoiding = dodged;
            s.FloatX = x;
            s.FloatY = y;
            ApplyFloatingBounds(hwnd, s, x, y, resize);
        }

        private static void ApplyFloatingBounds(IntPtr hwnd, RenderState s, int x, int y, bool resize)
        {
            uint flags = WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE;
            if (!resize) flags |= WindowInterop.SWP_NOSIZE;
            if (!WindowInterop.SetWindowPos(hwnd, IntPtr.Zero, x, y,
                s.PhysicalWidth, s.PhysicalHeight, flags))
            {
                if (resize)
                    Logger.Warn($"悬浮模式：应用窗口尺寸失败 err={Marshal.GetLastWin32Error()}——下一 tick 重试");
                return;
            }
            if (resize)
            {
                s.LastPlaceW = s.PhysicalWidth;
                s.LastPlaceH = s.PhysicalHeight;
            }
            EnsureFloatingRegion(hwnd, s);
            if (!resize) return;
            if (WindowInterop.GetWindowRect(hwnd, out var actual))
            {
                int actualW = actual.right - actual.left, actualH = actual.bottom - actual.top;
                string message = $"悬浮模式：HWND 实际位置=({actual.left},{actual.top})，尺寸={actualW}x{actualH}px，DPI={s.Dpi}";
                if (actualW != s.PhysicalWidth || actualH != s.PhysicalHeight)
                    Logger.Warn(message + $"——与绘制尺寸 {s.PhysicalWidth}x{s.PhysicalHeight}px 不一致");
                else
                    Logger.Info(message);
            }
        }

        // 悬浮模式的拖拽（一次按住 = 拖动，没超过阈值才算点击）: the press records the cursor's
        // offset inside the widget, the move only starts moving the window once it left the
        // click threshold (so a plain click still opens the popup), and the release either
        // swallows the click (a drag is not a click) + reports the new home to App.
        private static int FloatDragThreshold(RenderState s) => DpiScaleInt(4, s.Dpi);

        // --------------------------------------------------------------------
        // Keep the overlay glued to its anchor. The anchors move without notice: the
        // user flipping the taskbar between centre/left alignment, the centred icon
        // group resizing (the Start button slides), the tray gaining/losing icons.
        // The 1s timer and WM_APP_REPOSITION (settings changed) both land here; the
        // LastXRelative throttle (TrafficMonitor's m_last_start_pos equivalent) keeps
        // the no-change case to a few syscalls — MoveWindow only fires on a real move.
        // The Win11 path also re-measures the taskbar's HEIGHT and resizes the buffers
        // when it changes (the boot-time probe can catch a transient taller taskbar).
        // The classical family has its own path (ClassicalReposition): its "anchor" is
        // the task-buttons band it shrunk, re-checked on the 100ms TIMER_ID_POS.
        // --------------------------------------------------------------------
        private static void RepositionOverlay(IntPtr hwnd, RenderState s, bool force)
        {
            if (s == null) return;
            if (s.Floating)
            {
                FloatingReposition(hwnd, s, force);
                return;
            }
            if (s.Classical)
            {
                ClassicalReposition(hwnd, s, force);
                return;
            }
            if (!TryGetWindowRectGuarded(s.TaskbarHwnd, 300, out var taskbarRect)) return;

            // Orientation first: a taskbar dragged to another screen edge — or, on Win11
            // 26H2, switched to the left/right 任务栏位置 in 设置 — flips the layout. Transpose,
            // resize and re-dock (ReconfigureOrientation), never just move: the horizontal
            // grid is ~200 DIP wide and would swamp a 48-DIP side bar. The classical family
            // also watches for this on its 100ms TIMER_ID_POS; for the Win11 family this tick
            // is the only watcher. A zero-sized rect (mid-restart/mid-layout) is NOT an
            // orientation: the aspect is only read off a real rect.
            bool verticalNow = taskbarRect.right > taskbarRect.left && taskbarRect.bottom > taskbarRect.top
                && (taskbarRect.right - taskbarRect.left) < (taskbarRect.bottom - taskbarRect.top);
            if (verticalNow != s.Vertical)
            {
                ReconfigureOrientation(hwnd, s);
                return;
            }

            if (s.Vertical)
            {
                // Side taskbar: the anchor runs along the taskbar's axis (tray end / top
                // corner) and the bar's THICKNESS owns the size — widening it (26H2's
                // 显示标签 vertical taskbar, a DPI/缩放 change) can add a COLUMN, so re-derive
                // the target size every tick and resize on a real change. Same resize dance
                // as HandleDpiChange, DPI unchanged.
                int bandW = TaskbarBandCross(s.TaskbarHwnd, taskbarRect, out int bandX);
                s.AvailWidthDip = VerticalAvailWidth(bandW, s.Dpi);
                ComputeTargetSize(s.Owner._samplingEnabledMask, true, s.Dpi, bandW, 0,
                    s.Owner._compactLayout, s.Owner._itemOrder, out int wantW, out int wantH);
                if (wantW > 0 && wantH > 0 && (wantW != s.PhysicalWidth || wantH != s.PhysicalHeight))
                {
                    var wantLayout = ComputeLayout(s.Owner._samplingEnabledMask, true,
                        s.AvailWidthDip, s.Owner._compactLayout, s.Owner._itemOrder);
                    Logger.Info($"竖直任务栏条带变化 {s.PhysicalWidth}x{s.PhysicalHeight}→{wantW}x{wantH}px（{VerticalFormName(wantLayout)}）——覆盖层跟随重设");
                    ResizeBackBuffer(s, wantW, wantH, s.Dpi);
                    s.PhysicalWidth = wantW;
                    s.PhysicalHeight = wantH;
                    s.LogicalHeight = wantH * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi;
                    s.DComp?.Object?.Commit();   // null while the device is down
                    Draw(s);
                }
                DumpGeometryIfChanged(hwnd, s, taskbarRect);

                var (_, yRel, xRelV) = CalcPositionVertical(s.TaskbarHwnd, taskbarRect, bandW, bandX,
                    s.PhysicalWidth, s.PhysicalHeight, s.Dpi, s.Owner._onLeft, s.Owner._snapToStart);
                s.Owner.PublishLayout(true, s.AvailWidthDip);
                if (!force && xRelV == s.LastPlaceX && yRel == s.LastPlaceY) return;
                Logger.Debug($"重定位（竖直锚点{(force ? "，强制" : "")}）：({s.LastPlaceX},{s.LastPlaceY})→({xRelV},{yRel})，尺寸={s.PhysicalWidth}x{s.PhysicalHeight}");
                s.LastPlaceX = xRelV;
                s.LastPlaceY = yRel;
                WindowInterop.MoveWindow(hwnd, xRelV, yRel, s.PhysicalWidth, s.PhysicalHeight, true);
                return;
            }

            // Track the taskbar's HEIGHT too, not just the anchors. Start() sizes the
            // buffers from a rect probed once — that probe can catch a transient taller
            // taskbar (boot layout settling, a tablet-optimized/taskbar-mod height that
            // collapses later), and the overlay then stays too tall. The BAND height is
            // used, and the overlay is bottom-aligned into it (TaskbarBand remarks — a
            // taskbar-height mod can leave Shell_TrayWnd permanently taller than the
            // reserved band, the surplus strip floating over the desktop where
            // maximized windows cover it). Same resize dance as HandleDpiChange,
            // DPI unchanged.
            TaskbarBand(s.TaskbarHwnd, taskbarRect, out int taskbarHeight, out int bandY);
            if (taskbarHeight > 0 && taskbarHeight != s.PhysicalHeight)
            {
                ComputeTargetSize(s.Owner._samplingEnabledMask, false, s.Dpi, 0, taskbarHeight,
                    s.Owner._compactLayout, s.Owner._itemOrder, out int newW, out int newH);
                if (newW > 0 && newH > 0)
                {
                    Logger.Info($"任务栏高度变化 {s.PhysicalHeight}→{newH}px——覆盖层跟随重设");
                    ResizeBackBuffer(s, newW, newH, s.Dpi);
                    s.PhysicalWidth = newW;
                    s.PhysicalHeight = newH;
                    s.LogicalHeight = newH * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi;
                    s.DComp?.Object?.Commit();   // null while the device is down
                    Draw(s);
                }
            }

            DumpGeometryIfChanged(hwnd, s, taskbarRect);

            int taskbarWidth = taskbarRect.right - taskbarRect.left;
            var (_, xRel) = CalcPosition(s.TaskbarHwnd, taskbarRect, taskbarWidth, s.PhysicalWidth, s.Dpi,
                s.Owner._monitorZone, s.Owner._mediaReserveLeftDip, s.Owner._mediaReserveRightDip, s.Owner._mediaOffsetDip);
            s.Owner.PublishLayout(false, 0f);
            // The anchor may be unchanged while the band height changes. Skipping on X/Y alone
            // resizes only the back buffer and leaves the startup-height HWND clipped.
            if (!force && xRel == s.LastPlaceX && bandY == s.LastPlaceY
                && s.PhysicalWidth == s.LastPlaceW && s.PhysicalHeight == s.LastPlaceH) return;
            Logger.Debug($"重定位（Win11 锚点{(force ? "，强制" : "")}）：xRel {s.LastPlaceX}→{xRel}，y {s.LastPlaceY}→{bandY}，尺寸={s.PhysicalWidth}x{s.PhysicalHeight}");
            s.LastPlaceX = xRel;
            s.LastPlaceY = bandY;
            s.LastPlaceW = s.PhysicalWidth;
            s.LastPlaceH = s.PhysicalHeight;
            WindowInterop.MoveWindow(hwnd, xRel, bandY, s.PhysicalWidth, s.PhysicalHeight, true);
        }

        // Placement diagnostics: dump the full geometry whenever the taskbar's or our own
        // rect CHANGES (this runs every tick — change-gated so the steady state stays quiet).
        // Catches external nudges (taskbar mods) and confirms the tracking resize above
        // actually landed.
        private static void DumpGeometryIfChanged(IntPtr hwnd, RenderState s, WindowInterop.RECT taskbarRect)
        {
            if (WindowInterop.GetWindowRect(hwnd, out var overlayRect)
                && (!s.DiagLogged
                    || !RectsEqual(taskbarRect, s.DiagTaskbarRect)
                    || !RectsEqual(overlayRect, s.DiagOverlayRect)))
            {
                s.DiagTaskbarRect = taskbarRect;
                s.DiagOverlayRect = overlayRect;
                s.DiagLogged = true;
                LogGeometry(s.TaskbarHwnd, hwnd, "重定位");
            }
        }

        // The band of the taskbar window that explorer actually RESERVES — for a
        // bottom-docked taskbar, the strip between the work area's bottom and the
        // monitor's bottom, intersected with the taskbar's window rect; yOffset is
        // the band's top relative to the window (the overlay bottom-aligns into it).
        // A taskbar-height mod can leave Shell_TrayWnd TALLER than the reservation
        // (the 2026-08-01 report: window rect 90px @ y990-1080, but rcWork.bottom
        // 1020 → reserved band only 60px): the VISIBLE taskbar is the reserved
        // bottom band, and the surplus top strip floats over the desktop — the
        // taskbar's always-on-top doesn't reliably extend there, so maximized
        // windows cover whatever we draw in it. An overlay sized to the full window
        // rect and top-aligned at y=0 loses its top rows exactly there ("window
        // taller than the taskbar, part not visible"). On a stock taskbar the band
        // equals the whole window rect (height = full, yOffset = 0).
        private static void TaskbarBand(IntPtr taskbar, WindowInterop.RECT taskbarRect,
            out int height, out int yOffset)
        {
            height = taskbarRect.bottom - taskbarRect.top;
            yOffset = 0;
            IntPtr mon = WindowInterop.MonitorFromWindow(taskbar, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return;
            int bandTop = Math.Max(mi.rcWork.bottom, taskbarRect.top);
            int bandBottom = Math.Min(mi.rcMonitor.bottom, taskbarRect.bottom);
            int vis = bandBottom - bandTop;
            if (vis > 0 && vis < height)
            {
                height = vis;
                yOffset = bandTop - taskbarRect.top;
            }
        }

        // The SIDE-docked mirror of TaskbarBand: the width of the strip between the work
        // area's left edge and the monitor's left edge, intersected with the taskbar's rect;
        // xOffset is that strip's left edge relative to the window (the column grid is centred
        // inside it). Same reasoning and the same "only trust it when it is a real, smaller
        // strip" guard as the horizontal one — a right-docked (or oddly shaped) taskbar comes
        // out empty or oversized and simply gets the window's own width, offset 0.
        private static int TaskbarBandCross(IntPtr taskbar, WindowInterop.RECT taskbarRect, out int xOffset)
        {
            int width = taskbarRect.right - taskbarRect.left;
            xOffset = 0;
            IntPtr mon = WindowInterop.MonitorFromWindow(taskbar, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return width;
            int bandLeft = Math.Min(mi.rcWork.left, taskbarRect.right);
            int bandRight = Math.Max(mi.rcMonitor.left, taskbarRect.left);
            int vis = bandLeft - bandRight;
            if (vis > 0 && vis < width)
            {
                width = vis;
                xOffset = bandRight - taskbarRect.left;
            }
            return width;
        }

        private static bool RectsEqual(WindowInterop.RECT a, WindowInterop.RECT b)
            => a.left == b.left && a.top == b.top && a.right == b.right && a.bottom == b.bottom;

        private static int TaskbarBandHeight(IntPtr taskbar, WindowInterop.RECT taskbarRect)
        {
            TaskbarBand(taskbar, taskbarRect, out int h, out _);
            return h;
        }

        // Full placement-geometry dump (embed + every rect change): the taskbar's
        // window rect AND client rect (a non-client border would offset our child
        // coords), the client origin in screen space, the monitor and work area,
        // the visible height the overlay actually lays out to, and our own overlay
        // rect. Floating reads its OWN monitor, not its primary-taskbar anchor; deliberate
        // out-of-bounds/edge docking is not a clipping warning.
        private static void LogGeometry(IntPtr taskbar, IntPtr overlayHwnd, string context)
        {
            string msg = $"几何（{context}）：";
            if (TryGetWindowRectGuarded(taskbar, 300, out var tr))   // foreign window (gotchas §43)
            {
                msg += $"任务栏窗口=({tr.left},{tr.top})-({tr.right},{tr.bottom}) {tr.right - tr.left}x{tr.bottom - tr.top}px";
                if (tr.right - tr.left < tr.bottom - tr.top)
                {
                    // Side taskbar: the reservation runs across it (width), not along it.
                    int crossW = TaskbarBandCross(taskbar, tr, out int bandX);
                    if (crossW != tr.right - tr.left || bandX != 0)
                        msg += $"。系统保留带=宽{crossW}px x偏移{bandX}（覆盖层按此带宽居中）";
                    foreach (string cls in _clusterClasses)
                    {
                        IntPtr child = FindClassChild(taskbar, cls);
                        string childState = "缺失";
                        if (child != IntPtr.Zero)
                        {
                            childState = $"可见={WindowInterop.IsWindowVisible(child)}";
                            childState += TryGetWindowRectGuarded(child, 300, out var childRect)
                                ? $" 矩形=({childRect.left},{childRect.top})-({childRect.right},{childRect.bottom})"
                                : " 矩形读取失败";
                        }
                        msg += $"。{cls}: {childState}";
                    }
                }
                else
                {
                    TaskbarBand(taskbar, tr, out int bandH, out int bandY);
                    if (bandH != tr.bottom - tr.top || bandY != 0)
                        msg += $"。系统保留带=高{bandH}px y偏移{bandY}（窗口比保留区域高，覆盖层底对齐保留带）";
                }
            }
            WindowInterop.RECT cr = default;
            var pt = new WindowInterop.POINT { x = 0, y = 0 };
            bool clientOk = false;
            RunOnNativeWorker(() =>
            {
                // captured locals can't be out/ref targets (CS1628) — bounce through lambda-locals
                if (WindowInterop.GetClientRect(taskbar, out var t))
                {
                    cr = t;
                    var p = new WindowInterop.POINT { x = 0, y = 0 };
                    if (WindowInterop.ClientToScreen(taskbar, ref p))
                    {
                        pt = p;
                        clientOk = true;
                    }
                }
            }, 300);
            if (clientOk)
                msg += $"，任务栏客户区={cr.right - cr.left}x{cr.bottom - cr.top}px 原点=({pt.x},{pt.y})";
            var floating = overlayHwnd == IntPtr.Zero ? null : StateOf(overlayHwnd);
            bool isFloating = floating?.Floating == true;
            IntPtr mon = WindowInterop.MonitorFromWindow(isFloating ? overlayHwnd : taskbar,
                WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            bool hasMon = mon != IntPtr.Zero && WindowInterop.GetMonitorInfoW(mon, ref mi);
            if (hasMon)
                msg += $"，显示器=({mi.rcMonitor.left},{mi.rcMonitor.top})-({mi.rcMonitor.right},{mi.rcMonitor.bottom})，工作区=({mi.rcWork.left},{mi.rcWork.top})-({mi.rcWork.right},{mi.rcWork.bottom})";
            bool clipped = false;
            if (overlayHwnd != IntPtr.Zero && WindowInterop.GetWindowRect(overlayHwnd, out var ov))
            {
                msg += $"，覆盖层=({ov.left},{ov.top})-({ov.right},{ov.bottom}) {ov.right - ov.left}x{ov.bottom - ov.top}px";
                bool mayLeaveMonitor = isFloating
                    && (floating.Owner._floatingAllowOutOfBounds || floating.FloatDockEdge != 0);
                if (hasMon && !mayLeaveMonitor && (ov.left < mi.rcMonitor.left || ov.top < mi.rcMonitor.top
                    || ov.right > mi.rcMonitor.right || ov.bottom > mi.rcMonitor.bottom))
                {
                    clipped = true;
                    msg += "——覆盖层超出显示器边界，部分内容不可见";
                }
            }
            if (clipped) Logger.Warn(msg);
            else Logger.Info(msg);
        }

        // --------------------------------------------------------------------
        // CLASSICAL taskbar family (Windows 10, or an ExplorerPatcher-restored classic
        // taskbar on Win11): a 1:1 port of TrafficMonitor's CClassicalTaskbarDlg. There
        // is no free spot to anchor against — the task-buttons toolbar (MSTaskSwWClass)
        // is SHRUNK/SHIFTED to carve out our slot, and restored on exit (ResetTaskbarPos).
        // Placement: 靠左显示 off → the band's far end (next to the notification area —
        // the bottom end on a side-docked taskbar), on → its near end (next to Start —
        // the top end). All coordinates are relative to the ReBar's client area, so
        // top/bottom/left/right docking needs no edge math of its own.
        // --------------------------------------------------------------------
        private static void ClassicalReposition(IntPtr hwnd, RenderState s, bool force)
        {
            // A forced re-dock (our size/DPI/settings changed) first UNDOES our own
            // shrink — re-measuring a still-shrunk band would shrink it further every
            // time (explorer only re-expands it on its own layout events).
            if (force) RestoreMinWindow(s);
            CrashTrace.NoteStep("经典重定位:测带矩形");
            // Foreign-window rect reads go through the worker (gotchas §43) — a dying
            // explorer's band/ReBar deadlocks a direct GetWindowRect (CaptureStackOf).
            if (!TryGetWindowRectGuarded(s.MinHwnd, 300, out var rcMin)) return;
            if (!TryGetWindowRectGuarded(s.BarHwnd, 300, out var rcBar)) return;

            // Keep the UI-thread layout mirror current for this family too (the Win11 path
            // publishes in RepositionOverlay). The value is the one the window was SIZED for —
            // ClassicalReposition never resizes, so the live band is deliberately not adopted.
            s.Owner.PublishLayout(s.Vertical, s.AvailWidthDip);

            if (!s.Vertical)
            {
                // TrafficMonitor's m_last_width throttle: explorer's re-expansion shows up
                // as a band width different from what we left (full width - our width).
                if (!force && rcMin.right - rcMin.left == s.LastMinLength) return;
                int bandW = rcMin.right - rcMin.left;
                s.MinOriRect = rcMin;            // explorer's current full rect — the exit-restore target
                s.MinOriValid = true;
                s.MinSpace = rcMin.left - rcBar.left;
                s.LastMinLength = bandW - s.PhysicalWidth;
                int x;
                // The band move is a cross-thread call into explorer — OFF the message
                // loop, via the worker's bounded wait (the 卡死 root fix, gotchas §43).
                // A timeout skips this round; our window stays put until the band does.
                if (!s.Owner._onLeft)
                {
                    CrashTrace.NoteStep("经典重定位:带移动(横,远)");
                    if (!BandMoveAndWait(s.MinHwnd, s.MinSpace, 0, Math.Max(0, bandW - s.PhysicalWidth), rcMin.bottom - rcMin.top, 300))
                    {
                        Logger.WarnOnce("band-move-timeout", "任务按钮带移动超时（explorer 无响应/卡死）——本轮经典重定位跳过");
                        return;
                    }
                    x = s.MinSpace + bandW - s.PhysicalWidth + 2;   // TrafficMonitor's +2px nudge toward the tray
                }
                else
                {
                    CrashTrace.NoteStep("经典重定位:带移动(横,近)");
                    if (!BandMoveAndWait(s.MinHwnd, s.MinSpace + s.PhysicalWidth, 0, Math.Max(0, bandW - s.PhysicalWidth), rcMin.bottom - rcMin.top, 300))
                    {
                        Logger.WarnOnce("band-move-timeout", "任务按钮带移动超时（explorer 无响应/卡死）——本轮经典重定位跳过");
                        return;
                    }
                    x = s.MinSpace;
                }
                CrashTrace.NoteStep("经典重定位:移本窗(横)");
                int y = Math.Max(0, (rcBar.bottom - rcBar.top - s.PhysicalHeight) / 2);   // centred in the ReBar
                WindowInterop.MoveWindow(hwnd, x, y, s.PhysicalWidth, s.PhysicalHeight, true);
                Logger.Debug($"经典重定位{(force ? "（强制）" : "")}：任务按钮带 {bandW}→{Math.Max(0, bandW - s.PhysicalWidth)}px，覆盖层 ({x},{y}) {s.PhysicalWidth}x{s.PhysicalHeight}");
            }
            else
            {
                // Throttle FIRST, exactly like the horizontal branch above. With the
                // LastMinLength check after the assignment, the next 100ms pass found
                // rcMin.height == LastMinLength (which IS the shrunken height we left) and
                // returned having already stored the SHRUNKEN rect as the restore target:
                // RestoreMinWindow then "restored" the band to the size it already had, and
                // every forced pass (采样 toggle, DPI change, orientation flip, exit)
                // re-measured the shrunken band and took our height off it again until the
                // task buttons collapsed. gotcha §1 is exactly this rule.
                if (!force && rcMin.bottom - rcMin.top == s.LastMinLength) return;
                int bandH = rcMin.bottom - rcMin.top;
                s.MinOriRect = rcMin;
                s.MinOriValid = true;
                s.MinSpace = rcMin.top - rcBar.top;
                s.LastMinLength = bandH - s.PhysicalHeight;
                int y;
                if (!s.Owner._onLeft)
                {
                    CrashTrace.NoteStep("经典重定位:带移动(竖,远)");
                    if (!BandMoveAndWait(s.MinHwnd, 0, s.MinSpace, rcMin.right - rcMin.left, Math.Max(0, bandH - s.PhysicalHeight), 300))
                    {
                        Logger.WarnOnce("band-move-timeout", "任务按钮带移动超时（explorer 无响应/卡死）——本轮经典重定位跳过");
                        return;
                    }
                    y = s.MinSpace + bandH - s.PhysicalHeight + 2;
                }
                else
                {
                    CrashTrace.NoteStep("经典重定位:带移动(竖,近)");
                    if (!BandMoveAndWait(s.MinHwnd, 0, s.MinSpace + s.PhysicalHeight, rcMin.right - rcMin.left, Math.Max(0, bandH - s.PhysicalHeight), 300))
                    {
                        Logger.WarnOnce("band-move-timeout", "任务按钮带移动超时（explorer 无响应/卡死）——本轮经典重定位跳过");
                        return;
                    }
                    y = s.MinSpace;
                }
                CrashTrace.NoteStep("经典重定位:移本窗(竖)");
                int x = Math.Max(DpiScaleInt(2, s.Dpi), (rcMin.right - rcMin.left - s.PhysicalWidth) / 2);
                WindowInterop.MoveWindow(hwnd, x, y, s.PhysicalWidth, s.PhysicalHeight, true);
                Logger.Debug($"经典重定位（竖直{(force ? "，强制" : "")}）：任务按钮带 {bandH}→{Math.Max(0, bandH - s.PhysicalHeight)}px，覆盖层 ({x},{y}) {s.PhysicalWidth}x{s.PhysicalHeight}");
            }
        }

        // TrafficMonitor's auto_set_background_color (TrafficMonitorDlg.cpp), ported: the
        // 经典 taskbar form's backdrop must stay opaque (the 残影 cure — DrawHorizontal),
        // but a FIXED tint can never match the user's real taskbar (the reported 太黑).
        // Sample the COMPOSED taskbar colour in the 2px gap between the shrunk task-buttons
        // band and our own edge — a point that shows bare taskbar — and tint the backdrop
        // brush with it: visually seamless, still opaque. Runs on the tick (the taskbar
        // colour changes with theme/wallpaper/transparency) and once at dock time.
        // The raw single-pixel read is NOT trusted, though — operating the taskbar makes
        // explorer briefly re-expand the band ACROSS the gap, and a sample taken in that
        // instant reads a task BUTTON's colour, flipping the backdrop until the next
        // sample (the reported 浅色模式下底色来回轮换). Three guards: a 3-pixel average
        // around the point (antialiasing noise), a per-channel threshold (near-identical
        // colours never re-tint), and a STABILITY GATE — a new colour must survive
        // BACKDROP_STABLE_TICKS consecutive samples before it is adopted, so a sub-second
        // band re-expansion can never reach the brush. Pure black is ignored, like
        // TrafficMonitor's `color != 0` guard (a transient mid-explorer-restart read).
        private const int BACKDROP_STABLE_TICKS = 3;
        private const uint BACKDROP_DELTA_THRESHOLD = 8;   // per RGB channel, of 255

        private static void SampleTaskbarBackdropColor(IntPtr hwnd, RenderState s)
        {
            if (s.Floating || !s.Classical || s.CardBrush == null) return;
            if (!WindowInterop.GetWindowRect(hwnd, out var rc)) return;
            int x, y;
            if (!s.Vertical)
            {
                x = s.Owner._onLeft ? rc.right + 1 : rc.left - 1;   // the gap beside the band
                y = (rc.top + rc.bottom) / 2;                       // mid row, off the edge lines
            }
            else
            {
                x = (rc.left + rc.right) / 2;
                y = s.Owner._onLeft ? rc.bottom + 1 : rc.top - 1;   // the gap above/below the band
            }
            IntPtr dc = WindowInterop.GetDC(IntPtr.Zero);   // dpiAware → physical pixels, GetWindowRect's space
            if (dc == IntPtr.Zero) return;
            uint c = s.Vertical
                ? Avg3(WindowInterop.GetPixel(dc, x - 1, y), WindowInterop.GetPixel(dc, x, y), WindowInterop.GetPixel(dc, x + 1, y))
                : Avg3(WindowInterop.GetPixel(dc, x, y - 1), WindowInterop.GetPixel(dc, x, y), WindowInterop.GetPixel(dc, x, y + 1));
            WindowInterop.ReleaseDC(IntPtr.Zero, dc);
            if (c == 0 || c == 0xFFFFFFFF) { s.PendingBackdropCount = 0; return; }   // CLR_INVALID / black transient

            // First valid sample ever: adopt at once (the dock-time call needs no warm-up).
            bool adopt = s.LastBackdropColor == 0xFFFFFFFF;
            if (!adopt)
            {
                if (ColorDelta(c, s.LastBackdropColor) <= BACKDROP_DELTA_THRESHOLD)
                {
                    s.PendingBackdropCount = 0;   // back at (near) the current colour — cancel any pending flip
                    return;
                }
                if (c != s.PendingBackdropColor) { s.PendingBackdropColor = c; s.PendingBackdropCount = 1; }
                else s.PendingBackdropCount++;
                adopt = s.PendingBackdropCount >= BACKDROP_STABLE_TICKS;
            }
            if (!adopt) return;
            s.LastBackdropColor = c;
            s.PendingBackdropCount = 0;
            SetBrushColor(s.CardBrush, c);
        }

        private static uint Avg3(uint a, uint b, uint c)
        {
            if (a == 0xFFFFFFFF || b == 0xFFFFFFFF || c == 0xFFFFFFFF) return 0xFFFFFFFF;
            uint r = ((a & 0xFF) + (b & 0xFF) + (c & 0xFF)) / 3;
            uint g = (((a >> 8) & 0xFF) + ((b >> 8) & 0xFF) + ((c >> 8) & 0xFF)) / 3;
            uint bl = (((a >> 16) & 0xFF) + ((b >> 16) & 0xFF) + ((c >> 16) & 0xFF)) / 3;
            return (bl << 16) | (g << 8) | r;
        }

        private static uint ColorDelta(uint a, uint b)
        {
            uint dr = (uint)Math.Abs((int)(a & 0xFF) - (int)(b & 0xFF));
            uint dg = (uint)Math.Abs((int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF));
            uint db = (uint)Math.Abs((int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF));
            return Math.Max(dr, Math.Max(dg, db));
        }

        // ---- the foreign-window-call worker (the 2026-09-30 卡死 root fix — gotchas §43) ----
        // ANY potentially-synchronizing call into ANOTHER thread's window can block forever
        // while that window's owner is mid-teardown — not just MoveWindow (which SENDs
        // WM_WINDOWPOSCHANGING): the stall stack capture caught GetWindowRect (RIP=win32u)
        // dead on the dying band. Worse, the block is CIRCULAR: win32k's teardown of the
        // ReBar waits for OUR child window's destruction — which only a PUMPING message
        // loop delivers — while the loop is parked inside the foreign call and cannot pump.
        // So this loop never makes such calls: they all go to a sacrificial worker for THIS
        // calling native thread (one per channel, IsBackground) and the caller collects the
        // result with a BOUNDED, non-pumping wait (WaitForSingleObject — a CLR STA wait would
        // pump and re-enter). A stuck worker can therefore stall only its own channel, never
        // the overlays on every other screen. If a worker deadlocks, its caller's loop keeps
        // pumping: the teardown completes, and the worker's call eventually returns — the
        // circle cannot close. IsWindow / GetWindowLong / FindWindow / own-window calls stay
        // inline (no sync) — and SetParent MUST stay inline too: it delivers messages to OUR
        // window mid-call, so the caller must be able to pump (from a worker it deadlocks by
        // construction — the worker waits for this loop to pump while this loop waits for it).
        private sealed class NativeCallRequest
        {
            public Action Run;
            public ManualResetEventSlim Done;
        }
        private const int NATIVE_CALL_QUEUE_CAP = 16;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, NativeCallChannel> _nativeCallChannels =
            new System.Collections.Concurrent.ConcurrentDictionary<int, NativeCallChannel>();

        // Run `work` on this calling thread's worker and wait for it (bounded, non-pumping).
        // False = timed out: the target's owner is dead/dying, or this channel's worker is
        // stuck on an earlier one — every caller treats that as "skip this round" and retries.
        private static bool RunOnNativeWorker(Action work, int timeoutMs)
        {
            int callerNativeThreadId = (int)CrashTrace.CurrentNativeThreadId();
            var channel = _nativeCallChannels.GetOrAdd(callerNativeThreadId, id => new NativeCallChannel(id));
            return channel.Run(work, timeoutMs);
        }

        internal static void ReleaseNativeCallChannel()
        {
            int callerNativeThreadId = (int)CrashTrace.CurrentNativeThreadId();
            if (_nativeCallChannels.TryRemove(callerNativeThreadId, out var channel)) channel.Stop();
        }

        private sealed class NativeCallChannel
        {
            private readonly Queue<NativeCallRequest> _calls = new Queue<NativeCallRequest>();
            private readonly AutoResetEvent _ready = new AutoResetEvent(false);
            private readonly Thread _worker;
            private bool _workerStarted;
            private volatile bool _stopping;

            public NativeCallChannel(int callerNativeThreadId)
            {
                _worker = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "native-worker-" + callerNativeThreadId,
                };
            }

            public bool Run(Action work, int timeoutMs)
            {
                using (var done = new ManualResetEventSlim(false))
                {
                    lock (_calls)
                    {
                        if (_stopping) return false;
                        if (!_workerStarted)
                        {
                            _worker.Start();
                            _workerStarted = true;
                        }
                        _calls.Enqueue(new NativeCallRequest { Run = work, Done = done });
                        while (_calls.Count > NATIVE_CALL_QUEUE_CAP)
                        {
                            var dropped = _calls.Dequeue();
                            try { dropped.Done?.Set(); } catch { }
                        }
                    }
                    _ready.Set();
                    return WindowInterop.WaitForSingleObject(
                        done.WaitHandle.SafeWaitHandle.DangerousGetHandle(), (uint)timeoutMs) == 0;
                }
            }

            public void Stop()
            {
                _stopping = true;
                lock (_calls)
                {
                    while (_calls.Count > 0)
                    {
                        var dropped = _calls.Dequeue();
                        try { dropped.Done?.Set(); } catch { }
                    }
                }
                _ready.Set();
                // A wedged native call cannot be killed safely. Removing the channel above
                // keeps it out of the next generation even if the OS reuses the native id.
            }

            private void WorkerLoop()
            {
                while (!_stopping)
                {
                    _ready.WaitOne();
                    if (_stopping) break;
                    NativeCallRequest req;
                    lock (_calls) req = _calls.Count > 0 ? _calls.Dequeue() : null;
                    if (req == null) continue;
                    try { req.Run(); }
                    catch { }
                    finally { try { req.Done?.Set(); } catch { } }
                }
            }
        }

        private static bool BandMoveAndWait(IntPtr h, int x, int y, int w, int ht, int timeoutMs)
            => RunOnNativeWorker(() =>
            {
                if (WindowInterop.IsWindow(h) && BandResponsive(h))
                    WindowInterop.MoveWindow(h, x, y, w, ht, true);
            }, timeoutMs);

        // GetWindowRect on a FOREIGN window via the worker — the exact call the 卡死 died
        // in (CaptureStackOf: RIP=win32u inside GetWindowRect on the mid-teardown band).
        // False = timed out; rc is then default and the caller skips the round.
        private static bool TryGetWindowRectGuarded(IntPtr h, int timeoutMs, out WindowInterop.RECT rc)
        {
            WindowInterop.RECT tmp = default;
            bool ok = h != IntPtr.Zero && RunOnNativeWorker(() =>
            {
                // a captured local can't be an `out` target (CS1628) — bounce through a lambda-local
                if (WindowInterop.GetWindowRect(h, out var t)) tmp = t;
            }, timeoutMs);
            rc = tmp;
            return ok;
        }

        // The band (and every taskbar window) belongs to EXPLORER's thread, and any
        // SetWindowPos/MoveWindow into another thread's window synchronises with that
        // thread — it SENDs WM_WINDOWPOSCHANGING and waits for the answer. A healthy
        // explorer answers at once; a dying one (explorer restart mid-teardown) never
        // pumps again, and the call then blocks FOREVER, taking our whole taskbar thread
        // — message loop, tick, sentinel — with it (the 2026-09-30 卡死: watchdog saw
        // the overlay HWND vanish while Start() never returned). Probe the owner's
        // responsiveness first: SMTO_ABORTIFHUNG declines a thread the window manager
        // already knows is hung, and the 150ms timeout bounds the probe itself. Every
        // band move is best-effort (the 100ms poll retries; the exit-restore just
        // fails), so a false negative costs nothing.
        private static bool BandResponsive(IntPtr h)
        {
            if (h == IntPtr.Zero) return false;
            return WindowInterop.SendMessageTimeoutW(h, WindowInterop.WM_NULL, IntPtr.Zero, IntPtr.Zero,
                WindowInterop.SMTO_ABORTIFHUNG | WindowInterop.SMTO_BLOCK, 150, out _) != IntPtr.Zero;
        }

        // Return the task-buttons band to its original rect (TrafficMonitor's
        // ResetTaskbarPos): on exit, before an orientation flip re-docks along the other
        // axis, and before a forced re-measure. Nothing else re-expands the band promptly
        // once we're gone. A dead band (explorer restart) fails IsWindow and is skipped.
        private static void RestoreMinWindow(RenderState s)
        {
            if (!s.MinOriValid || s.MinHwnd == IntPtr.Zero || !WindowInterop.IsWindow(s.MinHwnd)) return;
            Logger.Debug($"恢复任务按钮带原始尺寸 {s.MinOriRect.right - s.MinOriRect.left}x{s.MinOriRect.bottom - s.MinOriRect.top}（{(s.Vertical ? "竖直" : "水平")}轴）");
            // Via the worker like every band move (gotchas §43) — a dying explorer just
            // costs the 500ms timeout, and the band stays shrunk until explorer's own
            // next layout pass re-expands it.
            CrashTrace.NoteStep("恢复按钮带:带移动");
            bool ok;
            if (!s.Vertical)
                ok = BandMoveAndWait(s.MinHwnd, s.MinSpace, 0,
                    s.MinOriRect.right - s.MinOriRect.left, s.MinOriRect.bottom - s.MinOriRect.top, 500);
            else
                ok = BandMoveAndWait(s.MinHwnd, 0, s.MinSpace,
                    s.MinOriRect.right - s.MinOriRect.left, s.MinOriRect.bottom - s.MinOriRect.top, 500);
            if (!ok)
                Logger.WarnOnce("band-restore-timeout", "恢复任务按钮带超时（explorer 无响应/卡死）——放弃，交由 explorer 下次布局自行恢复");
            else
                s.MinOriValid = false;
        }

        // A taskbar that changed orientation (dragged to another screen edge, or — Win11
        // 26H2 — switched between 任务栏位置 底部/左侧/右侧) flips the layout (horizontal grid
        // ⟷ vertical column grid): undo the old-axis dock, resize the buffers to the
        // transposed layout and re-dock. Watched by the classical family on the 100ms
        // TIMER_ID_POS and by both on the tick's RepositionOverlay.
        private static void ReconfigureOrientation(IntPtr hwnd, RenderState s)
        {
            RestoreMinWindow(s);            // undo along the OLD axis
            s.LastMinLength = -1;
            s.Vertical = !s.Vertical;
            Logger.Info($"任务栏方向翻转——重排覆盖层为{(s.Vertical ? "竖直条带" : "水平网格")}");

            GetBandSize(s, out int bandW, out int bandH);
            s.AvailWidthDip = s.Vertical ? VerticalAvailWidth(bandW, s.Dpi) : 0f;
            ComputeTargetSize(s.Owner._samplingEnabledMask, s.Vertical, s.Dpi, bandW, bandH,
                s.Owner._compactLayout, s.Owner._itemOrder, out int newWidth, out int newHeight);
            if (newWidth > 0 && newHeight > 0)
                ResizeBackBuffer(s, newWidth, newHeight, s.Dpi);
            s.PhysicalWidth = Math.Max(0, newWidth);
            s.PhysicalHeight = Math.Max(0, newHeight);
            s.LogicalHeight = s.PhysicalHeight * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi;

            // …which re-docks and re-publishes the UI-thread layout mirror (PublishLayout).
            RepositionOverlay(hwnd, s, force: true);
            s.DComp?.Object?.Commit();   // null while the device is down
            Draw(s);
        }

        // The band measurement feeding ComputeTargetSize: horizontal modes need the parent
        // band's height (Win11: the taskbar itself; classical: the ReBar); vertical mode
        // needs the band's cross-axis WIDTH — the classical task-buttons toolbar's, or (there
        // is no band to shrink on the Win11 family) the taskbar's own reserved strip.
        private static void GetBandSize(RenderState s, out int bandW, out int bandH)
        {
            bandW = 0; bandH = 0;
            if (s.Vertical)
            {
                if (s.Classical)
                {
                    if (TryGetWindowRectGuarded(s.MinHwnd, 300, out var rcMin))
                        bandW = rcMin.right - rcMin.left;
                    return;
                }
                if (TryGetWindowRectGuarded(s.TaskbarHwnd, 300, out var rcTb)
                    && rcTb.right > rcTb.left && rcTb.bottom > rcTb.top)
                    bandW = TaskbarBandCross(s.TaskbarHwnd, rcTb, out _);
                return;
            }
            IntPtr band = s.Classical ? s.BarHwnd : s.TaskbarHwnd;
            if (TryGetWindowRectGuarded(band, 300, out var rc))
            {
                bandW = rc.right - rc.left;
                bandH = s.Classical ? rc.bottom - rc.top : TaskbarBandHeight(band, rc);
            }
        }

        // The width the vertical layout is built against: the band's DIP thickness minus the
        // 2-DIP breathing margin, or 0 when the band is not measured yet (→ the layout's
        // natural width). It is stored on RenderState (AvailWidthDip) and reused by every
        // Draw/HitTest and by the UI-thread accessors — deriving the layout from the ROUNDED
        // window width instead makes the form flip at a boundary: a 69.9-DIP band rounds up to
        // a 70-DIP window, which crosses the two-line threshold and redraws a form the window
        // was never sized for.
        private static float VerticalAvailWidth(int bandW, uint dpi)
        {
            int maxW = bandW - DpiScaleInt(2, dpi);
            return maxW > 0 ? maxW * (float)USER_DEFAULT_SCREEN_DPI / dpi : 0f;
        }

        // Target physical size for the current layout. Horizontal: width is layout-driven,
        // height is the band's. Vertical: the band's THICKNESS (width, via VerticalAvailWidth)
        // decides the form AND the column count, so the layout is built against it and its own
        // Width/Height become the target. Those are rounded UP so the window never clips the
        // grid at fractional DPI scaling (125%, 175%). A 0 in the layout-driven dimension =
        // the every-metric-off stub (the caller keeps the old buffers).
        private static void ComputeTargetSize(int mask, bool vertical, uint dpi, int bandW, int bandH,
            bool compact, int[] itemOrder, out int width, out int height)
        {
            if (!vertical)
            {
                // CEIL, not truncate: the column widths are measured text, i.e. fractional DIP,
                // and dropping the fraction leaves the right-most column short by up to a pixel
                // — which cut the trailing glyph off 网络's rate (the 「0 B/」 report).
                width = DpiScaleCeil(ComputeLayout(mask, false, 0f, compact, itemOrder).Width, dpi);
                height = bandH;
                return;
            }
            var l = ComputeLayout(mask, true, VerticalAvailWidth(bandW, dpi), compact, itemOrder);
            width = l.Width > 0f ? DpiScaleCeil(l.Width, dpi) : 0;
            height = l.Height > 0f ? DpiScaleCeil(l.Height, dpi) : 0;
        }

        // TrafficMonitor's CClassicalTaskbarDlg::InitTaskbarWnd chain: Shell_TrayWnd →
        // ReBarWindow32 (WorkerW fallback) → MSTaskSwWClass (MSTaskListWClass fallback).
        // These are undocumented explorer internals (stable 7→10) — the fallbacks, and
        // the caller's "chain not found" degradation, must stay.
        private static bool TryFindClassicalChain(IntPtr taskbar,
            out IntPtr hBar, out IntPtr hMin,
            out WindowInterop.RECT rcBar, out WindowInterop.RECT rcMin)
        {
            hBar = WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "ReBarWindow32", null);
            if (hBar == IntPtr.Zero)
                hBar = WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "WorkerW", null);
            hMin = IntPtr.Zero;
            rcBar = default; rcMin = default;
            if (hBar == IntPtr.Zero) return false;
            hMin = WindowInterop.FindWindowExW(hBar, IntPtr.Zero, "MSTaskSwWClass", null);
            if (hMin == IntPtr.Zero)
                hMin = WindowInterop.FindWindowExW(hBar, IntPtr.Zero, "MSTaskListWClass", null);
            if (hMin == IntPtr.Zero) return false;
            return TryGetWindowRectGuarded(hBar, 500, out rcBar)
                && rcBar.right - rcBar.left > 0 && rcBar.bottom - rcBar.top > 0
                && TryGetWindowRectGuarded(hMin, 500, out rcMin)
                && rcMin.right - rcMin.left > 0 && rcMin.bottom - rcMin.top > 0;
        }

        // ---------- taskbar family + screen edge ----------
        // TrafficMonitor's CWinVersionHelper::IsWindows11OrLater (RtlGetNtVersionNumbers).
        private static readonly bool _isWin11OrLater = DetectWin11OrLater();

        // The raw OS check (no taskbar-shape test) — DetailWindow's Win10 carve-out (§40)
        // and App's startup log line read it.
        internal static bool IsWin11OrLater => _isWin11OrLater;

        private static bool DetectWin11OrLater()
        {
            try
            {
                SystemInfo.RtlGetNtVersionNumbers(out uint major, out uint minor, out uint build);
                build &= 0xFFFF;
                return major > 10 || (major == 10 && minor > 0) || (major == 10 && build >= 21996);
            }
            catch { return true; }   // can't tell → assume the modern family (today's default)
        }

        // UI-thread version (the settings page): finds the taskbar itself.
        internal static bool IsWindows11Taskbar() => IsWindows11Taskbar(WindowInterop.FindWindowW("Shell_TrayWnd", null));

        // TrafficMonitor's CheckWindows11Taskbar: the OS says Win11 AND the XAML taskbar
        // is present. On a Win11 WITHOUT the bridge child (ExplorerPatcher's restored
        // classic taskbar) the classical chain exists and is the one that works.
        internal static bool IsWindows11Taskbar(IntPtr taskbar)
            => _isWin11OrLater && taskbar != IntPtr.Zero
                && WindowInterop.FindWindowExW(taskbar, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null) != IntPtr.Zero;

        // Screen edge the overlay's taskbar is docked to, for DetailWindow's popup
        // placement: 0=bottom (the Win11 taskbar's only orientation), 1=top, 2=left,
        // 3=right. Read off the TASKBAR's rect, not the overlay's — a side-docked overlay
        // narrower than its band (centred strips) doesn't touch the screen edge itself.
        // Orientation comes from the rect's aspect (a taskbar spans the full edge, so a
        // vertical bar reaches BOTH horizontal edges — edge picks the side it hugs).
        internal static int GetTaskbarEdge(IntPtr overlayHwnd)
        {
            if (overlayHwnd == IntPtr.Zero) return 0;
            IntPtr taskbar = WindowInterop.GetAncestor(overlayHwnd, WindowInterop.GA_ROOT);   // reparented → Shell_TrayWnd
            // 悬浮模式 (and the degraded case where an embed failed): the widget IS its own
            // root — there is no taskbar edge to hug, so the popup opens toward the roomier
            // side. 1 = below the widget (the flyout then grows DOWNWARD from a fixed Top),
            // 0 = above it (bottom edge stays anchored, growing upward) — DetailWindow's two
            // existing growth modes, picked by free space instead of by docking.
            if (taskbar == IntPtr.Zero || taskbar == overlayHwnd)
            {
                if (!WindowInterop.GetWindowRect(overlayHwnd, out var wr)) return 0;
                IntPtr monF = WindowInterop.MonitorFromWindow(overlayHwnd, WindowInterop.MONITOR_DEFAULTTONEAREST);
                var miF = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
                if (monF == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(monF, ref miF)) return 0;
                int below = miF.rcWork.bottom - wr.bottom;
                int above = wr.top - miF.rcWork.top;
                return below >= above ? 1 : 0;
            }
            if (!TryGetWindowRectGuarded(taskbar, 300, out var r)) return 0;   // foreign window (gotchas §43)
            IntPtr mon = WindowInterop.MonitorFromWindow(taskbar, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            if (mon == IntPtr.Zero || !WindowInterop.GetMonitorInfoW(mon, ref mi)) return 0;
            const int tol = 4;
            int w = r.right - r.left, h = r.bottom - r.top;
            if (w >= h)
                return r.top <= mi.rcMonitor.top + tol ? 1 : 0;    // horizontal: top vs bottom
            return r.left <= mi.rcMonitor.left + tol ? 2 : 3;      // vertical: left vs right
        }

        // --------------------------------------------------------------------
        // Window procedure. The try/catch is NOT optional: on x64 a managed exception
        // cannot unwind across the user32 callback boundary — escaping it turns into
        // STATUS_FATAL_USER_CALLBACK_EXCEPTION (0xC000041D), an unconditional process
        // kill, and the ~20s WER dump freeze hangs explorer on our child window (the
        // 2026-07-30 crash). Catching INSIDE the boundary keeps both alive; the fault
        // is reported to the global CrashReporter (crash dialog) fire-and-forget — the
        // message loop must never block on the user here, or a SendMessage from
        // explorer hangs the taskbar. Note the catch only sees faults from the managed
        // body downward; an AV in the entry glue itself (before this frame exists —
        // e.g. a dead thunk) is out of its reach, which is what the static _wndProc
        // prevents. (A NATIVE fault is invisible here whatever we do — CrashTrace's VEH
        // is the record of those, gotcha §37.)
        // --------------------------------------------------------------------
        private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            // Remember what this thread is handling (CrashTrace's ring): a native fault inside
            // the DISPATCH path can leave no managed frame at all, and then the log's only clue
            // about "which message" is this. One array write, no allocation.
            CrashTrace.NoteMessage(msg, wParam.ToInt64());
            try
            {
                return WndProcCore(hwnd, msg, wParam, lParam);
            }
            catch (Exception ex)
            {
                CrashReporter.Report($"WndProc msg=0x{msg:X}", ex, fatal: false, block: false);
                return IntPtr.Zero;   // "handled" — the overlay is non-critical, never take the app down
            }
        }

        private static IntPtr WndProcCore(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WindowInterop.WM_MOUSEACTIVATE:
                {
                    // Never let clicks on the overlay steal focus — neither the overlay
                    // nor its taskbar parent should activate. This is why the MainWindow
                    // keeps its startup focus and why the detail popup stays active (and
                    // its acrylic doesn't flash) when switching columns.
                    // 悬浮模式 with 置顶显示 OFF is the one exception: that form is an ordinary
                    // window the user expects a click to bring forward. Windows keeps the
                    // FOREGROUND window at the top of the non-topmost band, so activating is the
                    // only way a click can raise the widget above the app they are working in —
                    // and that form is deliberately created WITHOUT WS_EX_NOACTIVATE (Start()'s
                    // ex-style), so this is the second half of the same decision.
                    var ms = StateOf(hwnd);
                    if (ms != null && ms.Floating && !ms.Owner._floatingTopmost)
                        return (IntPtr)WindowInterop.MA_ACTIVATE;
                    return (IntPtr)WindowInterop.MA_NOACTIVATE;
                }
                case WindowInterop.WM_MOUSEMOVE:
                {
                    var s = StateOf(hwnd);
                    if (s != null)
                    {
                        if (!s.TrackingMouse)
                        {
                            var tme = new WindowInterop.TRACKMOUSEEVENT
                            {
                                cbSize = (uint)Marshal.SizeOf<WindowInterop.TRACKMOUSEEVENT>(),
                                dwFlags = WindowInterop.TME_LEAVE,
                                hwndTrack = hwnd,
                                dwHoverTime = 0,
                            };
                            WindowInterop.TrackMouseEvent(ref tme);
                            s.TrackingMouse = true;
                        }
                        int lp = lParam.ToInt32();
                        short x = (short)(lp & 0xFFFF);
                        short y = (short)((lp >> 16) & 0xFFFF);
                        int hov = HitTestSlot(s, x, y);
                        if (s.Hovered != hov)
                        {
                            s.Hovered = hov;
                            Draw(s);
                        }

                        // 贴边隐藏: hovering the exposed strip pulls the docked widget back
                        // out (peek). Target = the normal derivation — dodge included, a
                        // pinned window may have parked on the home while it was away. The
                        // press guard matters: capture routes strays here mid-drag. The
                        // armed guard spares the cursor that never left since docking.
                        if (s.Floating && s.FloatDockEdge != 0 && !s.FloatPeekOpen
                            && s.FloatPeekArmed && !s.FloatPressed && !s.FloatSliding)
                        {
                            s.FloatPeekOpen = true;
                            ComputeFloatTarget(hwnd, s, out int px, out int py, out _);
                            if (FloatingHomeWorkArea(hwnd, s, out var peekWork))
                                ClampFloatingToWorkArea(peekWork, ref px, ref py, s.PhysicalWidth, s.PhysicalHeight);
                            Logger.Info("悬浮模式：贴边隐藏——鼠标移入，弹出悬浮窗");
                            StartFloatSlide(hwnd, s, px, py);
                        }

                        // 悬浮模式: a held left button drags the whole widget once it left the
                        // click threshold (below it the press is still a click — WM_LBUTTONUP
                        // opens the popup). Capture is ours, so these moves keep arriving even
                        // outside the window.
                        if (s.Floating && s.FloatPressed && (wParam.ToInt32() & WindowInterop.MK_LBUTTON) != 0
                            && WindowInterop.GetCursorPos(out var cur))
                        {
                            int nx = cur.x - s.FloatGrabX;
                            int ny = cur.y - s.FloatGrabY;
                            if (!s.FloatDragging
                                && Math.Abs(nx - s.FloatX) < FloatDragThreshold(s)
                                && Math.Abs(ny - s.FloatY) < FloatDragThreshold(s))
                                return IntPtr.Zero;   // still a click, not a drag yet
                            s.FloatDragging = true;
                            if (!s.Owner._floatingAllowOutOfBounds)
                                ClampFloatingToWorkArea(hwnd, ref nx, ref ny, s.PhysicalWidth, s.PhysicalHeight);
                            if (nx != s.FloatX || ny != s.FloatY)
                            {
                                int dx = nx - s.FloatX, dy = ny - s.FloatY;
                                s.FloatX = nx;
                                s.FloatY = ny;
                                WindowInterop.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0,
                                    WindowInterop.SWP_NOSIZE | WindowInterop.SWP_NOZORDER | WindowInterop.SWP_NOACTIVATE);
                                // The detail windows anchored to the widget travel with it: the
                                // drag moves the PAIR, not just the widget. Reported as the step
                                // (not the absolute position), so the details land exactly where
                                // the widget did — including the clamp above, which can make the
                                // step shorter than the cursor's.
                                s.Owner.FloatingDragged?.Invoke(dx, dy);
                            }
                        }
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_MOUSELEAVE:
                {
                    var s = StateOf(hwnd);
                    if (s != null)
                    {
                        s.TrackingMouse = false;
                        if (s.Hovered != -1)
                        {
                            s.Hovered = -1;
                            Draw(s);
                        }
                        // 贴边隐藏: a genuinely departed cursor slides a peeked widget back out.
                        // A changing window REGION can also emit WM_MOUSELEAVE under a stationary
                        // cursor; re-check the VISIBLE clip or that synthetic leave cancels the
                        // peek after a few ms. A selected column keeps the widget out for its flyout.
                        // Leaving also re-arms the peek for a cursor that docked onto the strip.
                        if (s.Floating)
                        {
                            s.FloatPeekArmed = true;
                            if (s.FloatDockEdge != 0 && s.FloatPeekOpen && !s.FloatPressed && s.Selected < 0
                                && !CursorOnFloat(hwnd, s))
                            {
                                Logger.Info("悬浮模式：贴边隐藏——鼠标移开，收起");
                                SlideFloatHidden(hwnd, s);
                            }
                        }
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_LBUTTONDOWN:
                {
                    // Capture so the matching button-up arrives here even if the
                    // pointer strays into a neighbour column while pressed.
                    WindowInterop.SetCapture(hwnd);
                    // 悬浮模式: remember where inside the widget the drag grabbed it (screen
                    // coords — the window moves under the pointer, so the offset is what stays
                    // constant). The click/drag decision waits for the move.
                    var ds = StateOf(hwnd);
                    if (ds != null && ds.Floating && WindowInterop.GetCursorPos(out var grab))
                    {
                        // 贴边隐藏: a press during a slide ends it FIRST (the grab offset
                        // below needs a stable position), and that press is not a column
                        // click — the widget was still moving under the cursor, so the slot
                        // it would land on is not the one the user aimed at.
                        if (ds.FloatSliding)
                        {
                            ds.FloatSwallowClick = true;
                            FinishFloatSlide(hwnd, ds);
                        }
                        else ds.FloatSwallowClick = false;
                        ds.FloatPressed = true;
                        ds.FloatDragging = false;
                        ds.FloatGrabX = grab.x - ds.FloatX;
                        ds.FloatGrabY = grab.y - ds.FloatY;
                        EnsureFloatingRegion(hwnd, ds);
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_LBUTTONUP:
                {
                    WindowInterop.ReleaseCapture();
                    var s = StateOf(hwnd);
                    if (s != null)
                    {
                        bool dragged = s.FloatDragging;
                        s.FloatPressed = false;
                        s.FloatDragging = false;
                        // A drag is not a click: it must not toggle the popup. The new home is
                        // remembered on the taskbar thread (a rebuild must reopen here, not at the
                        // session's start position) and reported to App for settings.yaml.
                        if (dragged)
                        {
                            s.Owner._floatingX = s.FloatX;
                            s.Owner._floatingY = s.FloatY;
                            s.Owner._floatingHomeValid = true;
                            Logger.Debug($"悬浮模式：拖动到 ({s.FloatX},{s.FloatY})");
                            s.Owner.FloatingPositionChanged?.Invoke(s.FloatX, s.FloatY);
                            // 贴边隐藏: a drop within EdgeSnapDip of an eligible work-area edge
                            // docks the widget there — it slides out leaving the strip; any other
                            // drop releases a previous dock. The home stays the drop position
                            // either way (the callback above already persisted it); the hidden
                            // rest is edge-relative, derived, never stored.
                            bool wasDocked = s.FloatDockEdge != 0;
                            s.FloatDockEdge = 0;
                            if (s.Owner._floatingEdgeHide && FloatingHomeWorkArea(hwnd, s, out var dropWork))
                                s.FloatDockEdge = FloatEdgeOf(s.FloatX, s.FloatY, s.PhysicalWidth, s.PhysicalHeight, dropWork, s.Dpi);
                            if (s.FloatDockEdge != 0)
                            {
                                s.FloatPeekOpen = false;
                                s.FloatPeekArmed = false;   // the cursor is inside the widget; the slide's end re-derives
                                Logger.Info($"悬浮模式：贴边隐藏——停靠{FloatEdgeName(s.FloatDockEdge)}边缘，收起（露出 {DpiScaleInt(EdgeStripDip, s.Dpi)}px）");
                                SlideFloatHidden(hwnd, s);
                            }
                            else if (wasDocked)
                            {
                                s.FloatPeekOpen = false;
                                Logger.Info("悬浮模式：贴边隐藏——拖离边缘，保持显示");
                            }
                            return IntPtr.Zero;
                        }

                        // 贴边隐藏: the press landed mid-slide (aimed at the strip, at a
                        // moving target) — the slot under the cursor now is not the one the
                        // user aimed at, so this is not a click.
                        if (s.Floating && s.FloatSwallowClick)
                        {
                            s.FloatSwallowClick = false;
                            return IntPtr.Zero;
                        }

                        int lp = lParam.ToInt32();
                        short x = (short)(lp & 0xFFFF);
                        short y = (short)((lp >> 16) & 0xFFFF);
                        int clicked = HitTestSlot(s, x, y);

                        // `clicked` is the SLOT (the highlight unit); everything the UI thread
                        // knows about is addressed by DETAIL COLUMN (the popup page), so the
                        // press is judged and reported in columns: 温度/显存 open their metric's
                        // page (DetailColumn), and the pinned-column / sampling-off masks are
                        // column bitmasks too.
                        int column = clicked >= 0 ? DetailColumn(clicked) : -1;

                        // A column whose window is pinned is press-disabled (hover still
                        // works) — the pinned window owns it until unpinned or closed.
                        // Same for a metric whose sampling is off (设置 → 采样): its rows are
                        // hidden and have no data, so a press must do nothing. (Hit-test
                        // already never returns hidden slots; this is the second line.)
                        int suppressed = s.Owner._clickDisabledMask | ~s.Owner._samplingEnabledMask;
                        if (column >= 0 && (suppressed & (1 << column)) != 0)
                            return IntPtr.Zero;

                        // Toggle: clicking the active column deselects (closes popup).
                        int newSel = (s.Selected == clicked) ? -1 : clicked;
                        s.Selected = newSel;
                        Draw(s);

                        // The click made our process the last-input owner; release the
                        // foreground lock so the WPF popup (same process) can activate.
                        WindowInterop.AllowSetForegroundWindow(WindowInterop.ASFW_ANY);

                        s.ToggleCallback?.Invoke(newSel < 0 ? -1 : DetailColumn(newSel));
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_RBUTTONUP:
                {
                    // 螢幕座標在訊息源頭取樣:lParam 是 client 座標(嵌入任務欄後與螢幕差一個
                    // 任務欄原點),而 UI 執行緒收到委派時游標可能已經跑掉。取不到就當作沒收到。
                    if (WindowInterop.GetCursorPos(out var menuAt))
                        StateOf(hwnd)?.RightClickRequested?.Invoke(menuAt.x, menuAt.y);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_DESELECT:
                {
                    // UI thread asked us to clear the highlight for a specific column
                    // (its popup closed) — ignore it if the selection has since moved on.
                    // Compared by COLUMN, not by slot: the highlighted row may be the page's
                    // 温度/显存 row while the message only names the page.
                    var s = StateOf(hwnd);
                    int column = wParam.ToInt32();
                    if (s != null && s.Selected >= 0 && DetailColumn(s.Selected) == column)
                    {
                        s.Selected = -1;
                        Draw(s);
                        // 贴边隐藏: that flyout is what kept the peek open (WM_MOUSELEAVE is
                        // suppressed while a column is selected) — go back in if the cursor
                        // has meanwhile left the widget.
                        if (s.Floating) TryRehideFloat(hwnd, s);
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SELECT:
                {
                    // UI thread marked a column selected (its window became a flyout
                    // again after unpinning) — force the highlight to that column. A
                    // selection that already belongs to that page keeps ITS row.
                    var s = StateOf(hwnd);
                    if (s != null)
                    {
                        int column = wParam.ToInt32();
                        if (column >= 0 && (s.Selected < 0 || DetailColumn(s.Selected) != column))
                        {
                            int slot = SlotForColumn(s, column);
                            if (slot >= 0)
                            {
                                s.Selected = slot;
                                Draw(s);
                            }
                        }
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_DPICHANGED:
                {
                    uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
                    var ds = StateOf(hwnd);
                    if (ds != null && ds.Floating) newDpi = FloatingEffectiveDpi(ds, newDpi);
                    if (newDpi > 0) HandleDpiChange(hwnd, newDpi, ds);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_DPICHANGED_AFTERPARENT:
                {
                    uint newDpi = WindowInterop.GetDpiForWindow(hwnd);
                    var ds = StateOf(hwnd);
                    if (ds != null && ds.Floating) newDpi = FloatingEffectiveDpi(ds, newDpi);
                    if (newDpi > 0) HandleDpiChange(hwnd, newDpi, ds);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_REPOSITION:
                {
                    RepositionOverlay(hwnd, StateOf(hwnd), force: true);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_FLOATING:
                {
                    // 悬浮模式 flipped (设置 → 外观). The form — taskbar child vs top-level
                    // card widget — is creation-time state (parent, ex-style, shell,
                    // geometry source), so the window cannot morph; tear it down and let App's
                    // recreate loop build the other form. _quickRestart keeps that gap at
                    // ~150ms. The classical band is restored first (a no-op unless we were the
                    // embedded classical form, which is exactly when it matters).
                    var fs = StateOf(hwnd);
                    if (fs == null || fs.Floating == fs.Owner._floating) return IntPtr.Zero;
                    RestoreMinWindow(fs);
                    fs.Owner._quickRestart = true;
                    Logger.Info($"悬浮模式{(fs.Owner._floating ? "开启" : "关闭")}——重建覆盖层窗口（{(fs.Owner._floating ? "脱离任务栏" : "重新嵌入任务栏")}）");
                    WindowInterop.DestroyWindow(hwnd);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_UPDATE_FLOATING:
                {
                    // A live floating-form style changed: 置顶显示, the app theme, or 透明度
                    // (App pushes all three). No rebuild — re-apply in place. The theme flip
                    // and the opacity both need nothing beyond the re-tint below: the card is
                    // painted by our own D2D pass, so its colour — and its alpha (透明度 is
                    // one multiplier on the same brushes) — are just another ApplyTaskbarTheme.
                    var us = StateOf(hwnd);
                    if (us == null || !us.Floating) return IntPtr.Zero;
                    ApplyFloatingTopmost(hwnd, us.Owner._floatingTopmost);
                    ApplyTaskbarTheme(us, !us.Owner._floatingDark);
                    Draw(us);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_FLOAT_KEEPOUT:
                {
                    // App republished the open detail windows: one may now cover the widget's
                    // home (a popup just opened, a pinned window was dragged over it) — or the
                    // last one may be gone (closed / unpinned / dragged away) — either way the
                    // position is re-derived, and the widget moves only if the result changed.
                    var ks = StateOf(hwnd);
                    if (ks != null && ks.Floating) FloatingReposition(hwnd, ks, force: false);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_FLOAT_EDGE_HIDE:
                {
                    // 贴边隐藏 flipped (设置 → 外观 → 悬浮模式, or the right-click menu). The
                    // dock is re-derived from the home: ON with the home at an edge slides the
                    // widget out at once; anywhere else it engages on the next drag-end drop.
                    // OFF while docked/peeked slides it back out to the normal position. A
                    // held button owns the position (same suspension as the dodge) — the drop
                    // path re-evaluates on release.
                    var es = StateOf(hwnd);
                    if (es == null || !es.Floating || es.FloatPressed) return IntPtr.Zero;
                    if (es.Owner._floatingEdgeHide)
                    {
                        if (FloatingHomeWorkArea(hwnd, es, out var dw))
                        {
                            int edge = FloatEdgeOf(es.Owner._floatingX, es.Owner._floatingY,
                                es.PhysicalWidth, es.PhysicalHeight, dw, es.Dpi);
                            es.FloatDockEdge = edge;
                            if (edge != 0)
                            {
                                es.FloatPeekOpen = false;
                                es.FloatPeekArmed = false;   // re-derived at the slide's end
                                Logger.Info($"悬浮模式：贴边隐藏开启——停靠{FloatEdgeName(edge)}边缘，收起");
                                SlideFloatHidden(hwnd, es);
                            }
                            // edge 0: nothing to dock yet — the next drag decides.
                        }
                    }
                    else if (es.FloatDockEdge != 0)
                    {
                        Logger.Info("悬浮模式：贴边隐藏关闭——悬浮窗滑回原位");
                        ComputeFloatTarget(hwnd, es, out int x, out int y, out _);
                        es.FloatDockEdge = 0;
                        es.FloatPeekOpen = false;
                        if (!es.Owner._floatingAllowOutOfBounds
                            && FloatingHomeWorkArea(hwnd, es, out var homeWork))
                            ClampFloatingToWorkArea(homeWork, ref x, ref y, es.PhysicalWidth, es.PhysicalHeight);
                        StartFloatSlide(hwnd, es, x, y);
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_FLOAT_OUT_OF_BOUNDS:
                {
                    var os = StateOf(hwnd);
                    if (os == null || !os.Floating || os.FloatPressed) return IntPtr.Zero;
                    if (!os.Owner._floatingAllowOutOfBounds && os.Owner._floatingHomeValid)
                    {
                        int hx = os.Owner._floatingX, hy = os.Owner._floatingY;
                        if (FloatingHomeWorkArea(hwnd, os, out var homeWork))
                            ClampFloatingToWorkArea(homeWork, ref hx, ref hy, os.PhysicalWidth, os.PhysicalHeight);
                        if (hx != os.Owner._floatingX || hy != os.Owner._floatingY)
                        {
                            os.Owner._floatingX = hx;
                            os.Owner._floatingY = hy;
                            os.Owner.FloatingPositionChanged?.Invoke(hx, hy);
                        }
                    }
                    FloatingReposition(hwnd, os, force: true);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_FLOAT_FULLSCREEN_HIDE:
                {
                    // 全屏时隐藏 flipped (设置 → 外观 → 悬浮模式, or the right-click menu).
                    // The probe runs at once — ON with a fullscreen foreground hides the
                    // widget immediately, OFF restores it no matter what is on screen. No
                    // positional state is touched; the tick carries it from here on.
                    var hs = StateOf(hwnd);
                    if (hs != null && hs.Floating) UpdateFullscreenHide(hwnd, hs);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_INTERVAL:
                {
                    // UI thread changed the sampling interval (SetSampleInterval) — re-arm
                    // the timer (KillTimer+SetTimer; SetTimer with a new elapse restarts it).
                    var s = StateOf(hwnd);
                    if (s != null && s.Owner != null)
                    {
                        WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID);
                        PowerInterop.SetCoalescableTimerOrFallback(hwnd, (IntPtr)TIMER_ID, (uint)s.Owner._sampleIntervalMs, 50);
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SET_METRICS:
                {
                    // UI thread flipped a per-metric sampling switch (SetMetricSamplingMask;
                    // the sampler already has the new mask), 紧凑模式 (SetCompactLayout — the
                    // item pitch changes), 项目顺序 (SetItemOrder — different rows, and with
                    // them a different size) or 字體大小 (SetOverlayLayoutScale) — resize to
                    // the new layout (hidden slots free their space), then redraw now.
                    var s = StateOf(hwnd);
                    if (s != null)
                    {
                        // The scale moved the DIPs the whole grid is derived from, so the five
                        // text formats have to move with it. Done HERE, on the owning thread:
                        // this window's DWrite factory is ISOLATED per HWND (§46).
                        RebuildTextFormats(s);
                        // RebuildTextFormats zeroes _slotNeed (the sizes derive from the formats).
                        // Measure them again HERE: resizing with a zeroed table sizes the window to
                        // the FLOOR widths, i.e. one frame per settings change at 366px instead of
                        // 374px — the strip is then clipped and the cells squeeze into each other
                        // (「沒有自動讓位」, 2026-11-24). MeasureColumnNeeds is what the draw pass
                        // calls; calling it early is the same work, just before it is needed.
                        MeasureColumnNeeds(s);

                        // Drop a stale selection/hover on a now-hidden slot (normally App
                        // closing the column's windows already deselected via RequestDeselect
                        // — belt-and-braces for the race). Visibility is the METRIC's sampling
                        // bit (SampleBit), which 温度/显存 share with their metric.
                        int mask = s.Owner._samplingEnabledMask;
                        if (s.Selected >= 0 && (mask & (1 << SampleBit(s.Selected))) == 0) s.Selected = -1;
                        if (s.Hovered >= 0 && (mask & (1 << SampleBit(s.Hovered))) == 0) s.Hovered = -1;
                        ResizeForLayout(hwnd, s);
                        s.ColumnNeedsDirty = false;   // just measured and applied — the tick has nothing left to do
                        DrawPublishedSnapshot(s);
                    }
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_APP_SNAPSHOT:
                {
                    var s = StateOf(hwnd);
                    if (s != null) DrawPublishedSnapshot(s);
                    return IntPtr.Zero;
                }

                case WindowInterop.WM_TIMER:
                {
                    if (wParam == (IntPtr)TIMER_ID_COLOR_ANIM)
                    {
                        var cs = StateOf(hwnd);
                        if (cs != null) Draw(cs);
                        return IntPtr.Zero;
                    }
                    // 贴边隐藏's slide step (armed only while a slide is in flight —
                    // StartFloatSlide / StepFloatSlide).
                    if (wParam == (IntPtr)TIMER_ID_FLOAT_SLIDE)
                    {
                        StepFloatSlide(hwnd, StateOf(hwnd));
                        return IntPtr.Zero;
                    }
                    if (wParam == (IntPtr)TIMER_ID_POS)
                    {
                        // Classical family only: re-dock against the band (TIMER_ID_POS).
                        // A flip of the taskbar's orientation is reconfigured, not just
                        // moved (transpose + resize + re-dock) — the Win11 family watches for
                        // the same flip on the sample tick inside RepositionOverlay.
                        CrashTrace.NoteStep("经典轮询(TIMER_ID_POS)");
                        var ps = StateOf(hwnd);
                        if (ps != null && ps.Classical)
                        {
                            CrashTrace.NoteStep("轮询:测任务栏矩形");
                            if (TryGetWindowRectGuarded(ps.TaskbarHwnd, 300, out var rcT))
                            {
                                bool vert = rcT.right - rcT.left < rcT.bottom - rcT.top;
                                if (vert != ps.Vertical)
                                {
                                    ReconfigureOrientation(hwnd, ps);
                                    return IntPtr.Zero;
                                }
                            }
                            CrashTrace.NoteStep("轮询:RepositionOverlay");
                            RepositionOverlay(hwnd, ps, force: false);
                        }
                        return IntPtr.Zero;
                    }
                    // Graceful self-exit: a non-elevated build step drops a sentinel file
                    // next to the exe; this elevated process sees it (file I/O isn't gated by
                    // UIPI the way cross-integrity SendMessage is) and shuts down on the UI
                    // thread, freeing the locked output exe for the rebuild.
                    if (ConsumeShutdownSentinel())
                    {
                        Logger.Info("检测到 shutdown.sentinel——构建触发的优雅退出");
                        System.Windows.Application.Current.Dispatcher.BeginInvoke(
                            new Action(() => System.Windows.Application.Current.Shutdown()));
                        return IntPtr.Zero;
                    }

                    var s = StateOf(hwnd);
                    if (s != null)
                    {
                        // Heartbeat for App's watchdog, BEFORE any work: it is the only way an
                        // outside observer can tell "this thread is stuck inside a call" (the
                        // widget then holds its last frame and ignores clicks) from "all fine" —
                        // a stalled tick cannot log itself. See the field's remarks.
                        if (s.Owner != null) s.Owner.LastTickTickCount = (long)SystemInfo.GetTickCount64();
                        // explorer died and took the taskbar with it. A reparented child
                        // is destroyed WITH its parent, so still being alive here means
                        // SetParent lost the race (we're a floating top-level popup) —
                        // self-destruct; the owner re-enters Start() and re-embeds us on
                        // the new taskbar. 悬浮模式 has no parent to lose, but it reads the
                        // taskbar for its height/theme, so it is rebuilt the same way (at the
                        // position the taskbar thread last remembered).
                        if (!WindowInterop.IsWindow(s.TaskbarHwnd))
                        {
                            Logger.Warn(s.Floating
                                ? "任务栏窗口已失效（explorer 重启）——悬浮窗自毁，等待任务栏就绪后按记忆位置重建"
                                : "任务栏父窗口已失效（explorer 重启且 SetParent 竞速落败，覆盖层浮为顶层窗口）——自毁，等待重建");
                            CrashTrace.NoteStep("自毁(DestroyWindow)");
                            WindowInterop.DestroyWindow(hwnd);
                            return IntPtr.Zero;
                        }

                        // Embed invariant (the belt to Start's retry braces): the taskbar
                        // being ALIVE does not mean we are still its child — a top-level
                        // overlay in embedded form receives parent-relative coords on every
                        // tick, i.e. it sits at the top-left of the screen and eats clicks
                        // there (the stranded (569,0) overlay, 2026-10-06). Start destroys
                        // instead of stranding now, so tripping this means something exotic
                        // un/re-parented us mid-run (an ExplorerPatcher band swap on the
                        // classical family included — the fresh rebuild re-probes the whole
                        // chain). One GetAncestor per tick; self-heal by the same destroy →
                        // rebuild → re-embed path as the dead-taskbar case above.
                        if (!s.Floating
                            && WindowInterop.GetAncestor(hwnd, WindowInterop.GA_PARENT) != (s.Classical ? s.BarHwnd : s.TaskbarHwnd))
                        {
                            Logger.Warn("嵌入不变量失守（任务栏仍在，覆盖层却不是其子窗口）——自毁，等待重建重新嵌入");
                            CrashTrace.NoteStep("嵌入不变量自毁(DestroyWindow)");
                            WindowInterop.DestroyWindow(hwnd);
                            return IntPtr.Zero;
                        }

                        // A LOST DEVICE owns this tick (显卡驱动更新/重置/TDR): rebuild the
                        // pipeline first — DPI tracking, repositioning and the sample-draw all
                        // funnel into Draw/ResizeBuffers, which a dead device can only reject.
                        // While the rebuild keeps failing, the shared controller keeps the
                        // detail popups ticking; this overlay holds its last frame.
                        if (s.DeviceLost && !RecoverDevice(hwnd, s))
                        {
                            DrawPublishedSnapshot(s);   // Draw no-ops while the device is lost
                            return IntPtr.Zero;
                        }

                        uint curDpi = WindowInterop.GetDpiForWindow(hwnd);
                        if (s.Floating) curDpi = FloatingEffectiveDpi(s, curDpi);
                        if (curDpi > 0 && curDpi != s.Dpi)
                            HandleDpiChange(hwnd, curDpi, s);

                        // Track the surface theme (light/dark) — like the anchors, it changes
                        // without notice; re-tint the brushes on a flip. Draw below runs every
                        // tick anyway, so no extra redraw is needed. Taskbar form follows the
                        // TASKBAR's system theme (the surface it is drawn on); 悬浮模式 follows
                        // the APP theme, like its card colour and the detail popup.
                        bool lightSurface = s.Floating ? !s.Owner._floatingDark : IsTaskbarLightThemed();
                        if (lightSurface != s.LightTaskbar)
                            ApplyTaskbarTheme(s, lightSurface);

                        // 悬浮模式: re-assert 置顶显示. A promotion can lose the foreground-lock
                        // race (ApplyFloatingTopmost verifies right after the call, gotcha §7);
                        // idempotent and free in the steady state — one GetWindowLongPtr.
                        if (s.Floating)
                        {
                            CrashTrace.NoteStep("置顶");
                            ApplyFloatingTopmost(hwnd, s.Owner._floatingTopmost);
                            // …and keep the rounded/clipped region in step with size, DPI and
                            // dock position (change-gated; an undocked steady state needs no
                            // monitor query).
                            CrashTrace.NoteStep("圆角区域");
                            EnsureFloatingRegion(hwnd, s);
                            // 全屏时隐藏: the visibility probe rides the same tick. It runs
                            // (and only acts on a transition) even while the widget is
                            // already hidden — the tick never pauses, which is what keeps the
                            // heartbeat, the sampling and the position maintenance alive.
                            CrashTrace.NoteStep("全屏隐藏");
                            UpdateFullscreenHide(hwnd, s);
                        }

                        // Track the placement anchors (Start button / tray / alignment) —
                        // they move without notice; MoveWindow only fires on a real change.
                        CrashTrace.NoteStep("RepositionOverlay");
                        RepositionOverlay(hwnd, s, force: false);

                        // 经典任务栏: keep the opaque backdrop's colour matched to the live
                        // taskbar (SampleTaskbarBackdropColor; change-gated inside).
                        if (s.Classical && !s.Floating)
                        {
                            CrashTrace.NoteStep("底色采样");
                            SampleTaskbarBackdropColor(hwnd, s);
                        }

                        DrawPublishedSnapshot(s);

                        // A column width derived from MEASURED text (MeasureColumnNeeds) changes
                        // only when the labels, the font scale or the compact pitch change — never
                        // per tick — so this resizes at most once per configuration change, and
                        // ResizeForLayout no-ops when the size came out the same.
                        if (s.ColumnNeedsDirty)
                        {
                            s.ColumnNeedsDirty = false;
                            ResizeForLayout(hwnd, s);
                            DrawPublishedSnapshot(s);
                        }
                    }
                    return IntPtr.Zero;
                }

            case WindowInterop.WM_DESTROY:
                {
                    Logger.Debug("WM_DESTROY——覆盖层销毁，拆除并退出消息循环");
                    TeardownOverlay(hwnd);
                    WindowInterop.PostQuitMessage(0);
                    return IntPtr.Zero;
                }

            case WindowInterop.WM_NCDESTROY:
                {
                    // win32k can deliver a bare WM_NCDESTROY with NO preceding WM_DESTROY
                    // when explorer tears the ReBar down while this thread is mid-work (the
                    // 2026-09-30 卡死's end state — the ring held 0x82 and no 0x2). Timers
                    // die with the window, the queue empties, and without this the loop
                    // parks in GetMessage FOREVER — the quit that only the destroy path
                    // posts never comes (the watchdog's CaptureStackOf: RIP=win32u =
                    // NtUserGetMessage). Run the SAME bounded teardown + post the quit;
                    // TeardownOverlay is once-guarded, so the normal WM_DESTROY →
                    // WM_NCDESTROY pair stays idempotent.
                    Logger.Debug("WM_NCDESTROY（无 WM_DESTROY 先行）——覆盖层已死，拆除并退出消息循环");
                    TeardownOverlay(hwnd);
                    WindowInterop.PostQuitMessage(0);
                    return WindowInterop.DefWindowProcW(hwnd, msg, wParam, lParam);
                }

                default:
                    return WindowInterop.DefWindowProcW(hwnd, msg, wParam, lParam);
            }
        }

        // The full overlay teardown, runnable from EITHER WM_DESTROY or a bare
        // WM_NCDESTROY (see its case): restore the band, kill the timers, release
        // the D3D/D2D/DComp pipeline and free the state handle. The shared sampler
        // has a process-level owner and deliberately does NOT die with an overlay.
        private static void TeardownOverlay(IntPtr hwnd)
        {
            var dying = StateOf(hwnd);
            if (dying == null || dying.TeardownRan) return;
            dying.TeardownRan = true;
            dying.Owner.OverlayHwnd = IntPtr.Zero;
            // Classical path: give the task-buttons band its size back BEFORE we
            // disappear (RestoreMinWindow) — nothing else re-expands it promptly.
            // Explorer-restart: the band is already dead, IsWindow skips it.
            CrashTrace.NoteStep("恢复按钮带");
            RestoreMinWindow(dying);
            WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID);
            WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_POS);
            WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_FLOAT_SLIDE);
            WindowInterop.KillTimer(hwnd, (IntPtr)TIMER_ID_COLOR_ANIM);
            IntPtr ptr = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWLP_USERDATA);
            if (ptr != IntPtr.Zero)
            {
                var handle = GCHandle.FromIntPtr(ptr);
                var s = handle.Target as RenderState;
                // The pipeline may be mid-rebuild (or half-built after a failed init):
                // ReleaseDeviceResources disposes whatever exists and tolerates a dead
                // device, and the handle is freed even if something in there throws.
                CrashTrace.NoteStep("释放设备资源");
                try { if (s != null) ReleaseDeviceResources(s); }
                catch (Exception ex) { Logger.Warn("覆盖层退出时释放 D3D/D2D/DComp 资源失败（进程即将退出，忽略）", ex); }
                if (s != null) ReleaseTextResources(s);
                handle.Free();
                WindowInterop.SetWindowLongPtr(hwnd, WindowInterop.GWLP_USERDATA, IntPtr.Zero);
            }
        }

        // Discard whatever is queued on this thread (bounded). Used after the
        // embed-failure DestroyWindow in Start(): the synchronous teardown posts WM_QUIT,
        // and Start returns WITHOUT entering the message loop — a WM_QUIT left in the
        // queue would make the next Start()'s first GetMessage return 0 instantly and
        // hot-loop the rebuild cycle.
        private static void DrainThreadQueue()
        {
            for (int i = 0; i < 256
                && WindowInterop.PeekMessageW(out var drained, IntPtr.Zero, 0, 0, WindowInterop.PM_REMOVE); i++)
            { /* discard — the window is gone and Start is returning */ }
        }

        private static RenderState StateOf(IntPtr hwnd)
        {
            IntPtr ptr = WindowInterop.GetWindowLongPtr(hwnd, WindowInterop.GWLP_USERDATA);
            if (ptr == IntPtr.Zero) return null;
            return GCHandle.FromIntPtr(ptr).Target as RenderState;
        }

        // ---------- shutdown sentinel (lets a non-elevated build step exit this elevated process) ----------
        private const string ShutdownSentinelName = "shutdown.sentinel";

        private static string SentinelPath => System.IO.Path.Combine(
            System.AppDomain.CurrentDomain.BaseDirectory, ShutdownSentinelName);

        // Returns true (and deletes the sentinel) if a "shutdown.sentinel" file sits next to
        // the exe. A non-elevated build step writes it, this 1s tick notices it within ~1s
        // and the caller shuts the app down — avoiding the right-click → 退出 dance every
        // rebuild (and working around the file lock from the elevated process).
        private static bool ConsumeShutdownSentinel()
        {
            try
            {
                if (System.IO.File.Exists(SentinelPath))
                {
                    System.IO.File.Delete(SentinelPath);
                    return true;
                }
            }
            catch { /* never let the sentinel check disrupt the timer tick */ }
            return false;
        }

        /// <summary>
        /// Startup-only counterpart of <see cref="ConsumeShutdownSentinel"/>: deletes a sentinel
        /// left behind by an earlier run (a double touch, or a touch with no instance running —
        /// 2026-09-29: the leftover file made a freshly started instance self-exit 2s in).
        /// Called from App.OnStartup AFTER the single-instance mutex, so the file can only be
        /// stale here — the instance it targeted has exited, and the build flow's own touch is
        /// always consumed by the still-running old instance before the new one starts.
        /// </summary>
        internal static void ClearStaleShutdownSentinel()
        {
            try
            {
                if (System.IO.File.Exists(SentinelPath)) System.IO.File.Delete(SentinelPath);
            }
            catch { /* a stale file must never block startup */ }
        }

        private static D2D1_BITMAP_PROPERTIES1 BitmapProps(uint dpi) => new D2D1_BITMAP_PROPERTIES1
        {
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX = dpi,
            dpiY = dpi,
            bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            colorContext = IntPtr.Zero,
        };

        private static int DpiScaleInt(int value, uint dpi)
            => (int)(value * dpi / USER_DEFAULT_SCREEN_DPI);

        // Round a DIP size UP into physical pixels — a size derived from the window must
        // never come out smaller than the layout it was derived from (see ComputeTargetSize).
        private static int DpiScaleCeil(float value, uint dpi)
            => (int)Math.Ceiling(value * dpi / USER_DEFAULT_SCREEN_DPI);

        // 2D hit-test over the CURRENT layout, returning the hit SLOT (0..7). Horizontal: x
        // picks a visible group (the last visible group extends to the window's right edge, so
        // the whole width is covered); inside a stacked group, y picks the row POSITION, which
        // maps to whichever metric packed into it — a trailing hole hits nothing (-1); the 网络
        // group is one whole-column slot regardless of y. Vertical: the COLUMN GRID — x picks
        // the column, y the row in it; a packed cell maps to its slot (either line of a
        // two-line block clicks the metric), 网络's ↑/↓ pair is one slot, and an empty cell (a
        // ragged column's trailing hole) hits nothing.
        //
        // It returns the SLOT, not the detail column, because a cell shared by two DIFFERENT
        // metrics (显存 beside 記憶體) highlights and clicks per row. A TILE — a lone row, or a
        // fused 使用率+溫度 pair — is one region though: either row maps to the tile's first slot
        // and the highlight fills the whole cell (TryHighlightRect). The page a click opens is
        // DetailColumn(slot); the two only coincide for 0..4.
        private static int HitTestSlot(RenderState s, int x, int y)
        {
            var layout = ComputeLayout(s.Owner._samplingEnabledMask, s.Vertical,
                s.AvailWidthDip, s.Owner._compactLayout, s.Owner._itemOrder);
            if (layout.Vertical)
            {
                if (x < 0 || y < 0) return -1;
                float xDip = x * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi;
                float yDip = y * (float)USER_DEFAULT_SCREEN_DPI / s.Dpi;
                for (int pos = 0; pos < PackedPositionCount; pos++)
                {
                    int slot = layout.SlotAt(pos);
                    if (slot < 0) continue;
                    if (!VerticalPosRect(layout, pos, out float left, out float top, out float right, out float bottom))
                        continue;
                    if (xDip >= left && xDip < right && yDip >= top && yDip < bottom) return slot;
                }
                return -1;
            }
            for (int g = 0; g < GroupCount; g++)
            {
                if (!layout.GroupVisible(g)) continue;
                int left = DpiScaleInt((int)layout.GroupLeft(g), s.Dpi);
                bool lastVisible = layout.GroupLeft(g) + layout.GroupW(g) >= layout.Width - 0.01f;
                int right = lastVisible ? s.PhysicalWidth : DpiScaleInt((int)(layout.GroupLeft(g) + layout.GroupW(g)), s.Dpi);
                if (x < left || x >= right) continue;

                int midPhys = s.PhysicalHeight / 2;
                // A TILE is ONE clickable region: a lone row, or a fused 使用率+溫度 pair — either
                // row opens the tile's page, and the hole under a lone row is not dead space
                // (「應該只有一個可按地方」). A cell shared by two DIFFERENT metrics still picks by
                // row, so 显存 and 記憶體 stay separately clickable.
                int topSlot = layout.SlotAt(g * 2);
                int bottomSlot = layout.SlotAt(g * 2 + 1);
                if (GroupIsLone(layout, g) || TryColumnLabel(layout, g, out _))
                    return topSlot >= 0 ? topSlot : bottomSlot;
                return y < midPhys ? topSlot : bottomSlot;
            }
            return -1;
        }

        // The SLOT that carries a detail column's highlight, for the column-addressed messages
        // (RequestSelect/RequestDeselect carry App's DetailWindow column ids). The canonical
        // slot — the one with the same number — wins when the bar shows it; otherwise the highest
        // visible slot of that page (the opt-in 温度/显存 rows). A column whose metric is switched
        // off has no slot: -1, i.e. nothing to highlight.
        private static int SlotForColumn(RenderState s, int column)
        {
            if (column < 0 || column >= DetailColumnCount) return -1;
            var l = ComputeLayout(s.Owner._samplingEnabledMask, s.Vertical,
                s.AvailWidthDip, s.Owner._compactLayout, s.Owner._itemOrder);
            if (l.SlotVisible(column) && l.PositionOf(column) >= 0) return column;
            for (int slot = SlotCount - 1; slot >= DetailColumnCount; slot--)
                if (DetailColumn(slot) == column && l.SlotVisible(slot) && l.PositionOf(slot) >= 0)
                    return slot;
            return -1;
        }

        private struct SlotAlertState
        {
            public int Level; // 0=Normal, 1=Warning, 2=Critical
            public int PendingLevel;
            public long PendingSinceTicks;
            public _D3DCOLORVALUE FromColor;
            public _D3DCOLORVALUE CurColor;
            public _D3DCOLORVALUE TargetColor;
            public long AnimStartTicks;
            public bool Animating;
        }

        /// <summary>Holds the DirectX resources and mutable UI state for one window.</summary>
        private sealed class RenderState
        {
            // ---- device pipeline: created by CreateDeviceResources, torn down as a set by
            // ReleaseDeviceResources. It lives here (never in Start() locals) so a device loss
            // can rebuild it in place — and so nothing stays rooted by the never-returning
            // message loop. Every field below is null while the pipeline is down.
            public IComObject<ID3D11Device> D3dDevice;
            public IDXGIDevice DxgiDevice;      // raw QI'd RCW — for the D2D device + DComposition
            public IDXGIDevice1 DxgiDevice1;    // raw QI'd RCW — for the swap chain
            public IComObject<IDXGIFactory2> DxgiFactory;
            public IComObject<ID2D1Factory1> D2dFactory;
            public IComObject<ID2D1Device> D2dDevice;
            public IComObject<ID2D1DeviceContext> D2dContext;
            public IComObject<IDXGISwapChain1> SwapChain;
            public ComObject<IDCompositionDevice> DComp;
            public IDCompositionTarget DCompTarget;   // raw RCWs (DirectN exposes no wrapper): kept
            public IDCompositionVisual DCompVisual;   // only to UNBIND them before a rebuild binds
                                                      // its own target to the same HWND
            // The D2D target's back buffer, wrapped. Replaced on every resize; the old
            // wrappers must be DISPOSED before ResizeBuffers (see ResizeBackBuffer).
            public IComObject<IDXGISurface> BackBufferSurface;
            public IComObject<ID2D1Bitmap1> BackBufferBitmap;
            // DirectWrite factory + formats: kept alive for the whole HWND lifetime, not just
            // the Start() stack. Device-loss recovery keeps them; final teardown releases them.
            public IComObject<IDWriteFactory> DWriteFactory;
            public IDWriteTypography TabularTypography;
            public IDWriteRenderingParams TextRenderingParams;
            public IComObject<IDWriteTextFormat> LabelFormat;
            public IComObject<IDWriteTextFormat> IconLabelFormat;
            public IComObject<IDWriteTextFormat> ValueFormat;
            public IComObject<IDWriteTextFormat> NetFormat;   // flush-right (TRAILING), for the net rates
            public IComObject<IDWriteTextFormat> StripLabelFormat;   // vertical two-line form: 11px, CENTRED
            public IComObject<IDWriteTextFormat> StripIconLabelFormat;
            public IComObject<IDWriteTextFormat> StripValueFormat;   // vertical two-line form: 12px, CENTRED
            public IComObject<ID2D1Brush> TextBrush;
            public IComObject<ID2D1Brush> AlertValueBrush;
            public IComObject<ID2D1Brush> LabelBrush;   // dimmed TextBrush for metric labels / ↑↓
            public IComObject<ID2D1Brush> IconLabelBrush; // brighter companion for 13px Fluent icon labels
            public readonly SlotAlertState[] Alerts = new SlotAlertState[SlotCount];
            public bool AlertStatesInit;
            public bool AlertColorThemeLight;
            public bool ColorAnimTimerActive;
            public int LastDrawHash;
            public bool ForceNextDraw = true;
            public IComObject<ID2D1Brush> HighlightBrush;
            public IComObject<ID2D1Brush> HoverBrush;
            public IComObject<ID2D1Brush> SeparatorBrush;
            // 悬浮模式's card fill AND the 经典任务栏 form's opaque backdrop (the 残影 cure —
            // DrawHorizontal/DrawVertical) — see ApplyTaskbarTheme.
            public IComObject<ID2D1Brush> CardBrush;
            // …and its outline: the 1px edge DWM's window border used to paint, which went away
            // with the frame that carried the drop shadow. Drawn by us instead (same section).
            public IComObject<ID2D1Brush> CardBorderBrush;
            // The D3D device is gone (driver update/reset/TDR): drawing is suspended and the
            // tick's RecoverDevice rebuilds the pipeline. Set by OnDeviceLost, cleared on a
            // successful rebuild; DeviceLostTicks counts failed attempts for log throttling.
            public bool DeviceLost;
            public int DeviceLostTicks;
            public IntPtr TaskbarHwnd;
            // ---- classical taskbar family (Win10 / restored-classic taskbar on Win11) ----
            public bool Classical;              // false = the Win11 taskbar path
            public bool Vertical;               // SIDE-docked taskbar, either family (column grid)
            // ---- 悬浮模式 (the floating form) ----
            public bool Floating;               // top-level self-drawn card widget instead of a taskbar child
            // The window region last applied to the floating widget (0×0 = none) — the
            // change-gate for EnsureFloatingRegion, which the tick calls every second.
            public int RegionW, RegionH;
            public uint RegionDpi;
            public WindowInterop.RECT RegionClip;
            public int FloatX, FloatY;          // its live screen position (the drag owns it)
            public bool FloatAvoiding;          // …currently stepped aside for an open detail window (ComputeFloatTarget)
            public bool FloatPressed;           // left button went down on us (mouse captured)
            public bool FloatDragging;          // …and passed the click threshold → a drag, not a click
            public int FloatGrabX, FloatGrabY;  // cursor offset inside the widget at press time
            // ---- 贴边隐藏 (edge dock; derived from the home, never stored) ----
            public int FloatDockEdge;           // 0 = not docked, 1 = left, 2 = right, 3 = top (FloatEdgeOf)
            public bool FloatPeekOpen;          // …docked, but currently pulled back out by hover
            public bool FloatPeekArmed = true;  // …hover may peek: false while the cursor never left since docking
            public bool FloatSliding;           // …a hide/peek slide owns the position (TIMER_ID_FLOAT_SLIDE)
            public int FloatSlideX, FloatSlideY;// …the slide's target screen position
            public bool FloatSwallowClick;      // …the press landed mid-slide — its UP is not a column click
            // ---- 全屏时隐藏 (SW_HIDE while a fullscreen app is foreground; visibility
            // only — UpdateFullscreenHide never touches the position) ----
            public bool FloatFullscreenHidden;  // …currently hidden by the fullscreen probe
            public IntPtr BarHwnd;              // ReBarWindow32 (WorkerW fallback) — our parent
            public IntPtr MinHwnd;              // MSTaskSwWClass (MSTaskListWClass fallback) — the shrunk task-buttons band
            public WindowInterop.RECT MinOriRect;   // the band's pre-shrink rect (the exit-restore target)
            public bool MinOriValid;
            public int MinSpace;                // the band's left/top offset inside the ReBar at last apply
            public int LastMinLength;           // the band width/height we left behind (explorer re-expansion detector)
            public uint LastBackdropColor = 0xFFFFFFFF;  // the taskbar colour last sampled into the backdrop (SampleTaskbarBackdropColor)
            public uint PendingBackdropColor;   // a candidate colour waiting out the stability gate
            public int PendingBackdropCount;    // …its consecutive-sample count so far
            public int PhysicalWidth;
            public int PhysicalHeight;
            // The floating card's creation-derived logical height; unlike LogicalHeight it
            // survives an every-metric-off stub and never depends on another monitor's DPI.
            public float FloatingHeightDip;
            // VERTICAL only: the band thickness (DIP) the layout is built against — the ONE
            // width all layout callers use (VerticalAvailWidth). 0 = not measured yet (the
            // layout falls back to its natural 70/84-DIP width). Never derive a layout from
            // PhysicalWidth: its DPI rounding can cross a form/column threshold (remarks at
            // VerticalAvailWidth).
            public float AvailWidthDip;
            public int LastPlaceX;      // taskbar-relative x last applied by MoveWindow (Win11 path)
            public int LastPlaceY;      // taskbar-relative y last applied (band bottom-alignment horizontal,
                                        // the vertical anchor along the side taskbar's axis)
            public int LastPlaceW, LastPlaceH;  // last applied HWND size, on either form (0 = not applied yet)
            // Placement diagnostics (LogGeometry): the rects at the last dump — the
            // per-tick dump is change-gated on these so the steady state stays quiet.
            public bool DiagLogged;
            public WindowInterop.RECT DiagTaskbarRect;
            public WindowInterop.RECT DiagOverlayRect;
            public bool TeardownRan;        // TeardownOverlay's once-guard (WM_DESTROY / bare WM_NCDESTROY — gotchas §43)
            public float LogicalHeight;
            // A draw filled in newly MEASURED column widths (MeasureColumnNeeds) — the tick
            // resizes the target right after that draw returns, never from inside it.
            public bool ColumnNeedsDirty;
            public uint Dpi;
            public int Hovered;         // hovered SLOT (0..7), -1 = none
            public bool TrackingMouse;
            public int Selected;        // selected SLOT (0..7), -1 = none — App speaks in detail
                                        // columns; DetailColumn/SlotForColumn translate
            public bool LightTaskbar;   // taskbar theme the brushes are currently tinted for
            public Action<int> ToggleCallback;
            public Action<int, int> RightClickRequested;
            public TaskbarWindow Owner;
            public SystemSnapshot Snapshot;
        }
    }
}
