// ULTAX KVM. Only rendering endpoints are accepted, including for loopback.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <wtsapi32.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <wrl/client.h>
#include <initguid.h>
#include <functiondiscoverykeys_devpkey.h>
#include <ks.h>
#include <ksmedia.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <new>

using Microsoft::WRL::ComPtr;

namespace {
struct Apartment {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(hr)) CoUninitialize(); }
};

struct Id {
    LPWSTR value = nullptr;
    ~Id() { CoTaskMemFree(value); }
};

bool soloConsole() {
    DWORD own = 0;
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &own) || own != WTSGetActiveConsoleSessionId())
        return false;
    PWTS_SESSION_INFOW sessions = nullptr;
    DWORD count = 0;
    if (!WTSEnumerateSessionsW(WTS_CURRENT_SERVER_HANDLE, 0, 1, &sessions, &count)) return false;
    bool ok = true;
    for (DWORD i = 0; i < count && ok; ++i) {
        const auto& s = sessions[i];
        if (!s.SessionId || s.SessionId == own || s.State == WTSListen || s.State == WTSDown) continue;
        LPWSTR user = nullptr;
        DWORD bytes = 0;
        if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, s.SessionId, WTSUserName, &user, &bytes)
            || (user && *user)) ok = false;
        if (user) WTSFreeMemory(user);
    }
    WTSFreeMemory(sessions);
    return ok;
}

struct Stereo { float l, r; };
int16_t pcm(float sample) {
    if (!std::isfinite(sample)) return 0;
    return static_cast<int16_t>(std::clamp(sample * 32768.f, -32768.f, 32767.f));
}

// Capture in the device mix format. Keep fractional phase across WASAPI packets.
struct Converter {
    unsigned rate = 0, channels = 0, bytes = 0, phase = 0;
    bool floating = false, ready = false;
    Stereo last{};
    std::array<Stereo, 16> matrix{};

    bool init(const WAVEFORMATEX* fmt) {
        if (!fmt) return false;
        rate = fmt->nSamplesPerSec;
        channels = fmt->nChannels;
        bytes = fmt->wBitsPerSample / 8;
        if (rate < 8000 || rate > 384000 || !channels || channels > matrix.size() ||
            fmt->wBitsPerSample != bytes * 8 || fmt->nBlockAlign != bytes * channels) return false;
        bool integer = fmt->wFormatTag == WAVE_FORMAT_PCM;
        floating = fmt->wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
        DWORD mask = 0;
        if (fmt->wFormatTag == WAVE_FORMAT_EXTENSIBLE &&
            fmt->cbSize >= sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)) {
            const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(fmt);
            integer = IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_PCM);
            floating = IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);
            mask = ext->dwChannelMask;
        }
        if (!(floating && bytes == 4) && !(integer && bytes >= 2 && bytes <= 4)) return false;
        for (unsigned i = 0; i < channels; ++i) {
            const DWORD speaker = mask ? mask & (~mask + 1) : 1UL << i;
            if (mask) mask &= mask - 1;
            if (channels == 1) matrix[i] = {1,1};
            else if (speaker == SPEAKER_FRONT_LEFT) matrix[i] = {1,0};
            else if (speaker == SPEAKER_FRONT_RIGHT) matrix[i] = {0,1};
            else if (speaker == SPEAKER_FRONT_CENTER) matrix[i] = {.7071f,.7071f};
            else if (speaker == SPEAKER_LOW_FREQUENCY) matrix[i] = {0,0};
            else if (speaker & (SPEAKER_BACK_LEFT | SPEAKER_SIDE_LEFT)) matrix[i] = {.5f,0};
            else if (speaker & (SPEAKER_BACK_RIGHT | SPEAKER_SIDE_RIGHT)) matrix[i] = {0,.5f};
            else matrix[i] = {.35f,.35f};
        }
        return true;
    }

    float sample(const BYTE* p) const {
        if (floating) {
            float v;
            std::memcpy(&v, p, sizeof(v));
            return std::isfinite(v) ? v : 0;
        }
        int32_t value = 0;
        std::memcpy(reinterpret_cast<BYTE*>(&value) + 4 - bytes, p, bytes);
        return static_cast<float>(value) / 2147483648.f;
    }

    int convert(const BYTE* data, unsigned frames, int16_t* dest, unsigned capacity) {
        if ((uint64_t(frames) * 48000 + phase) / rate > capacity) return -1;
        int n = 0;
        for (unsigned i = 0; i < frames; ++i) {
            Stereo current{};
            if (data) {
                for (unsigned ch = 0; ch < channels; ++ch, data += bytes) {
                    const float f = sample(data);
                    current.l += f * matrix[ch].l;
                    current.r += f * matrix[ch].r;
                }
            }
            if (!ready) { last = current; ready = true; }
            phase += 48000;
            while (phase >= rate) {
                phase -= rate;
                const float t = static_cast<float>(phase) / 48000.f;
                dest[n * 2] = pcm(current.l + (last.l - current.l) * t);
                dest[n * 2 + 1] = pcm(current.r + (last.r - current.r) * t);
                ++n;
            }
            last = current;
        }
        return n;
    }
};

