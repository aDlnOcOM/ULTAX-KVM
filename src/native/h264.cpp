// Optional Windows Media Foundation backend. All calls on a handle use one MTA worker.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>
#include "nv12.h"

using Microsoft::WRL::ComPtr;
namespace {
constexpr DWORD limit = 12 * 1024 * 1024;
constexpr LONGLONG rate = 30;
constexpr int decode = -2, software = -1; // Nonnegative indices select enumerated hardware MFTs.

void require(HRESULT hr)
{
    if (FAILED(hr)) throw hr;
}

struct Runtime {
    Runtime()
    {
        require(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
        auto hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
        if (FAILED(hr)) { CoUninitialize(); throw hr; }
    }
    ~Runtime() { MFShutdown(); CoUninitialize(); }
};

struct Encoders {
    IMFActivate** list{};
    UINT32 count{};
    Encoders()
    {
        MFT_REGISTER_TYPE_INFO output{MFMediaType_Video, MFVideoFormat_H264};
        require(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            nullptr, &output, &list, &count));
    }
    ~Encoders()
    {
        for (UINT32 i = 0; i < count; ++i) list[i]->Release();
        CoTaskMemFree(list);
    }
};

struct Locked {
    IMFMediaBuffer* buffer;
    BYTE* data{};
    DWORD size{}, used{};
    explicit Locked(IMFMediaBuffer* b) : buffer(b) { require(b->Lock(&data, &size, &used)); }
    ~Locked() { buffer->Unlock(); }
};

ComPtr<IMFSample> allocate(DWORD length)
{
    ComPtr<IMFSample> sample;
    ComPtr<IMFMediaBuffer> memory;
    require(MFCreateSample(&sample));
    require(MFCreateMemoryBuffer(length, &memory));
    require(sample->AddBuffer(memory.Get()));
    return sample;
}

ComPtr<IMFMediaType> type(REFGUID format, UINT32 width, UINT32 height)
{
    ComPtr<IMFMediaType> t;
    require(MFCreateMediaType(&t));
    require(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    require(t->SetGUID(MF_MT_SUBTYPE, format));
    require(MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, width, height));
    require(MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, rate, 1));
    require(MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    require(t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    return t;
}

struct Codec {
    Runtime runtime;
    Converter format;
    bool encoder;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    DWORD inputId{}, outputId{}, inputs{}, outputs{};
    UINT32 stride{}, rows{};
    LONGLONG frame{};

    Codec(UINT32 w, UINT32 h, int kind) : format(w, h), encoder(kind != decode) {}
    ~Codec()
    {
        if (transform) {
            transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        }
        if (activation) activation->ShutdownObject();
    }

    void options()
    {
        ComPtr<ICodecAPI> api;
        if (FAILED(transform.As(&api))) return;
        auto set = [&](const GUID& key, ULONG value, bool boolean = false) {
            VARIANT v{};
            if (boolean) { v.vt = VT_BOOL; v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE; }
            else { v.vt = VT_UI4; v.ulVal = value; }
            return api->SetValue(&key, &v);
        };
        if (FAILED(set(CODECAPI_AVLowLatencyMode, 1, true))) set(CODECAPI_AVLowLatencyMode, 1);
        if (encoder) {
            set(CODECAPI_AVEncCommonRealTime, 1, true);
            set(CODECAPI_AVEncMPVDefaultBPictureCount, 0);
            set(CODECAPI_AVEncMPVGOPSize, 60);
        }
    }

    void selectOutput()
    {
        for (DWORD i = 0; ; ++i) {
            ComPtr<IMFMediaType> t;
            require(transform->GetOutputAvailableType(outputId, i, &t));
            GUID sub{};
            require(t->GetGUID(MF_MT_SUBTYPE, &sub));
            if (encoder) {
                if (sub != MFVideoFormat_H264) continue;
                UINT32 width{}, height{};
                require(MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &width, &height));
                if (width != format.width || height != format.height) continue;
                require(transform->SetOutputType(outputId, t.Get(), 0));
                return;
            }
            if (sub != MFVideoFormat_NV12) continue;
            UINT32 w{}, h{};
            require(MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &w, &h));
            if (w < format.width || h < format.height || w >= format.width + 16 || h >= format.height + 16)
                throw MF_E_INVALIDMEDIATYPE;
            stride = MFGetAttributeUINT32(t.Get(), MF_MT_DEFAULT_STRIDE, w);
            rows = h;
            if (stride < w || stride > 4096 || stride % 2 || h % 2) throw MF_E_INVALIDMEDIATYPE;
            require(transform->SetOutputType(outputId, t.Get(), 0));
            return;
        }
    }

