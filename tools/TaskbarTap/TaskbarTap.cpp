// FluentMonitor.TaskbarTap.dll (v5)
// Official Windows XAML Diagnostics TAP (InitializeXamlDiagnosticsEx + IVisualTreeService3 + IVisualTreeServiceCallback2)
// Mirrors TranslucentTB (ExplorerTAP commit b8716c1) & Windhawk Taskbar Styler best practices:
// 1. Separate TapSite (IObjectWithSite) and non-agile VisualTreeWatcher (IVisualTreeServiceCallback2).
// 2. Calls IVisualTreeService3::AdviseVisualTreeChange on a dedicated worker thread AFTER SetSite returns.
// 3. Frees all 4 caller-owned BSTRs in OnVisualTreeChange (zero leak).
// 4. Matches DesktopWindowXamlSource (IDesktopWindowXamlSourceNative -> GetParent == Shell_TrayWnd)
//    and Taskbar.TaskbarFrame via XamlRoot().Content() (Windows 11 24H2 / 26H2 build 26300 safe).
// 5. Preserves StartButton's Margin.Left/Top/Bottom (Windhawk-friendly), only adjusts Margin.Right,
//    auto-unadvises shortly after acquiring StartButton (avoids CompVisualDiag overhead/leaks),
//    and immediately restores Margin.Right when FluentMonitor disconnects or exits.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#undef GetCurrentTime
#include "TapProtocol.h"
#include <oleauto.h>
#include <sddl.h>
#include <ocidl.h>
#include <xamlom.h>
#include <roapi.h>
#include <winstring.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <windows.ui.core.h>
#include <windows.ui.xaml.h>
#include <windows.ui.xaml.automation.h>
#include <windows.ui.xaml.hosting.h>
#include <windows.ui.xaml.hosting.desktopwindowxamlsource.h>
#include <windows.ui.xaml.media.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

using Microsoft::WRL::ChainInterfaces;
using Microsoft::WRL::ClassicCom;
using Microsoft::WRL::ComPtr;
using Microsoft::WRL::FtmBase;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;

namespace WinXaml = ABI::Windows::UI::Xaml;
namespace WinAuto = ABI::Windows::UI::Xaml::Automation;
namespace WinHost = ABI::Windows::UI::Xaml::Hosting;
namespace WinMedia = ABI::Windows::UI::Xaml::Media;
namespace WinCore = ABI::Windows::UI::Core;

// {E49A7B46-AD8F-4C27-E06D-8F1D6B9E4572}
static const CLSID CLSID_FluentMonitorTaskbarTap =
{ 0xe49a7b46, 0xad8f, 0x4c27, { 0xe0, 0x6d, 0x8f, 0x1d, 0x6b, 0x9e, 0x45, 0x72 } };

static constexpr wchar_t kPipeName[] = L"\\\\.\\pipe\\FluentMonitor.TaskbarTap.v7";

static std::atomic<long> g_dllRefCount{ 0 };

struct UniqueBstr
{
    BSTR ptr = nullptr;
    explicit UniqueBstr(BSTR p) noexcept : ptr(p) {}
    ~UniqueBstr() noexcept { if (ptr) SysFreeString(ptr); }
    UniqueBstr(const UniqueBstr&) = delete;
    UniqueBstr& operator=(const UniqueBstr&) = delete;
};

class DispatchedLambda final : public RuntimeClass<
    RuntimeClassFlags<ClassicCom>,
    WinCore::IDispatchedHandler,
    FtmBase>
{
    std::function<void()> m_fn;
public:
    explicit DispatchedLambda(std::function<void()> fn) : m_fn(std::move(fn)) {}
    HRESULT STDMETHODCALLTYPE Invoke() override
    {
        try
        {
            if (m_fn) m_fn();
        }
        catch (...) {}
        return S_OK;
    }
};

struct TrackedRootNode
{
    void* identityKey = nullptr;
    ComPtr<WinXaml::IDependencyObject> root;
    ComPtr<WinCore::ICoreDispatcher> dispatcher;
    bool isPrimary = false;
};

struct TrackedStartButton
{
    void* identityKey = nullptr;
    ComPtr<WinXaml::IFrameworkElement> element;
    ComPtr<WinCore::ICoreDispatcher> dispatcher;
    double originalRightMargin = 0.0;
    bool hasOriginalMargin = false;
    bool isPrimary = false;
};

struct PendingMarginApply
{
    void* identityKey = nullptr;
    ComPtr<WinXaml::IFrameworkElement> element;
    ComPtr<WinCore::ICoreDispatcher> dispatcher;
    double originalRightMargin = 0.0;
    double addRightDip = 0.0;
};

static bool ContainsIgnoreCase(const wchar_t* haystack, const wchar_t* needle) noexcept
{
    if (!haystack || !needle) return false;
    size_t nLen = wcslen(needle);
    if (nLen == 0) return true;
    for (const wchar_t* p = haystack; *p; ++p)
    {
        if (_wcsnicmp(p, needle, nLen) == 0) return true;
    }
    return false;
}

static std::string WideToAsciiSafe(const wchar_t* ws, size_t maxChars = 40)
{
    std::string out;
    if (!ws) return out;
    for (size_t i = 0; ws[i] && i < maxChars; ++i)
    {
        wchar_t c = ws[i];
        out.push_back((c >= 32 && c < 127) ? (char)c : '?');
    }
    return out;
}

