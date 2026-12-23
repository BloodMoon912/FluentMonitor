// TapSeparators.cpp — Win11 Taskbar Icon Separators inside explorer.exe
// Combines:
// 1. In-process IPinManagerInterop3 COM calls (PinItemFromTrustedCaller / UnpinTaskbarItem / MoveTaskbarPin)
// 2. Pure C++/WinRT XAML styling on separator Taskbar.TaskListButton nodes:
//    - Narrow MaxWidth (horizontal) / MaxHeight (vertical) with PropertyChangedCallback guard
//    - IconPanel / Icon centering + automatic 90 deg RotateTransform on vertical taskbars
//    - BackgroundElement hover chrome suppression (Opacity=0) + ToolTip suppression
//    - ContextRequested suppression on separator buttons ONLY (never touches empty taskbar clicks!)
//      showing a compact "Remove separator" MenuFlyout that reports removal back over the pipe.

#include <unknwn.h>
#include <inspectable.h>
#include "TapProtocol.h"

#include <shlobj.h>
#include <shellapi.h>
#include <shobjidl.h>

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Media.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <unordered_map>
#include <vector>

namespace wf = winrt::Windows::Foundation;
namespace wx = winrt::Windows::UI::Xaml;
namespace wxa = winrt::Windows::UI::Xaml::Automation;
namespace wxc = winrt::Windows::UI::Xaml::Controls;
namespace wxcp = winrt::Windows::UI::Xaml::Controls::Primitives;
namespace wxi = winrt::Windows::UI::Xaml::Input;
namespace wxm = winrt::Windows::UI::Xaml::Media;
namespace wuc = winrt::Windows::UI::Core;

namespace
{
    // Private Windows 11 Taskbar PinManager COM ABI (in-process explorer.exe)
    static const CLSID CLSID_PinManager = {
        0xA5C8D635, 0xB4ED, 0x452B,
        { 0x81, 0x09, 0x95, 0x01, 0x78, 0x10, 0x96, 0xD1 }
    };
    static const IID IID_IPinManagerInterop2 = {
        0x87D9E034, 0x56D0, 0x4F8C,
        { 0xBE, 0x59, 0x99, 0x7B, 0x01, 0x75, 0x47, 0x10 }
    };
    static const IID IID_IPinManagerInterop3 = {
        0x27216D91, 0x78B8, 0x406D,
        { 0x85, 0xC4, 0x5F, 0xDB, 0xF5, 0x1C, 0xD1, 0x6B }
    };

    enum PINNEDLISTMODIFYCALLER : int
    {
        PMC_JUMPVIEWBROKER = 11,
        PMC_TASKBANDPIN = 25,
        PMC_TASKBANDREORDER = 27,
    };

    struct IPinManagerInterop2 : IUnknown
    {
        virtual HRESULT STDMETHODCALLTYPE PinItemToTaskbarShim(PCUIDLIST_ABSOLUTE pidl, PINNEDLISTMODIFYCALLER caller) = 0;
        virtual HRESULT STDMETHODCALLTYPE PinItemFromTrustedCaller(PCUIDLIST_ABSOLUTE pidl, PINNEDLISTMODIFYCALLER caller) = 0;
        virtual HRESULT STDMETHODCALLTYPE ApplyPrependDefaultTaskbarLayout() = 0;
        virtual HRESULT STDMETHODCALLTYPE ApplyAppendDefaultTaskbarLayout() = 0;
        virtual HRESULT STDMETHODCALLTYPE ApplyInPlaceTaskbarLayout(int layoutType) = 0;
        virtual HRESULT STDMETHODCALLTYPE ApplyReorderTaskbarLayout(int layoutType, int value) = 0;
        virtual HRESULT STDMETHODCALLTYPE UnpinTaskbarItem(PCUIDLIST_ABSOLUTE pidl, PINNEDLISTMODIFYCALLER caller) = 0;
        virtual HRESULT STDMETHODCALLTYPE UpdatePinnedTaskbarItem(PCUIDLIST_ABSOLUTE oldPidl, PCUIDLIST_ABSOLUTE newPidl, PINNEDLISTMODIFYCALLER caller) = 0;
    };

