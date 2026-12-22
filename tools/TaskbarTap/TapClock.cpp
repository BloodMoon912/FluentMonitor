// TapClock.cpp — Pure C++/WinRT Win11 Taskbar Clock customization inside explorer.exe
// Drives SystemTray.DateTimeIconContent (all monitors) via official XAML Diagnostics TAP:
// - Custom top/bottom text with RegisterPropertyChangedCallback re-entrancy guards
// - StackPanel MaxWidth / Spacing + full independent TimeStyle / DateStyle typography
// - Custom ToolTip (Append / Replace) on DateTimeIconContent or hosting button
// - Clean full restoration of original local values & text when disabled or disconnected

#include <unknwn.h>
#include <inspectable.h>
#include "TapProtocol.h"

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Text.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Interop.h>
#include <winrt/Windows.UI.Xaml.Markup.h>
#include <winrt/Windows.UI.Xaml.Media.h>

#include <algorithm>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <unordered_map>
#include <vector>

namespace wf = winrt::Windows::Foundation;
namespace wui = winrt::Windows::UI;
namespace wut = winrt::Windows::UI::Text;
namespace wx = winrt::Windows::UI::Xaml;
namespace wxc = winrt::Windows::UI::Xaml::Controls;
namespace wxm = winrt::Windows::UI::Xaml::Media;
namespace wxk = winrt::Windows::UI::Xaml::Markup;
namespace wuc = winrt::Windows::UI::Core;

namespace
{
    thread_local bool t_applyingClock = false;

    struct ReentryGuard
    {
        bool prev;
        ReentryGuard() noexcept : prev(t_applyingClock) { t_applyingClock = true; }
        ~ReentryGuard() noexcept { t_applyingClock = prev; }
    };

    struct TrackedClockNode
    {
        void* key = nullptr;
        winrt::weak_ref<wx::FrameworkElement> root;
        winrt::weak_ref<wxc::StackPanel> stackPanel;
        winrt::weak_ref<wxc::TextBlock> timeBlock;
        winrt::weak_ref<wxc::TextBlock> dateBlock;
        winrt::weak_ref<wx::FrameworkElement> tooltipHost;
        wuc::CoreDispatcher dispatcher{ nullptr };

        bool originalsCaptured = false;
        std::wstring origTimeText;
        std::wstring origDateText;
        wf::IInspectable origTimeVis{ nullptr };
        wf::IInspectable origDateVis{ nullptr };
        bool tooltipOrigCaptured = false;
        std::wstring origTooltipBaseText;
        wf::IInspectable origTooltipLocal{ nullptr };

        std::optional<int64_t> timeTextToken;
        std::optional<int64_t> dateTextToken;
        std::optional<int64_t> timeVisToken;
        std::optional<int64_t> dateVisToken;
        std::optional<int64_t> tooltipToken;
        bool customized = false;
    };

    std::mutex g_clockMutex;
    TapProto::ClockApplyPayload g_clockPayload;
    std::unordered_map<void*, TrackedClockNode> g_clockNodes;

    wx::FrameworkElement FindChildByName(const wx::DependencyObject& parent, std::wstring_view targetName)
    {
        if (!parent) return nullptr;
        int count = wxm::VisualTreeHelper::GetChildrenCount(parent);
        for (int i = 0; i < count; ++i)
        {
            auto child = wxm::VisualTreeHelper::GetChild(parent, i);
            auto fe = child.try_as<wx::FrameworkElement>();
            if (fe && fe.Name() == targetName) return fe;
        }
        return nullptr;
    }

