#include "media.hpp"
#include "face_mesh.hpp"
#include "inference.hpp"
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <fstream>
#include <stdexcept>
#include <thread>

namespace facecam {
namespace {
// Sample pixel centres continuously. Nearest-neighbour upscaling makes a small
// face look blocky and causes jumps as the crop moves.
std::array<float, 3> sample(const VideoImage& image, float x, float y) {
    if (x < 0 || y < 0 || x >= image.width || y >= image.height) return {};
    x = std::max(0.f, x - .5f);
    y = std::max(0.f, y - .5f);
    const auto x0 = unsigned(x), y0 = unsigned(y);
    const auto x1 = std::min(x0 + 1, image.width - 1), y1 = std::min(y0 + 1, image.height - 1);
    const auto pixel = [&](unsigned a, unsigned b, int c) {
        return float(unsigned(image.bgra[(b * image.width + a) * 4 + c]));
    };
    std::array<float, 3> result;
    for (int c = 0; c < 3; ++c) {
        result[c] = std::lerp(std::lerp(pixel(x0, y0, c), pixel(x1, y0, c), x - x0),
                              std::lerp(pixel(x0, y1, c), pixel(x1, y1, c), x - x0), y - y0);
    }
    return result;
}

struct Model : Inference {
    using Inference::Inference;

    // Preserve aspect ratio and letterbox pixels outside the sensor.
    void run(const VideoImage& source, float cx, float cy, float size, int edge, bool unitRange=false) {
        auto* dst = tensor(-1, size_t(edge) * edge * 3);
        for (int y = 0; y < edge; ++y) for (int x = 0; x < edge; ++x) {
            const auto bgr = sample(source, cx + ((x + .5f) / edge - .5f) * size,
                                            cy + ((y + .5f) / edge - .5f) * size);
            for (int c = 2; c >= 0; --c) {
                *dst++ = unitRange ? bgr[c] / 255.f : bgr[c] / 127.5f - 1.0f;
            }
        }
        invoke();
    }
};

struct Face { float x, y, size, score; };
float distance(Face a, Face b) { return std::hypot(a.x - b.x, a.y - b.y); }

struct Search {
    std::optional<Face> face;
    bool multiple = false;
};

constexpr float acquireScore = .65f;

// Overlapping crops on a wide camera can each contain part of the same
// face. Before treating a weak, conflicting box as a second person, check
// it against the original pixels with the same crop used by track().
struct FaceChecks {
    Model& mesh;
    const VideoImage& image;
    int remaining = 4;

