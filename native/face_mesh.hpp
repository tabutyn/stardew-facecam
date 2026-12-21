#pragma once
#include "media.hpp"
#include <array>
#include <cmath>

namespace facecam {


// The canonical face is 15.328 units wide by 17.665 high. Preserve its
// old 102-unit neutral fit while allowing the jaw to move independently.
constexpr float skullWidth=88.5f;
inline float earSpan(const Landmarks& points) {
    auto d=points[454]-points[234];
    return std::hypot(d.x,d.y,d.z);
}

// Software rasterization keeps both view generation and inference off the
// game thread. Only the chosen pose is composited onto the farmer's sprite.
class FaceMesh {
    struct Triangle { unsigned a,b,c; };
    struct Sample { float depth; unsigned char rgba[4]; };
    // Each ear is a small curved fan mounted on the live temple. The
    // canonical 468 landmarks themselves stop at the side of the face.
    struct Ear {
        static constexpr int rim = 12;
        Point3 shape[rim+1], uv[rim+1];
    };
    using Ears = std::array<Ear,2>;
    static Ears fitEars(const Landmarks& model, const Landmarks& uv);
    struct Scalp {
        static constexpr int columns=17, rows=5;
        struct Vertex { Point3 shape, uv; };
        Vertex grid[rows][columns];
    };
    static Scalp fitScalp(const Landmarks& model, const Landmarks& uv, const Landmarks& mapped,
                          const unsigned char* texture);
    Landmarks reference{}, fitted{};
    std::array<unsigned,468> opposite{};
    using Coverage = std::array<float,468>;
    std::array<Triangle,898> triangles{};
    // Disjoint depth buffers let a small number of workers project
    // alternate angles without sharing mutable raster state.
    static constexpr size_t lanes=4;
    std::array<std::vector<Sample>,lanes> buffers;
    bool draw(const Landmarks& vertices, const Landmarks& uv, const Ears& ears, const Scalp& scalp,
              const unsigned char* texture, const Coverage& hidden, float pitch,
              float turn, unsigned char* atlas, std::vector<Sample>& samples, float* eyeOffset) const;
public:
    explicit FaceMesh(const std::filesystem::path& directory);
    void mirrorCrop(const Landmarks& crop,Landmarks& out) const {
        for (size_t i=0;i<out.size();++i) {
            const auto& p=crop[opposite[i]];
            out[i]={side-p.x,p.y,p.z};
        }
    }
    void monitor(const HeadPose& pose, unsigned char* dst) const;
    static bool measure(const Landmarks& points, HeadPose& pose);
    static bool noseInBounds(const Landmarks& points, const HeadPose& observed);
    bool render(const Landmarks& points, const Landmarks& uv,
                const unsigned char* texture, unsigned char* atlas, float pitch=0, float roll=0,
                float* eyeOffsets=nullptr);
};
}