    bool LocateClockChildren(
        const wx::FrameworkElement& dateTimeRoot,
        wxc::StackPanel& outStack,
        wxc::TextBlock& outTime,
        wxc::TextBlock& outDate)
    {
        outStack = nullptr;
        outTime = nullptr;
        outDate = nullptr;
        if (!dateTimeRoot) return false;

        auto grid = FindChildByName(dateTimeRoot, L"ContainerGrid").try_as<wxc::Grid>();
        if (grid && grid.Children().Size() > 0)
        {
            outStack = grid.Children().GetAt(0).try_as<wxc::StackPanel>();
        }

        // Fallback BFS if future Win11 template adjusts ContainerGrid structure
        if (!outStack)
        {
            std::vector<wx::DependencyObject> q;
            q.push_back(dateTimeRoot);
            for (size_t idx = 0; idx < q.size() && idx < 64; ++idx)
            {
                auto cur = q[idx];
                if (auto sp = cur.try_as<wxc::StackPanel>())
                {
                    outStack = sp;
                    break;
                }
                int n = wxm::VisualTreeHelper::GetChildrenCount(cur);
                for (int i = 0; i < n; ++i)
                    q.push_back(wxm::VisualTreeHelper::GetChild(cur, i));
            }
        }

        if (!outStack) return false;

        for (auto const& child : outStack.Children())
        {
            auto tb = child.try_as<wxc::TextBlock>();
            if (!tb) continue;
            auto name = tb.Name();
            if (name == L"TimeInnerTextBlock") outTime = tb;
            else if (name == L"DateInnerTextBlock") outDate = tb;
        }

        // Positional fallback if names ever differ
        if (!outTime || !outDate)
        {
            std::vector<wxc::TextBlock> tbs;
            for (auto const& child : outStack.Children())
            {
                if (auto tb = child.try_as<wxc::TextBlock>()) tbs.push_back(tb);
            }
            if (!outTime && tbs.size() >= 1) outTime = tbs[0];
            if (!outDate && tbs.size() >= 2) outDate = tbs[1];
        }

        return outTime != nullptr && outDate != nullptr;
    }

    wx::FrameworkElement FindTooltipHost(const wx::FrameworkElement& dateTimeRoot)
    {
        if (!dateTimeRoot) return nullptr;
        wx::DependencyObject cur = dateTimeRoot;
        wx::FrameworkElement fallback = dateTimeRoot;
        for (int depth = 0; depth < 6 && cur; ++depth)
        {
            if (auto fe = cur.try_as<wx::FrameworkElement>())
            {
                try
                {
                    auto tip = wxc::ToolTipService::GetToolTip(fe);
                    if (tip) return fe;
                }
                catch (...) {}

                std::wstring cls = winrt::get_class_name(fe).c_str();
                if (cls.find(L"OmniButton") != std::wstring::npos ||
                    cls.find(L"NotifyIconView") != std::wstring::npos ||
                    cls.find(L"Stack") != std::wstring::npos)
                {
                    fallback = fe;
                }
            }
            cur = wxm::VisualTreeHelper::GetParent(cur);
        }
        return fallback;
    }

    std::wstring ExtractTooltipText(const wf::IInspectable& tipObj)
    {
        if (!tipObj) return {};
        try
        {
            if (auto s = tipObj.try_as<wf::IReference<winrt::hstring>>())
                return s.Value().c_str();
        }
        catch (...) {}
        try
        {
            auto h = winrt::unbox_value_or<winrt::hstring>(tipObj, L"");
            if (!h.empty()) return h.c_str();
        }
        catch (...) {}
        try
        {
            if (auto tt = tipObj.try_as<wxc::ToolTip>())
            {
                auto content = tt.Content();
                if (content)
                {
                    auto h = winrt::unbox_value_or<winrt::hstring>(content, L"");
                    if (!h.empty()) return h.c_str();
                }
            }
        }
        catch (...) {}
        return {};
    }

    void RestoreLocalValue(
        const wx::DependencyObject& obj,
        const wx::DependencyProperty& prop,
        const wf::IInspectable& origLocal)
    {
        if (!obj) return;
        try
        {
            if (!origLocal || origLocal == wx::DependencyProperty::UnsetValue())
                obj.ClearValue(prop);
            else
                obj.SetValue(prop, origLocal);
        }
        catch (...) {}
    }

