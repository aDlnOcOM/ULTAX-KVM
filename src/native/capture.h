#pragma once
#define NOMINMAX
#include <windows.h>
#include <roapi.h>

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <d3d11.h>
#include <atomic>
#include <memory>
#include <vector>
namespace capture = winrt::Windows::Graphics::Capture;
namespace dx = winrt::Windows::Graphics::DirectX;

struct Capture {
    winrt::com_ptr<ID3D11Device> gpu;
    winrt::com_ptr<ID3D11DeviceContext> context;
    winrt::com_ptr<ID3D11Texture2D> staging;
    capture::GraphicsCaptureItem item{nullptr};
    capture::Direct3D11CaptureFramePool pool{nullptr};
    capture::GraphicsCaptureSession session{nullptr};
    std::shared_ptr<std::atomic_bool> lost = std::make_shared<std::atomic_bool>(false);
    UINT width{}, height{};
    bool copying{};
    static constexpr int pending = 2;

    ~Capture()
    {
        try { if (session) session.Close(); } catch (...) {}
        try { if (pool) pool.Close(); } catch (...) {}
    }

    void prepare(UINT w, UINT h)
    {
        item.Closed([flag = lost](auto&&, auto&&) { flag->store(true); });
        auto size = item.Size();
        if (size.Width != static_cast<int>(w) || size.Height != static_cast<int>(h)) throw winrt::hresult_invalid_argument();
        width = w;
        height = h;
        winrt::check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, gpu.put(), nullptr, context.put()));
        winrt::com_ptr<::IInspectable> wrapped;
        winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(gpu.as<IDXGIDevice>().get(), wrapped.put()));
        pool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
            wrapped.as<dx::Direct3D11::IDirect3DDevice>(), dx::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
        session = pool.CreateCaptureSession(item);
    }

    int next(BYTE* dest, UINT capacity)
    {
        if (!dest || capacity != width * height * 4) return E_INVALIDARG;
        if (lost->load()) return RO_E_CLOSED;
        if (copying) return readback(dest);
        auto frame = pool.TryGetNextFrame();
        if (!frame) return 0;
        if (auto fresh = pool.TryGetNextFrame()) { frame.Close(); frame = fresh; }
        auto size = frame.ContentSize();
        if (size.Width != static_cast<int>(width) || size.Height != static_cast<int>(height)) return E_BOUNDS;
        using Access = ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;
        auto access = frame.Surface().as<Access>();
        winrt::com_ptr<ID3D11Texture2D> surface;
        winrt::check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D), surface.put_void()));
        D3D11_TEXTURE2D_DESC desc{};
        surface->GetDesc(&desc);
        if (desc.Width != width || desc.Height != height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM)
            return DXGI_ERROR_UNSUPPORTED;
        if (!staging) {
            desc.BindFlags = desc.MiscFlags = 0;
            desc.Usage = D3D11_USAGE_STAGING;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            winrt::check_hresult(gpu->CreateTexture2D(&desc, nullptr, staging.put()));
        }
        context->CopyResource(staging.get(), surface.get());
        frame.Close();
        copying = true;
        int result = readback(dest);
        if (result == pending) context->Flush();
        return result;
    }

    // Keep the same staging texture until the copy completes. The caller
    // can cancel or time out between attempts without waiting inside Map.
    int readback(BYTE* dest)
    {
        D3D11_MAPPED_SUBRESOURCE mapped{};
        auto hr = context->Map(staging.get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
        if (hr == DXGI_ERROR_WAS_STILL_DRAWING) return pending;
        winrt::check_hresult(hr);
        for (UINT y = 0; y < height; ++y)
            memcpy(dest + y * width * 4, static_cast<BYTE*>(mapped.pData) + y * mapped.RowPitch, width * 4);
        context->Unmap(staging.get(), 0);
        copying = false;
        return 1;
    }
};