static HRESULT GetAutomationIdOf(WinXaml::IDependencyObject* depObj, std::wstring& outId)
{
    outId.clear();
    if (!depObj) return E_POINTER;

    HSTRING_HEADER hdr{};
    HSTRING className = nullptr;
    const wchar_t* name = RuntimeClass_Windows_UI_Xaml_Automation_AutomationProperties;
    HRESULT hr = WindowsCreateStringReference(name, (UINT32)wcslen(name), &hdr, &className);
    if (FAILED(hr)) return hr;

    ComPtr<WinAuto::IAutomationPropertiesStatics> statics;
    hr = RoGetActivationFactory(className, IID_PPV_ARGS(&statics));
    if (FAILED(hr) || !statics) return hr;

    HSTRING idStr = nullptr;
    hr = statics->GetAutomationId(depObj, &idStr);
    if (SUCCEEDED(hr) && idStr)
    {
        UINT32 len = 0;
        const wchar_t* raw = WindowsGetStringRawBuffer(idStr, &len);
        if (raw && len > 0) outId.assign(raw, len);
        WindowsDeleteString(idStr);
    }
    return hr;
}

static HRESULT GetElementNameOf(WinXaml::IFrameworkElement* fe, std::wstring& outName)
{
    outName.clear();
    if (!fe) return E_POINTER;
    HSTRING h = nullptr;
    HRESULT hr = fe->get_Name(&h);
    if (SUCCEEDED(hr) && h)
    {
        UINT32 len = 0;
        const wchar_t* raw = WindowsGetStringRawBuffer(h, &len);
        if (raw && len > 0) outName.assign(raw, len);
        WindowsDeleteString(h);
    }
    return hr;
}

static HRESULT GetRuntimeClassNameOf(IInspectable* insp, std::wstring& outCls)
{
    outCls.clear();
    if (!insp) return E_POINTER;
    HSTRING h = nullptr;
    HRESULT hr = insp->GetRuntimeClassName(&h);
    if (SUCCEEDED(hr) && h)
    {
        UINT32 len = 0;
        const wchar_t* raw = WindowsGetStringRawBuffer(h, &len);
        if (raw && len > 0) outCls.assign(raw, len);
        WindowsDeleteString(h);
    }
    return hr;
}

static HRESULT GetVisualTreeHelper(ComPtr<WinMedia::IVisualTreeHelperStatics>& outVth)
{
    HSTRING_HEADER hdr{};
    HSTRING className = nullptr;
    const wchar_t* name = RuntimeClass_Windows_UI_Xaml_Media_VisualTreeHelper;
    HRESULT hr = WindowsCreateStringReference(name, (UINT32)wcslen(name), &hdr, &className);
    if (FAILED(hr)) return hr;
    return RoGetActivationFactory(className, IID_PPV_ARGS(&outVth));
}

static void* GetComIdentity(IUnknown* unk)
{
    if (!unk) return nullptr;
    ComPtr<IUnknown> canon;
    if (SUCCEEDED(unk->QueryInterface(IID_PPV_ARGS(&canon))) && canon)
        return canon.Get();
    return unk;
}

static void* GetXamlRootContentIdentity(IInspectable* elementInsp)
{
    if (!elementInsp) return nullptr;
    ComPtr<WinXaml::IUIElement10> ui10;
    if (FAILED(elementInsp->QueryInterface(IID_PPV_ARGS(&ui10))) || !ui10) return nullptr;
    ComPtr<WinXaml::IXamlRoot> xr;
    if (FAILED(ui10->get_XamlRoot(&xr)) || !xr) return nullptr;
    ComPtr<WinXaml::IUIElement> content;
    if (FAILED(xr->get_Content(&content)) || !content) return nullptr;
    return GetComIdentity(content.Get());
}

// Preserves Left/Top/Bottom margins (Windhawk mod compatible!) and only adjusts Margin.Right.
// Returns false if the element is no longer live/attached to a XamlRoot (so caller can evict stale handles).
static bool ApplyMarginRightOnUiThread(WinXaml::IFrameworkElement* fe, double originalRight, double addRightDip)
{
    if (!fe) return false;
    if (!GetXamlRootContentIdentity(fe)) return false;
    WinXaml::Thickness cur{};
    if (FAILED(fe->get_Margin(&cur))) return false;
    double targetRight = originalRight + addRightDip;
    if (std::fabs(cur.Right - targetRight) < 0.25) return true;
    cur.Right = targetRight;
    return SUCCEEDED(fe->put_Margin(cur));
}

static void DispatchMarginApply(const PendingMarginApply& item, std::function<void(void*)> onStale = nullptr)
{
    if (!item.element || !item.dispatcher) return;
    auto fe = item.element;
    void* key = item.identityKey;
    double origRight = item.originalRightMargin;
    double addRightDip = item.addRightDip;

    auto handler = Microsoft::WRL::Make<DispatchedLambda>([fe, key, origRight, addRightDip, onStale]()
    {
        if (!ApplyMarginRightOnUiThread(fe.Get(), origRight, addRightDip))
        {
            if (onStale && key) onStale(key);
        }
    });
    if (!handler) return;

    ComPtr<ABI::Windows::Foundation::IAsyncAction> asyncAction;
    item.dispatcher->RunAsync(WinCore::CoreDispatcherPriority_Normal, handler.Get(), &asyncAction);
}

static void DispatchBatch(const std::vector<PendingMarginApply>& batch, const std::function<void(void*)>& onStale = nullptr)
{
    for (const auto& item : batch)
    {
        try { DispatchMarginApply(item, onStale); } catch (...) {}
    }
}

class SpacerManager
{
    std::mutex m_mutex;
    std::unordered_map<void*, TrackedStartButton> m_startButtons;
    std::unordered_map<void*, TrackedRootNode> m_roots;
    std::unordered_set<void*> m_primaryRootContents;
    std::vector<std::string> m_typeSamples;
    double m_desiredRightDip = 0.0;

    std::atomic<int> m_sitesAttached{ 0 };
    std::atomic<int> m_totalAdds{ 0 };
    std::atomic<int> m_xamlSourcesSeen{ 0 };
    std::atomic<int> m_taskbarFramesSeen{ 0 };
    std::atomic<int> m_unadvisedCount{ 0 };
    std::atomic<HRESULT> m_lastAdviseHr{ S_OK };
    std::atomic<bool> m_pipeStarted{ false };
    std::atomic<bool> m_stopPipe{ false };
    std::thread m_pipeThread;