    bool plausible(Face box) {
        // Strong detections and excessive ambiguity always block tracking.
        if (box.score >= acquireScore || remaining == 0) return true;
        --remaining;
        mesh.run(image, box.x, box.y-.08f*box.size, 1.85f*box.size, 192, true);
        return mesh.tensor(1,1)[0] > .55f;
    }
};

Search detect(Model& model, FaceChecks& checks, float cx, float cy, float size) {
    model.run(checks.image, cx, cy, size, 128);
    const auto* boxes = model.tensor(0, 896 * 16);
    const auto* scores = model.tensor(1, 896);
    std::vector<Face> hits;
    // BlazeFace short-range: two anchors per stride-8 cell, six per stride-16 cell.
    for (int i = 0; i < 896; ++i) {
        if (!(scores[i] > 0.0f)) continue;
        const int n = i < 512 ? 16 : 8;
        const int cell = i < 512 ? i / 2 : (i - 512) / 6;
        const auto* v = boxes + i * 16;
        const float x = ((cell % n + .5f) / n - .5f + v[0] / 128) * size + cx;
        const float y = ((cell / n + .5f) / n - .5f + v[1] / 128) * size + cy;
        const float width = std::max(v[2], v[3]) / 128 * size;
        if (width > 12 && width < size && std::isfinite(x) && std::isfinite(y))
            hits.push_back({x, y, width, 1.f / (1.f + std::exp(-scores[i]))});
    }
    if (hits.empty()) return {};
    const Face best = *std::max_element(hits.begin(), hits.end(), [](Face a, Face b){return a.score < b.score;});
    Face mean{};
    for (auto h : hits) {
        // Reject a separate detection rather than switching to another person.
        if (distance(best, h) > .48f * best.size) {
            if (checks.plausible(h)) return {std::nullopt, true};
            continue;
        }
        mean.x += h.x * h.score;
        mean.y += h.y * h.score;
        mean.size += h.size * h.score;
        mean.score += h.score;
    }
    return {Face{mean.x / mean.score, mean.y / mean.score, mean.size / mean.score, best.score}};
}

using Clock = std::chrono::steady_clock;
bool sameFace(Face a, Face b) {
    return distance(a, b) < .55f * std::max(a.size, b.size) &&
           std::min(a.size, b.size) > .50f * std::max(a.size, b.size);
}

// The detector only sees 128x128. Downscaling an entire wide sensor can turn
// a perfectly usable webcam face into a handful of pixels. Check the whole
// scene for ambiguity first, then revisit a smaller square at native resolution.
Search locate(Model& detector, Model& mesh, const VideoImage& source, const std::optional<Face>& last) {
    float cx = source.width * .5f, cy = source.height * .5f;
    float narrow = float(std::min(source.width, source.height));
    float wide = float(std::max(source.width, source.height));
    FaceChecks checks{mesh, source};
    auto scene = detect(detector, checks, cx, cy, wide);
    if (scene.multiple) return scene;
    auto candidate = scene.face;
    auto refine = [&](float x, float y, float extent) {
        auto next = detect(detector, checks, x, y, extent);
        if (next.multiple) return false;
        if (!next.face) return true;
        if (candidate && !sameFace(*next.face, *candidate)) {
            if (!checks.plausible(*next.face)) return true;
            if (checks.plausible(*candidate)) return false;
            candidate.reset();
        }
        if (!candidate || next.face->score > candidate->score) candidate = next.face;
        return true;
    };
    // Check both sides of widescreen frames too. Someone at the edge may be
    // too small to trigger the full-frame pass and outside the tracked crop.
    if (source.width > 1.35f * source.height) {
        if (!refine(narrow * .5f, cy, narrow) || !refine(source.width - narrow * .5f, cy, narrow))
            return {std::nullopt, true};
    }
    if (last && (!candidate || candidate->score < .85f || candidate->size < wide * .18f)) {
        float extent = std::clamp(last->size * 3.5f, narrow * .33f, wide);
        if (!refine(last->x, last->y, extent)) return {std::nullopt, true};
    }
    if (!candidate || candidate->score < acquireScore) {
        if (narrow < .95f * wide && !refine(cx, cy, narrow)) return {std::nullopt, true};
        if ((!candidate || candidate->score < acquireScore) &&
            !refine(cx, cy, narrow * .60f)) return {std::nullopt, true};
    }
    if (!candidate) return {};
    // Recenter on a marginal detection before giving up. A face at the
    // seam of the side crops may only be complete in this closer view.
    if (candidate->score < acquireScore) {
        float extent = std::clamp(candidate->size * 3.f, narrow * .33f, wide);
        if (!refine(candidate->x, candidate->y, extent)) return {std::nullopt, true};
    }
    bool continuous = last && sameFace(*candidate, *last);
    if (candidate->score < (continuous ? .52f : acquireScore)) return {};
    return {candidate};
}
}

struct Tracker::Impl {
    Model detector, mesh, segment;
    float cx=0, step=0, earX=0, earY=0, pitch=0;
    std::optional<Face> last;
    bool lookingUp=false;
    float yaw=0;
    Clock::time_point confirmed{},turnUntil{};
    unsigned width = 0, height = 0;
    explicit Impl(const std::filesystem::path& dir)
        : detector(dir / "face.tflite", 2),
          mesh(dir / "face_landmark.tflite", 2), segment(dir / "selfie.tflite", 1,
              int(std::clamp(std::thread::hardware_concurrency()/2,1u,4u))) {}
};

Tracker::Tracker(const std::filesystem::path& dir) : impl(std::make_unique<Impl>(dir)) {}
Tracker::~Tracker() = default;

struct Profiles::Impl {
    std::filesystem::path modelPath;
    std::unique_ptr<Model> mesh; // Remote feeds only. Local capture supplies landmarks.
    FaceMesh surface;
    HeadPose pose{};
    Landmarks points{};
    Clock::time_point confirmed{};
    explicit Impl(const std::filesystem::path& dir)
        : modelPath(dir / "face_landmark.tflite"), surface(dir) {}
};

Profiles::Profiles(const std::filesystem::path& dir) : impl(std::make_unique<Impl>(dir)) {}
Profiles::~Profiles() = default;

void Profiles::monitorMesh(unsigned char* output) const {
    impl->surface.monitor(impl->pose,output);
}

bool Profiles::render(const unsigned char* rgba, unsigned char* atlas, HeadPose* pose,const Landmarks* sensorCrop,float* eyeOffsets) {
    // Face Mesh consumes RGB in [0,1]. Use only the transmitted transparent head.
    auto pts = impl->points;
    Landmarks uv{},sensor{};
    const auto now = Clock::now();
    const bool smooth = now - impl->confirmed < std::chrono::milliseconds(350);
    // The landmark model expects upright eyes. Use the previous bank
    // as a starting point, then undo that transform for the live UVs.
    auto infer=[&](float angle,Landmarks& result) {
        if (!impl->mesh) impl->mesh=std::make_unique<Model>(impl->modelPath,2);
        auto& mesh=*impl->mesh;
        float cs=std::cos(angle),sn=std::sin(angle);
        auto* input=mesh.tensor(-1,192*192*3);
        for (int y=0;y<192;++y) for (int x=0;x<192;++x) {
            float dx=(x-95.5f)*(2.f/3),dy=(y-95.5f)*(2.f/3);
            float u=64+dx*cs-dy*sn,v=64+dy*cs+dx*sn;
            if (u<0 || v<0 || u>=side || v>=side) {
                std::fill_n(input,3,0.f); input+=3; continue;
            }
            auto* p=rgba+4*(int(v)*side+int(u));
            for (int c=0;c<3;++c) *input++=p[c]/255.f;
        }
        mesh.invoke();
        if (!(mesh.tensor(1,1)[0]>.6f)) return false;
        const auto* raw=mesh.tensor(0,468*3);
        for (int i=0;i<468*3;++i)
            if (!(std::abs(raw[i])<=400)) return false;
        for (int i=0;i<468;++i) {
            float x=(raw[i*3]-96)*(2.f/3),y=(raw[i*3+1]-96)*(2.f/3);
            result[i]={64+x*cs-y*sn,64+y*cs+x*sn,raw[i*3+2]*(2.f/3)};
        }
        return true;
    };
    if (sensorCrop) {
        // Local capture already measured all 468 landmarks before masking.
        // Reindex the mirrored crop instead of inferring again on a cutout.
        impl->surface.mirrorCrop(*sensorCrop,sensor);
    } else {
        float bank=smooth && std::abs(impl->pose.roll)>.06f ? impl->pose.roll : 0.f;
        if (!infer(bank,sensor)) {
            if (bank==0 || !infer(0.f,sensor)) { return false; }
            bank=0;
        }
        HeadPose initial;
        if (FaceMesh::measure(sensor,initial) && std::abs(initial.roll-bank)>.11f) {
            Landmarks corrected{};
            if (infer(std::clamp(initial.roll,-.8f,.8f),corrected)) sensor=corrected;
        }
    }
    for (int i = 0; i < 468; ++i) {
        auto& p = pts[i];
        auto [x,y,z]=sensor[i];
        uv[i] = {x,y,0};
        float w = smooth ? std::clamp(.46f + std::hypot(p.x-x, p.y-y)*.08f, .46f, 1.f) : 1.f;
        p = {std::lerp(p.x,x,w), std::lerp(p.y,y,w), std::lerp(p.z,z,w)};
    }
    const auto forehead = pts[10], nose = pts[1], chin = pts[152];
    const float h = chin.y - forehead.y;
    HeadPose observed;
    if (h < 28 || h > 119 ||
        nose.x < 6 || nose.x > 122 || std::abs(chin.x-forehead.x) > h*1.2f ||
        !FaceMesh::measure(pts,observed) || !FaceMesh::noseInBounds(pts,observed)) {
        return false;
    }
    // Ignore sub-degree fluctuations. Fast moves get a shorter time
    // constant. Never ease into a new acquisition from another feed.
    auto smoothAxis=[&](float raw,float old,float slack,float limit) {
        float aim=std::copysign(std::clamp(std::abs(raw)-slack,0.f,limit),raw);
        if (!smooth) return aim;
        float seconds=std::chrono::duration<float>(now-impl->confirmed).count();
        float rate=13.f+std::min(27.f,85.f*std::abs(aim-old));
        return std::lerp(old,aim,1.f-std::exp(-rate*seconds));
    };
    auto prior=impl->pose;
    HeadPose filtered{smoothAxis(observed.yaw,prior.yaw,.04f,1.18f),
                      smoothAxis(observed.pitch,prior.pitch,.07f,observed.pitch<0 ? .56f : .38f),
                      smoothAxis(observed.roll,prior.roll,.025f,.72f)};
    const bool valid = impl->surface.render(pts,uv,rgba,atlas,filtered.pitch,filtered.roll,eyeOffsets);
    if (valid) {
        impl->points=pts;
        impl->pose=filtered;
        if (pose) *pose=filtered;
    }
    if (valid) impl->confirmed=now;
    return valid;
}

std::optional<TrackedFace> Tracker::track(const VideoImage& source,TrackingTimes* times) {
    auto& previous = impl->last;
    const auto now = Clock::now();
    if (source.width != impl->width || source.height != impl->height ||
        now - impl->confirmed > std::chrono::milliseconds(450)) previous.reset();
    impl->width = source.width;
    impl->height = source.height;
    if (!source.valid()) { previous.reset(); return {}; }
    auto mark=now;
    auto record=[&](double& stage) {
        auto end=Clock::now();
        stage+=std::chrono::duration<double,std::milli>(end-mark).count();
        mark=end;
    };
    auto [face, multiple] = locate(impl->detector, impl->mesh, source, previous);
    if (times) record(times->detect);
    if (multiple) { previous.reset(); return {}; }
    // Fresh landmarks can keep a steep look alive even if the small
    // detector misses. Always scan the scene first to reject ambiguity.
    bool continuing=previous && (!face || sameFace(*face,*previous));
    const bool turning=continuing && now<impl->turnUntil;
    const bool retry=continuing && (impl->lookingUp || turning);
    if (!face && !retry) return {};
    Face box=face.value_or(previous.value_or(Face{}));
    if (face && continuing) {
        float movement=distance(box,*previous)/previous->size;
        float weight=std::clamp(.32f+3.2f*movement,.32f,1.f);
        box.x=std::lerp(previous->x,box.x,weight);
        box.y=std::lerp(previous->y,box.y,weight);
        box.size=std::lerp(previous->size,box.size,weight*.68f);
    }
    auto& mesh=impl->mesh;
    Landmarks pts{};
    HeadPose sensorPose;
    auto fit=[&](float x0,float y0,float extent,bool strict) {
        mesh.run(source,x0,y0,extent,192,true);
        if (!(mesh.tensor(1,1)[0]>(strict ? .90f : .55f))) return false;
        const auto* raw=mesh.tensor(0,468*3);
        for (int i=0;i<468;++i) {
            float x=raw[i*3]/192.f,y=raw[i*3+1]/192.f,z=raw[i*3+2]/192.f;
            if (!(x>-.25f && x<1.25f && y>-.25f && y<1.25f && std::abs(z)<2.f)) return false;
            pts[i]={x0+(x-.5f)*extent,y0+(y-.5f)*extent,z*extent};
        }
        if (!FaceMesh::measure(pts,sensorPose) || !FaceMesh::noseInBounds(pts,sensorPose)) return false;
        const float height=pts[152].y-pts[10].y, width=earSpan(pts);
        const auto mid=(pts[234]+pts[454])*.5f;
        if (height<(sensorPose.pitch<-.32f?.32f:.40f)*box.size || height>1.55f*box.size ||
            pts[152].y>source.height+1.f || !(pts[454].x>pts[234].x && width>.4f*box.size && width<1.7f*box.size))
            return false;
        if (strict && (impl->step<=0 || std::abs(width/72.f-impl->step)>.22f*impl->step ||
            std::hypot(mid.x-impl->earX,mid.y-impl->earY)>.38f*width ||
            std::abs(sensorPose.pitch-impl->pitch)>.46f)) return false;
        return true;
    };
    // A fast turn or upward look can defeat the small detector first.
    // Retry only on fresh pixels with tight continuity checks.
    if (!fit(box.x,box.y-.08f*box.size,box.size*1.85f,!face)) {
        if (!retry ||
            !fit(impl->earX,impl->earY-.08f*impl->step*72,impl->step*118,true)) return {};
    }
    const bool steady=continuing;
    const auto middleEar=(pts[234]+pts[454])*.5f;
    const float width=earSpan(pts);
    if (!face) {
        if (sensorPose.pitch>-.10f && !turning) return {};
        box.x+=middleEar.x-impl->earX;
        box.y+=middleEar.y-impl->earY;
    }
    // Only a detector-confirmed observation can open a short turn
    // window. Landmark-only matches never extend it.
    if (!continuing) impl->turnUntil={};
    if (face && (std::abs(sensorPose.yaw)>.30f ||
        (continuing && std::abs(sensorPose.yaw-impl->yaw)>.09f)))
        impl->turnUntil=now+std::chrono::milliseconds(120);
    impl->yaw=sensorPose.yaw;
    impl->earX=middleEar.x;
    impl->earY=middleEar.y;
    impl->pitch=sensorPose.pitch;
    impl->lookingUp=sensorPose.pitch<-.13f;
    previous=box;
    impl->confirmed=now;
    // Reserve space for hair and a lowered jaw in the 128px texture.
    // The chin can move the lower clipping boundary, never the zoom.
    const float h=width*(102.f/skullWidth);
    const float targetStep=width/72.f;
    // As the face goes into profile keep room on the nose side of the
    // texture. A rolled head can also put the jaw below landmark 152.
    float cx=middleEar.x+std::clamp(pts[1].x-middleEar.x,-.6f*width,.6f*width)*.22f;
    if (steady && impl->step>0 && std::abs(impl->step-targetStep)<.22f*targetStep) {
        float w=std::clamp(.32f+std::abs(cx-impl->cx)*4.f/h,.32f,.95f);
        cx=std::lerp(impl->cx,cx,w);
        impl->step=std::lerp(impl->step,targetStep,.36f);
    } else impl->step=targetStep;
    impl->cx=cx;
    const float step=std::max(impl->step,
        (std::max(cx-pts[234].x,pts[454].x-cx)+.115f*h)/63.f);
    if (times) record(times->landmarks);
    // Keep everything required to mask the matching frame in this sample.
    // The segmentation worker never reads mutable tracking history.
    return TrackedFace{pts,sensorPose,cx,step};
}

VideoImage Tracker::frame(const VideoImage& source, TrackingTimes* times) {
    auto observation=track(source,times);
    return observation ? mask(source,*observation,nullptr,times) : VideoImage{};
}

VideoImage Tracker::mask(const VideoImage& source,const TrackedFace& observation,
                         Landmarks* crop,TrackingTimes* times) {
    auto mark=Clock::now();
    auto record=[&](double& stage) {
        auto end=Clock::now();
        stage+=std::chrono::duration<double,std::milli>(end-mark).count();
        mark=end;
    };
    const auto& pts=observation.points;
    const auto chin=pts[152];
    const auto middleEar=(pts[234]+pts[454])*.5f;
    const float width=earSpan(pts),h=width*(102.f/skullWidth);
    const float step=observation.step,cx=observation.cx;
    static constexpr int jaw[]={234,93,132,58,172,136,150,149,176,148,152,377,400,378,379,365,397,288,361,323,454};
    float bottom=chin.y;
    for (int i:jaw) bottom=std::max(bottom,pts[i].y);
    const float cropBottom=std::max(bottom,middleEar.y+.74f*width);
    // Give the segmenter context beyond the head. Its six channels are
    // background, hair, body skin, face skin, clothing and accessories.
    const float span=h*2.35f, cy=middleEar.y+.39f*width;
    auto& segment=impl->segment;
    segment.run(source,cx,cy,span,256);
    if (times) record(times->segment);
    const auto* masks=segment.tensor(0,256*256*6);
    auto coverage = [&](int x,int y,bool chinEdge) {
        auto p=masks+6*(y*256+x);
        float m=*std::max_element(p,p+6);
        float sum=0,keep=0;
        for (int c=0;c<6;++c) {
            float a=std::exp(p[c]-m);
            sum+=a;
            if (c==1 || c==3 || (chinEdge && c==2)) keep+=a;
        }
        return keep/sum;
    };
    // Keep three more rows of the curved underside of the chin. The
    // central strip alone may include skin classified as below the jaw.
    // Leave the last row clear and exclude clothing and background.
    float cut[side], extra[side];
    for (int x=0;x<side;++x) {
        const float sx=cx+(x+.5f-64.f)*step;
        float limit=-1.f;
        for (size_t j=1;j<std::size(jaw);++j) {
            auto a=pts[jaw[j-1]], b=pts[jaw[j]];
            if (a.x>b.x) std::swap(a,b);
            if (sx<a.x || sx>b.x || b.x-a.x<.0001f) continue;
            // A tilted jaw can double back. Keep the outer silhouette.
            limit=std::max(limit,std::lerp(a.y,b.y,(sx-a.x)/(b.x-a.x)));
        }
        if (limit<0) limit=bottom;
        // The jaw turns sharply inward at 234/454. Keep the segmented
        // earlobe next to that bend without extending the cut down the neck.
        for (int sign : {-1,1}) {
            auto temple=pts[sign<0 ? 234 : 454], lobe=pts[sign<0 ? 132 : 361];
            float dx=(sx-temple.x)*sign/h;
            float margin=std::clamp((dx+.055f)/.045f,0.f,1.f);
            float base=std::min(lobe.y+.025f*h,bottom-.18f*h);
            limit=std::lerp(limit,std::max(limit,base),margin);
        }
        const float lateral=std::abs(sx-chin.x)/h;
        float t=std::clamp((.25f-lateral)/.15f,0.f,1.f);
        extra[x]=3.f*t*t*(3-2*t);
        cut[x]=124.f+(limit-cropBottom)/step+extra[x];
    }
    VideoImage head{side,side,std::vector<std::byte>(rgbaSize)};
    int opaque=0;
    for (int y=0;y<side-1;++y) for (int x=0;x<side;++x) {
        float sx=cx+(x+.5f-64.f)*step, sy=cropBottom+(y+.5f-124.f)*step;
        if (sx<0 || sy<0 || sx>=source.width || sy>=source.height || y>=cut[x]+.5f) continue;
        float u=(.5f+(sx-cx)/span)*256-.5f, v=(.5f+(sy-cy)/span)*256-.5f;
        if (!(u>=0 && u<255 && v>=0 && v<255)) continue;
        int i=int(u), j=int(v);
        bool chinEdge=extra[x]>0 && y>=cut[x]-extra[x]-3.f;
        float score=std::lerp(std::lerp(coverage(i,j,chinEdge),coverage(i+1,j,chinEdge),u-i),
                              std::lerp(coverage(i,j+1,chinEdge),coverage(i+1,j+1,chinEdge),u-i),v-j);
        if (!std::isfinite(score)) continue;
        float a=std::clamp((score-.46f)/.37f,0.f,1.f);
        a=a*a*(3-2*a)*std::clamp((cut[x]-y+.5f)*.65f,0.f,1.f);
        int alpha=int(std::lround(a*15));
        if (!alpha) continue;
        // Mirror the finished cutout once, including its mask. Both the
        // local pose solver and remote decoders then see the same handedness.
        auto* out=&head.bgra[(y*side+(side-1-x))*4];
        auto color=sample(source,sx,sy);
        for(int c=0;c<3;++c) out[c]=std::byte(std::lround(color[c]));
        out[3]=std::byte(alpha*17);
        opaque+=alpha>=12;
    }
    if (opaque<1900 || opaque>14000) return {};
    if (crop) {
        for (size_t i=0;i<pts.size();++i) {
            auto p=pts[i];
            (*crop)[i]={64.f+(p.x-cx)/step,124.f+(p.y-cropBottom)/step,p.z/step};
        }
    }
    if (times) record(times->matte);
    return head;
}
}
