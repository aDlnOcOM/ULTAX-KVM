// This process must never use the interactive clipboard. Run it separately
// from WPF and only in a newly created noninteractive window station.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <array>
#include <cstdio>
#include <cstring>
#include <cwchar>

extern "C" int UltaxReadText(HWND, DWORD, wchar_t*, int, int*);
extern "C" int UltaxWriteText(HWND, DWORD, const wchar_t*, int);
extern "C" int UltaxReadBinary(HWND, DWORD, BYTE*, int, int*, int*);
extern "C" int UltaxWriteBinary(HWND, DWORD, int, const BYTE*, int);

static bool submit(UINT format, const void* bytes, SIZE_T size) {
    auto memory = GlobalAlloc(GMEM_MOVEABLE, size);
    if (!memory) return false;
    auto data = GlobalLock(memory);
    if (!data) { GlobalFree(memory); return false; }
    std::memcpy(data, bytes, size);
    GlobalUnlock(memory);
    if (SetClipboardData(format, memory)) return true;
    GlobalFree(memory);
    return false;
}

static bool web_links(HWND window) {
    constexpr wchar_t url[] = L"https://example.org/путь?q=90%25&lang=ru#место";
    constexpr wchar_t title[] = L"Заголовок страницы";
    constexpr char narrow[] = "https://example.org/a?q=1&b=2#ref";
    constexpr wchar_t legacy[] = L"https://example.org/a?q=1&b=2#ref";
    const UINT wide = RegisterClipboardFormatW(L"UniformResourceLocatorW");
    const UINT ansi = RegisterClipboardFormatW(L"UniformResourceLocator");
    const UINT preview = RegisterClipboardFormatW(L"PNG");
    const UINT sync = RegisterClipboardFormatW(L"CanUploadToCloudClipboard");
    const UINT history = RegisterClipboardFormatW(L"CanIncludeInClipboardHistory");
    const DWORD yes = 1, no = 0;
    std::array<wchar_t, 65537> text{};
    auto begin = [&] { return OpenClipboard(window) && EmptyClipboard(); };
    auto check = [&](const char* label, const wchar_t* expected, int status = 1) {
        if (!CloseClipboard()) return false;
        auto seq = GetClipboardSequenceNumber();
        int kind{}, count{};
        int binary = UltaxReadBinary(window, seq, nullptr, 0, &kind, &count);
        int result = UltaxReadText(window, seq, text.data(), static_cast<int>(text.size()), &count);
        if (result != status || binary != (status == -3 ? -3 : -5) ||
            (expected && (static_cast<size_t>(count) != std::wcslen(expected) ||
                          std::wmemcmp(text.data(), expected, count)))) {
            std::printf("FAIL %s (binary %d, text %d)\n", label, binary, result);
            return false;
        }
        return true;
    };
    if (!begin() || !submit(wide, url, sizeof(url)) || !check("URL without plain text", url)) return false;
    if (!begin() || !submit(ansi, narrow, sizeof(narrow)) || !check("legacy URL", legacy)) return false;
    if (!begin() || !submit(wide, url, sizeof(url)) || !submit(CF_UNICODETEXT, title, sizeof(title)) ||
        !submit(preview, &yes, sizeof(yes)) || !check("URL with title and thumbnail", url)) return false;
    if (!begin() || !submit(CF_UNICODETEXT, url, sizeof(url)) || !submit(preview, &yes, sizeof(yes)) ||
        !check("address bar with thumbnail", url)) return false;
    for (auto flag : {sync, history}) {
        if (!begin() || !submit(CF_UNICODETEXT, url, sizeof(url)) || !submit(flag, &yes, sizeof(yes)) ||
            !check("explicit permission", url)) return false;
        if (!begin() || !submit(wide, url, sizeof(url)) || !submit(flag, &no, sizeof(no)) ||
            !check("explicit exclusion", nullptr, -3)) return false;
    }
    constexpr wchar_t file[] = L"file:///C:/local-only.txt";
    if (!begin() || !submit(wide, file, sizeof(file)) || !check("non-web shell object", nullptr, -5)) return false;
    if (!begin() || !submit(wide, file, sizeof(file)) || !submit(CF_UNICODETEXT, title, sizeof(title)) ||
        !check("plain fallback", title)) return false;
    if (!begin() || !submit(wide, url, sizeof(url)) || !submit(sync, &yes, sizeof(yes)) ||
        !submit(history, &no, sizeof(no)) || !check("exclusion wins", nullptr, -3)) return false;
    std::puts("PASS Win32 URLs, Unicode, title and thumbnail priority, permissions, exclusions and plain fallback");
    return true;
}