    void open(int kind, UINT32 bitrate)
    {
        if (kind >= 0) {
            Encoders devices;
            if (static_cast<UINT32>(kind) >= devices.count) throw MF_E_NO_MORE_TYPES;
            activation = devices.list[kind];
            require(activation->ActivateObject(IID_PPV_ARGS(&transform)));
        } else {
            require(CoCreateInstance(encoder ? CLSID_CMSH264EncoderMFT : CLSID_CMSH264DecoderMFT, nullptr,
                CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)));
        }
        ComPtr<IMFAttributes> attributes;
        if (SUCCEEDED(transform->GetAttributes(&attributes))) {
            if (MFGetAttributeUINT32(attributes.Get(), MF_TRANSFORM_ASYNC, 0)) {
                require(attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
                require(transform.As(&events));
            }
            attributes->SetUINT32(MF_LOW_LATENCY, TRUE);
        }
        HRESULT ids = transform->GetStreamIDs(1, &inputId, 1, &outputId);
        if (ids != E_NOTIMPL) require(ids);
        options();
        auto compressed = type(MFVideoFormat_H264, format.width, format.height);
        if (encoder) {
            require(compressed->SetUINT32(MF_MT_AVG_BITRATE, bitrate));
            require(compressed->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
            auto raw = type(MFVideoFormat_NV12, format.width, format.height);
            require(raw->SetUINT32(MF_MT_DEFAULT_STRIDE, format.width));
            require(transform->SetOutputType(outputId, compressed.Get(), 0));
            require(transform->SetInputType(inputId, raw.Get(), 0));
        } else {
            require(transform->SetInputType(inputId, compressed.Get(), 0));
            selectOutput();
        }
        require(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        require(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    }

    void wait(bool forInput)
    {
        if (!events) return;
        DWORD& credit = forInput ? inputs : outputs;
        auto end = GetTickCount64() + (frame == 0 ? 900 : 350);
        while (!credit) {
            if (GetTickCount64() >= end) throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            ComPtr<IMFMediaEvent> evt;
            auto hr = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &evt);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(1); continue; }
            require(hr);
            MediaEventType event{};
            HRESULT status{};
            require(evt->GetStatus(&status));
            require(status);
            require(evt->GetType(&event));
            if (event == METransformNeedInput) ++inputs;
            else if (event == METransformHaveOutput) ++outputs;
            else if (event == MEError) throw E_FAIL;
        }
        --credit;
    }

    ComPtr<IMFMediaBuffer> output()
    {
        for (int attempt = 0; attempt < 3; ++attempt) {
            wait(false);
            MFT_OUTPUT_STREAM_INFO info{};
            require(transform->GetOutputStreamInfo(outputId, &info));
            MFT_OUTPUT_DATA_BUFFER data{};
            data.dwStreamID = outputId;
            ComPtr<IMFSample> sample;
            if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                DWORD size = std::max<DWORD>(info.cbSize, encoder ? format.width * format.height : stride * rows * 3 / 2);
                if (size > 16 * 1024 * 1024) throw MF_E_BUFFERTOOSMALL;
                sample = allocate(size);
                data.pSample = sample.Get();
            }
            DWORD status{};
            HRESULT hr = transform->ProcessOutput(0, 1, &data, &status);
            if (data.pEvents) data.pEvents->Release();
            if (data.pSample != sample.Get()) sample.Attach(data.pSample);
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) { selectOutput(); continue; }
            require(hr);
            if (!sample || (data.dwStatus & MFT_OUTPUT_DATA_BUFFER_INCOMPLETE)) throw E_UNEXPECTED;
            ComPtr<IMFMediaBuffer> result;
            require(sample->ConvertToContiguousBuffer(&result));
            return result;
        }
        throw MF_E_INVALIDMEDIATYPE;
    }

    DWORD process(const BYTE* data, UINT32 size, UINT32 sw, UINT32 sh, BYTE* result, DWORD capacity)
    {
        if (!data || !result || !size || !capacity) throw E_INVALIDARG;
        if (encoder) {
            if (!sw || !sh || sw > 4096 || sh > 4096 || size != sw * sh * 4) throw E_INVALIDARG;
        } else if (size > limit || capacity < format.width * format.height * 4) throw E_INVALIDARG;
        wait(true);
        DWORD length = encoder ? format.width * format.height * 3 / 2 : size;
        auto sample = allocate(length);
        ComPtr<IMFMediaBuffer> memory;
        require(sample->GetBufferByIndex(0, &memory));
        {
            Locked lock(memory.Get());
            if (encoder) format.nv12(data, sw, sh, lock.data);
            else memcpy(lock.data, data, size);
        }
        require(memory->SetCurrentLength(length));
        require(sample->SetSampleTime(frame * 10000000 / rate));
        require(sample->SetSampleDuration(10000000 / rate));
        require(transform->ProcessInput(inputId, sample.Get(), 0));
        auto buffer = output();
        Locked lock(buffer.Get());
        ++frame;
        if (encoder) {
            if (!lock.used || lock.used > capacity || lock.used > limit) throw MF_E_BUFFERTOOSMALL;
            memcpy(result, lock.data, lock.used);
            return lock.used;
        }
        if (lock.used < stride * rows * 3 / 2) throw MF_E_BUFFERTOOSMALL;
        format.bgr(lock.data, stride, rows, result);
        return format.width * format.height * 4;
    }
};
}

#define API extern "C" __declspec(dllexport)
API int UltaxEncoderCount() noexcept
try {
    Runtime runtime;
    Encoders encoders;
    return static_cast<int>(std::min(encoders.count, 8u));
} catch (...) { return 0; }

API HRESULT UltaxCodecOpen(int kind, UINT32 width, UINT32 height, UINT32 bitrate, Codec** handle) noexcept
try {
    if (!handle) return E_POINTER;
    *handle = nullptr;
    if (kind < decode || kind > 7 || width < 64 || height < 64 || width > 3840 || height > 3840 ||
        std::min(width, height) > 2160 || width % 2 || height % 2 ||
        (kind >= software && (bitrate < 500000 || bitrate > 48000000))) return E_INVALIDARG;
    auto codec = std::make_unique<Codec>(width, height, kind);
    codec->open(kind, bitrate);
    *handle = codec.release();
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

API HRESULT UltaxCodecFrame(Codec* handle, const BYTE* data, UINT32 size, UINT32 width, UINT32 height,
    BYTE* result, DWORD capacity, DWORD* length) noexcept
try {
    if (!handle || !length) return E_POINTER;
    *length = handle->process(data, size, width, height, result, capacity);
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

API void UltaxCodecClose(Codec* handle) noexcept { delete handle; }