    struct IPinManagerInterop3 : IPinManagerInterop2
    {
        virtual HRESULT STDMETHODCALLTYPE MoveTaskbarPin(PCUIDLIST_ABSOLUTE pidl, int index, PINNEDLISTMODIFYCALLER caller) = 0;
    };

    HRESULT CreatePinManager(IPinManagerInterop3** outMgr)
    {
        *outMgr = nullptr;
        IPinManagerInterop2* p2 = nullptr;
        HRESULT hr = CoCreateInstance(
            CLSID_PinManager,
            nullptr,
            CLSCTX_INPROC_SERVER | CLSCTX_LOCAL_SERVER,
            IID_IPinManagerInterop2,
            reinterpret_cast<void**>(&p2));
        if (FAILED(hr) || !p2) return hr;
        hr = p2->QueryInterface(IID_IPinManagerInterop3, reinterpret_cast<void**>(outMgr));
        p2->Release();
        return hr;
    }

    thread_local bool t_applyingSep = false;

    struct SepReentryGuard
    {
        bool prev;
        SepReentryGuard() noexcept : prev(t_applyingSep) { t_applyingSep = true; }
        ~SepReentryGuard() noexcept { t_applyingSep = prev; }
    };

    struct TrackedSeparatorButton
    {
        void* key = nullptr;
        std::wstring stableId;
        winrt::weak_ref<wx::FrameworkElement> button;
        winrt::weak_ref<wx::FrameworkElement> iconPanel;
        winrt::weak_ref<wx::FrameworkElement> icon;
        winrt::weak_ref<wx::FrameworkElement> background;
        wuc::CoreDispatcher dispatcher{ nullptr };

        bool captured = false;
        wf::IInspectable origMaxW{ nullptr };
        wf::IInspectable origMaxH{ nullptr };
        wf::IInspectable origBtnTip{ nullptr };
        wf::IInspectable origPanelHAlign{ nullptr };
        wf::IInspectable origPanelVAlign{ nullptr };
        wf::IInspectable origPanelTip{ nullptr };
        wf::IInspectable origIconHAlign{ nullptr };
        wf::IInspectable origIconVAlign{ nullptr };
        wf::IInspectable origIconTransform{ nullptr };
        wf::IInspectable origIconOrigin{ nullptr };
        wf::IInspectable origBgOpacity{ nullptr };
        wxm::RotateTransform appliedRotation{ nullptr };

        std::optional<int64_t> maxWidthToken;
        std::optional<int64_t> maxHeightToken;
        std::optional<int64_t> bgOpacityToken;
        std::optional<int64_t> btnTipToken;
        std::optional<int64_t> autoNameToken;
        std::optional<winrt::event_token> contextToken;
        bool styled = false;
    };

    std::mutex g_sepMutex;
    bool g_sepEnabled = false;
    double g_sepWidthDip = 20.0;
    std::wstring g_removeMenuLabel = L"移除分隔線";
    std::unordered_map<void*, TrackedSeparatorButton> g_sepButtons;
    std::vector<std::string> g_pendingRemovedStableIds;

    void RestoreLocal(const wx::DependencyObject& obj, const wx::DependencyProperty& prop, const wf::IInspectable& orig)
    {
        if (!obj) return;
        try
        {
            if (!orig || orig == wx::DependencyProperty::UnsetValue())
                obj.ClearValue(prop);
            else
                obj.SetValue(prop, orig);
        }
        catch (...) {}
    }

    wx::FrameworkElement FindDescendantByName(const wx::DependencyObject& root, std::wstring_view name)
    {
        if (!root) return nullptr;
        std::vector<wx::DependencyObject> q;
        q.push_back(root);
        for (size_t idx = 0; idx < q.size() && idx < 128; ++idx)
        {
            auto cur = q[idx];
            if (idx > 0)
            {
                if (auto fe = cur.try_as<wx::FrameworkElement>())
                {
                    if (fe.Name() == name) return fe;
                }
            }
            int n = wxm::VisualTreeHelper::GetChildrenCount(cur);
            for (int i = 0; i < n; ++i)
                q.push_back(wxm::VisualTreeHelper::GetChild(cur, i));
        }
        return nullptr;
    }

