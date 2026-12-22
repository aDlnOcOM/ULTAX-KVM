// Inventory only. No activation of codecs, no access to screens or audio data.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <iostream>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")

namespace {
bool check(HRESULT result, const char* operation) {
    if (SUCCEEDED(result)) return true;
    std::cerr << operation << " failed: 0x" << std::hex
              << static_cast<unsigned long>(result) << std::dec << '\n';
    return false;
}

bool count_transforms(bool encoder, bool hardware) {
    const auto category = encoder ? MFT_CATEGORY_VIDEO_ENCODER : MFT_CATEGORY_VIDEO_DECODER;
    const UINT32 flags = hardware ? static_cast<UINT32>(MFT_ENUM_FLAG_HARDWARE)
        : static_cast<UINT32>(MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT);
    const MFT_REGISTER_TYPE_INFO h264{MFMediaType_Video, MFVideoFormat_H264};
    IMFActivate** entries = nullptr;
    UINT32 count = 0;
    const auto result = MFTEnumEx(category, flags, encoder ? nullptr : &h264,
                                  encoder ? &h264 : nullptr, &entries, &count);
    if (!check(result, "MFTEnumEx")) return false;
    for (UINT32 i = 0; i < count; ++i) entries[i]->Release();
    CoTaskMemFree(entries);
    std::cout << "H.264 " << (encoder ? "encoder" : "decoder")
              << (hardware ? " hardware" : " software") << " MFTs: " << count << '\n';
    return true;
}
} // namespace

int main() {
    if (!check(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "CoInitializeEx")) return 1;
    bool ok = check(MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET), "MFStartup");
    if (ok) {
        for (bool encoder : {true, false})
            for (bool hardware : {true, false})
                if (!count_transforms(encoder, hardware)) ok = false;
        if (!check(MFShutdown(), "MFShutdown")) ok = false;
    }
    CoUninitialize();
    return ok ? 0 : 1;
}
