// ULTAX KVM. The caller supplies the clipboard revision observed before copying.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <cstring>
#include <cwchar>
#include <initializer_list>

namespace {
constexpr int max_units = 65536;
enum Result { ok = 1, busy = -1, stale = -2, excluded = -3, size_limit = -4, unsupported = -5, failed = -6 };
constexpr int max_bytes = 32 * 1024 * 1024;
constexpr int max_files = 32;
constexpr int image = 1, files = 2, png = 3;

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
        L"ExcludeClipboardContentFromMonitorProcessing", L"Clipboard Viewer Ignore", L"DisableClipboardHistory"
    };
    for (auto name : names) {
        const auto format = RegisterClipboardFormatW(name);
        if (!format || IsClipboardFormatAvailable(format)) return true;
    }
    // Windows defines these two formats as DWORD switches. Only an explicit
    // value of 1 permits a copy. An unavailable or malformed switch blocks it.
    for (auto name : {L"CanIncludeInClipboardHistory", L"CanUploadToCloudClipboard"}) {
        const auto format = RegisterClipboardFormatW(name);
        if (!format) return true;
        if (!IsClipboardFormatAvailable(format)) continue;
        HANDLE h = GetClipboardData(format);
        if (!h || GlobalSize(h) < sizeof(DWORD)) return true;
        auto data = GlobalLock(h);
        if (!data) return true;
        DWORD value{};
        std::memcpy(&value, data, sizeof(value));
        GlobalUnlock(h);
        if (value != 1) return true;
    }
    return false;
}

template<class Char>
bool web_link(const Char* text, int count) {
    if (count <= 7) return false;
    constexpr char scheme[] = "http";
    for (int i = 0; i < 4; ++i)
        if (text[i] != scheme[i] && text[i] != scheme[i] - 32) return false;
    const int colon = text[4] == 's' || text[4] == 'S' ? 5 : 4;
    if (count <= colon + 3 || text[colon] != ':' || text[colon + 1] != '/' || text[colon + 2] != '/') return false;
    const auto first = text[colon + 3];
    if (first == '/' || first == '?' || first == '#') return false;
    for (int i = colon + 3; i < count; ++i) {
        const auto c = static_cast<unsigned>(text[i]);
        if (c <= 32 || c == 127 || c == '\\') return false;
    }
    return true;
}

// The caller already owns the clipboard. A null destination only probes
// priority when a browser also advertises a preview image.
int read_string(UINT format, bool ansi, bool link_only, wchar_t* dest, int* length) {
    if (!format || !IsClipboardFormatAvailable(format)) return unsupported;
    HANDLE h = GetClipboardData(format);
    if (!h) return unsupported;
    const SIZE_T units = GlobalSize(h) / (ansi ? sizeof(char) : sizeof(wchar_t));
    if (!units) return unsupported;
    const SIZE_T limit = units > max_units + 1 ? max_units + 1 : units;
    const auto data = GlobalLock(h);
    if (!data) return failed;
    int result = unsupported;
    if (ansi) {
        const auto* src = static_cast<const char*>(data);
        const auto* end = static_cast<const char*>(std::memchr(src, 0, limit));
        if (!end) result = size_limit;
        else if (web_link(src, static_cast<int>(end - src))) {
            *length = MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, src, static_cast<int>(end - src),
                                          dest, dest ? max_units : 0);
            if (*length > 0) result = ok;
        }
    } else {
        const auto* src = static_cast<const wchar_t*>(data);
        const auto* end = std::wmemchr(src, L'\0', limit);
        if (!end) result = size_limit;
        else if (end != src && (!link_only || web_link(src, static_cast<int>(end - src)))) {
            *length = static_cast<int>(end - src);
            if (dest) std::memcpy(dest, src, sizeof(wchar_t) * *length);
            result = ok;
        }
    }
    GlobalUnlock(h);
    return result;
}

int read_text(wchar_t* dest, int* length) {
    // CFSTR_INETURLW / CFSTR_INETURLA contain the address even when the
    // accompanying plain text is only the page title. Do not open the URL.
    int status = read_string(RegisterClipboardFormatW(L"UniformResourceLocatorW"), false, true, dest, length);
    if (status == unsupported)
        status = read_string(RegisterClipboardFormatW(L"UniformResourceLocator"), true, true, dest, length);
    if (status == unsupported)
        status = read_string(CF_UNICODETEXT, false, !dest, dest, length);
    return status;
}
}

