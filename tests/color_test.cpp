#define NOMINMAX
#include "../src/native/nv12.h"
#include <cstdio>
#include <random>

int main()
{
    std::mt19937 random(789);
    for (UINT32 w : {64u, 1278u, 1280u, 1920u}) {
        const UINT32 h = w == 1920 ? 1080 : 720;
        Converter converter(w, h);
        std::vector<BYTE> pixels(w*h*4), fast(w*h*3/2), reference(fast.size());
        for (auto& component : pixels) component = static_cast<BYTE>(random());
        converter.nv12(pixels.data(), w, h, fast.data());
        converter.scale(pixels.data(), w, h, reference.data());
        if (fast != reference) return 1;

        const UINT32 stride = w + 32, rows = (h + 15) & ~15u;
        std::vector<BYTE> padded(stride*rows*3/2), a(pixels.size()), b(pixels.size());
        for (auto& component : padded) component = static_cast<BYTE>(random());
        converter.bgr(padded.data(), stride, rows, a.data());
        converter.scalar(padded.data(), stride, rows, b.data());
        if (a != b) return 2;
    }
    std::puts("PASS BGRA/NV12 x64 conversion matches scalar output including padded rows");
    return 0;
}