    void ClearTextBlockStyle(const wxc::TextBlock& tb)
    {
        if (!tb) return;
        try
        {
            tb.ClearValue(wxc::TextBlock::TextWrappingProperty());
            tb.ClearValue(wxc::TextBlock::TextTrimmingProperty());
            tb.ClearValue(wxc::TextBlock::ForegroundProperty());
            tb.ClearValue(wxc::TextBlock::TextAlignmentProperty());
            tb.ClearValue(wxc::TextBlock::FontSizeProperty());
            tb.ClearValue(wxc::TextBlock::FontFamilyProperty());
            tb.ClearValue(wxc::TextBlock::FontWeightProperty());
            tb.ClearValue(wxc::TextBlock::FontStyleProperty());
            tb.ClearValue(wxc::TextBlock::FontStretchProperty());
            tb.ClearValue(wxc::TextBlock::CharacterSpacingProperty());
            tb.ClearValue(wxc::TextBlock::LineHeightProperty());
            tb.ClearValue(wxc::TextBlock::LineStackingStrategyProperty());
        }
        catch (...) {}
    }

    void ApplyTextBlockStyle(
        const wxc::TextBlock& tb,
        const TapProto::ClockLineStyle& st,
        bool noWrap)
    {
        if (!tb) return;
        if (st.hidden)
        {
            tb.Visibility(wx::Visibility::Collapsed);
            return;
        }

        tb.Visibility(wx::Visibility::Visible);

        if (noWrap)
        {
            tb.TextWrapping(wx::TextWrapping::NoWrap);
            tb.TextTrimming(wx::TextTrimming::CharacterEllipsis);
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::TextWrappingProperty());
            tb.ClearValue(wxc::TextBlock::TextTrimmingProperty());
        }

