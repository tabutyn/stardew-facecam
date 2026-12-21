#pragma once
#include "capture.hpp"
#include <filesystem>
#include <span>
#include <array>
#include <optional>

namespace facecam {
using superseller::VideoImage;
constexpr int side = 128, pixels = side * side, rgbaSize = pixels * 4;
constexpr int faceEdge=100, turnSteps=12, centerView=turnSteps+6, turnViews=2*centerView+1;
// Keep the original projection and neck anchor. Leave space for the
// crown above it and for the jaw to open below it.
constexpr int headroom=18, jawroom=20, viewHeight=faceEdge+headroom+jawroom;
constexpr int viewBytes=faceEdge*viewHeight*4, turnBytes=turnViews*viewBytes;
// Local monitoring is separate from both the masked image and the wire packet.
constexpr int monitorWidth=288, monitorHeight=162, monitorBytes=monitorWidth*monitorHeight*4;
bool monitorCamera(const VideoImage& image, unsigned char* output, int capacity);
constexpr int maxPacket = 32768, cameraFps = 30;

// Radians in image coordinates. Positive yaw looks right, pitch looks
// down and roll leans clockwise. This stays local to the projected view.
struct HeadPose { float yaw=0, pitch=0, roll=0; };

struct Point3 {
    float x, y, z;
    Point3 operator+(Point3 b) const { return {x+b.x, y+b.y, z+b.z}; }
    Point3 operator-(Point3 b) const { return {x-b.x, y-b.y, z-b.z}; }
    Point3 operator*(float s) const { return {x*s, y*s, z*s}; }
};
using Landmarks = std::array<Point3, 468>;

// The raw image and its sensor-space landmarks live only until masking.
struct TrackedFace {
    Landmarks points;
    HeadPose pose;
    float cx,step;
};

struct TrackingTimes {
    double detect=0, landmarks=0, segment=0, matte=0;
};

class Tracker {
    struct Impl;
    std::unique_ptr<Impl> impl;
public:
    explicit Tracker(const std::filesystem::path& directory);
    ~Tracker();
    std::optional<TrackedFace> track(const VideoImage& source,TrackingTimes* times=nullptr);
    VideoImage mask(const VideoImage& source,const TrackedFace& observation,
                    Landmarks* crop=nullptr,TrackingTimes* times=nullptr);
    VideoImage frame(const VideoImage& source, TrackingTimes* times=nullptr);
};

// One instance per local or decoded feed. Landmarks never go on the wire.
class Profiles {
    struct Impl;
    std::unique_ptr<Impl> impl;
public:
    explicit Profiles(const std::filesystem::path& directory);
    ~Profiles();
    void monitorMesh(unsigned char* output) const;
    bool render(const unsigned char* rgba, unsigned char* atlas, HeadPose* pose=nullptr,
                const Landmarks* sensorCrop=nullptr,float* eyeOffsets=nullptr);
};

class Encoder {
    superseller::VideoCodec codec{256, cameraFps};
    unsigned sequence = 0;
public:
    int encode(const VideoImage& head, unsigned char* packet, bool force);
};

class Decoder {
    superseller::VideoCodec codec;
public:
    bool decode(std::span<const unsigned char> packet, unsigned char* rgba);
};

void preview(const VideoImage& image, unsigned char* rgba);
}
