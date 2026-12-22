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
    RemoveClipboardFormatListener(window);
    DestroyWindow(window);
    std::puts("PASS isolated Win32 clipboard: Unicode, CF_HDROP, CF_DIB, notification, stale write, no echo");
    return 0;
}