        if (!st.textColor.empty())
        {
            try
            {
                auto col = wxk::XamlBindingHelper::ConvertValue(
                    winrt::xaml_typename<wui::Color>(),
                    winrt::box_value(st.textColor)).as<wui::Color>();
                tb.Foreground(wxm::SolidColorBrush{ col });
            }
            catch (...) { tb.ClearValue(wxc::TextBlock::ForegroundProperty()); }
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::ForegroundProperty());
        }

        if (!st.textAlignment.empty())
        {
            try
            {
                auto align = wxk::XamlBindingHelper::ConvertValue(
                    winrt::xaml_typename<wx::TextAlignment>(),
                    winrt::box_value(st.textAlignment)).as<wx::TextAlignment>();
                tb.TextAlignment(align);
            }
            catch (...) { tb.TextAlignment(wx::TextAlignment::End); }
        }
        else
        {
            tb.TextAlignment(wx::TextAlignment::End);
        }

        if (st.fontSize > 0) tb.FontSize(st.fontSize);
        else tb.ClearValue(wxc::TextBlock::FontSizeProperty());

        if (!st.fontFamily.empty())
        {
            try
            {
                tb.FontFamily(wxm::FontFamily(st.fontFamily));
            }
            catch (...) { tb.ClearValue(wxc::TextBlock::FontFamilyProperty()); }
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::FontFamilyProperty());
        }

        if (!st.fontWeight.empty())
        {
            try
            {
                auto fw = wxk::XamlBindingHelper::ConvertValue(
                    winrt::xaml_typename<wut::FontWeight>(),
                    winrt::box_value(st.fontWeight)).as<wut::FontWeight>();
                tb.FontWeight(fw);
            }
            catch (...) { tb.ClearValue(wxc::TextBlock::FontWeightProperty()); }
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::FontWeightProperty());
        }

        if (!st.fontStyle.empty())
        {
            try
            {
                auto fs = wxk::XamlBindingHelper::ConvertValue(
                    winrt::xaml_typename<wut::FontStyle>(),
                    winrt::box_value(st.fontStyle)).as<wut::FontStyle>();
                tb.FontStyle(fs);
            }
            catch (...) { tb.ClearValue(wxc::TextBlock::FontStyleProperty()); }
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::FontStyleProperty());
        }

        if (!st.fontStretch.empty())
        {
            try
            {
                auto fstr = wxk::XamlBindingHelper::ConvertValue(
                    winrt::xaml_typename<wut::FontStretch>(),
                    winrt::box_value(st.fontStretch)).as<wut::FontStretch>();
                tb.FontStretch(fstr);
            }
            catch (...) { tb.ClearValue(wxc::TextBlock::FontStretchProperty()); }
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::FontStretchProperty());
        }

        if (st.characterSpacing != 0) tb.CharacterSpacing(st.characterSpacing);
        else tb.ClearValue(wxc::TextBlock::CharacterSpacingProperty());

        if (st.lineHeight > 0)
        {
            tb.LineHeight(st.lineHeight);
            tb.LineStackingStrategy(wx::LineStackingStrategy::BlockLineHeight);
        }
        else
        {
            tb.ClearValue(wxc::TextBlock::LineHeightProperty());
            tb.ClearValue(wxc::TextBlock::LineStackingStrategyProperty());
        }
    }

    void UnregisterNodeCallbacks(TrackedClockNode& node)
    {
        if (auto tb = node.timeBlock.get())
        {
            if (node.timeTextToken)
            {
                try { tb.UnregisterPropertyChangedCallback(wxc::TextBlock::TextProperty(), *node.timeTextToken); } catch (...) {}
            }
            if (node.timeVisToken)
            {
                try { tb.UnregisterPropertyChangedCallback(wx::UIElement::VisibilityProperty(), *node.timeVisToken); } catch (...) {}
            }
        }
        if (auto tb = node.dateBlock.get())
        {
            if (node.dateTextToken)
            {
                try { tb.UnregisterPropertyChangedCallback(wxc::TextBlock::TextProperty(), *node.dateTextToken); } catch (...) {}
            }
            if (node.dateVisToken)
            {
                try { tb.UnregisterPropertyChangedCallback(wx::UIElement::VisibilityProperty(), *node.dateVisToken); } catch (...) {}
            }
        }
        if (auto host = node.tooltipHost.get())
        {
            if (node.tooltipToken)
            {
                try { host.UnregisterPropertyChangedCallback(wxc::ToolTipService::ToolTipProperty(), *node.tooltipToken); } catch (...) {}
            }
        }
        node.timeTextToken.reset();
        node.dateTextToken.reset();
        node.timeVisToken.reset();
        node.dateVisToken.reset();
        node.tooltipToken.reset();
    }

    void ApplyOrRestoreNodeOnUiThread(void* key)
    {
        if (!key) return;
        ReentryGuard guard;

        TapProto::ClockApplyPayload payload;
        wx::FrameworkElement root{ nullptr };
        wxc::StackPanel sp{ nullptr };
        wxc::TextBlock timeTb{ nullptr };
        wxc::TextBlock dateTb{ nullptr };
        wx::FrameworkElement tipHost{ nullptr };
        bool needCaptureOriginals = false;
        bool wasCustomized = false;
        std::wstring origTimeText, origDateText, origTipBase;
        wf::IInspectable origTimeVis{ nullptr }, origDateVis{ nullptr }, origTipLocal{ nullptr };

        {
            std::lock_guard<std::mutex> lock(g_clockMutex);
            auto it = g_clockNodes.find(key);
            if (it == g_clockNodes.end()) return;
            payload = g_clockPayload;
            root = it->second.root.get();
            if (!root)
            {
                g_clockNodes.erase(it);
                return;
            }
            sp = it->second.stackPanel.get();
            timeTb = it->second.timeBlock.get();
            dateTb = it->second.dateBlock.get();
            tipHost = it->second.tooltipHost.get();
            needCaptureOriginals = !it->second.originalsCaptured;
            wasCustomized = it->second.customized;
            origTimeText = it->second.origTimeText;
            origDateText = it->second.origDateText;
            origTimeVis = it->second.origTimeVis;
            origDateVis = it->second.origDateVis;
            origTipBase = it->second.origTooltipBaseText;
            origTipLocal = it->second.origTooltipLocal;
        }

        if (!sp || !timeTb || !dateTb)
        {
            if (!LocateClockChildren(root, sp, timeTb, dateTb)) return;
            tipHost = FindTooltipHost(root);
            std::lock_guard<std::mutex> lock(g_clockMutex);
            auto it = g_clockNodes.find(key);
            if (it == g_clockNodes.end()) return;
            it->second.stackPanel = winrt::make_weak(sp);
            it->second.timeBlock = winrt::make_weak(timeTb);
            it->second.dateBlock = winrt::make_weak(dateTb);
            it->second.tooltipHost = winrt::make_weak(tipHost);
        }

        if (needCaptureOriginals)
        {
            try
            {
                origTimeText = timeTb.Text().c_str();
                origDateText = dateTb.Text().c_str();
                origTimeVis = timeTb.ReadLocalValue(wx::UIElement::VisibilityProperty());
                origDateVis = dateTb.ReadLocalValue(wx::UIElement::VisibilityProperty());
                if (tipHost)
                {
                    origTipLocal = tipHost.ReadLocalValue(wxc::ToolTipService::ToolTipProperty());
                    origTipBase = ExtractTooltipText(wxc::ToolTipService::GetToolTip(tipHost));
                }
                std::lock_guard<std::mutex> lock(g_clockMutex);
                auto it = g_clockNodes.find(key);
                if (it != g_clockNodes.end())
                {
                    it->second.origTimeText = origTimeText;
                    it->second.origDateText = origDateText;
                    it->second.origTimeVis = origTimeVis;
                    it->second.origDateVis = origDateVis;
                    it->second.origTooltipLocal = origTipLocal;
                    it->second.origTooltipBaseText = origTipBase;
                    it->second.tooltipOrigCaptured = (tipHost != nullptr);
                    it->second.originalsCaptured = true;
                }
            }
            catch (...) {}
        }

        if (!payload.enabled)
        {
            if (!wasCustomized) return;
            {
                std::lock_guard<std::mutex> lock(g_clockMutex);
                auto it = g_clockNodes.find(key);
                if (it != g_clockNodes.end())
                {
                    UnregisterNodeCallbacks(it->second);
                    it->second.customized = false;
                }
            }

            try
            {
                sp.ClearValue(wx::FrameworkElement::MaxWidthProperty());
                sp.ClearValue(wxc::StackPanel::SpacingProperty());
                ClearTextBlockStyle(timeTb);
                ClearTextBlockStyle(dateTb);
                RestoreLocalValue(timeTb, wx::UIElement::VisibilityProperty(), origTimeVis);
                RestoreLocalValue(dateTb, wx::UIElement::VisibilityProperty(), origDateVis);
                if (!origTimeText.empty()) timeTb.Text(origTimeText);
                if (!origDateText.empty()) dateTb.Text(origDateText);
                if (tipHost) RestoreLocalValue(tipHost, wxc::ToolTipService::ToolTipProperty(), origTipLocal);
            }
            catch (...) {}
            return;
        }

        // Apply StackPanel layout
        try
        {
            if (payload.maxWidth > 0) sp.MaxWidth(payload.maxWidth);
            else sp.ClearValue(wx::FrameworkElement::MaxWidthProperty());

            if (payload.textSpacing != 0) sp.Spacing(payload.textSpacing);
            else sp.ClearValue(wxc::StackPanel::SpacingProperty());

            bool noWrap = payload.maxWidth > 0;
            ApplyTextBlockStyle(timeTb, payload.topStyle, noWrap);
            ApplyTextBlockStyle(dateTb, payload.bottomStyle, noWrap);

            if (!payload.topStyle.hidden)
            {
                if (!payload.useDefaultTop)
                {
                    if (std::wstring_view(timeTb.Text()) != payload.topText)
                        timeTb.Text(payload.topText);
                }
                else if (!origTimeText.empty() && wasCustomized)
                {
                    timeTb.Text(origTimeText);
                }
            }

            if (!payload.bottomStyle.hidden)
            {
                if (!payload.useDefaultBottom)
                {
                    if (std::wstring_view(dateTb.Text()) != payload.bottomText)
                        dateTb.Text(payload.bottomText);
                }
                else if (!origDateText.empty() && wasCustomized)
                {
                    dateTb.Text(origDateText);
                }
            }

            if (tipHost)
            {
                if (payload.hasTooltip && !payload.tooltipText.empty())
                {
                    std::wstring finalTip;
                    if (payload.replaceTooltip || origTipBase.empty())
                        finalTip = payload.tooltipText;
                    else
                        finalTip = origTipBase + L"\r\n\r\n" + payload.tooltipText;
                    wxc::ToolTipService::SetToolTip(tipHost, winrt::box_value(finalTip));
                }
                else if (wasCustomized)
                {
                    RestoreLocalValue(tipHost, wxc::ToolTipService::ToolTipProperty(), origTipLocal);
                }
            }
        }
        catch (...) {}

        // Ensure callbacks are registered so Windows minute/visibility updates cannot wipe custom text
        bool needRegister = false;
        {
            std::lock_guard<std::mutex> lock(g_clockMutex);
            auto it = g_clockNodes.find(key);
            if (it == g_clockNodes.end()) return;
            it->second.customized = true;
            needRegister = !it->second.timeTextToken.has_value();
        }

        if (needRegister)
        {
            try
            {
                int64_t tText = timeTb.RegisterPropertyChangedCallback(
                    wxc::TextBlock::TextProperty(),
                    [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                    {
                        if (t_applyingClock) return;
                        auto tb = sender.try_as<wxc::TextBlock>();
                        if (!tb) return;
                        std::wstring curText = tb.Text().c_str();
                        std::wstring wanted;
                        bool overrideText = false;
                        {
                            std::lock_guard<std::mutex> lock(g_clockMutex);
                            auto it = g_clockNodes.find(key);
                            if (it != g_clockNodes.end()) it->second.origTimeText = curText;
                            if (g_clockPayload.enabled && !g_clockPayload.useDefaultTop && !g_clockPayload.topStyle.hidden)
                            {
                                overrideText = true;
                                wanted = g_clockPayload.topText;
                            }
                        }
                        if (overrideText && curText != wanted)
                        {
                            ReentryGuard g;
                            try { tb.Text(wanted); } catch (...) {}
                        }
                    });

                int64_t dText = dateTb.RegisterPropertyChangedCallback(
                    wxc::TextBlock::TextProperty(),
                    [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                    {
                        if (t_applyingClock) return;
                        auto tb = sender.try_as<wxc::TextBlock>();
                        if (!tb) return;
                        std::wstring curText = tb.Text().c_str();
                        std::wstring wanted;
                        bool overrideText = false;
                        {
                            std::lock_guard<std::mutex> lock(g_clockMutex);
                            auto it = g_clockNodes.find(key);
                            if (it != g_clockNodes.end()) it->second.origDateText = curText;
                            if (g_clockPayload.enabled && !g_clockPayload.useDefaultBottom && !g_clockPayload.bottomStyle.hidden)
                            {
                                overrideText = true;
                                wanted = g_clockPayload.bottomText;
                            }
                        }
                        if (overrideText && curText != wanted)
                        {
                            ReentryGuard g;
                            try { tb.Text(wanted); } catch (...) {}
                        }
                    });

                int64_t tVis = timeTb.RegisterPropertyChangedCallback(
                    wx::UIElement::VisibilityProperty(),
                    [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                    {
                        if (t_applyingClock) return;
                        auto tb = sender.try_as<wxc::TextBlock>();
                        if (!tb) return;
                        bool shouldHide = false;
                        {
                            std::lock_guard<std::mutex> lock(g_clockMutex);
                            shouldHide = g_clockPayload.enabled && g_clockPayload.topStyle.hidden;
                        }
                        if (shouldHide && tb.Visibility() != wx::Visibility::Collapsed)
                        {
                            ReentryGuard g;
                            try { tb.Visibility(wx::Visibility::Collapsed); } catch (...) {}
                        }
                    });

                int64_t dVis = dateTb.RegisterPropertyChangedCallback(
                    wx::UIElement::VisibilityProperty(),
                    [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                    {
                        if (t_applyingClock) return;
                        auto tb = sender.try_as<wxc::TextBlock>();
                        if (!tb) return;
                        bool shouldHide = false;
                        {
                            std::lock_guard<std::mutex> lock(g_clockMutex);
                            shouldHide = g_clockPayload.enabled && g_clockPayload.bottomStyle.hidden;
                        }
                        if (shouldHide && tb.Visibility() != wx::Visibility::Collapsed)
                        {
                            ReentryGuard g;
                            try { tb.Visibility(wx::Visibility::Collapsed); } catch (...) {}
                        }
                    });

                std::optional<int64_t> tipTok;
                if (tipHost)
                {
                    tipTok = tipHost.RegisterPropertyChangedCallback(
                        wxc::ToolTipService::ToolTipProperty(),
                        [key](wx::DependencyObject const& sender, wx::DependencyProperty const&)
                        {
                            if (t_applyingClock) return;
                            auto fe = sender.try_as<wx::FrameworkElement>();
                            if (!fe) return;
                            std::wstring rawTip = ExtractTooltipText(wxc::ToolTipService::GetToolTip(fe));
                            std::wstring finalTip;
                            bool shouldSet = false;
                            {
                                std::lock_guard<std::mutex> lock(g_clockMutex);
                                auto it = g_clockNodes.find(key);
                                if (it != g_clockNodes.end() && !rawTip.empty())
                                    it->second.origTooltipBaseText = rawTip;
                                if (g_clockPayload.enabled && g_clockPayload.hasTooltip && !g_clockPayload.tooltipText.empty())
                                {
                                    shouldSet = true;
                                    if (g_clockPayload.replaceTooltip || rawTip.empty())
                                        finalTip = g_clockPayload.tooltipText;
                                    else
                                        finalTip = rawTip + L"\r\n\r\n" + g_clockPayload.tooltipText;
                                }
                            }
                            if (shouldSet && rawTip != finalTip)
                            {
                                ReentryGuard g;
                                try { wxc::ToolTipService::SetToolTip(fe, winrt::box_value(finalTip)); } catch (...) {}
                            }
                        });
                }

                std::lock_guard<std::mutex> lock(g_clockMutex);
                auto it = g_clockNodes.find(key);
                if (it != g_clockNodes.end())
                {
                    it->second.timeTextToken = tText;
                    it->second.dateTextToken = dText;
                    it->second.timeVisToken = tVis;
                    it->second.dateVisToken = dVis;
                    it->second.tooltipToken = tipTok;
                }
            }
            catch (...) {}
        }
    }

    void DispatchAllClockNodes()
    {
        std::vector<std::pair<void*, wuc::CoreDispatcher>> targets;
        {
            std::lock_guard<std::mutex> lock(g_clockMutex);
            for (auto it = g_clockNodes.begin(); it != g_clockNodes.end();)
            {
                if (!it->second.root.get() || !it->second.dispatcher)
                {
                    it = g_clockNodes.erase(it);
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
                    try { ApplyOrRestoreNodeOnUiThread(key); } catch (...) {}
                });
            }
            catch (...) {}
        }
    }
}

void TapClock_TrackElementOnUiThread(IInspectable* dateTimeIconContentRaw)
{
    if (!dateTimeIconContentRaw) return;
    try
    {
        winrt::Windows::Foundation::IInspectable insp{ nullptr };
        winrt::copy_from_abi(insp, dateTimeIconContentRaw);
        auto fe = insp.try_as<wx::FrameworkElement>();
        if (!fe) return;

        IUnknown* unk = nullptr;
        if (FAILED(dateTimeIconContentRaw->QueryInterface(IID_IUnknown, reinterpret_cast<void**>(&unk))) || !unk)
            return;
        void* key = unk;
        unk->Release();

        auto disp = fe.Dispatcher();
        if (!disp) return;

        bool needApply = false;
        {
            std::lock_guard<std::mutex> lock(g_clockMutex);
            auto it = g_clockNodes.find(key);
            if (it == g_clockNodes.end())
            {
                TrackedClockNode node;
                node.key = key;
                node.root = winrt::make_weak(fe);
                node.dispatcher = disp;
                g_clockNodes.emplace(key, std::move(node));
            }
            needApply = g_clockPayload.enabled;
        }

        if (needApply)
        {
            ApplyOrRestoreNodeOnUiThread(key);
        }
    }
    catch (...) {}
}

void TapClock_SetPayloadAndApply(const TapProto::ClockApplyPayload& payload)
{
    {
        std::lock_guard<std::mutex> lock(g_clockMutex);
        g_clockPayload = payload;
    }
    DispatchAllClockNodes();
}

void TapClock_DisableAndRestoreAll()
{
    {
        std::lock_guard<std::mutex> lock(g_clockMutex);
        g_clockPayload = TapProto::ClockApplyPayload{};
        g_clockPayload.enabled = false;
    }
    DispatchAllClockNodes();
}

int TapClock_GetTrackedCount()
{
    std::lock_guard<std::mutex> lock(g_clockMutex);
    int alive = 0;
    for (auto const& kv : g_clockNodes)
    {
        if (kv.second.root.get()) ++alive;
    }
    return alive;
}