struct Port {
    Apartment com;
    HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    ComPtr<IMMDevice> device;
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> capture;
    ComPtr<IAudioRenderClient> render;
    Converter converter;
    UINT32 bufferSize = 0;
    ULONGLONG nextCheck = 0;

    ~Port() {
        if (client) client->Stop();
        capture.Reset();
        render.Reset();
        client.Reset();
        if (event) CloseHandle(event);
    }

    int start(LPCWSTR id, bool send, bool probe = false) {
        if (!id || !*id || FAILED(com.hr) || !event) return -1;
        if (send && !soloConsole()) return -3;
        ComPtr<IMMDeviceEnumerator> devices;
        ComPtr<IMMEndpoint> endpoint;
        EDataFlow flow = eAll;
        if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER,
                                    IID_PPV_ARGS(&devices))) ||
            FAILED(devices->GetDevice(id, &device)) || FAILED(device.As(&endpoint)) ||
            FAILED(endpoint->GetDataFlow(&flow)) || flow != eRender ||
            FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                                    reinterpret_cast<void**>(client.GetAddressOf())))) return -1;
        constexpr DWORD common = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_NOPERSIST;
        constexpr REFERENCE_TIME duration = 400000; // 40 ms in 100 ns units
        if (probe) {
            // Validate the render endpoint's mix format without opening loopback.
            WAVEFORMATEX* mix = nullptr;
            if (FAILED(client->GetMixFormat(&mix))) return -2;
            const bool supported = converter.init(mix);
            CoTaskMemFree(mix);
            if (!supported) return -2;
        }
        if (send) {
            WAVEFORMATEX* mix = nullptr;
            if (FAILED(client->GetMixFormat(&mix))) return -2;
            const auto hr = converter.init(mix)
                ? client->Initialize(AUDCLNT_SHAREMODE_SHARED, common | AUDCLNT_STREAMFLAGS_LOOPBACK,
                    duration, 0, mix, nullptr) : E_INVALIDARG;
            CoTaskMemFree(mix);
            if (FAILED(hr) || FAILED(client->GetService(IID_PPV_ARGS(&capture)))) return -2;
        } else {
            WAVEFORMATEX fmt{WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0};
            if (FAILED(client->Initialize(AUDCLNT_SHAREMODE_SHARED,
                    common | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    duration, 0, &fmt, nullptr)) || FAILED(client->GetService(IID_PPV_ARGS(&render)))) return -2;
        }
        if (FAILED(client->GetBufferSize(&bufferSize)) || FAILED(client->SetEventHandle(event))) return -1;
        if (probe) return 1;
        if (FAILED(client->Start())) return -1;
        return 1;
    }

    int wait() {
        const auto now = GetTickCount64();
        if (now >= nextCheck) {
            DWORD state{};
            if (FAILED(device->GetState(&state)) || state != DEVICE_STATE_ACTIVE) return -1;
            if (capture && !soloConsole()) return -3;
            nextCheck = now + 1000;
        }
        return WaitForSingleObject(event, 25) == WAIT_FAILED ? -1 : 1;
    }
};
}

#define API extern "C" __declspec(dllexport) int

