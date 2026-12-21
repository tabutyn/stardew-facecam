#pragma once
#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <vector>
#include <memory>
namespace superseller {
struct VideoImage {
    unsigned width=0,height=0;
    std::vector<std::byte> bgra; // top-down, tightly packed, opaque
    bool valid()const;
};
struct EncodedVideoFrame { std::uint32_t timestamp; std::vector<std::byte> bytes; bool keyframe; };
class VideoCodec {
public:
    explicit VideoCodec(unsigned bitrate_kbps=600,unsigned frames_per_second=15);
    ~VideoCodec();
    VideoCodec(const VideoCodec&)=delete;
    VideoCodec& operator=(const VideoCodec&)=delete;
    std::optional<EncodedVideoFrame> encode(const VideoImage& image,std::uint32_t timestamp,bool force_keyframe=false);
    std::optional<VideoImage> decode(std::span<const std::byte> frame);
    void reset_decoder();
private:
    struct Impl;std::unique_ptr<Impl> impl_;
};
}