    SpacerManager() = default;

    std::vector<PendingMarginApply> CollectApplyBatchLocked(double rightDip)
    {
        std::vector<PendingMarginApply> batch;
        bool anyPrimary = false;
        for (const auto& kv : m_startButtons)
        {
            if (kv.second.isPrimary) { anyPrimary = true; break; }
        }

        bool appliedOne = false;
        for (auto& kv : m_startButtons)
        {
            auto& sb = kv.second;
            if (!sb.element || !sb.dispatcher || !sb.hasOriginalMargin) continue;
            bool shouldApply = anyPrimary ? sb.isPrimary : !appliedOne;
            double value = shouldApply ? rightDip : 0.0;
            PendingMarginApply p;
            p.identityKey = sb.identityKey;
            p.element = sb.element;
            p.dispatcher = sb.dispatcher;
            p.originalRightMargin = sb.originalRightMargin;
            p.addRightDip = value;
            batch.push_back(std::move(p));
            if (shouldApply) appliedOne = true;
        }
        return batch;
    }

    std::string BuildTypesLocked() const
    {
        std::string s;
        for (size_t i = 0; i < m_typeSamples.size(); ++i)
        {
            if (i > 0) s.push_back(',');
            s += m_typeSamples[i];
        }
        return s;
    }

    void PipeServerLoop()
    {
        HRESULT hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        bool comInited = SUCCEEDED(hrInit);

        PSECURITY_DESCRIPTOR sd = nullptr;
        try
        {
            SECURITY_ATTRIBUTES sa{};
            sa.nLength = sizeof(sa);
            if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    L"D:(A;;GA;;;BA)(A;;GA;;;SY)(A;;GRGW;;;AU)",
                    SDDL_REVISION_1, &sd, nullptr))
            {
                sa.lpSecurityDescriptor = sd;
            }

