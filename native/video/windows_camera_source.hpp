#pragma once
#include "capture.hpp"
#include <windows.h>
struct IMFSample;
namespace superseller {
// Exposed separately so actual Media Foundation buffer conversion can be
// checked with generated samples, without activating a physical camera.
long camera_sample(IMFSample* sample,unsigned width,unsigned height,long stride,VideoImage& image);
using CameraModuleLoader=decltype(&LoadLibraryExW);
std::unique_ptr<VideoCaptureSource> make_windows_camera_source(CameraModuleLoader loader=&LoadLibraryExW,unsigned target_fps=15);
}