API UltaxOutputs(void (*visit)(const wchar_t*, const wchar_t*, int)) {
    Apartment com;
    if (!visit || (FAILED(com.hr) && com.hr != RPC_E_CHANGED_MODE)) return -1;
    ComPtr<IMMDeviceEnumerator> devices;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER,
                                IID_PPV_ARGS(&devices)))) return -1;
    ComPtr<IMMDeviceCollection> list;
    UINT count{};
    if (FAILED(devices->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &list)) ||
        FAILED(list->GetCount(&count))) return -1;
    ComPtr<IMMDevice> primary;
    Id defaultId;
    if (SUCCEEDED(devices->GetDefaultAudioEndpoint(eRender, eMultimedia, &primary))) primary->GetId(&defaultId.value);
    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> device;
        ComPtr<IPropertyStore> properties;
        Id id;
        if (FAILED(list->Item(i, &device)) || FAILED(device->GetId(&id.value)) ||
            FAILED(device->OpenPropertyStore(STGM_READ, &properties))) continue;
        PROPVARIANT name{};
        if (SUCCEEDED(properties->GetValue(PKEY_Device_FriendlyName, &name)) && name.vt == VT_LPWSTR && name.pwszVal)
            visit(id.value, name.pwszVal, defaultId.value && !std::wcscmp(defaultId.value, id.value));
        PropVariantClear(&name);
    }
    return 1;
}

// A port is opened, pumped and released on one dedicated thread.
API UltaxAudioOpen(LPCWSTR id, int send, Port** result) {
    if (!result || !id || !*id) return -1;
    *result = nullptr;
    auto* port = new(std::nothrow) Port();
    if (!port) return -1;
    const int status = port->start(id, send != 0);
    if (status < 0) delete port;
    else *result = port;
    return status;
}

API UltaxAudioClose(Port* port) { delete port; return 0; }

API UltaxAudioProbe(LPCWSTR id) {
    Port port;
    return port.start(id, false, true);
}

API UltaxAudioRead(Port* port, int16_t* data, int capacity) {
    if (!port || !port->capture || !data || capacity < 1) return -1;
    int result = port->wait();
    if (result < 0) return result;
    int written = 0;
    for (;;) {
        UINT32 frames = 0;
        DWORD flags{};
        BYTE* source = nullptr;
        auto hr = port->capture->GetBuffer(&source, &frames, &flags, nullptr, nullptr);
        if (hr == AUDCLNT_S_BUFFER_EMPTY) return written;
        if (FAILED(hr)) return -1;
        if (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) port->converter.ready = false;
        const int n = port->converter.convert(flags & AUDCLNT_BUFFERFLAGS_SILENT ? nullptr : source,
            frames, data + written * 2, static_cast<unsigned>(capacity - written));
        if (FAILED(port->capture->ReleaseBuffer(frames)) || n < 0) return -1;
        written += n;
        if (written >= capacity / 2) return written;
    }
}

API UltaxAudioSpace(Port* port) {
    if (!port || !port->render || port->wait() < 0) return -1;
    UINT32 padding = 0;
    if (FAILED(port->client->GetCurrentPadding(&padding)) || padding > port->bufferSize) return -1;
    const UINT32 goal = std::min<UINT32>(port->bufferSize, 960);
    return padding >= goal ? 0 : static_cast<int>(goal - padding);
}

API UltaxAudioWrite(Port* port, const int16_t* data, int frames) {
    if (!port || !port->render || !data || frames < 1 || frames > 960) return -1;
    BYTE* dst = nullptr;
    if (FAILED(port->render->GetBuffer(static_cast<UINT32>(frames), &dst))) return -1;
    std::memcpy(dst, data, static_cast<size_t>(frames) * 4);
    return FAILED(port->render->ReleaseBuffer(static_cast<UINT32>(frames), 0)) ? -1 : 1;
}

// Synthetic input only. No audio device is opened by this check.
API UltaxAudioCheck() {
    Converter converter;
    WAVEFORMATEX fmt{WAVE_FORMAT_IEEE_FLOAT, 1, 44100, 176400, 4, 32, 0};
    if (!converter.init(&fmt)) return 0;
    std::array<float,441> wave{};
    wave.fill(.5f);
    std::array<int16_t,960> output{};
    const auto* data = reinterpret_cast<const BYTE*>(wave.data());
    const int n = converter.convert(data, 217, output.data(), 480);
    if (n < 0 || n + converter.convert(data + 217 * 4, 224, output.data() + 2*n, 480 - n) != 480) return 0;
    for (const auto s : output) if (s != 16384) return 0;
    Converter stereo;
    WAVEFORMATEX pcm24{WAVE_FORMAT_PCM, 2, 48000, 288000, 6, 24, 0};
    const BYTE bytes[]{0,0,0x80,0xff,0xff,0x7f};
    if (!stereo.init(&pcm24) || stereo.convert(bytes, 1, output.data(), 1) != 1 ||
        output[0] != -32768 || output[1] != 32767) return 0;
    if (stereo.convert(nullptr, 1, output.data(), 1) != 1 || output[0] || output[1]) return 0;
    return 1;
}