static bool roundtrip(HWND window, int kind, UINT format, const BYTE* payload, int size, int expected) {
    auto seq = GetClipboardSequenceNumber();
    int type{}, length{};
    if (UltaxWriteBinary(window, seq + 1, kind, payload, size) != -2 ||
        UltaxWriteBinary(window, seq, kind, payload, size) != 1 ||
        UltaxReadBinary(window, GetClipboardSequenceNumber(), nullptr, 0, &type, &length) != -3) return false;
    // Simulate a new local copy of only the native format, without our marker.
    if (!OpenClipboard(window)) return false;
    auto source = GetClipboardData(format);
    if (!source) return false;
    auto bytes = GlobalSize(source);
    auto clone = GlobalAlloc(GMEM_MOVEABLE, bytes);
    auto input = GlobalLock(source);
    auto output = GlobalLock(clone);
    if (!input || !output) return false;
    std::memcpy(output, input, bytes);
    GlobalUnlock(source);
    GlobalUnlock(clone);
    if (!EmptyClipboard() || !SetClipboardData(format, clone) || !CloseClipboard()) return false;
    std::array<BYTE, 512> copy{};
    seq = GetClipboardSequenceNumber();
    return UltaxReadBinary(window, seq, nullptr, 0, &type, &length) == 1 && type == kind &&
        length == expected && UltaxReadBinary(window, seq, copy.data(), expected, &type, &length) == 1 &&
        type == kind && length == expected && !std::memcmp(copy.data(), payload, expected);
}

int main() {
    auto station = CreateWindowStationW(nullptr, CWF_CREATE_ONLY, GENERIC_ALL, nullptr);
    if (!station || !SetProcessWindowStation(station)) {
        std::printf("SKIP isolated clipboard station unavailable: %lu\n", GetLastError());
        return 77;
    }
    USEROBJECTFLAGS flags{};
    DWORD length{};
    if (!GetUserObjectInformationW(GetProcessWindowStation(), UOI_FLAGS, &flags, sizeof(flags), &length)
        || (flags.dwFlags & WSF_VISIBLE)) return 2;
    const auto desktop = CreateDesktopW(L"UltaxClipboardTest", nullptr, nullptr, 0, GENERIC_ALL, nullptr);
    if (!desktop || !SetThreadDesktop(desktop)) return 3;
    const auto window = CreateWindowExW(0, L"STATIC", L"UltaxClipboardTest", 0, 0, 0, 0, 0,
                                        HWND_MESSAGE, nullptr, nullptr, nullptr);
    if (!window || !AddClipboardFormatListener(window)) return 4;
    constexpr wchar_t seed[] = L"Тест KVM · こんにちは";
    const auto memory = GlobalAlloc(GMEM_MOVEABLE, sizeof(seed));
    if (!memory) return 5;
    auto buffer = GlobalLock(memory);
    if (!buffer) return 6;
    std::memcpy(buffer, seed, sizeof(seed));
    GlobalUnlock(memory);
    if (!OpenClipboard(window) || !EmptyClipboard() || !SetClipboardData(CF_UNICODETEXT, memory)
        || !CloseClipboard()) return 7;
    const auto version = GetClipboardSequenceNumber();
    std::array<wchar_t, 65537> text{};
    int size = 0;
    if (UltaxReadText(window, version, text.data(), 65537, &size) != 1 ||
        size != static_cast<int>(std::wcslen(seed)) || std::wcscmp(text.data(), seed)) return 8;
    if (UltaxWriteText(window, version + 1, L"old", 3) != -2) return 9;
    constexpr wchar_t received[] = L"αβв";
    if (UltaxWriteText(window, version, received, 3) != 1) return 10;
    const auto next = GetClipboardSequenceNumber();
    if (next == version || UltaxReadText(window, next, text.data(), 65537, &size) != -3) return 11;
    if (!OpenClipboard(window)) return 12;
    auto data = GetClipboardData(CF_UNICODETEXT);
    const auto* plain = static_cast<const wchar_t*>(GlobalLock(data));
    if (!plain || std::wcscmp(plain, received)) return 13;
    GlobalUnlock(data);
    CloseClipboard();
    MSG msg{};
    if (!PeekMessageW(&msg, window, WM_CLIPBOARDUPDATE, WM_CLIPBOARDUPDATE, PM_REMOVE)) return 14;
    constexpr wchar_t paths[] = L"C:\\a\\тест.txt\0C:\\b\\file.png\0";
    if (!roundtrip(window, 2, CF_HDROP, reinterpret_cast<const BYTE*>(paths), sizeof(paths),
                   sizeof(paths) - sizeof(wchar_t))) return 15;
    constexpr std::array<BYTE, 48> image{40,0,0,0, 2,0,0,0, 1,0,0,0, 1,0,32,0,
        0,0,0,0, 0,0,0,0, 0,0,0,0, 0,0,0,0, 0,0,0,0, 0,0,0,0, 0,0,255,255, 0,255,0,255};
    if (!roundtrip(window, 1, CF_DIB, image.data(), 48, 48)) return 16;
    if (!web_links(window)) return 17;
    RemoveClipboardFormatListener(window);
    DestroyWindow(window);
    std::puts("PASS isolated Win32 clipboard: Unicode, CF_HDROP, CF_DIB, notification, stale write, no echo");
    return 0;
}
