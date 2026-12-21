#pragma once
#include "video_codec.hpp"
#include <functional>
#include <filesystem>
namespace superseller {
class VideoCaptureSource {
public:
    virtual ~VideoCaptureSource()=default;
    virtual long open()=0;
    // Zero returns a sample, positive means pending, negative is an error.
    virtual long read(VideoImage& image)=0;
};
#ifndef _WIN32
std::unique_ptr<VideoCaptureSource> make_camera_source(const std::filesystem::path& assets,unsigned fps);
#endif
struct CameraStatus {bool pending=false,enabled=false;long error=0;std::uint64_t captured=0,dropped=0;};
class Camera {
public:
    using Factory=std::function<std::unique_ptr<VideoCaptureSource>()>;
    explicit Camera(Factory factory={},unsigned target_fps=15);
    ~Camera();
    Camera(const Camera&)=delete;
    Camera& operator=(const Camera&)=delete;
    void start();
    void stop();
    CameraStatus status()const;
    std::optional<VideoImage> take();
private:
    struct Impl;std::unique_ptr<Impl> impl_;
};
}
