// ULTAX KVM. Input is received only after interactive pairing and a live grant.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <array>
#include <cstdint>
#include <cwchar>

namespace {
struct MouseSample {
    int dx, dy, buttons, wheel;
};

constexpr std::array<DWORD, 5> press{
    MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_MIDDLEDOWN,
    MOUSEEVENTF_XDOWN, MOUSEEVENTF_XDOWN};
constexpr std::array<DWORD, 5> release{
    MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP,
    MOUSEEVENTF_XUP, MOUSEEVENTF_XUP};
std::array<bool, 512> held_keys{};
std::array<bool, 5> held_buttons{};

bool valid(int kind, int x, int y) {
    switch (kind) {
    case 10: case 14: return x >= -8192 && x <= 8192 && y >= -8192 && y <= 8192;
    case 11: return x >= 0 && x < 5 && (y == 0 || y == 1);
    case 12: return (x == 0 || x == 1) && y >= -32768 && y <= 32767;
    case 13: {
        const int scan = x & 255;
        return x >= 0 && x < 512 && (x == 1 || (scan > 1 && scan < 128)) && (y == 0 || y == 1);
    }
    default: return false;
    }
}

bool apply(int kind, int x, int y) {
    if (!valid(kind, x, y)) return false;
    INPUT event{};
    bool* bit = nullptr;
    switch (kind) {
    case 14: {
        // The sender applied the Windows curve. The profile is already applied
        // on the sender (legacy) or by the receiving monitor's motion filter.
        // A second relative SendInput would apply the receiver's acceleration.
        POINT point{};
        return GetCursorPos(&point) && SetCursorPos(point.x + x, point.y + y);
    }
    case 10:
        event.mi.dx = x;
        event.mi.dy = y;
        event.mi.dwFlags = MOUSEEVENTF_MOVE;
        break;
    case 11:
        bit = &held_buttons[x];
        event.mi.dwFlags = y ? press[x] : release[x];
        if (x >= 3) event.mi.mouseData = x == 3 ? XBUTTON1 : XBUTTON2;
        break;
    case 12:
        event.mi.dwFlags = x ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
        event.mi.mouseData = static_cast<DWORD>(y);
        break;
    case 13:
        bit = &held_keys[x];
        event.type = INPUT_KEYBOARD;
        event.ki.wScan = static_cast<WORD>(x & 255);
        event.ki.dwFlags = KEYEVENTF_SCANCODE | (x & 256 ? KEYEVENTF_EXTENDEDKEY : 0)
                            | (y ? 0 : KEYEVENTF_KEYUP);
        break;
    }
    if (bit && !y && !*bit) return true;
    if (SendInput(1, &event, sizeof(event)) != 1) return false;
    if (bit) *bit = y != 0;
    return true;
}
} // namespace

#define API extern "C" __declspec(dllexport) int
API UltaxValidate(int kind, int x, int y) { return valid(kind, x, y); }

// Called only when a handoff is imminent. No key identities leave this check.
API UltaxBusy() {
    for (int vk = 1; vk <= 0xFE; ++vk) {
        if (GetAsyncKeyState(vk) < 0) return true;
    }
    return false;
}

// One caller at a time. Session stop serializes input and release via the same lock.
API UltaxApply(int kind, int x, int y) { return apply(kind, x, y); }

API UltaxEnd() {
    bool ok = true;
    for (int i = 0; i < static_cast<int>(held_buttons.size()); ++i)
        if (held_buttons[i] && !apply(11, i, 0)) ok = false;
    for (int i = 0; i < static_cast<int>(held_keys.size()); ++i)
        if (held_keys[i] && !apply(13, i, 0)) ok = false;
    return ok;
}

API UltaxDesktopReady() {
    const auto desktop = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!desktop) return false;
    wchar_t name[128]{};
    DWORD length = 0;
    const bool ok = GetUserObjectInformationW(desktop, UOI_NAME, name, sizeof(name), &length)
                    && _wcsicmp(name, L"Default") == 0;
    CloseDesktop(desktop);
    return ok;
}

// Raw mouse input is registered only for the foreground control window.
API UltaxWatchMouse(HWND target) {
    RAWINPUTDEVICE device{1, 2, target ? 0UL : RIDEV_REMOVE, target};
    return RegisterRawInputDevices(&device, 1, sizeof(device));
}

API UltaxReadMouse(HRAWINPUT message, MouseSample* sample) {
    RAWINPUT raw{};
    UINT size = sizeof(raw);
    if (!sample || GetRawInputData(message, RID_INPUT, &raw, &size, sizeof(RAWINPUTHEADER)) == UINT(-1)
        || raw.header.dwType != RIM_TYPEMOUSE) return false;
    const auto& m = raw.data.mouse;
    *sample = {m.lLastX, m.lLastY, m.usButtonFlags, static_cast<short>(m.usButtonData)};
    return (m.usFlags & MOUSE_MOVE_ABSOLUTE) ? 2 : 1;
}