            while (!m_stopPipe.load())
            {
                HANDLE hPipe = CreateNamedPipeW(
                    kPipeName,
                    PIPE_ACCESS_DUPLEX,
                    PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                    1,
                    16384,
                    16384,
                    0,
                    sd ? &sa : nullptr);

                if (hPipe == INVALID_HANDLE_VALUE)
                {
                    Sleep(500);
                    continue;
                }

                BOOL connected = ConnectNamedPipe(hPipe, nullptr)
                    ? TRUE
                    : (GetLastError() == ERROR_PIPE_CONNECTED);

                if (connected && !m_stopPipe.load())
                {
                    std::string acc;
                    char buf[4096];
                    DWORD readBytes = 0;
                    bool quitRequested = false;

                    while (!m_stopPipe.load() && ReadFile(hPipe, buf, sizeof(buf) - 1, &readBytes, nullptr) && readBytes > 0)
                    {
                        acc.append(buf, readBytes);
                        size_t pos = 0;
                        while ((pos = acc.find('\n')) != std::string::npos)
                        {
                            std::string line = acc.substr(0, pos);
                            acc.erase(0, pos + 1);
                            while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) line.pop_back();

                            int count = 0;
                            int prim = 0;
                            double applied = 0.0;
                            std::string types;
                            std::string customReply;

                            if (line == "QUIT")
                            {
                                SetDesiredRightDip(0.0, count, prim);
                                TapClock_DisableAndRestoreAll();
                                TapSep_DisableAndRestoreAll();
                                quitRequested = true;
                                m_stopPipe.store(true);
                            }
                            else if (line.rfind("SET ", 0) == 0)
                            {
                                double val = std::strtod(line.c_str() + 4, nullptr);
                                SetDesiredRightDip(val, count, prim);
                                applied = val;
                            }
                            else if (line.rfind("CLOCK_APPLY ", 0) == 0)
                            {
                                TapProto::ClockApplyPayload payload;
                                if (TapProto::ParseClockPayload(std::string_view(line).substr(12), payload))
                                {
                                    TapClock_SetPayloadAndApply(payload);
                                    if (TapClock_GetTrackedCount() == 0) RescanAllRootsAsync();
                                }
                                std::lock_guard<std::mutex> lock(m_mutex);
                                count = (int)m_startButtons.size();
                                for (const auto& kv : m_startButtons) if (kv.second.isPrimary) ++prim;
                                applied = m_desiredRightDip;
                            }
                            else if (line == "CLOCK_OFF")
                            {
                                TapClock_DisableAndRestoreAll();
                                std::lock_guard<std::mutex> lock(m_mutex);
                                count = (int)m_startButtons.size();
                                for (const auto& kv : m_startButtons) if (kv.second.isPrimary) ++prim;
                                applied = m_desiredRightDip;
                            }
                            else if (line.rfind("SEP_CONFIG ", 0) == 0)
                            {
                                // Format: SEP_CONFIG <0|1> <widthDip> <b64RemoveLabel>
                                std::string_view rest = std::string_view(line).substr(11);
                                size_t s1 = rest.find(' ');
                                size_t s2 = (s1 != std::string_view::npos) ? rest.find(' ', s1 + 1) : std::string_view::npos;
                                if (s1 != std::string_view::npos)
                                {
                                    bool en = TapProto::ParseInt(rest.substr(0, s1), 0) != 0;
                                    std::string wStr(s2 != std::string_view::npos ? rest.substr(s1 + 1, s2 - s1 - 1) : rest.substr(s1 + 1));
                                    double w = std::strtod(wStr.c_str(), nullptr);
                                    std::wstring lbl = (s2 != std::string_view::npos)
                                        ? TapProto::Base64DecodeUtf8ToWide(rest.substr(s2 + 1))
                                        : L"";
                                    TapSep_SetConfigAndApply(en, w, lbl);
                                    if (en) RescanAllRootsAsync();
                                }
                                std::lock_guard<std::mutex> lock(m_mutex);
                                count = (int)m_startButtons.size();
                                for (const auto& kv : m_startButtons) if (kv.second.isPrimary) ++prim;
                                applied = m_desiredRightDip;
                            }
                            else if (line.rfind("SEP_PIN ", 0) == 0)
                            {
                                std::wstring lnk = TapProto::Base64DecodeUtf8ToWide(std::string_view(line).substr(8));
                                HRESULT hr = TapSep_PinShortcut(lnk);
                                if (SUCCEEDED(hr)) RescanAllRootsAsync();
                                char rbuf[128];
                                std::snprintf(rbuf, sizeof(rbuf), "OK op=PIN hr=0x%08X seps=%d\n", (unsigned int)hr, TapSep_GetTrackedCount());
                                customReply = rbuf;
                            }
                            else if (line.rfind("SEP_UNPIN ", 0) == 0)
                            {
                                std::wstring lnk = TapProto::Base64DecodeUtf8ToWide(std::string_view(line).substr(10));
                                HRESULT hr = TapSep_UnpinShortcut(lnk, true);
                                RescanAllRootsAsync();
                                char rbuf[128];
                                std::snprintf(rbuf, sizeof(rbuf), "OK op=UNPIN hr=0x%08X seps=%d\n", (unsigned int)hr, TapSep_GetTrackedCount());
                                customReply = rbuf;
                            }
                            else if (line.rfind("SEP_MOVE ", 0) == 0)
                            {
                                std::string_view rest = std::string_view(line).substr(9);
                                size_t sp = rest.find(' ');
                                HRESULT hr = E_INVALIDARG;
                                if (sp != std::string_view::npos)
                                {
                                    int idx = TapProto::ParseInt(rest.substr(0, sp), -1);
                                    std::wstring lnk = TapProto::Base64DecodeUtf8ToWide(rest.substr(sp + 1));
                                    hr = TapSep_MoveShortcut(lnk, idx);
                                }
                                char rbuf[128];
                                std::snprintf(rbuf, sizeof(rbuf), "OK op=MOVE hr=0x%08X seps=%d\n", (unsigned int)hr, TapSep_GetTrackedCount());
                                customReply = rbuf;
                            }
                            else if (line == "SEP_REFRESH")
                            {
                                RescanAllRootsAsync();
                                std::lock_guard<std::mutex> lock(m_mutex);
                                count = (int)m_startButtons.size();
                                for (const auto& kv : m_startButtons) if (kv.second.isPrimary) ++prim;
                                applied = m_desiredRightDip;
                            }
                            else if (line == "PING")
                            {
                                std::lock_guard<std::mutex> lock(m_mutex);
                                count = (int)m_startButtons.size();
                                for (const auto& kv : m_startButtons)
                                    if (kv.second.isPrimary) ++prim;
                                applied = m_desiredRightDip;
                            }

                            if (!customReply.empty())
                            {
                                DWORD written = 0;
                                WriteFile(hPipe, customReply.data(), (DWORD)customReply.size(), &written, nullptr);
                                FlushFileBuffers(hPipe);
                            }
                            else
                            {
                                {
                                    std::lock_guard<std::mutex> lock(m_mutex);
                                    types = BuildTypesLocked();
                                }

                                auto removedIds = TapSep_ConsumeRemovedStableIds();
                                std::string removedCsv;
                                for (size_t i = 0; i < removedIds.size(); ++i)
                                {
                                    if (i > 0) removedCsv.push_back(',');
                                    removedCsv += removedIds[i];
                                }

                                char reply[1024];
                                int n = std::snprintf(
                                    reply, sizeof(reply),
                                    "OK count=%d applied=%.1f sites=%d add=%d src=%d frames=%d prim=%d unadv=%d clocks=%d seps=%d removed=[%s] hr=0x%08X types=[%s]\n",
                                    count, applied,
                                    m_sitesAttached.load(),
                                    m_totalAdds.load(),
                                    m_xamlSourcesSeen.load(),
                                    m_taskbarFramesSeen.load(),
                                    prim,
                                    m_unadvisedCount.load(),
                                    TapClock_GetTrackedCount(),
                                    TapSep_GetTrackedCount(),
                                    removedCsv.c_str(),
                                    (unsigned int)m_lastAdviseHr.load(),
                                    types.c_str());
                                if (n > 0)
                                {
                                    DWORD written = 0;
                                    WriteFile(hPipe, reply, (DWORD)n, &written, nullptr);
                                    FlushFileBuffers(hPipe);
                                }
                            }
                            if (quitRequested) break;
                        }
                        if (quitRequested) break;
                    }

                    // Client exited/crashed/closed -> immediately restore StartButton.Margin.Right & Clock;
                    // keep pinned separator shortcuts intact (positions survive reboot), only release XAML overrides!
                    int d1 = 0, d2 = 0;
                    SetDesiredRightDip(0.0, d1, d2);
                    TapClock_DisableAndRestoreAll();
                    TapSep_DisableAndRestoreAll();
                }

                DisconnectNamedPipe(hPipe);
                CloseHandle(hPipe);
            }
        }
        catch (...) {}

        if (sd) LocalFree(sd);
        if (comInited) CoUninitialize();
    }

