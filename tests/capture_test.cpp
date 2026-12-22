#include "../src/native/capture.h"
#include <cstdio>

static bool check(HWND target)
{
    Capture sample;
    auto factory = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    auto hr = factory->CreateForWindow(target, winrt::guid_of<capture::GraphicsCaptureItem>(), winrt::put_abi(sample.item));
    if (FAILED(hr)) std::fprintf(stderr, "CreateForWindow failed, visible=%d\n", IsWindowVisible(target));
    winrt::check_hresult(hr);
    auto size = sample.item.Size();
    if (size.Width < 40 || size.Width > 500 || size.Height < 40 || size.Height > 500) return false;
    sample.prepare(size.Width, size.Height);
    sample.session.StartCapture();
    std::vector<BYTE> pixels(sample.width * sample.height * 4);
    for (int i = 0; i < 120; ++i) {
        MSG message{};
        while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&message);
        int result = sample.next(pixels.data(), static_cast<UINT>(pixels.size()));
        if (result < 0) return false;
        if (result == 1) {
            auto center = &pixels[(sample.height / 2 * sample.width + sample.width / 2) * 4];
            // A solid green test surface. Never save the captured pixels.
            if (center[1] > 160 && center[0] < 100 && center[2] < 100) return true;
        }
        Sleep(20);
    }
    return false;
}

int main()
{
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    WNDCLASSW cls{};
    cls.lpszClassName = L"UltaxCaptureTest";
    cls.hInstance = GetModuleHandleW(nullptr);
    cls.lpfnWndProc = DefWindowProcW;
    cls.hbrBackground = CreateSolidBrush(RGB(40, 220, 40));
    if (!RegisterClassW(&cls)) return 1;
    HWND window = CreateWindowExW(WS_EX_APPWINDOW | WS_EX_NOACTIVATE, cls.lpszClassName, L"ULTAX test",
        WS_POPUP, 4, 4, 160, 90, nullptr, nullptr, cls.hInstance, nullptr);
    if (!window) return 1;
    SetWindowPos(window, nullptr, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    UpdateWindow(window);
    Sleep(100);
    bool ok = false;
    try { ok = check(window); }
    catch (const winrt::hresult_error& e) { std::fprintf(stderr, "WGC error %08X\n", unsigned(e.code().value)); }
    DestroyWindow(window);
    UnregisterClassW(cls.lpszClassName, cls.hInstance);
    DeleteObject(cls.hbrBackground);
    winrt::uninit_apartment();
    if (!ok) return 1;
    std::puts("PASS Windows Graphics Capture and D3D11 on an isolated synthetic window");
    return 0;
}
