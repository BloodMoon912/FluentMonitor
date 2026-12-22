#pragma once

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#undef GetCurrentTime

#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

struct IInspectable;

namespace TapProto
{
    static constexpr wchar_t kSeparatorMarker[] = L".FMSEP8F3.";

    inline std::wstring Utf8ToWide(std::string_view utf8)
    {
        if (utf8.empty()) return {};
        int len = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), (int)utf8.size(), nullptr, 0);
        if (len <= 0) return {};
        std::wstring out((size_t)len, L'\0');
        MultiByteToWideChar(CP_UTF8, 0, utf8.data(), (int)utf8.size(), out.data(), len);
        return out;
    }

    inline std::string WideToUtf8(std::wstring_view wide)
    {
        if (wide.empty()) return {};
        int len = WideCharToMultiByte(CP_UTF8, 0, wide.data(), (int)wide.size(), nullptr, 0, nullptr, nullptr);
        if (len <= 0) return {};
        std::string out((size_t)len, '\0');
        WideCharToMultiByte(CP_UTF8, 0, wide.data(), (int)wide.size(), out.data(), len, nullptr, nullptr);
        return out;
    }

    inline std::string Base64DecodeBytes(std::string_view input)
    {
        static constexpr int8_t kTable[256] = {
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,62,-1,-1,-1,63,
            52,53,54,55,56,57,58,59,60,61,-1,-1,-1,-1,-1,-1,
            -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9,10,11,12,13,14,
            15,16,17,18,19,20,21,22,23,24,25,-1,-1,-1,-1,-1,
            -1,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,
            41,42,43,44,45,46,47,48,49,50,51,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,
            -1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1
        };

        std::string out;
        out.reserve((input.size() * 3) / 4);
        int val = 0;
        int valb = -8;
        for (unsigned char c : input)
        {
            if (c == '=') break;
            int8_t d = kTable[c];
            if (d < 0) continue;
            val = (val << 6) | d;
            valb += 6;
            if (valb >= 0)
            {
                out.push_back((char)((val >> valb) & 0xFF));
                valb -= 8;
            }
        }
        return out;
    }

    inline std::wstring Base64DecodeUtf8ToWide(std::string_view b64)
    {
        return Utf8ToWide(Base64DecodeBytes(b64));
    }

    inline std::vector<std::string_view> SplitTabs(std::string_view s)
    {
        std::vector<std::string_view> parts;
        size_t pos = 0;
        while (pos <= s.size())
        {
            size_t next = s.find('\t', pos);
            if (next == std::string_view::npos)
            {
                parts.push_back(s.substr(pos));
                break;
            }
            parts.push_back(s.substr(pos, next - pos));
            pos = next + 1;
        }
        return parts;
    }

    inline int ParseInt(std::string_view s, int fallback = 0)
    {
        if (s.empty()) return fallback;
        std::string tmp(s);
        char* end = nullptr;
        long v = std::strtol(tmp.c_str(), &end, 10);
        return (end && *end == '\0') ? (int)v : fallback;
    }

    struct ClockLineStyle
    {
        bool hidden = false;
        std::wstring textColor;
        std::wstring textAlignment;
        int fontSize = 0;
        std::wstring fontFamily;
        std::wstring fontWeight;
        std::wstring fontStyle;
        std::wstring fontStretch;
        int characterSpacing = 0;
        int lineHeight = 0;
    };

    struct ClockApplyPayload
    {
        bool enabled = false;
        bool useDefaultTop = true;
        bool useDefaultBottom = true;
        std::wstring topText;
        std::wstring bottomText;
        bool hasTooltip = false;
        bool replaceTooltip = false;
        std::wstring tooltipText;
        int maxWidth = 0;
        int textSpacing = 0;
        ClockLineStyle topStyle;
        ClockLineStyle bottomStyle;
    };

    // Format of decoded CLOCK_APPLY UTF-8 payload (28 tab-separated fields):
    //  0: useDefaultTop (0/1)
    //  1: topText
    //  2: useDefaultBottom (0/1)
    //  3: bottomText
    //  4: hasTooltip (0/1)
    //  5: replaceTooltip (0/1)
    //  6: tooltipText
    //  7: maxWidth
    //  8: textSpacing
    //  9..18: topStyle (hidden, color, align, fontSize, fontFamily, fontWeight, fontStyle, fontStretch, charSpacing, lineHeight)
    // 19..28: bottomStyle (same 10 fields)
    // Inside text fields, literal newlines are encoded as \n and tabs as \t (backslash escaped as \\).
    inline std::wstring UnescapeField(std::string_view utf8)
    {
        std::string unescaped;
        unescaped.reserve(utf8.size());
        for (size_t i = 0; i < utf8.size(); ++i)
        {
            if (utf8[i] == '\\' && i + 1 < utf8.size())
            {
                char n = utf8[++i];
                if (n == 'n') unescaped.push_back('\n');
                else if (n == 'r') unescaped.push_back('\r');
                else if (n == 't') unescaped.push_back('\t');
                else unescaped.push_back(n);
            }
            else
            {
                unescaped.push_back(utf8[i]);
            }
        }
        return Utf8ToWide(unescaped);
    }

    inline bool ParseClockPayload(std::string_view b64Payload, ClockApplyPayload& out)
    {
        std::string raw = Base64DecodeBytes(b64Payload);
        auto f = SplitTabs(raw);
        if (f.size() < 29) return false;

        out = ClockApplyPayload{};
        out.enabled = true;
        out.useDefaultTop = ParseInt(f[0], 1) != 0;
        out.topText = UnescapeField(f[1]);
        out.useDefaultBottom = ParseInt(f[2], 1) != 0;
        out.bottomText = UnescapeField(f[3]);
        out.hasTooltip = ParseInt(f[4], 0) != 0;
        out.replaceTooltip = ParseInt(f[5], 0) != 0;
        out.tooltipText = UnescapeField(f[6]);
        out.maxWidth = ParseInt(f[7], 0);
        out.textSpacing = ParseInt(f[8], 0);

        auto parseStyle = [&](size_t baseIdx, ClockLineStyle& st)
        {
            st.hidden = ParseInt(f[baseIdx + 0], 0) != 0;
            st.textColor = UnescapeField(f[baseIdx + 1]);
            st.textAlignment = UnescapeField(f[baseIdx + 2]);
            st.fontSize = ParseInt(f[baseIdx + 3], 0);
            st.fontFamily = UnescapeField(f[baseIdx + 4]);
            st.fontWeight = UnescapeField(f[baseIdx + 5]);
            st.fontStyle = UnescapeField(f[baseIdx + 6]);
            st.fontStretch = UnescapeField(f[baseIdx + 7]);
            st.characterSpacing = ParseInt(f[baseIdx + 8], 0);
            st.lineHeight = ParseInt(f[baseIdx + 9], 0);
        };
        parseStyle(9, out.topStyle);
        parseStyle(19, out.bottomStyle);
        return true;
    }
}

// ==================== TapClock bridge (implemented in TapClock.cpp) ====================
void TapClock_TrackElementOnUiThread(IInspectable* dateTimeIconContentRaw);
void TapClock_SetPayloadAndApply(const TapProto::ClockApplyPayload& payload);
void TapClock_DisableAndRestoreAll();
int TapClock_GetTrackedCount();

// ==================== TapSeparators bridge (implemented in TapSeparators.cpp) ====================
void TapSep_SetConfigAndApply(bool enabled, double widthDip, const std::wstring& removeMenuLabel);
void TapSep_DisableAndRestoreAll();
void TapSep_InspectTaskListButtonOnUiThread(IInspectable* taskListButtonRaw);
int TapSep_GetTrackedCount();
std::vector<std::string> TapSep_ConsumeRemovedStableIds();

// Native explorer.exe in-process IPinManagerInterop3 helpers
HRESULT TapSep_PinShortcut(const std::wstring& lnkPath);
HRESULT TapSep_UnpinShortcut(const std::wstring& lnkPath, bool recoverMissingPin);
HRESULT TapSep_MoveShortcut(const std::wstring& lnkPath, int targetIndex);