public:
    static SpacerManager& Instance()
    {
        static SpacerManager* s_inst = new SpacerManager();
        return *s_inst;
    }

    void EnsurePipeStarted()
    {
        m_sitesAttached.fetch_add(1);
        bool expected = false;
        if (m_pipeStarted.compare_exchange_strong(expected, true))
        {
            m_stopPipe.store(false);
            m_pipeThread = std::thread([this]() { PipeServerLoop(); });
            m_pipeThread.detach();
        }
    }

    void NoteAdviseResult(HRESULT hr) { m_lastAdviseHr.store(hr); }
    void NoteXamlSource() { m_xamlSourcesSeen.fetch_add(1); }
    void NoteTaskbarFrame() { m_taskbarFramesSeen.fetch_add(1); }
    void NoteUnadvised() { m_unadvisedCount.fetch_add(1); }

    void EvictStartButton(void* key)
    {
        if (!key) return;
        std::lock_guard<std::mutex> lock(m_mutex);
        m_startButtons.erase(key);
    }

    void EvictRoot(void* key)
    {
        if (!key) return;
        std::lock_guard<std::mutex> lock(m_mutex);
        m_roots.erase(key);
    }

    void RescanAllRootsAsync()
    {
        std::vector<TrackedRootNode> snapshot;
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            snapshot.reserve(m_roots.size());
            for (const auto& kv : m_roots)
            {
                if (kv.second.root && kv.second.dispatcher)
                    snapshot.push_back(kv.second);
            }
        }

        for (auto& item : snapshot)
        {
            auto root = item.root;
            void* key = item.identityKey;
            bool isPrim = item.isPrimary;
            auto handler = Microsoft::WRL::Make<DispatchedLambda>([this, root, key, isPrim]()
            {
                if (!GetXamlRootContentIdentity(root.Get()))
                {
                    EvictRoot(key);
                    return;
                }
                ScanTaskbarSubtreeOnUiThread(root.Get(), isPrim);
            });
            if (!handler) continue;
            ComPtr<ABI::Windows::Foundation::IAsyncAction> asyncAction;
            item.dispatcher->RunAsync(WinCore::CoreDispatcherPriority_Normal, handler.Get(), &asyncAction);
        }
    }

    void NoteAdd(const wchar_t* typeName)
    {
        m_totalAdds.fetch_add(1);
        if (!typeName || !*typeName) return;

        bool priority =
            ContainsIgnoreCase(typeName, L"DesktopWindowXamlSource") ||
            ContainsIgnoreCase(typeName, L"TaskbarFrame") ||
            ContainsIgnoreCase(typeName, L"ExperienceToggleButton") ||
            ContainsIgnoreCase(typeName, L"SystemTray") ||
            ContainsIgnoreCase(typeName, L"Taskbar.");

        std::lock_guard<std::mutex> lock(m_mutex);
        if (!priority && m_typeSamples.size() >= 6) return;
        if (m_typeSamples.size() >= 12) return;
        std::string s = WideToAsciiSafe(typeName, 36);
        if (s.empty()) return;
        for (const auto& ex : m_typeSamples)
            if (ex == s) return;
        m_typeSamples.push_back(std::move(s));
    }

    void MarkPrimaryRootContent(void* contentId)
    {
        if (!contentId) return;
        std::lock_guard<std::mutex> lock(m_mutex);
        m_primaryRootContents.insert(contentId);
    }

    bool IsPrimaryRootContent(void* contentId)
    {
        if (!contentId) return false;
        std::lock_guard<std::mutex> lock(m_mutex);
        return m_primaryRootContents.count(contentId) > 0;
    }

    int GetStartButtonCount()
    {
        std::lock_guard<std::mutex> lock(m_mutex);
        return (int)m_startButtons.size();
    }

    void SetDesiredRightDip(double dip, int& outCount, int& outPrimary)
    {
        if (dip < 0.0) dip = 0.0;
        if (dip > 900.0) dip = 900.0;

        std::vector<PendingMarginApply> batch;
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            m_desiredRightDip = dip;
            outCount = (int)m_startButtons.size();
            outPrimary = 0;
            for (const auto& kv : m_startButtons)
                if (kv.second.isPrimary) ++outPrimary;
            batch = CollectApplyBatchLocked(dip);
        }
        DispatchBatch(batch, [this](void* staleKey) { EvictStartButton(staleKey); });
    }

    // Must run on the element's XAML UI thread (e.g. directly inside OnVisualTreeChange).
    void RegisterStartButtonOnUiThread(
        WinXaml::IFrameworkElement* fe,
        WinCore::ICoreDispatcher* disp,
        bool isPrimary)
    {
        if (!fe || !disp) return;
        void* key = GetComIdentity(fe);
        if (!key) return;

        double origRight = 0.0;
        double desiredToApply = 0.0;
        bool shouldApplyNow = false;

        {
            std::lock_guard<std::mutex> lock(m_mutex);
            auto it = m_startButtons.find(key);
            if (it == m_startButtons.end())
            {
                WinXaml::Thickness orig{};
                if (FAILED(fe->get_Margin(&orig))) return;
                TrackedStartButton sb;
                sb.identityKey = key;
                sb.element = fe;
                sb.dispatcher = disp;
                sb.originalRightMargin = orig.Right;
                sb.hasOriginalMargin = true;
                sb.isPrimary = isPrimary;
                origRight = orig.Right;
                m_startButtons[key] = std::move(sb);
            }
            else
            {
                if (isPrimary) it->second.isPrimary = true;
                origRight = it->second.originalRightMargin;
            }

            bool anyPrimary = false;
            for (const auto& kv : m_startButtons)
                if (kv.second.isPrimary) { anyPrimary = true; break; }

            if (m_desiredRightDip > 0.5)
            {
                bool isTarget = anyPrimary ? m_startButtons[key].isPrimary : (m_startButtons.size() == 1);
                if (isTarget)
                {
                    desiredToApply = m_desiredRightDip;
                    shouldApplyNow = true;
                }
            }
        }

        if (shouldApplyNow)
        {
            ApplyMarginRightOnUiThread(fe, origRight, desiredToApply);
        }
    }

    // Walks a Taskbar.TaskbarFrame or DesktopWindowXamlSource.Content subtree on the UI thread.
    // Simultaneously discovers StartButton, SystemTray.DateTimeIconContent, and Taskbar.TaskListButton nodes.
    void ScanTaskbarSubtreeOnUiThread(WinXaml::IDependencyObject* rootNode, bool forcePrimary)
    {
        if (!rootNode) return;

        ComPtr<WinCore::ICoreDispatcher> disp;
        if (FAILED(rootNode->get_Dispatcher(&disp)) || !disp) return;

        void* rootKey = GetComIdentity(rootNode);
        if (rootKey)
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            auto it = m_roots.find(rootKey);
            if (it == m_roots.end())
            {
                TrackedRootNode rn;
                rn.identityKey = rootKey;
                rn.root = rootNode;
                rn.dispatcher = disp;
                rn.isPrimary = forcePrimary;
                m_roots[rootKey] = std::move(rn);
            }
            else if (forcePrimary)
            {
                it->second.isPrimary = true;
            }
        }

        ComPtr<WinMedia::IVisualTreeHelperStatics> vth;
        if (FAILED(GetVisualTreeHelper(vth)) || !vth) return;

        struct Item { ComPtr<WinXaml::IDependencyObject> obj; int depth; };
        std::vector<Item> stack;
        stack.reserve(256);
        stack.push_back({ rootNode, 0 });

        bool foundTray = forcePrimary;
        std::vector<ComPtr<WinXaml::IFrameworkElement>> starts;
        int visited = 0;
        constexpr int kMaxVisited = 3500;
        constexpr int kMaxDepth = 26;

        while (!stack.empty() && visited < kMaxVisited)
        {
            auto cur = std::move(stack.back());
            stack.pop_back();
            if (!cur.obj) continue;
            ++visited;

            ComPtr<WinXaml::IFrameworkElement> fe;
            if (SUCCEEDED(cur.obj.As(&fe)) && fe)
            {
                std::wstring cls;
                GetRuntimeClassNameOf(fe.Get(), cls);
                std::wstring nm;
                GetElementNameOf(fe.Get(), nm);

                if (!foundTray &&
                    (ContainsIgnoreCase(cls.c_str(), L"SystemTrayFrame") ||
                     ContainsIgnoreCase(cls.c_str(), L"SystemTray") ||
                     ContainsIgnoreCase(nm.c_str(), L"SystemTrayFrame")))
                {
                    foundTray = true;
                }

                if (ContainsIgnoreCase(cls.c_str(), L"DateTimeIconContent"))
                {
                    TapClock_TrackElementOnUiThread(cur.obj.Get());
                }
                else if (_wcsicmp(cls.c_str(), L"Taskbar.TaskListButton") == 0)
                {
                    TapSep_InspectTaskListButtonOnUiThread(cur.obj.Get());
                }

                std::wstring autoId;
                GetAutomationIdOf(cur.obj.Get(), autoId);
                if (autoId == L"StartButton" || _wcsicmp(nm.c_str(), L"StartButton") == 0)
                {
                    starts.push_back(fe);
                }
            }

            if (cur.depth >= kMaxDepth) continue;
            INT32 childCount = 0;
            if (SUCCEEDED(vth->GetChildrenCount(cur.obj.Get(), &childCount)) && childCount > 0)
            {
                if (childCount > 128) childCount = 128;
                for (INT32 i = childCount - 1; i >= 0; --i)
                {
                    ComPtr<WinXaml::IDependencyObject> child;
                    if (SUCCEEDED(vth->GetChild(cur.obj.Get(), i, &child)) && child)
                    {
                        stack.push_back({ child, cur.depth + 1 });
                    }
                }
            }
        }

        for (auto& sb : starts)
        {
            RegisterStartButtonOnUiThread(sb.Get(), disp.Get(), foundTray);
        }
    }
};

