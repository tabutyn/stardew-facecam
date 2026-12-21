#pragma once
#include "capture.hpp"
namespace superseller {
// The kernel may pad rows. Never infer stride from the total buffer length.
bool camera_pixels(VideoImage& dst, std::span<const unsigned char> bytes,
    unsigned format, unsigned width, unsigned height, unsigned stride);
}
