using System;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// WinUI's stock <see cref="MicaBackdrop"/> maps the controller's IsInputActive to window
    /// activation, so an unfocused window paints the flat fallback colour (#202020) instead of the
    /// material. A desktop overlay is almost never the foreground window (and an elevated process
    /// often cannot become one at all), so this surface owns its
    /// <see cref="SystemBackdropConfiguration"/> and keeps the material active. The material itself
    /// is the same shipped Mica controller, not a hand-drawn imitation.
    /// </summary>
    internal sealed class MicaSurface : SystemBackdrop
    {
        private MicaController _controller;
        private SystemBackdropConfiguration _configuration;

        /// <summary>
        /// True once a Mica controller is attached to a real target. A window whose backdrop never
        /// attached paints NOTHING behind its content, so a transparent root comes up pure black —
        /// the caller has to fall back to the opaque Fluent surface when this is false.
        /// </summary>
        internal bool Painted { get; private set; }

        /// <summary>
        /// How the material got to its current state, in words — logged with every transition and
        /// quoted when the host enables its opaque fallback.
        /// </summary>
        internal string State { get; private set; } = "未连接";

        /// <summary>
        /// Raised whenever <see cref="Painted"/> changes: the caller must treat the value read right
        /// after assigning the backdrop as a guess, not a verdict (2026-11-26 review 3.1).
        /// </summary>
        internal event Action<MicaSurface, bool> PaintedChanged;

        private FrameworkElement _themeSource;

        /// <summary>
        /// The XAML element whose actual theme drives the controller's theme. The window's own
        /// <see cref="FrameworkElement.ActualTheme"/> is the only source that cannot disagree with the
        /// tree it paints behind: <see cref="FluentStyle.IsLight"/> is read from the registry when the
        /// process starts, so it never sees a per-window override or a live switch (gotchas §67).
        /// </summary>
        internal FrameworkElement ThemeSource
        {
            get
            {
                return _themeSource;
            }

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

        internal MicaSurface()
        {
            Logger.Info("MicaSurface：已创建（等待窗口连接）");
        }

        private void Report()
        {
            Logger.Info("MicaSurface：Painted 状态变更 → Painted=" + Painted + "，状态=" + State);
            try
            {
                PaintedChanged?.Invoke(this, Painted);
            }
            catch (Exception ex)
            {
                // A throwing subscriber must not take the compositor callback (and the window) down.
                Logger.WarnOnce("mica-surface-event", "MicaSurface 状态回调失败", ex);
            }
        }


        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
        {
            base.OnTargetConnected(target, xamlRoot);
            Painted = false;
            State = "正在挂载";
            Logger.Info("MicaSurface：OnTargetConnected 目标已连接，开始挂载 Mica 控制器");

            MicaController controller = null;
            try
            {
                if (!MicaController.IsSupported())
                {
                    throw new NotSupportedException("MicaController.IsSupported() = false");
                }

                SystemBackdropConfiguration configuration = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
                configuration.IsInputActive = true;
                configuration.Theme = ResolveTheme();

                controller = new MicaController();
                controller.AddSystemBackdropTarget(target);
                controller.SetSystemBackdropConfiguration(configuration);

                _configuration = configuration;
                _controller = controller;
                Painted = true;
                State = "已挂载";
                Logger.Info("MicaSurface：OnTargetConnected 成功，控制器已附着到窗口，材质可见");
            }
            catch (Exception ex)
            {
                // Never throw out of here: an exception inside the backdrop callback takes the
                // whole window down, and the caller handles the fallback instead.
                try { controller?.Dispose(); } catch { }
                Painted = false;
                State = "挂载失败：" + ex.Message;
                Logger.WarnOnce("mica-surface-attach", "挂载 Mica 控制器失败，窗口改用不透明 Fluent 表面", ex);
            }

            Report();
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
        {
            base.OnTargetDisconnected(target);

            try { _controller?.Dispose(); }
            catch (Exception ex) { Logger.WarnOnce("mica-surface", "释放 Mica 控制器失败", ex); }
            _controller = null;
            _configuration = null;
            Painted = false;
            State = "已断开";
            Logger.Info("MicaSurface：OnTargetDisconnected，材质已随窗口断开");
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
                _configuration.Theme = ResolveTheme();
            }
            catch (Exception ex)
            {
                // A throwing theme update must not escape into the XAML callback.
                Logger.WarnOnce("mica-surface-theme", "同步 Mica 主题失败", ex);
            }
        }

        /// <summary>
        /// The tree's actual theme; the requested theme when the element never resolved one (an
        /// element that is not in a loaded tree yet), and the process-wide flag only as the last
        /// resort.
        /// </summary>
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