#define API extern "C" __declspec(dllexport) int
API UltaxReadText(HWND window, DWORD expected, wchar_t* dest, int capacity, int* length) {
    if (!window || !dest || capacity != max_units + 1 || !length) return failed;
    Clipboard guard(window);
    if (!guard.open) return busy;
    if (!expected || expected != GetClipboardSequenceNumber()) return stale;
    if (protected_text()) return excluded;
    if (IsClipboardFormatAvailable(CF_HDROP)) return unsupported;
    const int status = read_text(dest, length);
    return expected == GetClipboardSequenceNumber() ? status : stale;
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

// Return a canonical 32-bit DIB, a list of local UTF-16 paths, or a local PNG
// for normalization by WPF. Never transmit a shell object or a remote path.
API UltaxReadBinary(HWND window, DWORD expected, BYTE* dest, int capacity, int* kind, int* length) {
    if (!window || !kind || !length || capacity < 0 || capacity > max_bytes) return failed;
    Clipboard guard(window);
    if (!guard.open) return busy;
    if (!expected || expected != GetClipboardSequenceNumber()) return stale;
    if (protected_text()) return excluded;
    const auto pngFormat = RegisterClipboardFormatW(L"PNG");
    const bool has_files = IsClipboardFormatAvailable(CF_HDROP) != FALSE;
    if (!has_files && (IsClipboardFormatAvailable(CF_BITMAP) || (pngFormat && IsClipboardFormatAvailable(pngFormat)))) {
        int count{};
        const auto status = read_text(nullptr, &count);
        if (expected != GetClipboardSequenceNumber()) return stale;
        if (status == ok) return unsupported;
    }
    if (has_files) {
        auto drop = static_cast<HDROP>(GetClipboardData(CF_HDROP));
        if (!drop) return unsupported;
        const UINT count = DragQueryFileW(drop, 0xffffffff, nullptr, 0);
        if (!count || count > max_files) return size_limit;
        int pos = 0;
        for (UINT i = 0; i < count; ++i) {
            const UINT n = DragQueryFileW(drop, i, nullptr, 0);
            if (!n || n >= 32767) return size_limit;
            if (dest) {
                if (pos + static_cast<int>(n) + 1 > capacity / 2) return stale;
                if (DragQueryFileW(drop, i, reinterpret_cast<wchar_t*>(dest) + pos, n + 1) != n) return failed;
            }
            pos += static_cast<int>(n) + 1;
        }
        *kind = files;
        *length = pos * 2;
    } else if (IsClipboardFormatAvailable(CF_BITMAP)) {
        auto bmp = static_cast<HBITMAP>(GetClipboardData(CF_BITMAP));
        BITMAP details{};
        if (!bmp || !GetObjectW(bmp, sizeof(details), &details)) return unsupported;
        const LONG w = details.bmWidth, h = details.bmHeight;
        if (w < 1 || h < 1 || w > 8192 || h > 8192 || w * h > (max_bytes - 40) / 4) return size_limit;
        *kind = image;
        *length = 40 + w * h * 4;
        if (dest) {
            if (capacity < *length) return stale;
            BITMAPINFO info{};
            info.bmiHeader = { sizeof(BITMAPINFOHEADER), w, h, 1, 32, BI_RGB, 0, 0, 0, 0, 0 };
            auto dc = GetDC(nullptr);
            if (!dc) return failed;
            const int lines = GetDIBits(dc, bmp, 0, static_cast<UINT>(h), dest + 40, &info, DIB_RGB_COLORS);
            ReleaseDC(nullptr, dc);
            if (lines != h) return failed;
            const BITMAPINFOHEADER canonical{40, w, h, 1, 32, BI_RGB, 0, 0, 0, 0, 0};
            std::memcpy(dest, &canonical, 40);
            for (int i = 43; i < *length; i += 4) dest[i] = 255;
        }
    } else if (pngFormat && IsClipboardFormatAvailable(pngFormat)) {
        auto handle = GetClipboardData(pngFormat);
        const auto n = GlobalSize(handle);
        if (!handle || !n || n > max_bytes) return size_limit;
        *kind = png;
        *length = static_cast<int>(n);
        if (dest) {
            if (capacity < *length) return stale;
            auto data = GlobalLock(handle);
            if (!data) return failed;
            std::memcpy(dest, data, n);
            GlobalUnlock(handle);
        }
    } else return unsupported;
    return expected == GetClipboardSequenceNumber() ? ok : stale;
}

API UltaxWriteBinary(HWND window, DWORD expected, int kind, const BYTE* data, int count) {
    if (!window || !data || count <= 0 || count > max_bytes || (kind != files && kind != image)) return failed;
    if (kind == files && (count < 6 || count % 2 || data[count-1] || data[count-2] || data[count-3] || data[count-4]))
        return failed;
    if (kind == image) {
        if (count < 44) return failed;
        BITMAPINFOHEADER h{};
        std::memcpy(&h, data, 40);
        if (h.biSize != 40 || h.biPlanes != 1 || h.biBitCount != 32 || h.biCompression != BI_RGB ||
            h.biWidth < 1 || h.biWidth > 8192 || h.biHeight < 1 || h.biHeight > 8192 ||
            h.biWidth * h.biHeight * 4 != count - 40 || h.biClrUsed != 0) return failed;
    }
    const UINT marker = RegisterClipboardFormatW(L"ExcludeClipboardContentFromMonitorProcessing");
    const SIZE_T header = kind == files ? sizeof(DROPFILES) : 0;
    Buffer content(header + count), exclude(sizeof(DWORD));
    if (!marker || !content.handle || !exclude.handle) return failed;
    auto dest = static_cast<BYTE*>(GlobalLock(content.handle));
    if (!dest) return failed;
    if (kind == files) {
        auto drop = reinterpret_cast<DROPFILES*>(dest);
        drop->pFiles = sizeof(DROPFILES);
        drop->fWide = TRUE;
    }
    std::memcpy(dest + header, data, count);
    GlobalUnlock(content.handle);
    Clipboard guard(window);
    if (!guard.open) return busy;
    if (!expected || expected != GetClipboardSequenceNumber()) return stale;
    if (!EmptyClipboard() || !exclude.submit(marker) || !content.submit(kind == files ? CF_HDROP : CF_DIB)) return failed;
    return ok;
}
