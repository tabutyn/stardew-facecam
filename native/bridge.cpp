#include "media.hpp"
#include <mutex>
#include <cstring>

using namespace facecam;
#ifdef _WIN32
#define API extern "C" __declspec(dllexport)
#else
#define API extern "C" __attribute__((visibility("default")))
#endif
using PathChar=std::filesystem::path::value_type;
struct Capture {VideoImage image; TrackedFace face; long long timestamp;};
struct Session {
    std::mutex gate;
    std::optional<Capture> pending;
    bool miss=false;
    std::unique_ptr<Tracker> tracker;
    std::optional<VideoImage> captured; // Used exclusively by the tracking thread.
    Encoder encoder;
    // The capture queue paces delivery and keeps only the newest frame.
    superseller::Camera camera;
    bool force = true;
    explicit Session([[maybe_unused]] const PathChar* directory) :
#ifdef _WIN32
        camera({},cameraFps)
#else
        camera([dir=std::filesystem::path(directory)]{return superseller::make_camera_source(dir,cameraFps);},cameraFps)
#endif
        { camera.start(); }
};

// Capture and masking have separate workers. Their caller joins both
// before closing the camera. No exceptions cross the managed boundary.
// Start the camera first. Model loading is independent of the capture worker,
// so a slow disk or first inference cannot delay the unmasked local view.
API Session* fc_open_camera(const PathChar* directory) noexcept {
    try { return new Session(directory); } catch (...) { return nullptr; }
}
API int fc_prepare(Session* s,const PathChar* directory) noexcept {
    try {
        if (!s || !directory) return 0;
        s->tracker=std::make_unique<Tracker>(directory);
        return 1;
    } catch (...) { return 0; }
}
API Session* fc_open(const PathChar* directory) noexcept {
    std::unique_ptr<Session> s(fc_open_camera(directory));
    return fc_prepare(s.get(),directory) ? s.release() : nullptr;
}
API int fc_capture(Session* s,unsigned char* preview,int capacity) noexcept {
    try {
        if (!s || s->camera.status().error || (preview && capacity!=monitorBytes)) return -1;
        s->captured=s->camera.take();
        if (!s->captured) return 0;
        if (preview && !monitorCamera(*s->captured,preview,capacity)) return -1;
        return 1;
    } catch (...) { return -1; }
}
API void fc_keyframe(Session* session) noexcept { if (session) session->force = true; }
API void fc_close(Session* session) noexcept { delete session; }
// The landmark worker publishes only the latest sample. A missed
// detection replaces any pending capture, so it cannot be replayed.
API int fc_track(Session* s,long long timestamp,float* yaw) noexcept {
    try {
        if (!s || !yaw || s->camera.status().error) return -1;
        if (!s->tracker) return -1;
        std::optional<VideoImage> image;
        image.swap(s->captured);
        if (!image) image=s->camera.take();
        if (!image) return 0;
        auto found=s->tracker->track(*image);
        if (found) *yaw=-found->pose.yaw; // sensor to mirrored display
        std::lock_guard lock(s->gate);
        s->pending.reset();
        s->miss=!found;
        if (!found) return -2;
        s->pending.emplace(Capture{std::move(*image),*found,timestamp});
        return 1;
    } catch (...) { return -1; }
}

// A different worker runs segmentation and VP8. It owns the encoder
// exclusively, including keyframe requests after a dropped projection.
API int fc_mask(Session* s,unsigned char* rgba,unsigned char* payload,float* landmarks,
                long long* timestamp) noexcept {
    try {
        if (!s || !rgba || !payload || !landmarks || !timestamp) return -1;
        std::optional<Capture> shot;
        {
            std::lock_guard lock(s->gate);
            if (s->miss) {s->miss=false; s->force=true; return -2;}
            if (!s->pending) return 0;
            shot.swap(s->pending);
        }
        *timestamp=shot->timestamp;
        Landmarks points;
        auto head=s->tracker->mask(shot->image,shot->face,&points);
        if (!head.valid()) { s->force=true; return -2; }
        static_assert(sizeof(Landmarks)==468*3*sizeof(float));
        std::memcpy(landmarks,points.data(),sizeof(points));
        preview(head,rgba);
        const int length=s->encoder.encode(head,payload,s->force);
        s->force=length==0;
        return length ? length : -2;
    } catch (...) { return -1; }
}
API Decoder* fc_decoder() noexcept {
    try { return new Decoder(); } catch (...) { return nullptr; }
}
API void fc_free(Decoder* decoder) noexcept { delete decoder; }
API Profiles* fc_profiles(const PathChar* directory) noexcept {
    try { return new Profiles(directory); } catch (...) { return nullptr; }
}
API void fc_release_profiles(Profiles* profiles) noexcept { delete profiles; }
API int fc_render_pose(Profiles* profiles, const unsigned char* rgba, unsigned char* atlas,
                       int capacity, HeadPose* pose) noexcept {
    if (capacity != turnBytes || !pose) return 0;
    try { return profiles && rgba && atlas && profiles->render(rgba, atlas, pose); }
    catch (...) { return 0; }
}
// One offset per rendered view, kept in-process alongside the atlas.
API int fc_render_anchored(Profiles* profiles,const unsigned char* rgba,unsigned char* atlas,
                          int capacity,HeadPose* pose,const float* points,float* eyes,int count) noexcept {
    if (!profiles || !rgba || !atlas || !eyes || !pose || capacity!=turnBytes || count!=turnViews) return 0;
    Landmarks crop;
    if (points) std::memcpy(crop.data(),points,sizeof(crop));
    try { return profiles->render(rgba,atlas,pose,points ? &crop : nullptr,eyes); }
    catch (...) { return 0; }
}
API int fc_preview_mesh(Profiles* profiles,unsigned char* output,int capacity) noexcept {
    if (!profiles || !output || capacity!=monitorBytes) return 0;
    try { profiles->monitorMesh(output); return 1; } catch (...) { return 0; }
}
API int fc_decode(Decoder* decoder, const unsigned char* data, int length, unsigned char* rgba) noexcept {
    try {
        return decoder && length > 0 && length <= maxPacket && decoder->decode({data, size_t(length)}, rgba);
    } catch (...) { return 0; }
}
