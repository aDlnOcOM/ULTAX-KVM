// ULTAX KVM. The caller supplies the clipboard revision observed before copying.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <cstring>
#include <cwchar>

namespace {
constexpr int max_units = 65536;
enum Result { ok = 1, busy = -1, stale = -2, excluded = -3, size_limit = -4, unsupported = -5, failed = -6 };

struct Clipboard {
    bool open;
    explicit Clipboard(HWND window) : open(OpenClipboard(window) != FALSE) {}
    ~Clipboard() { if (open) CloseClipboard(); }
};

struct Buffer {
    HGLOBAL handle;
    explicit Buffer(SIZE_T size) : handle(GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, size)) {}
    ~Buffer() { if (handle) GlobalFree(handle); }
    bool submit(UINT format) {
        if (!handle || !SetClipboardData(format, handle)) return false;
        handle = nullptr;  // Windows now owns the allocation.
        return true;
    }
};

bool protected_text() {
    // Respect exclusion markers even when a source offers a plain-text fallback.
    constexpr const wchar_t* names[] = {
        L"ExcludeClipboardContentFromMonitorProcessing", L"CanIncludeInClipboardHistory",
        L"CanUploadToCloudClipboard", L"Clipboard Viewer Ignore", L"DisableClipboardHistory"
    };
    for (auto name : names) {
        const auto format = RegisterClipboardFormatW(name);
        if (!format || IsClipboardFormatAvailable(format)) return true;
    }
    return false;
}
}

#define API extern "C" __declspec(dllexport) int
API UltaxReadText(HWND window, DWORD expected, wchar_t* dest, int capacity, int* length) {
    if (!window || !dest || capacity != max_units + 1 || !length) return failed;
    Clipboard guard(window);
    if (!guard.open) return busy;
    if (!expected || expected != GetClipboardSequenceNumber()) return stale;
    if (protected_text()) return excluded;
    if (IsClipboardFormatAvailable(CF_HDROP) || !IsClipboardFormatAvailable(CF_UNICODETEXT))
        return unsupported;
    HANDLE h = GetClipboardData(CF_UNICODETEXT);
    if (!h) return unsupported;
    const SIZE_T units = GlobalSize(h) / sizeof(wchar_t);
    if (!units) return unsupported;
    const auto* src = static_cast<const wchar_t*>(GlobalLock(h));
    if (!src) return failed;
    const auto* end = std::wmemchr(src, L'\0', units > max_units + 1 ? max_units + 1 : units);
    int count = end ? static_cast<int>(end - src) : 0;
    if (count) std::memcpy(dest, src, sizeof(wchar_t) * count);
    GlobalUnlock(h);
    if (expected != GetClipboardSequenceNumber()) return stale;
    if (!count) return end ? unsupported : size_limit;
    *length = count;
    return ok;
}

API UltaxWriteText(HWND window, DWORD expected, const wchar_t* text, int count) {
    if (!window || !text || count <= 0 || count > max_units || std::wmemchr(text, 0, count)) return failed;
    UINT marker = RegisterClipboardFormatW(L"ExcludeClipboardContentFromMonitorProcessing");
    const SIZE_T bytes = count * sizeof(wchar_t);
    Buffer content(bytes + sizeof(wchar_t)), exclude(sizeof(DWORD));
    if (!marker || !content.handle || !exclude.handle) return failed;
    void* buffer = GlobalLock(content.handle);
    if (!buffer) return failed;
    std::memcpy(buffer, text, bytes);
    GlobalUnlock(content.handle);
    Clipboard guard(window);
    if (!guard.open) return busy;
    if (!expected || expected != GetClipboardSequenceNumber()) return stale;
    if (!EmptyClipboard() || !exclude.submit(marker) || !content.submit(CF_UNICODETEXT)) return failed;
    return ok;
}
