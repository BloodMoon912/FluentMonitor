using System;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// Windows 11 Start Menu–style Desktop Acrylic backdrop for flyout windows
    /// (<see cref="DetailWindowUi"/> and <see cref="MediaFlyoutHost"/>).
    ///
    /// <para>Uses <see cref="DesktopAcrylicController"/> with <see cref="DesktopAcrylicKind.Base"/>
    /// and leaves tint/luminosity at the OS defaults so the surface inherits the exact Windows 11
    /// Start Menu / Shell flyout acrylic recipe across Light, Dark and High-Contrast themes.
    /// <see cref="SystemBackdropConfiguration.IsInputActive"/> is held <c>true</c> so unfocused,
    /// elevated and pinned popups keep their frosted glass instead of collapsing to the flat
    /// fallback colour.</para>
    /// </summary>
    internal sealed class AcrylicSurface : SystemBackdrop
    {
        private DesktopAcrylicController _controller;
        private SystemBackdropConfiguration _configuration;
        private FrameworkElement _themeSource;

        /// <summary>
        /// True once the <see cref="DesktopAcrylicController"/> is attached to a real target.
        /// While false (Windows 10, transparency unsupported or controller refused), the host must
        /// keep an opaque Fluent surface so a transparent XAML root never renders pure black.
        /// </summary>
        internal bool Painted { get; private set; }

        /// <summary>Human-readable lifecycle state for diagnostics.</summary>
        internal string State { get; private set; } = "未连接";

        /// <summary>Raised whenever <see cref="Painted"/> transitions.</summary>
        internal event Action<AcrylicSurface, bool> PaintedChanged;

        /// <summary>
        /// The XAML element whose <see cref="FrameworkElement.ActualTheme"/> drives the controller.
        /// Must be cleared to <c>null</c> on detach/dispose so long-lived parked roots do not pin
        /// retired backdrop instances (gotchas §72).
        /// </summary>
        internal FrameworkElement ThemeSource
        {
            get => _themeSource;
            set
            {
                if (ReferenceEquals(_themeSource, value))
                {
                    return;
                }

                if (_themeSource != null)
                {
                    _themeSource.ActualThemeChanged -= OnThemeSourceChanged;
                }

                _themeSource = value;

                if (_themeSource != null)
                {
                    _themeSource.ActualThemeChanged += OnThemeSourceChanged;
                }

                ApplyTheme();
            }
        }

        internal AcrylicSurface()
        {
            Logger.Info("AcrylicSurface：已创建（等待窗口连接，DesktopAcrylicKind.Base）");
        }

        private void Report()
        {
            Logger.Info("AcrylicSurface：Painted 状态变更 → Painted=" + Painted + "，状态=" + State);
            try
            {
                PaintedChanged?.Invoke(this, Painted);
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("acrylic-surface-event", "AcrylicSurface 状态回调失败", ex);
            }
        }

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
        {
            base.OnTargetConnected(target, xamlRoot);
            Painted = false;
            State = "正在挂载";
            Logger.Info("AcrylicSurface：OnTargetConnected 目标已连接，开始挂载 DesktopAcrylic Base 控制器");

            DesktopAcrylicController controller = null;
            try
            {
                if (!DesktopAcrylicController.IsSupported())
                {
                    throw new NotSupportedException("DesktopAcrylicController.IsSupported() = false");
                }

                SystemBackdropConfiguration configuration = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
                configuration.IsInputActive = true;
                configuration.Theme = ResolveTheme();

                controller = new DesktopAcrylicController
                {
                    Kind = DesktopAcrylicKind.Base,
                };
                controller.AddSystemBackdropTarget(target);
                controller.SetSystemBackdropConfiguration(configuration);

                _configuration = configuration;
                _controller = controller;
                Painted = true;
                State = "已挂载（DesktopAcrylic Base）";
                Logger.Info("AcrylicSurface：OnTargetConnected 成功，控制器已附着到窗口，材质可见");
            }
            catch (Exception ex)
            {
                // Never throw out of the compositor callback; host falls back to opaque Fluent surface.
                try { controller?.Dispose(); } catch { }
                Painted = false;
                State = "挂载失败：" + ex.Message;
                Logger.WarnOnce("acrylic-surface-attach", "挂载 DesktopAcrylic 控制器失败，窗口改用不透明 Fluent 表面", ex);
            }

            Report();
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
        {
            base.OnTargetDisconnected(target);

            try { _controller?.Dispose(); }
            catch (Exception ex) { Logger.WarnOnce("acrylic-surface", "释放 DesktopAcrylic 控制器失败", ex); }
            _controller = null;
            _configuration = null;
            Painted = false;
            State = "已断开";
            Logger.Info("AcrylicSurface：OnTargetDisconnected，材质已随窗口断开");
            Report();
        }

        protected override void OnDefaultSystemBackdropConfigurationChanged(
            ICompositionSupportsSystemBackdrop target,
            XamlRoot xamlRoot)
        {
            if (_configuration == null)
            {
                return;
            }

            _configuration.IsInputActive = true;
            _configuration.Theme = ResolveTheme();
        }

        private void OnThemeSourceChanged(FrameworkElement sender, object args)
        {
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            if (_configuration == null)
            {
                return;
            }

            try
            {
                _configuration.IsInputActive = true;
                _configuration.Theme = ResolveTheme();
            }
            catch (Exception ex)
            {
                Logger.WarnOnce("acrylic-surface-theme", "同步 DesktopAcrylic 主题失败", ex);
            }
        }

        private SystemBackdropTheme ResolveTheme()
        {
            ElementTheme theme = _themeSource?.ActualTheme ?? ElementTheme.Default;
            if (theme == ElementTheme.Default)
            {
                theme = _themeSource?.RequestedTheme ?? ElementTheme.Default;
            }

            switch (theme)
            {
                case ElementTheme.Light:
                    return SystemBackdropTheme.Light;
                case ElementTheme.Dark:
                    return SystemBackdropTheme.Dark;
                default:
                    return FluentStyle.IsLight ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark;
            }
        }
    }
}