// Non-agile VisualTreeWatcher implementing IVisualTreeServiceCallback2 (exact TranslucentTB & Styler pattern).
class VisualTreeWatcher final : public RuntimeClass<
    RuntimeClassFlags<ClassicCom>,
    ChainInterfaces<IVisualTreeServiceCallback2, IVisualTreeServiceCallback>>
{
    ComPtr<IXamlDiagnostics> m_diag;
    ComPtr<IVisualTreeService3> m_vts3;
    ComPtr<IVisualTreeService> m_vts;
    std::mutex m_sourcesMutex;
    std::unordered_set<InstanceHandle> m_xamlSources;
    std::atomic<bool> m_unadvised{ false };
    std::atomic<bool> m_scheduledUnadvise{ false };

    bool CheckIsPrimarySource(WinHost::IDesktopWindowXamlSource* src, void** outContentId)
    {
        if (outContentId) *outContentId = nullptr;
        if (!src) return false;
        HWND primaryTray = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (!primaryTray) return false;

        ComPtr<IDesktopWindowXamlSourceNative> nativeSrc;
        if (FAILED(src->QueryInterface(IID_PPV_ARGS(&nativeSrc))) || !nativeSrc) return false;
        HWND bridgeHwnd = nullptr;
        if (FAILED(nativeSrc->get_WindowHandle(&bridgeHwnd)) || !bridgeHwnd) return false;

        bool isPrimary = (GetParent(bridgeHwnd) == primaryTray);
        if (isPrimary)
        {
            ComPtr<WinXaml::IUIElement> content;
            if (SUCCEEDED(src->get_Content(&content)) && content && outContentId)
            {
                *outContentId = GetComIdentity(content.Get());
            }
        }
        return isPrimary;
    }

    void ScheduleAutoUnadviseOnceFound()
    {
        if (SpacerManager::Instance().GetStartButtonCount() <= 0) return;
        bool expected = false;
        if (!m_scheduledUnadvise.compare_exchange_strong(expected, true)) return;

        ComPtr<VisualTreeWatcher> self(this);
        std::thread([self]()
        {
            Sleep(2200);
            self->UnadviseSafe();
        }).detach();
    }

public:
    explicit VisualTreeWatcher(IUnknown* site)
    {
        g_dllRefCount.fetch_add(1);
        if (site)
        {
            site->QueryInterface(IID_PPV_ARGS(&m_diag));
            site->QueryInterface(IID_PPV_ARGS(&m_vts3));
            site->QueryInterface(IID_PPV_ARGS(&m_vts));
        }
    }

    ~VisualTreeWatcher() override
    {
        g_dllRefCount.fetch_sub(1);
    }

    // Must be called AFTER SetSite returns - spawns a dedicated worker thread to call
    // IVisualTreeService3::AdviseVisualTreeChange (avoids Advising::RunOnUIThread hang/skip!).
    void StartAdvisingAsync()
    {
        ComPtr<VisualTreeWatcher> self(this);
        std::thread([self]()
        {
            HRESULT hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            bool comInited = SUCCEEDED(hrInit);
            try
            {
                HRESULT hr = E_NOINTERFACE;
                if (self->m_vts3)
                    hr = self->m_vts3->AdviseVisualTreeChange(self.Get());
                else if (self->m_vts)
                    hr = self->m_vts->AdviseVisualTreeChange(self.Get());
                SpacerManager::Instance().NoteAdviseResult(hr);
            }
            catch (...) {}
            if (comInited) CoUninitialize();
        }).detach();
    }

    void UnadviseSafe()
    {
        bool expected = false;
        if (!m_unadvised.compare_exchange_strong(expected, true)) return;
        try
        {
            if (m_vts3) m_vts3->UnadviseVisualTreeChange(this);
            else if (m_vts) m_vts->UnadviseVisualTreeChange(this);
            SpacerManager::Instance().NoteUnadvised();
        }
        catch (...) {}
    }

    HRESULT STDMETHODCALLTYPE OnVisualTreeChange(
        ParentChildRelation /*relation*/,
        VisualElement element,
        VisualMutationType mutationType) override
    {
        // Always take ownership and free the 4 BSTRs allocated by Windows.UI.Xaml.dll
        UniqueBstr bFile(element.SrcInfo.FileName);
        UniqueBstr bHash(element.SrcInfo.Hash);
        UniqueBstr bName(element.Name);
        UniqueBstr bType(element.Type);

        try
        {
            if (mutationType == Add)
            {
                SpacerManager::Instance().NoteAdd(bType.ptr);
                if (!m_diag || !bType.ptr) return S_OK;

                if (_wcsicmp(bType.ptr, L"Windows.UI.Xaml.Hosting.DesktopWindowXamlSource") == 0)
                {
                    SpacerManager::Instance().NoteXamlSource();
                    {
                        std::lock_guard<std::mutex> lock(m_sourcesMutex);
                        m_xamlSources.insert(element.Handle);
                    }

                    ComPtr<IInspectable> insp;
                    if (SUCCEEDED(m_diag->GetIInspectableFromHandle(element.Handle, &insp)) && insp)
                    {
                        ComPtr<WinHost::IDesktopWindowXamlSource> src;
                        if (SUCCEEDED(insp.As(&src)) && src)
                        {
                            void* contentId = nullptr;
                            bool isPrim = CheckIsPrimarySource(src.Get(), &contentId);
                            if (isPrim && contentId)
                            {
                                SpacerManager::Instance().MarkPrimaryRootContent(contentId);
                            }
                            ComPtr<WinXaml::IUIElement> content;
                            if (SUCCEEDED(src->get_Content(&content)) && content)
                            {
                                ComPtr<WinXaml::IDependencyObject> dep;
                                if (SUCCEEDED(content.As(&dep)) && dep)
                                {
                                    SpacerManager::Instance().ScanTaskbarSubtreeOnUiThread(dep.Get(), isPrim);
                                    ScheduleAutoUnadviseOnceFound();
                                }
                            }
                        }
                    }
                }
                else if (_wcsicmp(bType.ptr, L"Taskbar.TaskbarFrame") == 0)
                {
                    SpacerManager::Instance().NoteTaskbarFrame();
                    ComPtr<IInspectable> insp;
                    if (SUCCEEDED(m_diag->GetIInspectableFromHandle(element.Handle, &insp)) && insp)
                    {
                        void* rootContentId = GetXamlRootContentIdentity(insp.Get());
                        bool isPrimary = SpacerManager::Instance().IsPrimaryRootContent(rootContentId);

                        if (!isPrimary && rootContentId)
                        {
                            // Match against recorded DesktopWindowXamlSource handles (TranslucentTB commit b8716c1)
                            std::vector<InstanceHandle> srcCopy;
                            {
                                std::lock_guard<std::mutex> lock(m_sourcesMutex);
                                srcCopy.assign(m_xamlSources.begin(), m_xamlSources.end());
                            }
                            for (InstanceHandle sh : srcCopy)
                            {
                                ComPtr<IInspectable> sInsp;
                                if (FAILED(m_diag->GetIInspectableFromHandle(sh, &sInsp)) || !sInsp) continue;
                                ComPtr<WinHost::IDesktopWindowXamlSource> src;
                                if (FAILED(sInsp.As(&src)) || !src) continue;
                                void* sContentId = nullptr;
                                bool sPrim = CheckIsPrimarySource(src.Get(), &sContentId);
                                if (sPrim && sContentId && sContentId == rootContentId)
                                {
                                    isPrimary = true;
                                    SpacerManager::Instance().MarkPrimaryRootContent(rootContentId);
                                    break;
                                }
                            }
                        }

                        ComPtr<WinXaml::IDependencyObject> dep;
                        if (SUCCEEDED(insp.As(&dep)) && dep)
                        {
                            SpacerManager::Instance().ScanTaskbarSubtreeOnUiThread(dep.Get(), isPrimary);
                            ScheduleAutoUnadviseOnceFound();
                        }
                    }
                }
                else if (ContainsIgnoreCase(bType.ptr, L"DateTimeIconContent"))
                {
                    ComPtr<IInspectable> insp;
                    if (SUCCEEDED(m_diag->GetIInspectableFromHandle(element.Handle, &insp)) && insp)
                    {
                        TapClock_TrackElementOnUiThread(insp.Get());
                    }
                }
                else if (_wcsicmp(bType.ptr, L"Taskbar.TaskListButton") == 0)
                {
                    ComPtr<IInspectable> insp;
                    if (SUCCEEDED(m_diag->GetIInspectableFromHandle(element.Handle, &insp)) && insp)
                    {
                        TapSep_InspectTaskListButtonOnUiThread(insp.Get());
                    }
                }
                else if (ContainsIgnoreCase(bType.ptr, L"ExperienceToggleButton") ||
                         (bName.ptr && _wcsicmp(bName.ptr, L"StartButton") == 0))
                {
                    ComPtr<IInspectable> insp;
                    if (SUCCEEDED(m_diag->GetIInspectableFromHandle(element.Handle, &insp)) && insp)
                    {
                        ComPtr<WinXaml::IDependencyObject> dep;
                        ComPtr<WinXaml::IFrameworkElement> fe;
                        if (SUCCEEDED(insp.As(&dep)) && SUCCEEDED(insp.As(&fe)))
                        {
                            std::wstring autoId;
                            GetAutomationIdOf(dep.Get(), autoId);
                            bool isStart = (autoId == L"StartButton") ||
                                           (bName.ptr && _wcsicmp(bName.ptr, L"StartButton") == 0);
                            if (isStart)
                            {
                                ComPtr<WinCore::ICoreDispatcher> disp;
                                if (SUCCEEDED(dep->get_Dispatcher(&disp)) && disp)
                                {
                                    void* rootContentId = GetXamlRootContentIdentity(insp.Get());
                                    bool isPrimary = SpacerManager::Instance().IsPrimaryRootContent(rootContentId);
                                    SpacerManager::Instance().RegisterStartButtonOnUiThread(fe.Get(), disp.Get(), isPrimary);
                                    ScheduleAutoUnadviseOnceFound();
                                }
                            }
                        }
                    }
                }
            }
            else if (mutationType == Remove)
            {
                std::lock_guard<std::mutex> lock(m_sourcesMutex);
                m_xamlSources.erase(element.Handle);
            }
        }
        catch (...) {}
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnElementStateChanged(
        InstanceHandle,
        VisualElementState,
        LPCWSTR) override
    {
        return S_OK;
    }
};

class TapSite final : public RuntimeClass<
    RuntimeClassFlags<ClassicCom>,
    IObjectWithSite,
    FtmBase>
{
    std::mutex m_mutex;
    ComPtr<IUnknown> m_site;
    ComPtr<VisualTreeWatcher> m_watcher;

public:
    TapSite() { g_dllRefCount.fetch_add(1); }
    ~TapSite() override { g_dllRefCount.fetch_sub(1); }

    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* pUnkSite) override
    {
        try
        {
            ComPtr<VisualTreeWatcher> oldWatcher;
            ComPtr<VisualTreeWatcher> newWatcher;

            if (pUnkSite)
            {
                newWatcher = Microsoft::WRL::Make<VisualTreeWatcher>(pUnkSite);
            }

            {
                std::lock_guard<std::mutex> lock(m_mutex);
                oldWatcher = std::move(m_watcher);
                m_watcher = newWatcher;
                m_site = pUnkSite;
            }

            if (oldWatcher) oldWatcher->UnadviseSafe();
            if (!pUnkSite) return S_OK;

            SpacerManager::Instance().EnsurePipeStarted();

            // Crucial: spawn AdviseVisualTreeChange AFTER SetSite is ready to return!
            if (newWatcher) newWatcher->StartAdvisingAsync();
            return S_OK;
        }
        catch (...)
        {
            return E_FAIL;
        }
    }

    HRESULT STDMETHODCALLTYPE GetSite(REFIID riid, void** ppvSite) override
    {
        try
        {
            if (!ppvSite) return E_POINTER;
            *ppvSite = nullptr;
            ComPtr<IUnknown> copy;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                copy = m_site;
            }
            if (!copy) return E_FAIL;
            return copy.CopyTo(riid, ppvSite);
        }
        catch (...)
        {
            return E_FAIL;
        }
    }
};

class TapClassFactory final : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IClassFactory>
{
public:
    TapClassFactory() { g_dllRefCount.fetch_add(1); }
    ~TapClassFactory() override { g_dllRefCount.fetch_sub(1); }

    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override
    {
        try
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;
            if (pUnkOuter) return CLASS_E_NOAGGREGATION;
            auto site = Microsoft::WRL::Make<TapSite>();
            if (!site) return E_OUTOFMEMORY;
            return site.CopyTo(riid, ppvObject);
        }
        catch (...)
        {
            return E_FAIL;
        }
    }

    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override
    {
        if (fLock) g_dllRefCount.fetch_add(1);
        else g_dllRefCount.fetch_sub(1);
        return S_OK;
    }
};

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    try
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (!IsEqualCLSID(rclsid, CLSID_FluentMonitorTaskbarTap)) return CLASS_E_CLASSNOTAVAILABLE;
        auto factory = Microsoft::WRL::Make<TapClassFactory>();
        if (!factory) return E_OUTOFMEMORY;
        return factory.CopyTo(riid, ppv);
    }
    catch (...)
    {
        return E_FAIL;
    }
}

STDAPI DllCanUnloadNow()
{
    return g_dllRefCount.load() == 0 ? S_OK : S_FALSE;
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}