    bool IsButtonOnVerticalTaskbar(const wx::FrameworkElement& btn)
    {
        wx::DependencyObject cur = btn;
        for (int depth = 0; depth < 20 && cur; ++depth)
        {
            if (auto fe = cur.try_as<wx::FrameworkElement>())
            {
                std::wstring cls = winrt::get_class_name(fe).c_str();
                if (cls == L"Taskbar.TaskbarFrame")
                {
                    double w = fe.ActualWidth();
                    double h = fe.ActualHeight();
                    if (w > 1.0 && h > 1.0) return h > w;
                    break;
                }
            }
            cur = wxm::VisualTreeHelper::GetParent(cur);
        }
        return false;
    }

    bool ExtractStableIdFromAutomationName(std::wstring_view autoName, std::wstring& outStableId)
    {
        outStableId.clear();
        size_t pos = autoName.find(TapProto::kSeparatorMarker);
        if (pos == std::wstring_view::npos) return false;
        std::wstring_view rest = autoName.substr(pos + wcslen(TapProto::kSeparatorMarker));
        if (rest.empty()) return false;

        // stableId ends at '.' (before generation token) or whitespace/end
        size_t end = 0;
        while (end < rest.size())
        {
            wchar_t c = rest[end];
            if ((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'z') || (c >= L'A' && c <= L'Z') || c == L'-' || c == L'_')
                ++end;
            else
                break;
        }
        if (end == 0 || end > 64) return false;
        outStableId.assign(rest.substr(0, end));
        return true;
    }

    bool IsButtonStillSeparator(const wx::FrameworkElement& fe, std::wstring* outStableId = nullptr)
    {
        if (!fe) return false;
        try
        {
            winrt::hstring autoName = wxa::AutomationProperties::GetName(fe);
            std::wstring sid;
            if (!ExtractStableIdFromAutomationName(autoName.c_str(), sid))
                return false;
            if (outStableId) *outStableId = std::move(sid);
            return true;
        }
        catch (...) { return false; }
    }

    void UnhookSeparatorNode(TrackedSeparatorButton& st)
    {
        if (auto btn = st.button.get())
        {
            if (st.maxWidthToken) { try { btn.UnregisterPropertyChangedCallback(wx::FrameworkElement::MaxWidthProperty(), *st.maxWidthToken); } catch (...) {} }
            if (st.maxHeightToken) { try { btn.UnregisterPropertyChangedCallback(wx::FrameworkElement::MaxHeightProperty(), *st.maxHeightToken); } catch (...) {} }
            if (st.btnTipToken) { try { btn.UnregisterPropertyChangedCallback(wxc::ToolTipService::ToolTipProperty(), *st.btnTipToken); } catch (...) {} }
            if (st.autoNameToken) { try { btn.UnregisterPropertyChangedCallback(wxa::AutomationProperties::NameProperty(), *st.autoNameToken); } catch (...) {} }
            if (st.contextToken)
            {
                try { btn.ContextRequested(*st.contextToken); } catch (...) {}
            }
        }
        if (auto bg = st.background.get())
        {
            if (st.bgOpacityToken) { try { bg.UnregisterPropertyChangedCallback(wx::UIElement::OpacityProperty(), *st.bgOpacityToken); } catch (...) {} }
        }
        st.maxWidthToken.reset();
        st.maxHeightToken.reset();
        st.btnTipToken.reset();
        st.autoNameToken.reset();
        st.bgOpacityToken.reset();
        st.contextToken.reset();
    }

