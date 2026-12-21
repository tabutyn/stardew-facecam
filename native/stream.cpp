#include "media.hpp"
#include <algorithm>
#include <cstring>

namespace facecam {
namespace {
void rgbaPixel(const std::byte* bgra, unsigned alpha, unsigned char* out) {
    for (unsigned c = 0; c < 3; ++c)
        out[c] = static_cast<unsigned char>((unsigned(bgra[2 - c]) * alpha + 127) / 255);
    out[3] = static_cast<unsigned char>(alpha);
}
}

// Fit the entire unmasked sensor view into a local, mirrored 16:9 viewport.
// Letterbox other aspect ratios instead of cropping or stretching the face.
bool monitorCamera(const VideoImage& image, unsigned char* dst, int capacity) {
    if (!dst || capacity!=monitorBytes || !image.valid()) return false;
    std::memset(dst,0,monitorBytes);
    const float scale=std::min(float(monitorWidth)/image.width,float(monitorHeight)/image.height);
    const int w=std::clamp(int(image.width*scale+.5f),1,monitorWidth);
    const int h=std::clamp(int(image.height*scale+.5f),1,monitorHeight);
    for (int y=0;y<h;++y) {
        const unsigned sy=unsigned((2*y+1)*image.height)/(2*h);
        auto* row=dst+4*(((monitorHeight-h)/2+y)*monitorWidth+(monitorWidth-w)/2);
        for (int x=0;x<w;++x) {
            const unsigned sx=image.width-1-unsigned((2*x+1)*image.width)/(2*w);
            const auto* p=image.bgra.data()+4*(sy*image.width+sx);
            rgbaPixel(p,255,row+4*x);
        }
    }
    return true;
}

void preview(const VideoImage& image, unsigned char* rgba) {
    for (int p = 0; p < pixels; ++p)
        rgbaPixel(&image.bgra[p * 4], unsigned(image.bgra[p * 4 + 3]), rgba + p * 4);
}

// One self-contained message: little-endian VP8 length, VP8, then 4-bit
// coverage runs (high nibble = opacity, low nibble = length minus one).
int Encoder::encode(const VideoImage& head, unsigned char* packet, bool force) {
    if (!head.valid() || head.width != side || head.height != side) return 0;
    VideoImage color = head;
    for (int p = 0; p < pixels; ++p) {
        auto* pixel = &color.bgra[4 * p];
        if (unsigned(pixel[3]) < 16) std::fill_n(pixel, 3, std::byte{});
    }
    auto frame = codec.encode(color, sequence * (90000 / cameraFps), force || sequence % 5 == 0);
    ++sequence;
    if (!frame || frame->bytes.size() + 2 + pixels > maxPacket) return 0;
    const auto length = int(frame->bytes.size());
    packet[0] = static_cast<unsigned char>(length);
    packet[1] = static_cast<unsigned char>(length >> 8);
    std::memcpy(packet + 2, frame->bytes.data(), length);
    int used = 2 + length;
    const auto alpha = [&](int p){return int(head.bgra[4 * p + 3]) & 0xf0;};
    for (int p = 0; p < pixels;) {
        const int value = alpha(p);
        int run = 1;
        while (run < 16 && p + run < pixels && alpha(p + run) == value) ++run;
        packet[used++] = static_cast<unsigned char>(value | (run - 1));
        p += run;
    }
    return used;
}

bool Decoder::decode(std::span<const unsigned char> packet, unsigned char* rgba) {
    if (packet.size() < 6 || packet.size() > maxPacket) return false;
    const size_t bytes = packet[0] | (packet[1] << 8);
    if (bytes < 3 || bytes + 2 >= packet.size()) return false;
    const auto vp8 = packet.subspan(2, bytes);
    if (!(vp8[0] & 1)) {
        if (bytes < 10 || vp8[3] != 0x9d || vp8[4] != 1 || vp8[5] != 0x2a ||
            vp8[6] != side || vp8[7] != 0 || vp8[8] != side || vp8[9] != 0) return false;
    }
    const auto runs = packet.subspan(2 + bytes);
    int count = 0;
    for (auto run : runs) count += (run & 15) + 1;
    if (count != pixels) return false;
    auto image = codec.decode(std::as_bytes(vp8));
    if (!image || image->width != side || image->height != side) return false;
    int p = 0;
    for (auto run : runs) for (int i = 0; i <= (run & 15); ++i, ++p)
        rgbaPixel(&image->bgra[p * 4], (run >> 4) * 17, rgba + p * 4);
    return true;
}
}
