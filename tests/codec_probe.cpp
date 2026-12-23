// Opt-in local experiment. Exercise the same Media Foundation transforms with
// synthetic pixels. The managed tests also exercise the production entry points.
#include "../src/native/h264.cpp"
#include <chrono>
#include <cstdio>

namespace {
constexpr UINT32 width = 3840, height = 2160, bytes = width * height * 4;

bool probe(int kind)
{
    const char* phase = "encoder";
    try {
        Codec encoder(width, height, kind);
        encoder.open(kind, 16000000);
        phase = "decoder";
        Codec decoder(width, height, decode);
        decoder.open(decode, 0);
        std::vector<BYTE> source(bytes), packed(limit), output(bytes);
        for (int i = 0; i < 3; ++i) {
            int left = 30 + i * 70, right = 240 - left;
            for (UINT32 y = 0; y < height; ++y) {
                auto row = source.data() + y * width * 4;
                std::fill_n(row, width * 2, static_cast<BYTE>(left));
                std::fill_n(row + width * 2, width * 2, static_cast<BYTE>(right));
            }
            phase = "encode";
            auto start = std::chrono::steady_clock::now();
            auto size = encoder.process(source.data(), bytes, width, height, packed.data(), limit);
            auto middle = std::chrono::steady_clock::now();
            phase = "decode";
            auto written = decoder.process(packed.data(), size, 0, 0, output.data(), bytes);
            auto end = std::chrono::steady_clock::now();
            phase = "compare";
            if (written != bytes) throw E_FAIL;
            for (UINT32 y : { 32u, height / 2, height - 32 }) {
                for (UINT32 x : { 32u, width / 4, width * 3 / 4, width - 32 }) {
                    UINT32 pixel = (y * width + x) * 4;
                    for (UINT32 c = 0; c < 3; ++c)
                        if (std::abs(output[pixel + c] - source[pixel + c]) > 12) throw E_FAIL;
                }
            }
            using ms = std::chrono::duration<double, std::milli>;
            std::printf("H264 kind=%d frame=%d bytes=%lu encode_ms=%.2f decode_ms=%.2f\n",
                kind, i + 1, size, ms(middle - start).count(), ms(end - middle).count());
        }
        return true;
    } catch (HRESULT hr) {
        std::printf("UNAVAILABLE kind=%d stage=%s HRESULT=0x%08lX\n", kind, phase, static_cast<unsigned long>(hr));
        return false;
    }
}
}

int main()
{
    int count = UltaxEncoderCount();
    std::printf("Local H.264 3840x2160 probe, software=-1 hardware_count=%d\n", count);
    int working = 0;
    for (int kind = software; kind < count; ++kind) {
        if (probe(kind)) ++working;
    }
    std::printf("4K local round trips supported by %d of %d tested encoders\n", working, count + 1);
    return working ? 0 : 77;
}