    void ApplyOrRestoreSeparatorOnUiThread(void* key)
    {
        if (!key) return;
        SepReentryGuard guard;

        bool enabled = false;
        double widthDip = 20.0;
        std::wstring removeLabel;
        std::wstring stableId;
        wx::FrameworkElement btn{ nullptr };
        wx::FrameworkElement iconPanel{ nullptr };
        wx::FrameworkElement icon{ nullptr };
        wx::FrameworkElement bg{ nullptr };
        bool captured = false;
        bool styled = false;

        {
            std::lock_guard<std::mutex> lock(g_sepMutex);
            auto it = g_sepButtons.find(key);
            if (it == g_sepButtons.end()) return;
            btn = it->second.button.get();
            if (!btn)
            {
                g_sepButtons.erase(it);
                return;
            }
            enabled = g_sepEnabled;
            widthDip = g_sepWidthDip;
            removeLabel = g_removeMenuLabel;
            stableId = it->second.stableId;
            iconPanel = it->second.iconPanel.get();
            icon = it->second.icon.get();
            bg = it->second.background.get();
            captured = it->second.captured;
            styled = it->second.styled;
        }

        // Verify the button STILL belongs to a FluentMonitor separator (virtualized containers may be recycled!)
        bool recycled = false;
        {
            std::wstring curStableId;
            if (!IsButtonStillSeparator(btn, &curStableId))
            {
                recycled = true;
                enabled = false; // recycled for a normal app button -> immediately restore & stop tracking!
            }
            else if (curStableId != stableId)
            {
                stableId = curStableId;
                std::lock_guard<std::mutex> lock(g_sepMutex);
                auto it = g_sepButtons.find(key);
                if (it != g_sepButtons.end()) it->second.stableId = curStableId;
            }
        }

        if (!iconPanel) iconPanel = FindDescendantByName(btn, L"IconPanel");
        if (!icon && iconPanel) icon = FindDescendantByName(iconPanel, L"Icon");
        if (!icon) icon = FindDescendantByName(btn, L"Icon");
        if (!bg && iconPanel) bg = FindDescendantByName(iconPanel, L"BackgroundElement");
        if (!bg) bg = FindDescendantByName(btn, L"BackgroundElement");

        if (!captured)
        {
            try
            {
                std::lock_guard<std::mutex> lock(g_sepMutex);
                auto it = g_sepButtons.find(key);
                if (it == g_sepButtons.end()) return;
                it->second.iconPanel = iconPanel ? winrt::make_weak(iconPanel) : winrt::weak_ref<wx::FrameworkElement>{};
                it->second.icon = icon ? winrt::make_weak(icon) : winrt::weak_ref<wx::FrameworkElement>{};
                it->second.background = bg ? winrt::make_weak(bg) : winrt::weak_ref<wx::FrameworkElement>{};
                it->second.origMaxW = btn.ReadLocalValue(wx::FrameworkElement::MaxWidthProperty());
                it->second.origMaxH = btn.ReadLocalValue(wx::FrameworkElement::MaxHeightProperty());
                it->second.origBtnTip = btn.ReadLocalValue(wxc::ToolTipService::ToolTipProperty());
                if (iconPanel)
                {
                    it->second.origPanelHAlign = iconPanel.ReadLocalValue(wx::FrameworkElement::HorizontalAlignmentProperty());
                    it->second.origPanelVAlign = iconPanel.ReadLocalValue(wx::FrameworkElement::VerticalAlignmentProperty());
                    it->second.origPanelTip = iconPanel.ReadLocalValue(wxc::ToolTipService::ToolTipProperty());
                }
                if (icon)
                {
                    it->second.origIconHAlign = icon.ReadLocalValue(wx::FrameworkElement::HorizontalAlignmentProperty());
                    it->second.origIconVAlign = icon.ReadLocalValue(wx::FrameworkElement::VerticalAlignmentProperty());
                    it->second.origIconTransform = icon.ReadLocalValue(wx::UIElement::RenderTransformProperty());
                    it->second.origIconOrigin = icon.ReadLocalValue(wx::UIElement::RenderTransformOriginProperty());
                }
                if (bg)
                {
                    it->second.origBgOpacity = bg.ReadLocalValue(wx::UIElement::OpacityProperty());
                }
                it->second.captured = true;
            }
            catch (...) {}
        }

        if (!enabled)
        {
            TrackedSeparatorButton snapshot;
            bool hadStyled = false;
            {
                std::lock_guard<std::mutex> lock(g_sepMutex);
                auto it = g_sepButtons.find(key);
                if (it == g_sepButtons.end()) return;
                UnhookSeparatorNode(it->second);
                hadStyled = it->second.styled;
                snapshot = it->second;
                it->second.styled = false;
                it->second.appliedRotation = nullptr;
                if (recycled)
                {
                    g_sepButtons.erase(it);
                }
            }
            if (!hadStyled) return;

            RestoreLocal(btn, wx::FrameworkElement::MaxWidthProperty(), snapshot.origMaxW);
            RestoreLocal(btn, wx::FrameworkElement::MaxHeightProperty(), snapshot.origMaxH);
            RestoreLocal(btn, wxc::ToolTipService::ToolTipProperty(), snapshot.origBtnTip);
            if (iconPanel)
            {
                RestoreLocal(iconPanel, wx::FrameworkElement::HorizontalAlignmentProperty(), snapshot.origPanelHAlign);
                RestoreLocal(iconPanel, wx::FrameworkElement::VerticalAlignmentProperty(), snapshot.origPanelVAlign);
                RestoreLocal(iconPanel, wxc::ToolTipService::ToolTipProperty(), snapshot.origPanelTip);
            }
            if (icon)
            {
                RestoreLocal(icon, wx::FrameworkElement::HorizontalAlignmentProperty(), snapshot.origIconHAlign);
                RestoreLocal(icon, wx::FrameworkElement::VerticalAlignmentProperty(), snapshot.origIconVAlign);
                RestoreLocal(icon, wx::UIElement::RenderTransformProperty(), snapshot.origIconTransform);
                RestoreLocal(icon, wx::UIElement::RenderTransformOriginProperty(), snapshot.origIconOrigin);
            }
            if (bg)
            {
                RestoreLocal(bg, wx::UIElement::OpacityProperty(), snapshot.origBgOpacity);
            }
            return;
        }

        bool vertical = IsButtonOnVerticalTaskbar(btn);
        try
        {
            wf::IInspectable origMaxW{ nullptr }, origMaxH{ nullptr };
            wf::IInspectable origPanelVAlign{ nullptr }, origIconVAlign{ nullptr }, origIconTrans{ nullptr }, origIconOrigin{ nullptr };
            wxm::RotateTransform curRot{ nullptr };
            {
                std::lock_guard<std::mutex> lock(g_sepMutex);
                auto it = g_sepButtons.find(key);
                if (it != g_sepButtons.end())
                {
                    origMaxW = it->second.origMaxW;
                    origMaxH = it->second.origMaxH;
                    origPanelVAlign = it->second.origPanelVAlign;
                    origIconVAlign = it->second.origIconVAlign;
                    origIconTrans = it->second.origIconTransform;
                    origIconOrigin = it->second.origIconOrigin;
                    curRot = it->second.appliedRotation;
                }
            }

            if (vertical)
            {
                RestoreLocal(btn, wx::FrameworkElement::MaxWidthProperty(), origMaxW);
                if (std::fabs(btn.MaxHeight() - widthDip) > 0.25) btn.MaxHeight(widthDip);
            }
            else
            {
                RestoreLocal(btn, wx::FrameworkElement::MaxHeightProperty(), origMaxH);
                if (std::fabs(btn.MaxWidth() - widthDip) > 0.25) btn.MaxWidth(widthDip);
            }

            // Center IconPanel and Icon; auto-rotate 90 deg on vertical taskbar
            if (iconPanel)
            {
                iconPanel.HorizontalAlignment(wx::HorizontalAlignment::Center);
                if (vertical) iconPanel.VerticalAlignment(wx::VerticalAlignment::Center);
                else RestoreLocal(iconPanel, wx::FrameworkElement::VerticalAlignmentProperty(), origPanelVAlign);
                wxc::ToolTipService::SetToolTip(iconPanel, nullptr);
            }
            if (icon)
            {
                icon.HorizontalAlignment(wx::HorizontalAlignment::Center);
                if (vertical)
                {
                    icon.VerticalAlignment(wx::VerticalAlignment::Center);
                    if (!curRot || winrt::get_abi(icon.RenderTransform()) != winrt::get_abi(curRot))
                    {
                        wxm::RotateTransform rot;
                        rot.Angle(90.0);
                        icon.RenderTransformOrigin({ 0.5f, 0.5f });
                        icon.RenderTransform(rot);
                        std::lock_guard<std::mutex> lock(g_sepMutex);
                        auto it = g_sepButtons.find(key);
                        if (it != g_sepButtons.end()) it->second.appliedRotation = rot;
                    }
                }
                else if (curRot)
                {
                    RestoreLocal(icon, wx::FrameworkElement::VerticalAlignmentProperty(), origIconVAlign);
                    RestoreLocal(icon, wx::UIElement::RenderTransformProperty(), origIconTrans);
                    RestoreLocal(icon, wx::UIElement::RenderTransformOriginProperty(), origIconOrigin);
                    std::lock_guard<std::mutex> lock(g_sepMutex);
                    auto it = g_sepButtons.find(key);
                    if (it != g_sepButtons.end()) it->second.appliedRotation = nullptr;
                }
            }

            // Suppress rounded hover/press chrome & tooltip
            if (bg) bg.Opacity(0.0);
            wxc::ToolTipService::SetToolTip(btn, nullptr);
        }
        catch (...) {}

        // Attach property guards & separator-only right-click flyout once
        bool needHook = false;
        {
            std::lock_guard<std::mutex> lock(g_sepMutex);
            auto it = g_sepButtons.find(key);
            if (it == g_sepButtons.end()) return;
            it->second.styled = true;
            needHook = !it->second.maxWidthToken.has_value();
        }

        if (needHook)
        {
            try
            {
                auto onDimChanged = [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                {
                    if (t_applyingSep) return;
                    auto fe = sender.try_as<wx::FrameworkElement>();
                    if (!fe) return;
                    if (!IsButtonStillSeparator(fe))
                    {
                        ApplyOrRestoreSeparatorOnUiThread(key);
                        return;
                    }
                    bool en = false;
                    double w = 20.0;
                    {
                        std::lock_guard<std::mutex> lock(g_sepMutex);
                        en = g_sepEnabled;
                        w = g_sepWidthDip;
                    }
                    if (!en) return;
                    bool vert = IsButtonOnVerticalTaskbar(fe);
                    SepReentryGuard g;
                    try
                    {
                        if (vert && std::fabs(fe.MaxHeight() - w) > 0.25) fe.MaxHeight(w);
                        else if (!vert && std::fabs(fe.MaxWidth() - w) > 0.25) fe.MaxWidth(w);
                    }
                    catch (...) {}
                };

                int64_t mwTok = btn.RegisterPropertyChangedCallback(wx::FrameworkElement::MaxWidthProperty(), onDimChanged);
                int64_t mhTok = btn.RegisterPropertyChangedCallback(wx::FrameworkElement::MaxHeightProperty(), onDimChanged);
                int64_t nameTok = btn.RegisterPropertyChangedCallback(
                    wxa::AutomationProperties::NameProperty(),
                    [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                    {
                        if (t_applyingSep) return;
                        auto fe = sender.try_as<wx::FrameworkElement>();
                        if (!fe) return;
                        if (!IsButtonStillSeparator(fe))
                        {
                            ApplyOrRestoreSeparatorOnUiThread(key);
                        }
                    });
                int64_t tipTok = btn.RegisterPropertyChangedCallback(
                    wxc::ToolTipService::ToolTipProperty(),
                    [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                    {
                        if (t_applyingSep) return;
                        auto fe = sender.try_as<wx::FrameworkElement>();
                        if (!fe) return;
                        if (!IsButtonStillSeparator(fe))
                        {
                            ApplyOrRestoreSeparatorOnUiThread(key);
                            return;
                        }
                        bool en = false;
                        { std::lock_guard<std::mutex> lock(g_sepMutex); en = g_sepEnabled; }
                        if (!en) return;
                        SepReentryGuard g;
                        try { wxc::ToolTipService::SetToolTip(sender, nullptr); } catch (...) {}
                    });

                std::optional<int64_t> bgTok;
                if (bg)
                {
                    bgTok = bg.RegisterPropertyChangedCallback(
                        wx::UIElement::OpacityProperty(),
                        [key, weakBtn = winrt::make_weak(btn)](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                        {
                            if (t_applyingSep) return;
                            auto ownerBtn = weakBtn.get();
                            if (!ownerBtn || !IsButtonStillSeparator(ownerBtn))
                            {
                                ApplyOrRestoreSeparatorOnUiThread(key);
                                return;
                            }
                            bool en = false;
                            { std::lock_guard<std::mutex> lock(g_sepMutex); en = g_sepEnabled; }
                            if (!en) return;
                            if (auto ui = sender.try_as<wx::UIElement>())
                            {
                                if (ui.Opacity() > 0.001)
                                {
                                    SepReentryGuard g;
                                    try { ui.Opacity(0.0); } catch (...) {}
                                }
                            }
                        });
                }

                // Separator-only right-click: consume stock JumpView and offer clean "Remove separator"
                winrt::event_token ctxTok = btn.ContextRequested(
                    [key](wx::UIElement const& sender, wxi::ContextRequestedEventArgs const& args)
                    {
                        auto fe = sender.try_as<wx::FrameworkElement>();
                        if (!fe || !IsButtonStillSeparator(fe))
                        {
                            ApplyOrRestoreSeparatorOnUiThread(key);
                            return;
                        }
                        std::wstring label;
                        std::wstring sid;
                        bool en = false;
                        {
                            std::lock_guard<std::mutex> lock(g_sepMutex);
                            en = g_sepEnabled;
                            label = g_removeMenuLabel;
                            auto it = g_sepButtons.find(key);
                            if (it != g_sepButtons.end()) sid = it->second.stableId;
                        }
                        if (!en || sid.empty()) return;
                        args.Handled(true);

                        try
                        {
                            wxc::MenuFlyout flyout;
                            wxc::MenuFlyoutItem item;
                            item.Text(label.empty() ? L"Remove separator" : label);
                            item.Click([sid](wf::IInspectable const&, wx::RoutedEventArgs const&)
                            {
                                std::lock_guard<std::mutex> lock(g_sepMutex);
                                g_pendingRemovedStableIds.push_back(TapProto::WideToUtf8(sid));
                            });
                            flyout.Items().Append(item);
                            flyout.ShowAt(fe);
                        }
                        catch (...) {}
                    });

                std::lock_guard<std::mutex> lock(g_sepMutex);
                auto it = g_sepButtons.find(key);
                if (it != g_sepButtons.end())
                {
                    it->second.maxWidthToken = mwTok;
                    it->second.maxHeightToken = mhTok;
                    it->second.btnTipToken = tipTok;
                    it->second.autoNameToken = nameTok;
                    it->second.bgOpacityToken = bgTok;
                    it->second.contextToken = ctxTok;
                }
            }
            catch (...) {}
        }
    }

    void DispatchAllSeparatorButtons()
    {
        std::vector<std::pair<void*, wuc::CoreDispatcher>> targets;
        {
            std::lock_guard<std::mutex> lock(g_sepMutex);
            for (auto it = g_sepButtons.begin(); it != g_sepButtons.end();)
            {
                if (!it->second.button.get() || !it->second.dispatcher)
                {
                    it = g_sepButtons.erase(it);
                    continue;
                }
                targets.emplace_back(it->first, it->second.dispatcher);
                ++it;
            }
        }

        for (auto& [key, disp] : targets)
        {
            try
            {
                disp.RunAsync(wuc::CoreDispatcherPriority::Normal, [key]()
                {
                    try { ApplyOrRestoreSeparatorOnUiThread(key); } catch (...) {}
                });
            }
            catch (...) {}
        }
    }
}

void TapSep_SetConfigAndApply(bool enabled, double widthDip, const std::wstring& removeMenuLabel)
{
    {
        std::lock_guard<std::mutex> lock(g_sepMutex);
        g_sepEnabled = enabled;
        g_sepWidthDip = std::clamp(widthDip, 1.0, 1000.0);
        if (!removeMenuLabel.empty()) g_removeMenuLabel = removeMenuLabel;
    }
    DispatchAllSeparatorButtons();
}

void TapSep_DisableAndRestoreAll()
{
    {
        std::lock_guard<std::mutex> lock(g_sepMutex);
        g_sepEnabled = false;
    }
    DispatchAllSeparatorButtons();
}

void TapSep_InspectTaskListButtonOnUiThread(IInspectable* taskListButtonRaw)
{
    if (!taskListButtonRaw) return;
    try
    {
        wf::IInspectable insp{ nullptr };
        winrt::copy_from_abi(insp, taskListButtonRaw);
        auto fe = insp.try_as<wx::FrameworkElement>();
        if (!fe) return;

        IUnknown* unk = nullptr;
        if (FAILED(taskListButtonRaw->QueryInterface(IID_IUnknown, reinterpret_cast<void**>(&unk))) || !unk)
            return;
        void* key = unk;
        unk->Release();

        std::wstring stableId;
        if (!IsButtonStillSeparator(fe, &stableId))
        {
            bool wasTracked = false;
            {
                std::lock_guard<std::mutex> lock(g_sepMutex);
                wasTracked = (g_sepButtons.find(key) != g_sepButtons.end());
            }
            if (wasTracked)
            {
                ApplyOrRestoreSeparatorOnUiThread(key);
            }
            return;
        }

        auto disp = fe.Dispatcher();
        if (!disp) return;

        bool needApply = false;
        {
            std::lock_guard<std::mutex> lock(g_sepMutex);
            auto it = g_sepButtons.find(key);
            if (it == g_sepButtons.end())
            {
                TrackedSeparatorButton st;
                st.key = key;
                st.stableId = stableId;
                st.button = winrt::make_weak(fe);
                st.dispatcher = disp;
                g_sepButtons.emplace(key, std::move(st));
            }
            else
            {
                it->second.stableId = stableId;
            }
            needApply = g_sepEnabled;
        }

        if (needApply)
        {
            ApplyOrRestoreSeparatorOnUiThread(key);
        }
    }
    catch (...) {}
}

int TapSep_GetTrackedCount()
{
    std::lock_guard<std::mutex> lock(g_sepMutex);
    int alive = 0;
    for (auto const& kv : g_sepButtons)
    {
        if (kv.second.button.get()) ++alive;
    }
    return alive;
}

std::vector<std::string> TapSep_ConsumeRemovedStableIds()
{
    std::lock_guard<std::mutex> lock(g_sepMutex);
    std::vector<std::string> out;
    out.swap(g_pendingRemovedStableIds);
    return out;
}

HRESULT TapSep_PinShortcut(const std::wstring& lnkPath)
{
    if (lnkPath.empty()) return E_INVALIDARG;
    PIDLIST_ABSOLUTE pidl = nullptr;
    SFGAOF attrs = 0;
    HRESULT hr = SHParseDisplayName(lnkPath.c_str(), nullptr, &pidl, 0, &attrs);
    if (FAILED(hr) || !pidl) return FAILED(hr) ? hr : E_FAIL;

    IPinManagerInterop3* mgr = nullptr;
    hr = CreatePinManager(&mgr);
    if (SUCCEEDED(hr) && mgr)
    {
        hr = mgr->PinItemFromTrustedCaller(pidl, PMC_TASKBANDPIN);
        mgr->Release();
    }
    CoTaskMemFree(pidl);
    return hr;
}

HRESULT TapSep_UnpinShortcut(const std::wstring& lnkPath, bool recoverMissingPin)
{
    if (lnkPath.empty()) return E_INVALIDARG;
    PIDLIST_ABSOLUTE pidl = nullptr;
    SFGAOF attrs = 0;
    HRESULT hr = SHParseDisplayName(lnkPath.c_str(), nullptr, &pidl, 0, &attrs);
    if (FAILED(hr) || !pidl) return FAILED(hr) ? hr : E_FAIL;

    IPinManagerInterop3* mgr = nullptr;
    hr = CreatePinManager(&mgr);
    if (SUCCEEDED(hr) && mgr)
    {
        HRESULT unpinHr = mgr->UnpinTaskbarItem(pidl, PMC_JUMPVIEWBROKER);
        if (FAILED(unpinHr) && recoverMissingPin)
        {
            if (SUCCEEDED(mgr->PinItemFromTrustedCaller(pidl, PMC_TASKBANDPIN)))
            {
                unpinHr = mgr->UnpinTaskbarItem(pidl, PMC_JUMPVIEWBROKER);
            }
        }
        hr = unpinHr;
        mgr->Release();
    }
    CoTaskMemFree(pidl);
    return hr;
}

HRESULT TapSep_MoveShortcut(const std::wstring& lnkPath, int targetIndex)
{
    if (lnkPath.empty() || targetIndex < 0) return E_INVALIDARG;
    PIDLIST_ABSOLUTE pidl = nullptr;
    SFGAOF attrs = 0;
    HRESULT hr = SHParseDisplayName(lnkPath.c_str(), nullptr, &pidl, 0, &attrs);
    if (FAILED(hr) || !pidl) return FAILED(hr) ? hr : E_FAIL;

    IPinManagerInterop3* mgr = nullptr;
    hr = CreatePinManager(&mgr);
    if (SUCCEEDED(hr) && mgr)
    {
        hr = mgr->MoveTaskbarPin(pidl, targetIndex, PMC_TASKBANDREORDER);
        mgr->Release();
    }
    CoTaskMemFree(pidl);
    return hr;
}
