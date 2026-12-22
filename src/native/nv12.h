#pragma once
#include <windows.h>
#include <algorithm>
#include <vector>
#include <emmintrin.h>

// Studio range BT.601. One chroma pair is shared by four luma samples.
struct Converter {
    const UINT32 width, height;
    std::vector<UINT32> columns;

    Converter(UINT32 w, UINT32 h) : width(w), height(h), columns(w) {}

    // SSE2 is available on every x64 target. Each lane contains one channel.
    struct Channels {
        __m128i b, g, r;

        explicit Channels(const BYTE* p)
        {
            auto lo = _mm_loadu_si128(reinterpret_cast<const __m128i*>(p));
            auto hi = _mm_loadu_si128(reinterpret_cast<const __m128i*>(p + 16));
            auto mask = _mm_set1_epi32(255);
            auto channel = [&](int shift) {
                return _mm_packs_epi32(_mm_and_si128(_mm_srli_epi32(lo, shift), mask),
                    _mm_and_si128(_mm_srli_epi32(hi, shift), mask));
            };
            b = channel(0); g = channel(8); r = channel(16);
        }

        void luma(BYTE* p) const
        {
            auto value = _mm_add_epi16(_mm_mullo_epi16(r, _mm_set1_epi16(66)),
                _mm_add_epi16(_mm_mullo_epi16(g, _mm_set1_epi16(129)), _mm_mullo_epi16(b, _mm_set1_epi16(25))));
            value = _mm_srli_epi16(_mm_add_epi16(value, _mm_set1_epi16(16 * 256 + 128)), 8);
            _mm_storel_epi64(reinterpret_cast<__m128i*>(p), _mm_packus_epi16(value, value));
        }

        void chroma(const Channels& below, BYTE* p) const
        {
            auto blue = _mm_add_epi16(b, below.b);
            auto green = _mm_add_epi16(g, below.g);
            auto red = _mm_add_epi16(r, below.r);
            auto pairs = [&](short cr, short cg, short cb) {
                auto sum = _mm_add_epi32(_mm_madd_epi16(red, _mm_set1_epi16(cr)),
                    _mm_add_epi32(_mm_madd_epi16(green, _mm_set1_epi16(cg)), _mm_madd_epi16(blue, _mm_set1_epi16(cb))));
                return _mm_srai_epi32(_mm_add_epi32(sum, _mm_set1_epi32(128 * 1024 + 512)), 10);
            };
            auto values = _mm_packs_epi32(pairs(-38, -74, 112), pairs(112, -94, -18));
            auto bytes = _mm_packus_epi16(values, values);
            _mm_storel_epi64(reinterpret_cast<__m128i*>(p), _mm_unpacklo_epi8(bytes, _mm_srli_si128(bytes, 4)));
        }
    };

    void nv12(const BYTE* src, UINT32 sw, UINT32 sh, BYTE* dst)
    {
        if (sw == width && sh == height && width % 8 == 0) {
            auto uv = dst + width * height;
            for (UINT32 y = 0; y < height; y += 2) {
                for (UINT32 x = 0; x < width; x += 8) {
                    Channels top(src + 4*x), bottom(src + 4*(width+x));
                    top.luma(dst + x);
                    bottom.luma(dst + width + x);
                    top.chroma(bottom, uv + x);
                }
                src += 8 * width;
                dst += 2 * width;
                uv += width;
            }
            return;
        }
        scale(src, sw, sh, dst);
    }

    void scale(const BYTE* src, UINT32 sw, UINT32 sh, BYTE* dst)
    {
        for (UINT32 x = 0; x < width; ++x) columns[x] = ((2 * x + 1) * sw / (2 * width)) * 4;
        auto uv = dst + width * height;
        for (UINT32 y = 0; y < height; y += 2) {
            auto top = src + ((2 * y + 1) * sh / (2 * height)) * sw * 4;
            auto next = src + ((2 * y + 3) * sh / (2 * height)) * sw * 4;
            for (UINT32 x = 0; x < width; x += 2) {
                int r = 0, g = 0, b = 0;
                auto luma = [&](const BYTE* p) {
                    r += p[2]; g += p[1]; b += p[0];
                    return static_cast<BYTE>(16 + ((66 * p[2] + 129 * p[1] + 25 * p[0] + 128) >> 8));
                };
                dst[x] = luma(top + columns[x]);
                dst[x+1] = luma(top + columns[x+1]);
                dst[width+x] = luma(next + columns[x]);
                dst[width+x+1] = luma(next + columns[x+1]);
                uv[x] = static_cast<BYTE>(128 + ((-38 * r - 74 * g + 112 * b + 512) >> 10));
                uv[x+1] = static_cast<BYTE>(128 + ((112 * r - 94 * g - 18 * b + 512) >> 10));
            }
            dst += width * 2;
            uv += width;
        }
    }

    void bgr(const BYTE* src, UINT32 stride, UINT32 rows, BYTE* dst) const
    {
        if (width % 8) { scalar(src, stride, rows, dst); return; }
        auto uv = src + stride * rows;
        const auto offset = _mm_set1_epi16(128);
        const auto factor = _mm_set1_epi32(65536 + 298);
        const auto alpha = _mm_set1_epi8(-1);
        for (UINT32 y = 0; y < height; ++y) {
            for (UINT32 x = 0; x < width; x += 8) {
                auto expand = [](const BYTE* p) {
                    return _mm_unpacklo_epi8(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(p)), _mm_setzero_si128());
                };
                auto chroma = _mm_sub_epi16(expand(uv + x), offset);
                auto lum = _mm_sub_epi16(expand(src + x), _mm_set1_epi16(16));
                auto lo = _mm_madd_epi16(_mm_unpacklo_epi16(lum, offset), factor);
                auto hi = _mm_madd_epi16(_mm_unpackhi_epi16(lum, offset), factor);
                auto channel = [&](short u, short v) {
                    auto c = _mm_madd_epi16(chroma, _mm_set_epi16(v,u,v,u,v,u,v,u));
                    auto a = _mm_add_epi32(lo, _mm_unpacklo_epi32(c, c));
                    auto b = _mm_add_epi32(hi, _mm_unpackhi_epi32(c, c));
                    auto words = _mm_packs_epi32(_mm_srai_epi32(a, 8), _mm_srai_epi32(b, 8));
                    return _mm_packus_epi16(words, words);
                };
                auto bg = _mm_unpacklo_epi8(channel(516, 0), channel(-100, -208));
                auto ra = _mm_unpacklo_epi8(channel(0, 409), alpha);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm_unpacklo_epi16(bg, ra));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + 16), _mm_unpackhi_epi16(bg, ra));
                dst += 32;
            }
            if (y & 1) uv += stride;
            src += stride;
        }
    }

    void scalar(const BYTE* src, UINT32 stride, UINT32 rows, BYTE* dst) const
    {
        auto uv = src + stride * rows;
        auto byte = [](int v) { return static_cast<BYTE>(std::clamp((v + 128) >> 8, 0, 255)); };
        for (UINT32 y = 0; y < height; ++y) {
            for (UINT32 x = 0; x < width; x += 2) {
                int u = uv[x] - 128, v = uv[x+1] - 128;
                for (int i = 0; i < 2; ++i) {
                    int l = 298 * (src[x+i] - 16);
                    dst[0] = byte(l + 516*u);
                    dst[1] = byte(l - 100*u - 208*v);
                    dst[2] = byte(l + 409*v);
                    dst[3] = 255;
                    dst += 4;
                }
            }
            if (y & 1) uv += stride;
            src += stride;
        }
    }
};
