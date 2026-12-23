using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;
using WUXC = Microsoft.UI.Xaml.Controls;
using WUXM = Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// 獨立 WinUI 3 媒體飛出面板（與系統監控詳情窗共用 <see cref="DetailWindowHost"/> + <see cref="AcrylicSurface"/>
    /// Windows 11 開始選單風格外殼：Desktop Acrylic Base 壓克力毛玻璃、8px 圓角、1px 中性柔亮邊框、
    /// 12 DIP 工作列間距、歌詞／播放清單圓角分區卡片與 44 DIP 開始選單微暗頁尾操作列）：
    /// <para>
    /// - 頂部為無遮擋大尺寸高清專輯封面（<c>336×336</c> DIP，直接解碼原始 FLAC/MP3/M4A 內嵌或資料夾高清原圖）。
    /// - 中段為曲名／歌手、單列進度條與置中播放控制。
    /// - 下段圓角分區卡片整合「同步歌詞」與「正在播放清單」，底部為開始選單同款微暗頁尾列（左側來源切換膠囊，右側釘選／設定／釘選時關閉）。
    /// </para>
    /// </summary>
    internal sealed class MediaFlyoutHost : IDisposable
    {
        private const int FlyoutWidthDip = 360;
        private const int DefaultFlyoutHeightDip = 736;
        private const int CoverInsetDip = 12;
        private const int DefaultCoverSizeDip = FlyoutWidthDip - CoverInsetDip * 2; // 336 DIP
        private const int MinCoverSizeDip = 200;
        private const int EdgeMarginDip = FluentStyle.FlyoutGapDip;

        private readonly MediaController _media;
        private readonly Action _openSettings;
        private DetailWindowHost _host;
        private WUXC.Grid _root;
        private WUXC.Border _surfaceLayer;
        private WUXC.Border _frameOverlay;
        private WUXC.Border _drawerCard;
        private WUXC.Border _footerBar;
        private bool _surfaceLayerPainted;
        private bool _surfaceLayerLight;
        private WUXC.Grid _contentShell;
        private WUXC.Grid _layoutGrid;

        private WUXC.Button _pinBtn;
        private WUXC.FontIcon _pinIcon;
        private WUXC.Button _settingsBtn;
        private WUXC.FontIcon _settingsIcon;
        private WUXC.Button _closeBtn;
        private WUXC.FontIcon _closeIcon;
        private WUXC.Image _coverImg;
        private WUXC.FontIcon _coverGlyph;
        private WUXC.Border _coverBox;
        private WUXC.TextBlock _titleText;
        private WUXC.TextBlock _artistText;
        private WUXC.Button _sourceBtn;
        private WUXC.FontIcon _sourceIcon;
        private WUXC.TextBlock _sourceCaption;
        private WUXC.FontIcon _sourceChevron;
        private WUXC.Slider _seekSlider;
        private WUXC.TextBlock _posText;
        private WUXC.TextBlock _durText;
        private WUXC.Button _playBtn;
        private WUXC.FontIcon _playIcon;
        private WUXC.Button _prevBtn;
        private WUXC.Button _nextBtn;

        // Integrated segmented tabs (0 = 同步歌詞, 1 = 正在播放清單)
        private WUXC.Border _tabBarBg;
        private WUXC.Button _tabLyricsBtn;
        private WUXC.Border _tabLyricsPill;
        private WUXC.FontIcon _tabLyricsIcon;
        private WUXC.TextBlock _tabLyricsLabel;
        private WUXC.Button _tabQueueBtn;
        private WUXC.Border _tabQueuePill;
        private WUXC.FontIcon _tabQueueIcon;
        private WUXC.TextBlock _tabQueueLabel;

        // Lyrics view + toolbar
        private WUXC.Grid _lyricsView;
        private WUXC.Border _lyricOriginBadge;
        private WUXC.TextBlock _lyricOriginText;
        private WUXC.Button _offsetMinusBtn;
        private WUXC.Button _offsetResetBtn;
        private WUXC.TextBlock _offsetResetText;
        private WUXC.Button _offsetPlusBtn;
        private WUXC.Button _refreshLyricsBtn;
        private WUXC.ScrollViewer _lyricsScroller;
        private WUXC.StackPanel _lyricsPanel;

        // Queue view + toolbar
        private WUXC.Grid _queueView;
        private WUXC.TextBlock _queueHeaderText;
        private WUXC.Button _refreshQueueBtn;
        private WUXC.ScrollViewer _queueScroller;
        private WUXC.StackPanel _queuePanel;

        private DispatcherTimer _progressTimer;
        private UISettings _uiSettings;
        private Microsoft.UI.Dispatching.DispatcherQueue _uiQueue;

        private MediaTaskbarWindow.RECT _lastAnchor;
        private int _activeTab; // 0 = 同步歌詞（預設）, 1 = 正在播放清單
        private double _currentScale = 1.0;
        private int _currentCoverSizeDip = DefaultCoverSizeDip;
        private bool _pinned;
        private bool _seeking;
        private bool _hiding;
        private int _hideGen;
        private long _seekLockUntilTick;
        private int _coverLoadGen;
        private int _uiRefreshQueued;

        private string _drawnCoverKey = "";
        private string _drawnLyricsKey = "";
        private int _drawnActiveLine = -2;
        private long _drawnQueueVersion = -1;
        private MediaSourceKind _drawnQueueSource = MediaSourceKind.None;
        private int _drawnQueueIndex = -2;
        private bool _pendingQueueScroll;

        private readonly List<(WUXC.Button Btn, WUXC.TextBlock Main, WUXC.TextBlock Trans)> _lyricRows =
            new List<(WUXC.Button, WUXC.TextBlock, WUXC.TextBlock)>();
        private readonly List<(int QueueIndex, WUXC.Button Btn, WUXC.Border Indicator, WUXC.TextBlock Num, WUXC.TextBlock Title)> _queueRows =
            new List<(int, WUXC.Button, WUXC.Border, WUXC.TextBlock, WUXC.TextBlock)>();

        public MediaFlyoutHost(MediaController media, Action openSettings = null)
        {
            _media = media ?? throw new ArgumentNullException(nameof(media));
            _openSettings = openSettings;
        }

        public bool IsOpen => _host != null && _host.IsOpen && !_hiding;
        public bool IsPinned => _pinned;

        public void ToggleNear(MediaTaskbarWindow.RECT anchorScreenRect, MediaFlyoutOpenMode openMode = MediaFlyoutOpenMode.Compact)
        {
            if (IsOpen)
            {
                Hide();
                return;
            }

            // 浮窗開啟時再點工作列按鈕：mouse-down 會先觸發外部點擊收起，mouse-up 的 ToggleNear
            // 直接承接該次收起而不再重開
            if (_host != null && (_host.IsClosing || _host.WasRecentlyLightDismissed(350)))
            {
                return;
            }

            // 每次開啟音樂浮窗預設直接呈現同步歌詞（原歌詞浮窗內容完整整合於此）
            _activeTab = 0;
            ShowNear(anchorScreenRect);
        }

        public void ShowNear(MediaTaskbarWindow.RECT anchorScreenRect)
        {
            _lastAnchor = anchorScreenRect;
            _hiding = false;
            _hideGen++;
            EnsureBuilt();
            FluentStyle.RefreshThemeFromSystem();
            RefreshTheme();
            ApplyActiveTabVisuals();
            // 開啟時按需載入高清本機封面並請求 MusicBee 同步最新「正在播放」清單與狀態
            _media.SetFlyoutVisible(true);
            _media.RequestQueueSync();
            RefreshMetadataAndLists(force: true);
            RefreshProgressAndActiveLyric();
            PositionAndShow(playEntrance: true);
            _progressTimer?.Start();
        }

        public void Hide()
        {
            _progressTimer?.Stop();
            _hiding = false;
            _media.SetFlyoutVisible(false);
            int gen = ++_hideGen;
            if (_host == null || !_host.IsOpen)
            {
                ReleaseHeavyVisualsOnHide();
                return;
            }
            _host.Hide(animate: true, onHidden: () =>
            {
                if (gen != _hideGen || IsOpen) return;
                ReleaseHeavyVisualsOnHide();
                SystemInfo.TrimMemory();
            });
        }

        /// <summary>浮窗隱藏後立即釋放解碼後的大尺寸專輯封面位圖與大量播放清單 WinUI 節點，降低背景常駐記憶體。</summary>
        private void ReleaseHeavyVisualsOnHide()
        {
            _coverLoadGen++;
            if (_coverImg != null) _coverImg.Source = null;
            if (_coverGlyph != null) _coverGlyph.Visibility = Visibility.Visible;
            _drawnCoverKey = "";
            if (_queuePanel != null && _queuePanel.Children.Count > 0)
            {
                _queuePanel.Children.Clear();
                _queueRows.Clear();
                _drawnQueueVersion = -1;
                _drawnQueueIndex = -2;
            }
        }

        public void Dispose()
        {
            _progressTimer?.Stop();
            _progressTimer = null;
            _media.SetFlyoutVisible(false);
            ReleaseHeavyVisualsOnHide();
            _media.SnapshotChanged -= OnMediaEvent;
            _media.LyricsChanged -= OnLyricsEvent;
            FluentStyle.ThemeChanged -= OnFluentThemeChanged;
            if (_uiSettings != null)
            {
                try { _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged; } catch { }
                _uiSettings = null;
            }
            _host?.Dispose();
            _host = null;
        }

        public void RefreshTheme()
        {
            if (_root == null) return;
            bool light = FluentStyle.IsLight;
            _root.RequestedTheme = light ? ElementTheme.Light : ElementTheme.Dark;
            FluentStyle.ApplyAccentResources(_root.Resources);
            ApplySurfaceLayer(_host != null && _host.HasMaterial);
            _host?.ApplyThemeToFrame(light);

            if (_coverBox != null)
            {
                _coverBox.Background = FluentStyle.SubtleHoverBrush();
                _coverBox.BorderBrush = FluentStyle.StartMenuCardStroke();
            }
            if (_coverGlyph != null) _coverGlyph.Foreground = FluentStyle.TertiaryText();
            if (_titleText != null) _titleText.Foreground = FluentStyle.PrimaryText();
            if (_artistText != null) _artistText.Foreground = FluentStyle.SecondaryText();
            if (_sourceIcon != null) _sourceIcon.Foreground = FluentStyle.TertiaryText();
            if (_sourceCaption != null) _sourceCaption.Foreground = FluentStyle.SecondaryText();
            if (_sourceChevron != null) _sourceChevron.Foreground = FluentStyle.TertiaryText();
            if (_posText != null) _posText.Foreground = FluentStyle.SecondaryText();
            if (_durText != null) _durText.Foreground = FluentStyle.SecondaryText();
            if (_queueHeaderText != null) _queueHeaderText.Foreground = FluentStyle.TertiaryText();

            if (_tabBarBg != null)
            {
                _tabBarBg.Background = FluentStyle.SubtleHoverBrush();
                _tabBarBg.BorderBrush = FluentStyle.DividerBrush();
            }

            if (_lyricOriginBadge != null)
            {
                _lyricOriginBadge.Background = FluentStyle.SubtleHoverBrush();
                _lyricOriginBadge.BorderBrush = FluentStyle.DividerBrush();
            }
            if (_lyricOriginText != null) _lyricOriginText.Foreground = FluentStyle.TertiaryText();
            if (_offsetResetText != null) _offsetResetText.Foreground = FluentStyle.SecondaryText();

            if (_sourceBtn != null)
            {
                FluentStyle.StyleButton(_sourceBtn, ButtonLook.Subtle);
                _sourceBtn.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
            }
            if (_settingsBtn != null)
            {
                FluentStyle.StyleButton(_settingsBtn, ButtonLook.Subtle);
                _settingsBtn.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
            }
            if (_closeBtn != null)
            {
                FluentStyle.StyleButton(_closeBtn, ButtonLook.Subtle);
                _closeBtn.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
            }
            if (_prevBtn != null) FluentStyle.StyleButton(_prevBtn, ButtonLook.Subtle);
            if (_nextBtn != null) FluentStyle.StyleButton(_nextBtn, ButtonLook.Subtle);
            if (_tabLyricsBtn != null) FluentStyle.StyleButton(_tabLyricsBtn, ButtonLook.Subtle);
            if (_tabQueueBtn != null) FluentStyle.StyleButton(_tabQueueBtn, ButtonLook.Subtle);
            if (_offsetMinusBtn != null) FluentStyle.StyleButton(_offsetMinusBtn, ButtonLook.Subtle);
            if (_offsetResetBtn != null) FluentStyle.StyleButton(_offsetResetBtn, ButtonLook.Subtle);
            if (_offsetPlusBtn != null) FluentStyle.StyleButton(_offsetPlusBtn, ButtonLook.Subtle);
            if (_refreshLyricsBtn != null) FluentStyle.StyleButton(_refreshLyricsBtn, ButtonLook.Subtle);
            if (_refreshQueueBtn != null) FluentStyle.StyleButton(_refreshQueueBtn, ButtonLook.Subtle);

            StylePlayButton();
            StyleSeekSlider();
            UpdatePinVisual();
            ApplyActiveTabVisuals();

            _drawnLyricsKey = "";
            _drawnQueueVersion = -1;
            if (IsOpen)
            {
                RefreshMetadataAndLists(force: true);
                RefreshProgressAndActiveLyric();
            }
        }

        private void EnsureBuilt()
        {
            if (_host != null) return;

            WinUi.EnsureStarted();
            FluentStyle.RefreshThemeFromSystem();
            _uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            _root = new WUXC.Grid
            {
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
                RequestedTheme = FluentStyle.IsLight ? ElementTheme.Light : ElementTheme.Dark,
            };
            FluentStyle.ApplyAccentResources(_root.Resources);
            _root.ActualThemeChanged += (s, e) => ApplySurfaceLayer(_host != null && _host.HasMaterial);

            // ==================== Row 0: 純淨無遮擋大尺寸高清專輯封面（336×336 DIP） ====================
            _coverImg = new WUXC.Image
            {
                Stretch = WUXM.Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            _coverGlyph = new WUXC.FontIcon
            {
                Glyph = "\uE8D6",
                FontFamily = FluentStyle.IconFont,
                FontSize = 64,
                Foreground = FluentStyle.TertiaryText(),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            _coverBox = new WUXC.Border
            {
                Width = DefaultCoverSizeDip,
                Height = DefaultCoverSizeDip,
                CornerRadius = new CornerRadius(FluentStyle.FlyoutCardRadius),
                Background = FluentStyle.SubtleHoverBrush(),
                BorderBrush = FluentStyle.StartMenuCardStroke(),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(CoverInsetDip, CoverInsetDip, CoverInsetDip, 0),
                Child = new WUXC.Grid { Children = { _coverGlyph, _coverImg } },
            };
            _coverBox.PointerPressed += OnDragAreaPointerPressed;

            // ==================== Row 1: 曲名 + 歌手（完整寬度，來源切換移至底部頁尾列） ====================
            _titleText = new WUXC.TextBlock
            {
                Text = Loc.T("media.idle"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                LineHeight = 20,
                Foreground = FluentStyle.PrimaryText(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };

            _artistText = new WUXC.TextBlock
            {
                Text = "",
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                LineHeight = 16,
                Foreground = FluentStyle.SecondaryText(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var metaStack = new WUXC.StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(14, 10, 14, 0),
                Background = new WUXM.SolidColorBrush(Colors.Transparent),
                Children = { _titleText, _artistText },
            };
            metaStack.PointerPressed += OnDragAreaPointerPressed;

            // ==================== Row 2: 進度列（0:00 | Slider | 3:45） ====================
            _posText = new WUXC.TextBlock
            {
                Text = "0:00",
                FontSize = 11.5,
                Foreground = FluentStyle.SecondaryText(),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            SetTabular(_posText);

            _durText = new WUXC.TextBlock
            {
                Text = "0:00",
                FontSize = 11.5,
                Foreground = FluentStyle.SecondaryText(),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            SetTabular(_durText);

            _seekSlider = new WUXC.Slider
            {
                Minimum = 0,
                Maximum = 1000,
                Value = 0,
                Height = 20,
                MinHeight = 20,
                VerticalAlignment = VerticalAlignment.Center,
                IsThumbToolTipEnabled = false,
            };
            StyleSeekSlider();
            _seekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) => { _seeking = true; }), handledEventsToo: true);
            _seekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, e) => CommitSliderSeek()), handledEventsToo: true);
            _seekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((s, e) => CommitSliderSeek()), handledEventsToo: true);
            _seekSlider.ValueChanged += (s, e) =>
            {
                if (_seeking) _posText.Text = FormatTime((long)e.NewValue);
            };

            var progressRow = new WUXC.Grid
            {
                Height = 20,
                ColumnSpacing = 8,
                Margin = new Thickness(14, 8, 14, 0),
            };
            progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            WUXC.Grid.SetColumn(_posText, 0);
            WUXC.Grid.SetColumn(_seekSlider, 1);
            WUXC.Grid.SetColumn(_durText, 2);
            progressRow.Children.Add(_posText);
            progressRow.Children.Add(_seekSlider);
            progressRow.Children.Add(_durText);

            // ==================== Row 3: 置中播放控制列 ====================
            _prevBtn = MakeSizedIconButton(FluentStyle.Icon("\uE892", 15), 38, 36, () => _media.PreviousTrack());
            _playIcon = FluentStyle.Icon("\uE768", 16);
            _playBtn = new WUXC.Button
            {
                Content = _playIcon,
                Width = 48,
                Height = 36,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
            };
            _playBtn.Click += (s, e) => _media.TogglePlayPause();
            StylePlayButton();
            _nextBtn = MakeSizedIconButton(FluentStyle.Icon("\uE893", 15), 38, 36, () => _media.NextTrack());

            var controlsRow = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Height = 36,
                Spacing = 12,
                Margin = new Thickness(0, 6, 0, 10),
                Children = { _prevBtn, _playBtn, _nextBtn },
            };

            // ==================== Row 4: 內嵌頁籤列（同步歌詞 ｜ 正在播放清單） ====================
            _tabLyricsIcon = FluentStyle.Icon("\uE8D2", 13);
            _tabLyricsLabel = new WUXC.TextBlock
            {
                Text = Loc.T("media.flyout.tab.lyrics"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var tabLyricsContent = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _tabLyricsIcon, _tabLyricsLabel },
            };
            _tabLyricsPill = new WUXC.Border
            {
                CornerRadius = new CornerRadius(5),
                IsHitTestVisible = false,
            };
            _tabLyricsBtn = new WUXC.Button
            {
                Content = tabLyricsContent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
            };
            FluentStyle.StyleButton(_tabLyricsBtn, ButtonLook.Subtle);
            _tabLyricsBtn.Click += (s, e) => SwitchTab(0);
            var tabLyricsHost = new WUXC.Grid { Children = { _tabLyricsPill, _tabLyricsBtn } };

            _tabQueueIcon = FluentStyle.Icon("\uE90B", 13);
            _tabQueueLabel = new WUXC.TextBlock
            {
                Text = Loc.T("media.flyout.tab.playlist"),
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var tabQueueContent = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _tabQueueIcon, _tabQueueLabel },
            };
            _tabQueuePill = new WUXC.Border
            {
                CornerRadius = new CornerRadius(5),
                IsHitTestVisible = false,
            };
            _tabQueueBtn = new WUXC.Button
            {
                Content = tabQueueContent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
            };
            FluentStyle.StyleButton(_tabQueueBtn, ButtonLook.Subtle);
            _tabQueueBtn.Click += (s, e) => SwitchTab(1);
            var tabQueueHost = new WUXC.Grid { Children = { _tabQueuePill, _tabQueueBtn } };

            var tabGrid = new WUXC.Grid { ColumnSpacing = 4 };
            tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            WUXC.Grid.SetColumn(tabLyricsHost, 0);
            WUXC.Grid.SetColumn(tabQueueHost, 1);
            tabGrid.Children.Add(tabLyricsHost);
            tabGrid.Children.Add(tabQueueHost);

            _tabBarBg = new WUXC.Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(3),
                Margin = new Thickness(8, 0, 8, 4),
                Background = FluentStyle.SubtleHoverBrush(),
                BorderBrush = FluentStyle.DividerBrush(),
                BorderThickness = new Thickness(1),
                Child = tabGrid,
            };

            // ==================== Row 5: 常駐內容區（同步歌詞 / 正在播放清單） ====================
            // --- 同步歌詞面板 ---
            _lyricOriginText = new WUXC.TextBlock
            {
                Text = "",
                FontSize = 11,
                Foreground = FluentStyle.TertiaryText(),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _lyricOriginBadge = new WUXC.Border
            {
                Background = FluentStyle.SubtleHoverBrush(),
                BorderBrush = FluentStyle.DividerBrush(),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
                Child = _lyricOriginText,
            };

            _offsetMinusBtn = MakeToolButton("−100", Loc.T("media.flyout.lyrics.offset-minus"), () =>
            {
                _media.AdjustLyricsOffset(-100);
                UpdateLyricsToolbar();
            });
            _offsetResetText = new WUXC.TextBlock
            {
                Text = "0ms",
                FontSize = 11.5,
                Foreground = FluentStyle.SecondaryText(),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };
            SetTabular(_offsetResetText);
            _offsetResetBtn = new WUXC.Button
            {
                Content = _offsetResetText,
                Height = 24,
                MinWidth = 48,
                Padding = new Thickness(4, 0, 4, 0),
                CornerRadius = new CornerRadius(4),
            };
            FluentStyle.StyleButton(_offsetResetBtn, ButtonLook.Subtle);
            ToolTipService.SetToolTip(_offsetResetBtn, Loc.T("media.flyout.lyrics.offset-reset"));
            _offsetResetBtn.Click += (s, e) =>
            {
                _media.AdjustLyricsOffset(0, reset: true);
                UpdateLyricsToolbar();
            };
            _offsetPlusBtn = MakeToolButton("+100", Loc.T("media.flyout.lyrics.offset-plus"), () =>
            {
                _media.AdjustLyricsOffset(+100);
                UpdateLyricsToolbar();
            });
            _refreshLyricsBtn = new WUXC.Button
            {
                Content = FluentStyle.Icon("\uE72C", 12),
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
            };
            FluentStyle.StyleButton(_refreshLyricsBtn, ButtonLook.Subtle);
            ToolTipService.SetToolTip(_refreshLyricsBtn, Loc.T("media.flyout.lyrics.refresh"));
            _refreshLyricsBtn.Click += (s, e) => _media.ForceRefreshLyrics();

            var lyricsToolRight = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _offsetMinusBtn, _offsetResetBtn, _offsetPlusBtn, _refreshLyricsBtn },
            };

            var lyricsToolbar = new WUXC.Grid
            {
                Height = 28,
                Margin = new Thickness(10, 0, 10, 2),
            };
            lyricsToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            lyricsToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            WUXC.Grid.SetColumn(_lyricOriginBadge, 0);
            WUXC.Grid.SetColumn(lyricsToolRight, 1);
            lyricsToolbar.Children.Add(_lyricOriginBadge);
            lyricsToolbar.Children.Add(lyricsToolRight);

            _lyricsPanel = new WUXC.StackPanel { Spacing = 2, Padding = new Thickness(6, 2, 6, 8) };
            _lyricsScroller = new WUXC.ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _lyricsPanel,
            };

            _lyricsView = new WUXC.Grid();
            _lyricsView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
            _lyricsView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            WUXC.Grid.SetRow(lyricsToolbar, 0);
            WUXC.Grid.SetRow(_lyricsScroller, 1);
            _lyricsView.Children.Add(lyricsToolbar);
            _lyricsView.Children.Add(_lyricsScroller);

            // --- 正在播放清單面板 ---
            _queueHeaderText = new WUXC.TextBlock
            {
                Text = Loc.T("media.flyout.tab.playlist"),
                FontSize = 11.5,
                Foreground = FluentStyle.TertiaryText(),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _refreshQueueBtn = new WUXC.Button
            {
                Content = FluentStyle.Icon("\uE72C", 12),
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            FluentStyle.StyleButton(_refreshQueueBtn, ButtonLook.Subtle);
            _refreshQueueBtn.Click += (s, e) =>
            {
                _pendingQueueScroll = true;
                _media.RequestQueueSync();
            };

            var queueToolbar = new WUXC.Grid
            {
                Height = 28,
                Margin = new Thickness(10, 0, 10, 2),
            };
            queueToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            queueToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            WUXC.Grid.SetColumn(_queueHeaderText, 0);
            WUXC.Grid.SetColumn(_refreshQueueBtn, 1);
            queueToolbar.Children.Add(_queueHeaderText);
            queueToolbar.Children.Add(_refreshQueueBtn);

            _queuePanel = new WUXC.StackPanel { Spacing = 1, Padding = new Thickness(6, 2, 6, 8) };
            _queueScroller = new WUXC.ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _queuePanel,
            };

            _queueView = new WUXC.Grid { Visibility = Visibility.Collapsed };
            _queueView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
            _queueView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            WUXC.Grid.SetRow(queueToolbar, 0);
            WUXC.Grid.SetRow(_queueScroller, 1);
            _queueView.Children.Add(queueToolbar);
            _queueView.Children.Add(_queueScroller);

            var panelHost = new WUXC.Grid { Children = { _lyricsView, _queueView } };

            // 將分頁條與歌詞／清單整合放進開始選單式圓角分區卡片
            var drawerInner = new WUXC.Grid();
            drawerInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            drawerInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            WUXC.Grid.SetRow(_tabBarBg, 0);
            WUXC.Grid.SetRow(panelHost, 1);
            drawerInner.Children.Add(_tabBarBg);
            drawerInner.Children.Add(panelHost);

            _drawerCard = FluentStyle.CreateFlyoutSectionCard(drawerInner, new Thickness(0, 8, 0, 4), painted: false);
            _drawerCard.Margin = new Thickness(12, 0, 12, 10);

            // ==================== Row 5: 開始選單微暗頁尾操作列（44 DIP） ====================
            _sourceIcon = FluentStyle.Icon("\uE8D6", 13);
            _sourceIcon.Foreground = FluentStyle.TertiaryText();
            _sourceIcon.VerticalAlignment = VerticalAlignment.Center;

            _sourceCaption = new WUXC.TextBlock
            {
                Text = "Media",
                FontSize = FluentStyle.SecondarySize,
                FontWeight = FontWeights.Normal,
                Foreground = FluentStyle.SecondaryText(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _sourceChevron = new WUXC.FontIcon
            {
                Glyph = "\uE70D",
                FontFamily = FluentStyle.IconFont,
                FontSize = 8,
                Foreground = FluentStyle.TertiaryText(),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 1, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            var sourceRow = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _sourceIcon, _sourceCaption, _sourceChevron },
            };
            _sourceBtn = new WUXC.Button
            {
                Content = sourceRow,
                Height = 32,
                MinHeight = 32,
                MinWidth = 0,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            FluentStyle.StyleButton(_sourceBtn, ButtonLook.Subtle);
            _sourceBtn.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
            ToolTipService.SetToolTip(_sourceBtn, Loc.T("media.flyout.source.tooltip"));
            _sourceBtn.Click += OnSourceButtonClick;

            _pinBtn = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE718",
                Loc.T("detail.window.pin.tooltip"),
                () =>
                {
                    _pinned = !_pinned;
                    _host?.SetPinned(_pinned);
                    UpdatePinVisual();
                },
                out _pinIcon);

            _settingsBtn = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE713",
                Loc.T("detail.window.settings.tooltip"),
                OnOpenSettingsClicked,
                out _settingsIcon);

            _closeBtn = FluentStyle.MakeFlyoutFooterIconButton(
                "\uE711",
                Loc.T("detail.window.close.tooltip"),
                () =>
                {
                    _pinned = false;
                    _host?.SetPinned(false);
                    UpdatePinVisual();
                    Hide();
                },
                out _closeIcon);
            _closeBtn.Visibility = Visibility.Collapsed;

            var footerRight = new WUXC.StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
            };
            footerRight.Children.Add(_pinBtn);
            if (_openSettings != null)
            {
                footerRight.Children.Add(_settingsBtn);
            }
            footerRight.Children.Add(_closeBtn);

            _footerBar = FluentStyle.CreateFlyoutFooterBar(_sourceBtn, footerRight, painted: false);
            _footerBar.PointerPressed += OnDragAreaPointerPressed;
            UpdatePinVisual();

            // ==================== 總佈局 Grid ====================
            _layoutGrid = new WUXC.Grid();
            _layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Cover
            _layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Title/Artist
            _layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Progress
            _layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 3: Controls
            _layoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 4: Lyrics/Queue Card
            _layoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(FluentStyle.FlyoutFooterHeight) }); // 5: Start Menu Footer

            WUXC.Grid.SetRow(_coverBox, 0);
            WUXC.Grid.SetRow(metaStack, 1);
            WUXC.Grid.SetRow(progressRow, 2);
            WUXC.Grid.SetRow(controlsRow, 3);
            WUXC.Grid.SetRow(_drawerCard, 4);
            WUXC.Grid.SetRow(_footerBar, 5);

            _layoutGrid.Children.Add(_coverBox);
            _layoutGrid.Children.Add(metaStack);
            _layoutGrid.Children.Add(progressRow);
            _layoutGrid.Children.Add(controlsRow);
            _layoutGrid.Children.Add(_drawerCard);
            _layoutGrid.Children.Add(_footerBar);

            _contentShell = new WUXC.Grid
            {
                RenderTransform = new TranslateTransform(),
                Children = { _layoutGrid },
            };
            _root.Children.Add(_contentShell);

            // Top Z-order 1 px neutral rounded hairline border matching Start Menu & DetailWindowUi.
            _frameOverlay = FluentStyle.CreateFlyoutFrameOverlay();
            _root.Children.Add(_frameOverlay);

            _host = new DetailWindowHost();
            _host.EnsureCreated(_root);
            ApplySurfaceLayer(_host.HasMaterial);
            _host.MaterialChanged += painted => ApplySurfaceLayer(painted);
            _host.Dismissed += () => Hide();

            _media.SnapshotChanged += OnMediaEvent;
            _media.LyricsChanged += OnLyricsEvent;
            FluentStyle.ThemeChanged += OnFluentThemeChanged;
            try
            {
                _uiSettings = new UISettings();
                _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;
            }
            catch { }

            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _progressTimer.Tick += (s, e) => RefreshProgressAndActiveLyric();

            ApplyActiveTabVisuals();
        }

        private void OnMediaEvent(MediaSnapshot _) => EnqueueUiRefresh();
        private void OnLyricsEvent(LyricsState _) => EnqueueUiRefresh();

        private void EnqueueUiRefresh()
        {
            if (_uiQueue == null || !IsOpen) return;
            if (Interlocked.Exchange(ref _uiRefreshQueued, 1) != 0) return;
            _uiQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _uiRefreshQueued, 0);
                if (!IsOpen) return;
                RefreshMetadataAndLists(force: false);
                RefreshProgressAndActiveLyric();
            });
        }

        private void SwitchTab(int tab)
        {
            if (_activeTab == tab) return;
            _activeTab = tab;
            ApplyActiveTabVisuals();
            if (tab == 1)
            {
                _pendingQueueScroll = true;
                _media.RequestQueueSync();
            }
            if (IsOpen)
            {
                RefreshMetadataAndLists(force: false);
                RefreshProgressAndActiveLyric();
                if (tab == 0 && _drawnActiveLine >= 0 && _drawnActiveLine < _lyricRows.Count)
                {
                    ScrollRowToCenter(_lyricsScroller, _lyricsPanel, _lyricRows[_drawnActiveLine].Btn);
                }
            }
        }

        private void ApplyActiveTabVisuals()
        {
            bool lyrOn = _activeTab == 0;
            bool qOn = _activeTab == 1;
            var activeFill = FluentStyle.CardFill();
            var transparent = new WUXM.SolidColorBrush(Colors.Transparent);

            if (_lyricsView != null) _lyricsView.Visibility = lyrOn ? Visibility.Visible : Visibility.Collapsed;
            if (_queueView != null) _queueView.Visibility = qOn ? Visibility.Visible : Visibility.Collapsed;

            if (_tabLyricsPill != null) _tabLyricsPill.Background = lyrOn ? activeFill : transparent;
            if (_tabLyricsIcon != null) _tabLyricsIcon.Foreground = lyrOn ? FluentStyle.Accent() : FluentStyle.SecondaryText();
            if (_tabLyricsLabel != null)
            {
                _tabLyricsLabel.Foreground = lyrOn ? FluentStyle.PrimaryText() : FluentStyle.SecondaryText();
                _tabLyricsLabel.FontWeight = lyrOn ? FontWeights.SemiBold : FontWeights.Normal;
            }

            if (_tabQueuePill != null) _tabQueuePill.Background = qOn ? activeFill : transparent;
            if (_tabQueueIcon != null) _tabQueueIcon.Foreground = qOn ? FluentStyle.Accent() : FluentStyle.SecondaryText();
            if (_tabQueueLabel != null)
            {
                _tabQueueLabel.Foreground = qOn ? FluentStyle.PrimaryText() : FluentStyle.SecondaryText();
                _tabQueueLabel.FontWeight = qOn ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        private void CommitSliderSeek()
        {
            if (!_seeking) return;
            _seeking = false;
            _seekLockUntilTick = Environment.TickCount64 + 350;
            long targetMs = (long)_seekSlider.Value;
            _posText.Text = FormatTime(targetMs);
            _media.SeekTo(targetMs);
        }

        private void PositionAndShow(bool playEntrance)
        {
            if (_host == null) return;
            double scale = 1.0;
            int midX = (_lastAnchor.Left + _lastAnchor.Right) / 2;
            int midY = (_lastAnchor.Top + _lastAnchor.Bottom) / 2;
            try
            {
                if (DisplayInterop.TryGetDpiAtPoint(midX, midY, out uint dx) && dx > 0)
                    scale = dx / 96.0;
            }
            catch { }
            _currentScale = scale;

            int marginPx = (int)Math.Round(EdgeMarginDip * scale);
            var pt = new WindowInterop.POINT { x = midX, y = midY };
            IntPtr mon = WindowInterop.MonitorFromPoint(pt, WindowInterop.MONITOR_DEFAULTTONEAREST);
            var mi = new WindowInterop.MONITORINFO { cbSize = (uint)Marshal.SizeOf<WindowInterop.MONITORINFO>() };
            bool hasWork = mon != IntPtr.Zero && WindowInterop.GetMonitorInfoW(mon, ref mi);

            // 依工作區可用高度自適應調整封面與視窗總高（1080p/1440p 完整顯示 336×336 大封面 + 歌詞區）
            int targetHeightDip = DefaultFlyoutHeightDip;
            int coverDip = DefaultCoverSizeDip;
            if (hasWork)
            {
                double workHDip = (mi.rcWork.bottom - mi.rcWork.top) / scale;
                double maxFlyoutHDip = Math.Max(420, workHDip - EdgeMarginDip * 2);
                if (targetHeightDip > maxFlyoutHDip)
                {
                    targetHeightDip = (int)Math.Floor(maxFlyoutHDip);
                    // 保留底部歌詞／清單卡片 + 曲目控制列 + 44 DIP 頁尾列空間，平順縮放封面高度
                    int availCover = targetHeightDip - 386;
                    coverDip = Math.Clamp(availCover, MinCoverSizeDip, DefaultCoverSizeDip);
                }
            }

            if (_coverBox != null && _currentCoverSizeDip != coverDip)
            {
                _currentCoverSizeDip = coverDip;
                _coverBox.Width = DefaultCoverSizeDip;
                _coverBox.Height = coverDip;
            }

            int wPx = (int)Math.Round(FlyoutWidthDip * scale);
            int hPx = (int)Math.Round(targetHeightDip * scale);
            int left = midX - wPx / 2;
            int top;

            FlyoutSlideEdge slideEdge = FlyoutSlideEdge.Bottom;
            if (hasWork)
            {
                int minLeft = mi.rcWork.left + marginPx;
                int maxLeft = Math.Max(minLeft, mi.rcWork.right - wPx - marginPx);
                left = Math.Clamp(left, minLeft, maxLeft);

                top = mi.rcWork.bottom - marginPx - hPx;
                int minTop = mi.rcWork.top + marginPx;
                int maxTop = Math.Max(minTop, mi.rcWork.bottom - hPx - marginPx);
                top = Math.Clamp(top, minTop, maxTop);

                if (midY <= mi.rcWork.top) slideEdge = FlyoutSlideEdge.Top;
                else if (midX <= mi.rcWork.left) slideEdge = FlyoutSlideEdge.Left;
                else if (midX >= mi.rcWork.right) slideEdge = FlyoutSlideEdge.Right;
            }
            else
            {
                left = Math.Max(marginPx, left);
                top = Math.Max(marginPx, _lastAnchor.Top - hPx - marginPx);
            }

            _host.Show(left, top, wPx, hPx, slideEdge);
            if (playEntrance) PlayEntrance();
        }

        private void PlayEntrance()
        {
            if (_contentShell == null) return;
            _contentShell.Opacity = 1;
            if (_contentShell.RenderTransform is TranslateTransform translate)
                translate.Y = 0;
        }

        private void ApplySurfaceLayer(bool painted)
        {
            if (_root == null) return;
            bool light = _root.RequestedTheme == ElementTheme.Light
                || (_root.RequestedTheme == ElementTheme.Default && FluentStyle.IsLight);

            if (_frameOverlay != null)
            {
                _frameOverlay.BorderBrush = FluentStyle.StartMenuFrameBorder();
            }
            if (_drawerCard != null)
            {
                _drawerCard.Background = FluentStyle.StartMenuCardFill(painted);
                _drawerCard.BorderBrush = FluentStyle.StartMenuCardStroke();
            }
            if (_footerBar != null)
            {
                _footerBar.Background = FluentStyle.StartMenuFooterFill(painted);
                _footerBar.BorderBrush = FluentStyle.StartMenuFooterDivider();
            }

            if (_surfaceLayer != null && _surfaceLayerPainted == painted && _surfaceLayerLight == light)
                return;

            WUXC.Border layer = FluentStyle.CreateFlyoutFallbackLayer(light, painted);

            int idx = 0;
            if (_surfaceLayer != null)
            {
                int existing = _root.Children.IndexOf(_surfaceLayer);
                if (existing >= 0)
                {
                    idx = existing;
                    _root.Children.RemoveAt(existing);
                }
            }
            _root.Children.Insert(idx, layer);
            _surfaceLayer = layer;
            _surfaceLayerPainted = painted;
            _surfaceLayerLight = light;
        }

        private void OnDragAreaPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_pinned || _host == null) return;
            try
            {
                var pt = e.GetCurrentPoint(null);
                if (!pt.Properties.IsLeftButtonPressed) return;
                if (FluentStyle.IsInteractiveControl(e.OriginalSource as DependencyObject, sender as DependencyObject)) return;
                e.Handled = true;
                _host.BeginDragMove();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("media-drag-press", "發起釘選媒體浮窗拖動失敗", ex);
            }
        }

        private void OnOpenSettingsClicked()
        {
            try
            {
                if (!_pinned) Hide();
                _openSettings?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn("從媒體浮窗開啟設定失敗", ex);
            }
        }

        private void OnFluentThemeChanged()
        {
            if (_root == null) return;
            RefreshTheme();
        }

        private void OnSystemColorValuesChanged(UISettings sender, object args)
        {
            _uiQueue?.TryEnqueue(() =>
            {
                if (FluentStyle.RefreshThemeFromSystem())
                    RefreshTheme();
            });
        }

        private void UpdatePinVisual()
        {
            if (_pinBtn == null || _pinIcon == null) return;
            _pinIcon.Glyph = _pinned ? "\uE77A" : "\uE718";
            _pinIcon.Foreground = _pinned
                ? FluentStyle.Accent()
                : FluentStyle.PrimaryText();
            FluentStyle.StyleButton(_pinBtn, ButtonLook.Subtle);
            _pinBtn.CornerRadius = new CornerRadius(FluentStyle.MiniRadius);
            _pinBtn.Background = _pinned
                ? FluentStyle.StartMenuPinActiveFill()
                : new WUXM.SolidColorBrush(Colors.Transparent);
            ToolTipService.SetToolTip(_pinBtn, Loc.T(_pinned ? "detail.window.unpin.tooltip" : "detail.window.pin.tooltip"));

            if (_closeBtn != null)
            {
                _closeBtn.Visibility = _pinned ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void StylePlayButton()
        {
            if (_playBtn == null || _playIcon == null) return;
            var iconFg = new WUXM.SolidColorBrush(FluentStyle.AccentIconContrast());
            _playIcon.Foreground = iconFg;
            _playBtn.Background = FluentStyle.Accent();
            _playBtn.Foreground = iconFg;
            _playBtn.Resources["ButtonBackground"] = FluentStyle.Accent();
            _playBtn.Resources["ButtonBackgroundPointerOver"] = FluentStyle.AccentWithOpacity(0.90);
            _playBtn.Resources["ButtonBackgroundPressed"] = FluentStyle.AccentWithOpacity(0.80);
            _playBtn.Resources["ButtonForeground"] = iconFg;
            _playBtn.Resources["ButtonForegroundPointerOver"] = iconFg;
            _playBtn.Resources["ButtonForegroundPressed"] = iconFg;
            _playBtn.Resources["ControlCornerRadius"] = new CornerRadius(6);
        }

        private void StyleSeekSlider()
        {
            if (_seekSlider == null) return;
            bool light = FluentStyle.IsLight;
            var accent = FluentStyle.Accent();
            var trackBg = FluentStyle.TertiaryText();
            var thumbOuter = new WUXM.SolidColorBrush(light
                ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xFF, 0x45, 0x45, 0x45));

            var res = _seekSlider.Resources;
            res["SliderTrackValueFill"] = accent;
            res["SliderTrackValueFillPointerOver"] = accent;
            res["SliderTrackValueFillPressed"] = accent;
            res["SliderTrackFill"] = trackBg;
            res["SliderTrackFillPointerOver"] = trackBg;
            res["SliderTrackFillPressed"] = trackBg;
            res["SliderThumbBackground"] = accent;
            res["SliderThumbBackgroundPointerOver"] = accent;
            res["SliderThumbBackgroundPressed"] = accent;
            res["SliderThumbBorderBrush"] = thumbOuter;
            res["SliderThumbBorderBrushPointerOver"] = thumbOuter;
            res["SliderThumbBorderBrushPressed"] = thumbOuter;
            res["SliderTrackThemeHeight"] = 4.0;
            res["SliderHorizontalThumbWidth"] = 16.0;
            res["SliderHorizontalThumbHeight"] = 16.0;
            res["ControlCornerRadius"] = new CornerRadius(2);
        }

        private void OnSourceButtonClick(object sender, RoutedEventArgs e)
        {
            var snap = _media.LatestSnapshot ?? MediaSnapshot.Empty;
            var sessions = snap.AvailableSessions;
            if (sessions == null || sessions.Count == 0) return;

            var flyout = new WUXC.MenuFlyout();
            var autoItem = new WUXC.ToggleMenuFlyoutItem
            {
                Text = Loc.T("media.flyout.source.auto"),
                IsChecked = !snap.IsSessionPinned,
            };
            autoItem.Click += (s, args) =>
            {
                _media.SelectSession(null);
                RefreshMetadataAndLists(force: true);
            };
            flyout.Items.Add(autoItem);
            flyout.Items.Add(new WUXC.MenuFlyoutSeparator());

            string activeId = snap.SessionId ?? "";
            foreach (var sess in sessions)
            {
                string capturedId = sess.Id;
                string label = sess.IsPlaying ? $"▶ {sess.DisplayName}" : sess.DisplayName;
                var item = new WUXC.ToggleMenuFlyoutItem
                {
                    Text = label,
                    IsChecked = snap.IsSessionPinned && string.Equals(activeId, capturedId, StringComparison.OrdinalIgnoreCase),
                };
                item.Click += (s, args) =>
                {
                    _media.SelectSession(capturedId);
                    RefreshMetadataAndLists(force: true);
                };
                flyout.Items.Add(item);
            }

            flyout.ShowAt(_sourceBtn);
        }

        private void UpdateLyricsToolbar()
        {
            if (_offsetResetText != null)
            {
                int off = _media.LyricsOffsetMs;
                _offsetResetText.Text = off == 0 ? "0ms" : $"{off:+#;-#;0}ms";
            }

            var lyrics = _media.LatestLyrics ?? LyricsState.Empty;
            if (_lyricOriginBadge != null && _lyricOriginText != null)
            {
                string originKey = lyrics.Origin switch
                {
                    LyricsOrigin.SidecarLrc => "media.lyrics.origin.lrc",
                    LyricsOrigin.EmbeddedTag => "media.lyrics.origin.embedded",
                    LyricsOrigin.MusicBee => "media.lyrics.origin.musicbee",
                    LyricsOrigin.DiskCache => "media.lyrics.origin.cache",
                    LyricsOrigin.Lrclib => "media.lyrics.origin.lrclib",
                    _ => "",
                };
                if (!string.IsNullOrEmpty(originKey))
                {
                    _lyricOriginText.Text = Loc.T(originKey);
                    _lyricOriginBadge.Visibility = Visibility.Visible;
                }
                else
                {
                    _lyricOriginBadge.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void RefreshProgressAndActiveLyric()
        {
            if (_root == null) return;
            var snap = _media.LatestSnapshot ?? MediaSnapshot.Empty;

            long pos = snap.GetEstimatedPositionMs();
            long dur = Math.Max(1, snap.DurationMs);
            if (!_seeking && Environment.TickCount64 >= _seekLockUntilTick)
            {
                _seekSlider.Maximum = dur;
                _seekSlider.Value = Math.Clamp(pos, 0, dur);
                _posText.Text = FormatTime(pos);
            }
            _durText.Text = FormatTime(snap.DurationMs);

            if (_lyricRows.Count > 0)
            {
                var active = _media.GetCurrentLyricLine();
                int idx = active.Index;
                if (idx != _drawnActiveLine)
                {
                    if (_drawnActiveLine >= 0 && _drawnActiveLine < _lyricRows.Count)
                    {
                        var oldRow = _lyricRows[_drawnActiveLine];
                        oldRow.Main.FontWeight = FontWeights.Normal;
                        oldRow.Main.Foreground = FluentStyle.TertiaryText();
                        if (oldRow.Trans != null) oldRow.Trans.Foreground = FluentStyle.TertiaryText();
                    }
                    if (idx >= 0 && idx < _lyricRows.Count)
                    {
                        var curRow = _lyricRows[idx];
                        curRow.Main.FontWeight = FontWeights.SemiBold;
                        curRow.Main.Foreground = FluentStyle.PrimaryText();
                        if (curRow.Trans != null) curRow.Trans.Foreground = FluentStyle.SecondaryText();
                        if (_activeTab == 0)
                            ScrollRowToCenter(_lyricsScroller, _lyricsPanel, curRow.Btn);
                    }
                    _drawnActiveLine = idx;
                }
            }
        }

        private void RefreshMetadataAndLists(bool force)
        {
            if (_root == null) return;
            var snap = _media.LatestSnapshot ?? MediaSnapshot.Empty;
            var lyrics = _media.LatestLyrics ?? LyricsState.Empty;

            _titleText.Text = snap.HasMedia ? snap.Title : Loc.T("media.idle");
            _artistText.Text = snap.HasMedia
                ? (string.IsNullOrEmpty(snap.Album) ? snap.Artist : $"{snap.Artist} · {snap.Album}")
                : "";

            int totalTracks = Math.Max(snap.QueueTotal, snap.Queue.Count);
            if (snap.SourceKind == MediaSourceKind.MusicBee)
            {
                _sourceCaption.Text = "MusicBee";
            }
            else if (snap.SourceKind == MediaSourceKind.Smtc)
            {
                _sourceCaption.Text = string.IsNullOrEmpty(snap.SourceDisplayName) ? "Windows Media" : snap.SourceDisplayName;
            }
            else
            {
                _sourceCaption.Text = snap.MusicBeeConnected ? "MusicBee" : Loc.T("media.idle");
            }

            if (_tabQueueLabel != null)
            {
                _tabQueueLabel.Text = totalTracks > 0
                    ? $"{Loc.T("media.flyout.tab.playlist")} ({totalTracks})"
                    : Loc.T("media.flyout.tab.playlist");
            }
            if (_queueHeaderText != null)
            {
                _queueHeaderText.Text = totalTracks > 0
                    ? $"{Loc.T("media.flyout.tab.playlist")} · {totalTracks} {Loc.T("media.flyout.tracks")}"
                    : Loc.T("media.flyout.tab.playlist");
            }

            bool hasMultiSource = snap.AvailableSessions != null && snap.AvailableSessions.Count > 1;
            _sourceBtn.Visibility = Visibility.Visible;
            _sourceBtn.IsEnabled = hasMultiSource || snap.IsSessionPinned || (snap.AvailableSessions != null && snap.AvailableSessions.Count > 0);
            _sourceChevron.Visibility = (hasMultiSource || snap.IsSessionPinned) ? Visibility.Visible : Visibility.Collapsed;

            _playIcon.Glyph = snap.IsPlaying ? "\uE769" : "\uE768";

            // 高清封面載入（含序號競態保護與高 DPI 物理像素解碼）
            string cKey = snap.CoverArtKey + ":" + (snap.CoverArtBytes?.Length ?? 0) + ":" + (int)Math.Round(_currentScale * 100);
            if (force || cKey != _drawnCoverKey)
            {
                _drawnCoverKey = cKey;
                LoadCoverAsync(snap.CoverArtBytes, ++_coverLoadGen);
            }

            // 同步歌詞列表
            UpdateLyricsToolbar();
            string lKey = lyrics.Key + ":" + (int)lyrics.Status + ":" + (int)lyrics.Origin + ":" + lyrics.Lines.Count + ":" + (lyrics.Plain?.Length ?? 0);
            if (force || lKey != _drawnLyricsKey)
            {
                _drawnLyricsKey = lKey;
                _drawnActiveLine = -2;
                RebuildLyricsList(lyrics);
            }

            // 正在播放清單（隨 MusicBee 同步即時刷新，切歌時就地更新焦點列不閃爍）
            if (force || snap.QueueVersion != _drawnQueueVersion || snap.SourceKind != _drawnQueueSource)
            {
                _drawnQueueVersion = snap.QueueVersion;
                _drawnQueueSource = snap.SourceKind;
                _drawnQueueIndex = snap.QueueIndex;
                RebuildQueueList(snap);
            }
            else if (snap.QueueIndex != _drawnQueueIndex)
            {
                _drawnQueueIndex = snap.QueueIndex;
                UpdateQueueActiveStyles(snap.QueueIndex);
            }

            if (_pendingQueueScroll && _activeTab == 1 && _queueRows.Count > 0 && snap.QueueIndex >= 0)
            {
                _pendingQueueScroll = false;
                ScrollQueueToCurrent(snap.QueueIndex);
            }
        }

        private void RebuildLyricsList(LyricsState lyrics)
        {
            _lyricsPanel.Children.Clear();
            _lyricRows.Clear();

            if (lyrics.Status == LyricsStatus.Synced && lyrics.Lines.Count > 0)
            {
                for (int i = 0; i < lyrics.Lines.Count; i++)
                {
                    var line = lyrics.Lines[i];
                    var mainTb = new WUXC.TextBlock
                    {
                        Text = line.Text,
                        FontSize = 14,
                        FontWeight = FontWeights.Normal,
                        LineHeight = 20,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Foreground = FluentStyle.TertiaryText(),
                    };

                    WUXC.TextBlock transTb = null;
                    UIElement contentEl;
                    if (!string.IsNullOrWhiteSpace(line.Translation))
                    {
                        transTb = new WUXC.TextBlock
                        {
                            Text = line.Translation,
                            FontSize = 12,
                            FontWeight = FontWeights.Normal,
                            LineHeight = 16,
                            TextWrapping = TextWrapping.Wrap,
                            TextAlignment = TextAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            Foreground = FluentStyle.TertiaryText(),
                        };
                        contentEl = new WUXC.StackPanel
                        {
                            Spacing = 1,
                            Padding = new Thickness(10, 4, 10, 4),
                            Children = { mainTb, transTb },
                        };
                    }
                    else
                    {
                        mainTb.Padding = new Thickness(10, 4, 10, 4);
                        contentEl = mainTb;
                    }

                    var btn = new WUXC.Button
                    {
                        Content = contentEl,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(4),
                    };
                    FluentStyle.StyleButton(btn, ButtonLook.Subtle);
                    if (line.Ms >= 0)
                    {
                        long seekMs = line.Ms;
                        btn.Click += (s, e) => _media.SeekTo(seekMs);
                    }
                    _lyricRows.Add((btn, mainTb, transTb));
                    _lyricsPanel.Children.Add(btn);
                }
            }
            else if (lyrics.Status == LyricsStatus.Plain && !string.IsNullOrWhiteSpace(lyrics.Plain))
            {
                var plainLines = lyrics.Plain.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
                foreach (string pl in plainLines)
                {
                    _lyricsPanel.Children.Add(new WUXC.TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(pl) ? " " : pl.Trim(),
                        FontSize = 13.5,
                        LineHeight = 20,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Foreground = FluentStyle.SecondaryText(),
                        Padding = new Thickness(10, 3, 10, 3),
                    });
                }
            }
            else
            {
                string msg = lyrics.Status switch
                {
                    LyricsStatus.Loading => Loc.T("media.lyrics.loading"),
                    LyricsStatus.Instrumental => Loc.T("media.lyrics.instrumental"),
                    _ => Loc.T("media.lyrics.not-found"),
                };
                _lyricsPanel.Children.Add(new WUXC.TextBlock
                {
                    Text = msg,
                    FontSize = 12,
                    Foreground = FluentStyle.TertiaryText(),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 48, 0, 0),
                });
            }
        }

        private void RebuildQueueList(MediaSnapshot snap)
        {
            _queuePanel.Children.Clear();
            _queueRows.Clear();

            if (snap.Queue.Count == 0)
            {
                string msg = snap.SourceKind == MediaSourceKind.MusicBee
                    ? Loc.T("media.playlist.empty")
                    : Loc.T("media.playlist.need-musicbee");
                _queuePanel.Children.Add(new WUXC.TextBlock
                {
                    Text = msg,
                    FontSize = 12,
                    Foreground = FluentStyle.TertiaryText(),
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(12, 48, 12, 0),
                });
                return;
            }

            foreach (var item in snap.Queue)
            {
                bool current = item.Index == snap.QueueIndex;
                var rowGrid = new WUXC.Grid
                {
                    Height = 44,
                    ColumnSpacing = 6,
                };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var indicator = new WUXC.Border
                {
                    Width = 3,
                    Height = 16,
                    CornerRadius = new CornerRadius(1.5),
                    Background = current ? FluentStyle.Accent() : new WUXM.SolidColorBrush(Colors.Transparent),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var numTb = new WUXC.TextBlock
                {
                    Text = (item.Index + 1).ToString(),
                    FontSize = 11.5,
                    Foreground = current ? FluentStyle.Accent() : FluentStyle.TertiaryText(),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                };
                SetTabular(numTb);

                var titleTb = new WUXC.TextBlock
                {
                    Text = item.Title,
                    FontSize = 13,
                    LineHeight = 18,
                    FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = current ? FluentStyle.Accent() : FluentStyle.PrimaryText(),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                };
                var textStack = new WUXC.StackPanel
                {
                    Spacing = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                textStack.Children.Add(titleTb);
                if (!string.IsNullOrEmpty(item.Artist))
                {
                    textStack.Children.Add(new WUXC.TextBlock
                    {
                        Text = item.Artist,
                        FontSize = 11.5,
                        LineHeight = 15,
                        Foreground = FluentStyle.TertiaryText(),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                    });
                }

                WUXC.Grid.SetColumn(indicator, 0);
                WUXC.Grid.SetColumn(numTb, 1);
                WUXC.Grid.SetColumn(textStack, 2);
                rowGrid.Children.Add(indicator);
                rowGrid.Children.Add(numTb);
                rowGrid.Children.Add(textStack);

                int capturedIdx = item.Index;
                var btn = new WUXC.Button
                {
                    Content = rowGrid,
                    Height = 44,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(4, 0, 8, 0),
                    CornerRadius = new CornerRadius(4),
                };
                FluentStyle.StyleButton(btn, ButtonLook.Subtle);
                btn.Click += (s, e) => _media.PlayQueueIndex(capturedIdx);
                _queueRows.Add((capturedIdx, btn, indicator, numTb, titleTb));
                _queuePanel.Children.Add(btn);
            }
            _pendingQueueScroll = true;
        }

        private void UpdateQueueActiveStyles(int queueIndex)
        {
            var transparent = new WUXM.SolidColorBrush(Colors.Transparent);
            foreach (var row in _queueRows)
            {
                bool cur = row.QueueIndex == queueIndex;
                row.Indicator.Background = cur ? FluentStyle.Accent() : transparent;
                row.Num.Foreground = cur ? FluentStyle.Accent() : FluentStyle.TertiaryText();
                row.Title.FontWeight = cur ? FontWeights.SemiBold : FontWeights.Normal;
                row.Title.Foreground = cur ? FluentStyle.Accent() : FluentStyle.PrimaryText();
            }
            if (_activeTab == 1 && queueIndex >= 0)
                ScrollQueueToCurrent(queueIndex);
        }

        private void ScrollQueueToCurrent(int queueIndex)
        {
            _uiQueue?.TryEnqueue(() =>
            {
                foreach (var entry in _queueRows)
                {
                    if (entry.QueueIndex != queueIndex) continue;
                    ScrollRowToCenter(_queueScroller, _queuePanel, entry.Btn);
                    break;
                }
            });
        }

        private static void ScrollRowToCenter(WUXC.ScrollViewer scroller, UIElement panel, FrameworkElement row)
        {
            if (scroller == null || panel == null || row == null) return;
            try
            {
                var pt = row.TransformToVisual(panel).TransformPoint(new Windows.Foundation.Point(0, 0));
                double rowH = row.ActualHeight > 0 ? row.ActualHeight : 36;
                double targetY = Math.Max(0, pt.Y - (scroller.ViewportHeight - rowH) * 0.5);
                scroller.ChangeView(null, targetY, null, disableAnimation: !FluentStyle.MotionOn);
            }
            catch { }
        }

        private async void LoadCoverAsync(byte[] bytes, int gen)
        {
            if (bytes == null || bytes.Length == 0)
            {
                if (gen != _coverLoadGen) return;
                _coverImg.Source = null;
                _coverGlyph.Visibility = Visibility.Visible;
                return;
            }
            try
            {
                using var ras = new InMemoryRandomAccessStream();
                await ras.WriteAsync(bytes.AsBuffer());
                if (gen != _coverLoadGen) return;
                ras.Seek(0);

                var bmp = new BitmapImage
                {
                    DecodePixelType = DecodePixelType.Physical,
                };
                // 僅在原圖大於目標 1.5x 高清尺寸時適度封頂（保護記憶體），絕不對小圖做額外縮放劣化
                int targetDecodePx = Math.Clamp((int)Math.Ceiling(DefaultCoverSizeDip * _currentScale * 1.5), 512, 960);
                if (LocalCoverArtReader.TryGetImagePixelSize(bytes, out int srcW, out int srcH)
                    && Math.Max(srcW, srcH) > targetDecodePx)
                {
                    if (srcW >= srcH) bmp.DecodePixelWidth = targetDecodePx;
                    else bmp.DecodePixelHeight = targetDecodePx;
                }

                await bmp.SetSourceAsync(ras);
                if (gen != _coverLoadGen) return;
                _coverImg.Source = bmp;
                _coverGlyph.Visibility = Visibility.Collapsed;
            }
            catch
            {
                if (gen != _coverLoadGen) return;
                _coverImg.Source = null;
                _coverGlyph.Visibility = Visibility.Visible;
            }
        }

        private static void SetTabular(WUXC.TextBlock tb)
        {
            try { Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular); }
            catch { }
        }

        private static WUXC.Button MakeToolButton(string text, string tooltip, Action onClick)
        {
            var btn = new WUXC.Button
            {
                Content = new WUXC.TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.Normal },
                MinWidth = 28,
                Height = 24,
                Padding = new Thickness(4, 0, 4, 0),
                CornerRadius = new CornerRadius(4),
            };
            FluentStyle.StyleButton(btn, ButtonLook.Subtle);
            ToolTipService.SetToolTip(btn, tooltip);
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static WUXC.Button MakeSizedIconButton(WUXC.FontIcon icon, double width, double height, Action onClick)
        {
            var btn = new WUXC.Button
            {
                Content = icon,
                Width = width,
                Height = height,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
            };
            FluentStyle.StyleButton(btn, ButtonLook.Subtle);
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static string FormatTime(long ms)
        {
            if (ms <= 0) return "0:00";
            var ts = TimeSpan.FromMilliseconds(ms);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes}:{ts.Seconds:D2}";
        }
    }
}
