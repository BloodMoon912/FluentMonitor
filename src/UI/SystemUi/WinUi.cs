using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;

namespace FluentMonitor.UI.SystemUi
{
    /// <summary>
    /// Process-wide WinUI 3 start-up for a WPF app that hosts XAML islands.
    ///
    /// WinUI 3 needs three things on the thread that owns the XAML before any XAML object can be
    /// constructed, and each of them is easy to forget (the failures are opaque COM errors):
    ///
    ///   1. a <see cref="DispatcherQueue"/> on that thread (created, not just found);
    ///   2. exactly one <see cref="Application"/> instance — WinUI resolves the control theme
    ///      resources through it, and without it the first control throws;
    ///   3. <see cref="XamlControlsResources"/> merged into that Application, which is where the
    ///      WinUI 3 styles (rounded acrylic flyouts included) actually live.
    ///
    /// All three are done once and never again: creating a second Application, or re-creating the
    /// dispatcher, tears down the XAML core of the islands already on screen.
    /// </summary>
    internal static class WinUi
    {
        private static bool _ready;
        private static DispatcherQueueController _queueController;
        private static WindowsXamlManager _xamlManager;
        private static Application _application;

        internal static bool IsReady => _ready;

        /// <summary>
        /// Brings up the WinUI 3 core on the calling thread. Must run on the UI thread (the WPF
        /// dispatcher thread) — every XAML island afterwards is bound to it.
        /// </summary>
        internal static void EnsureStarted()
        {
            if (_ready) return;

            // The queue controller must be created while the thread has no queue yet; holding the
            // field keeps the queue alive for the process lifetime.
            if (DispatcherQueue.GetForCurrentThread() == null)
                _queueController = DispatcherQueueController.CreateOnCurrentThread();

            // WinUI throws if an Application already exists, so this is created exactly once and
            // kept in a field rather than left to the GC.
            _application = new WinUiApplication();

            // InitializeForCurrentThread must run on this thread before the first island; it is what
            // hooks the WinUI XAML core (compositor, input, theming) to the thread's DispatcherQueue.
            _xamlManager = WindowsXamlManager.InitializeForCurrentThread();

            // …and the control styles go in AFTER the constructor, never inside it. See
            // MergeControlStyles for why.
            MergeControlStyles(_application);

            // Loads the reference's button template once at startup so a XAML problem shows up in
            // the log at boot instead of as an unstyled button the first time a surface opens.
            FluentStyle.Preflight();

            _ready = true;
        }

        /// <summary>
        /// Merges <see cref="XamlControlsResources"/> into the Application. This is what gives WinUI
        /// 3 controls their Fluent appearance — without it a MenuFlyout renders as a flat, square,
        /// unstyled panel instead of the rounded acrylic one Windows itself shows
        /// (microsoft/PowerToys `.github/skills/wpf-to-winui3-migration`: "XamlControlsResources must
        /// be the first merged dictionary … Omitting it gives you controls with no visual
        /// appearance").
        ///
        /// The call has to happen after the Application constructor returns: accessing
        /// <c>Application.Resources</c> from inside the constructor throws
        /// <c>COMException 0x8000FFFF</c> from <c>IApplicationMethods.get_Resources</c>, because the
        /// Application object is still a bare proxy until the XAML core finishes connecting it
        /// (microsoft/microsoft-ui-xaml#4639). The stock template sidesteps this by declaring the
        /// merge in App.xaml, which the generated InitializeComponent applies late; a WPF app has no
        /// such file, so it is done here by hand.
        /// </summary>
        private static void MergeControlStyles(Application app)
        {
            try
            {
                var merged = app.Resources.MergedDictionaries;
                for (var i = 0; i < merged.Count; i++)
                {
                    if (merged[i] is XamlControlsResources) return;
                }
                // Insert at 0: further dictionaries must be able to override the defaults.
                merged.Insert(0, new XamlControlsResources());
            }
            catch (Exception ex)
            {
                Logger.Error("WinUI 控制样式加载失败——菜单会退化成无样式方块", ex);
            }
        }
    }

    /// <summary>
    /// The WinUI 3 <see cref="Application"/> the islands resolve their styles through. Nothing
    /// subclasses it usefully — a WPF app has no WinUI x:Class generation and no startup lifetime
    /// to hook — so it exists only to own the resource dictionaries.
    /// </summary>
    internal sealed class WinUiApplication : Application, IXamlMetadataProvider
    {
        private readonly XamlControlsXamlMetaDataProvider _provider = new XamlControlsXamlMetaDataProvider();

        internal WinUiApplication()
        {
            // Deliberately empty. Touching Resources here throws — the Application object is still a
            // bare proxy until the XAML core finishes connecting it, so the first access fails with
            // COMException 0x8000FFFF (microsoft/microsoft-ui-xaml#4639). The style merge that a
            // WinUI 3 App.xaml performs is applied by WinUi.MergeControlStyles after construction.
        }

        // The metadata provider is not optional: without it the framework cannot resolve the WinUI
        // control types that XamlControlsResources instantiates, and merging that dictionary throws.
        // Microsoft's WinUI XAML Islands guidance for a C# host says exactly this ("implement
        // IXamlMetadataProvider … and merge XamlControlsResources into the application resources").
        public IXamlType GetXamlType(Type type) => _provider.GetXamlType(type);

        public IXamlType GetXamlType(string fullName) => _provider.GetXamlType(fullName);

        public XmlnsDefinition[] GetXmlnsDefinitions() => _provider.GetXmlnsDefinitions();
    }
}
