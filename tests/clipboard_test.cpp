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
    RemoveClipboardFormatListener(window);
    DestroyWindow(window);
    std::puts("PASS isolated Win32 clipboard: Unicode, notification, stale write, no echo");
    return 0;
}
