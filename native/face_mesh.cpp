#include "face_mesh.hpp"
#include <algorithm>
#include <cmath>
#include <fstream>
#if defined(_WIN32)
#include <execution>
#endif
#include <locale>
#include <sstream>
#include <stdexcept>

namespace facecam {
namespace {
float dot(Point3 a, Point3 b) { return a.x*b.x + a.y*b.y + a.z*b.z; }
Point3 cross(Point3 a, Point3 b) {
    return {a.y*b.z-a.z*b.y, a.z*b.x-a.x*b.z, a.x*b.y-a.y*b.x};
}
Point3 unit(Point3 v) { return v * (1.f / std::sqrt(std::max(dot(v,v), 1.e-9f))); }
float area(Point3 a, Point3 b, float x, float y) {
    return (b.x-a.x)*(y-a.y) - (b.y-a.y)*(x-a.x);
}

// Separate the rigid camera rotation from the expression. Reapply it
// once, relative to the direction of the farmer at display time.
bool align(const Landmarks& input, Landmarks* output, HeadPose* pose=nullptr) {
    Point3 top = input[10];
    // Only the rigid upper face drives pose and scale. The eye corners
    // and bridge average to approximately the depth of the forehead.
    Point3 temples = input[454]-input[234];
    Point3 right = unit(temples + (input[263]-input[33]));
    Point3 bridge = (input[33]+input[263])*.25f + input[6]*.5f;
    Point3 away = unit(cross(right,bridge-top));
    Point3 down = cross(away,right);
    float width = earSpan(input);
    if (!(width > 1.f && away.z > .16f && right.x > .16f && dot(temples,right) > .8f*width)) return false;
    if (pose) {
        pose->yaw=std::atan2(right.z,std::hypot(right.x,right.y));
        pose->pitch=std::atan2(down.z,away.z);
        pose->roll=std::atan2(right.y,right.x);
    }
    if (!output) return true;
    float scale = skullWidth / width;
    Point3 middle = (input[234]+input[454])*.5f;
    Point3 origin = top + right*dot(middle-top,right);
    for (size_t i=0; i<input.size(); ++i) {
        Point3 p = (input[i]-origin)*scale;
        (*output)[i] = {dot(p,right),dot(p,down),dot(p,away)};
    }
    return true;
}

void textureSample(const unsigned char* image, float u, float v, float light, unsigned char* dst) {
    u = std::clamp(u-.5f, 0.f, 126.999f);
    v = std::clamp(v-.5f, 0.f, 126.999f);
    const int x=int(u), y=int(v);
    const auto* p = image + (y*side+x)*4;
    const auto* q = p + side*4;
    for (int c=3; c>=0; --c) {
        float value = std::lerp(std::lerp(float(p[c]),float(p[c+4]),u-x),
                                std::lerp(float(q[c]),float(q[c+4]),u-x),v-y);
        if (c!=3) value = std::min(value*light, float(dst[3]));
        dst[c] = static_cast<unsigned char>(value+.5f);
    }
}
}

bool FaceMesh::measure(const Landmarks& points, HeadPose& pose) {
    return align(points,nullptr,&pose);
}

bool FaceMesh::noseInBounds(const Landmarks& points,const HeadPose& observed) {
    // In an upward look the nose projects closer to the forehead. Only
    // accept that geometry when the upper face independently confirms it.
    const float height=points[152].y-points[10].y;
    const float up=std::clamp((-observed.pitch-.24f)/.34f,0.f,1.f);
    const float nose=points[1].y-points[10].y;
    return height>0 && nose>=height*(.14f-.105f*up) && nose<=height*.94f;
}

FaceMesh::FaceMesh(const std::filesystem::path& directory) {
    for (auto& buffer:buffers) buffer.resize(faceEdge*viewHeight);
    // Only the pinned OBJ's connectivity and reference shape are used.
    // Static UVs would put a moving mouth or eye in the wrong place.
    std::ifstream file(directory / "canonical_face_model.obj");
    Landmarks points{};
    size_t nv=0, nt=0;
    auto fail = [] { throw std::runtime_error("Invalid MediaPipe face mesh"); };
    std::string line;
    while (std::getline(file,line)) {
        std::istringstream row(line);
        row.imbue(std::locale::classic());
        std::string tag;
        row >> tag;
        if (tag=="v") {
            Point3 p{};
            if (nv>=points.size() || !(row>>p.x>>p.y>>p.z) ||
                !(std::abs(p.x)<20 && std::abs(p.y)<20 && std::abs(p.z)<20)) fail();
            points[nv++] = {p.x,-p.y,-p.z};
        } else if (tag=="f") {
            if (nt>=triangles.size()) fail();
            auto index = [&]() {
                unsigned i=0, tex=0;
                char slash=0;
                if (!(row>>i>>slash>>tex) || slash!='/' || !i || i>points.size()) fail();
                return i-1;
            };
            triangles[nt++] = {index(),index(),index()};
        }
    }
    if (nv!=points.size() || nt!=triangles.size() || !align(points, &reference)) fail();
    // Pair anatomical counterparts once from the symmetric canonical mesh.
    // Mirroring screen X would project a nose or an eye onto a cheek.
    for (unsigned i=0;i<points.size();++i) {
        Point3 target=points[i];
        target.x=-target.x;
        float best=1.e10f;
        for (unsigned j=0;j<points.size();++j) {
            auto d=points[j]-target;
            if (float error=dot(d,d);error<best) { best=error; opposite[i]=j; }
        }
        if (best>.001f) fail();
    }
}

FaceMesh::Ears FaceMesh::fitEars(const Landmarks& model, const Landmarks& uv) {
    // Local coordinates run outward, down and back. The broader upper rim
    // curls behind the cheek, with a narrower lobe below. UVs use the live
    // temple positions and camera roll, never the inward-biased cheek UVs.
    static constexpr Point3 outline[Ear::rim+1] = {
        {-4,-10,-7}, {0,-14,-4}, {5,-15,1}, {8,-12,5},
        {9,-7,8}, {8,0,9}, {6,7,8}, {4,12,5},
        {1,15,2}, {-3,13,-3}, {-5,7,-7}, {-4,0,-8},
        {3,0,-2}
    };
    Ears result{};
    const Point3 across = unit(uv[454]-uv[234]);
    const Point3 down = {-across.y,across.x,0};
    const float scale = earSpan(uv)/skullWidth;
    for (int k=0; k<2; ++k) {
        int upper=k ? 454 : 234, lower=k ? 323 : 93;
        float sign=k ? 1.f : -1.f;
        Point3 hinge = (model[upper]+model[lower])*.5f;
        Point3 root = (uv[upper]+uv[lower])*.5f;
        for (int j=0; j<=Ear::rim; ++j) {
            Point3 p=outline[j];
            result[k].shape[j]=hinge+Point3{sign*p.x,p.y,p.z};
            result[k].uv[j]=root+(across*(sign*p.x)+down*p.y)*scale;
        }
    }
    return result;
}

FaceMesh::Scalp FaceMesh::fitScalp(const Landmarks& model, const Landmarks& uv,
                                   const Landmarks& mapped, const unsigned char* texture) {
    // Follow the upper open boundary of the face from ear to ear. The
    // transmitted matte already contains real hair, including its colour.
    // Trace connected coverage outward in camera coordinates, then bend
    // those strips back around the skull in the pose-corrected 3D basis.
    constexpr int rim[]={234,127,162,21,54,103,67,109,10,338,297,332,284,251,389,356,454};
    static_assert(std::size(rim)==Scalp::columns);
    const Point3 across=unit(uv[454]-uv[234]);
    const Point3 down={-across.y,across.x,0};
    const Point3 origin=(uv[234]+uv[454])*.5f;
    float scale=std::max(.1f,earSpan(uv)/skullWidth);
    Scalp scalp{};
    for (int j=0;j<Scalp::columns;++j) {
        int i=rim[j];
        Point3 ray=unit(uv[i]-origin);
        float reach=0;
        if (j>0 && j+1<Scalp::columns) {
            for (float d=0;d<=std::min(60.f,scale*58.f);d+=.5f) {
                Point3 p=uv[i]+ray*d;
                if (p.x<1 || p.x>=side-1 || p.y<1 || p.y>=side-1) break;
                if (texture[4*(int(p.y)*side+int(p.x))+3]>=112) reach=d;
                if (d-reach>2.f) break; // never jump a gap to another object
            }
        }
        // The lowest strip overlaps the top of the ear. Keep that strip
        // short so the ear has its own silhouette in profile.
        bool temple=j==1 || j==Scalp::columns-2;
        if (temple) reach=std::min(reach,4.f*scale);
        float dx=dot(ray,across), dy=dot(ray,down);
        float amount=std::clamp(reach/(scale*4.f),0.f,1.f);
        Point3 end=model[i];
        end.x=std::clamp(end.x+dx*reach/scale,-53.f,53.f);
        end.y+=dy*reach/scale;
        // Compress taller hair gradually to fit the view without a flat top.
        if (end.y < -12.f) end.y=-12.f-12.f*(1.f-std::exp((end.y+12.f)/14.f));
        float depth=temple ? 48.f : 34.f+17.f*std::abs(dx);
        auto outer=uv[i]+ray*std::max(0.f,reach-.5f);
        if (temple) outer=outer-down*(amount*scale*4.f);
        for (int k=0;k<Scalp::rows;k++) {
            float t=float(k)/(Scalp::rows-1);
            auto& v=scalp.grid[k][j];
            v.shape=model[i]+(end-model[i])*t;
            v.shape.y=std::lerp(model[i].y,end.y,t*(1.8f-.8f*t));
            v.shape.z=std::lerp(model[i].z,std::max(model[i].z,depth),amount*t*t);
            v.uv=mapped[i]+(outer-mapped[i])*t;
        }
    }
    return scalp;
}

bool FaceMesh::render(const Landmarks& points, const Landmarks& uv,
                      const unsigned char* texture, unsigned char* atlas, float pitch, float roll, float* eyeOffsets) {
    Landmarks model{};
    HeadPose camera;
    if (!align(points,&model,&camera)) return false;
    Landmarks mapped=uv;
    for (size_t i=0; i<model.size(); ++i) {
        auto& p = model[i];
        if (!(std::abs(p.x)<170 && std::abs(p.y)<170 && std::abs(p.z)<170 &&
              std::abs(uv[i].x)<320 && std::abs(uv[i].y)<320)) return false;
        // Monocular depth is noisier than the image coordinates. Regularize
        // it toward the reference while keeping the expression and jaw live.
        p.x = std::lerp(p.x,reference[i].x,.12f);
        p.y = std::lerp(p.y,reference[i].y,.12f);
        p.z = std::lerp(p.z,reference[i].z,.30f);
        // A frontal camera has almost no texel coverage at the temples and
        // the underside of the jaw. Pull those UVs toward the visible cheek
        // so the room behind the ears doesn't get stretched across the face.
        const auto ref = reference[i];
        const float rim = std::clamp((ref.z-5.f)/26.f,0.f,1.f);
        const float jaw = std::clamp((ref.y-52.f)/40.f,0.f,1.f);
        const float centre = std::lerp(uv[10].x,(uv[234].x+uv[454].x)*.5f,std::min(1.f,ref.y/52.f));
        mapped[i].x=std::lerp(uv[i].x,centre,(.09f+.15f*jaw)*rim);
        mapped[i].y=std::lerp(uv[i].y,uv[1].y,jaw*(.07f+.23f*rim));
        // Open the lower contour without moving the lips, eyes or hair.
        // Lift the inward UV bias near the chin and follow the real matte
        // down to the extra chin samples. Don't sample beyond a missing edge.
        float chin=std::clamp((ref.y-78.f)/24.f,0.f,1.f);
        chin=chin*chin*(3.f-2.f*chin);
        if (chin>0) {
            int x=std::clamp(int(mapped[i].x),0,side-1);
            float end=std::min(uv[i].y+4.f,126.f);
            while (end>mapped[i].y && end>=1 && texture[4*(int(end)*side+x)+3]<150) end-=1;
            mapped[i].y=std::lerp(mapped[i].y,std::max(mapped[i].y,end),chin);
            p.y+=3.6f*chin;
        }
    }
    // The far temple disappears first, then the eye and cheek. Blend
    // colours from matching surface points, never UVs across the nose.
    Coverage hidden{};
    const int far=camera.yaw>0 ? 1 : 0;
    if (std::abs(camera.yaw)>.32f) {
        for (unsigned i=0;i<model.size();++i) {
            float lateral=reference[i].x*(far ? 1.f : -1.f);
            if (lateral<=0) continue;
            float start=.85f-.53f*std::min(1.f,lateral/43.f);
            float t=std::clamp((std::abs(camera.yaw)-start)/.32f,0.f,1.f);
            hidden[i]=t*t*(3-2*t);
            Point3 other=model[opposite[i]];
            other.x=-other.x;
            model[i]=model[i]+(other-model[i])*hidden[i];
        }
    }
    fitted=model;
    Ears ears=fitEars(model,uv);
    Scalp scalp=fitScalp(model,uv,mapped,texture);
    if (hidden[far ? 454 : 234]>.5f) {
        std::copy_n(ears[1-far].uv,Ear::rim+1,ears[far].uv);
        for (auto& row:scalp.grid) for (int j=0;j<3;++j) {
            int left=j,right=Scalp::columns-1-j;
            auto& dst=row[far ? right : left];
            dst=row[far ? left : right];
            dst.shape.x=-dst.shape.x;
        }
    }
    // The game can animate a turn at display speed between webcam frames.
    std::array<unsigned char,turnViews> valid{};
    std::for_each(
#ifdef _WIN32
        std::execution::par,
#endif
        buffers.begin(),buffers.end(),[&](auto& samples) {
        const int lane=int(&samples-buffers.data());
        for (int i=lane; i<turnViews; i+=int(lanes)) {
            // Match HeadOrientation.Project. Camera roll becomes depth in
            // profile. The sprite batch applies the complementary screen tilt.
            const float turn=float(i-centerView)/turnSteps;
            const float theta=turn*1.57079633f;
            const float z=std::sin(pitch)*std::cos(theta)-std::sin(roll)*std::cos(pitch)*std::sin(theta);
            const float incline=std::clamp(std::asin(std::clamp(z,-1.f,1.f)),-.56f,.38f);
            valid[i]=draw(model,mapped,ears,scalp,texture,hidden,incline,turn,atlas+i*viewBytes,samples,
                          eyeOffsets ? eyeOffsets+i : nullptr);
        }
    });
    // Beyond profile the rear sprite progressively hides the oblique view.
    return std::all_of(valid.begin()+centerView-turnSteps,valid.begin()+centerView+turnSteps+1,
                       [](auto v){return v!=0;});
}

// Render the same regularized, symmetry-completed surface that feeds the atlas.
// This pass runs only while the local FaceCam tab is visible. Normals light the
// facets and barycentric edge distance reveals the actual triangle topology.
void FaceMesh::monitor(const HeadPose& pose, unsigned char* dst) const {
    constexpr int w=monitorWidth,h=monitorHeight;
    std::fill_n(dst,monitorBytes,0);
    std::vector<float> depth(w*h,1.e6f);
    Landmarks projected;
    const float sy=std::sin(pose.yaw),cy=std::cos(pose.yaw);
    const float sp=std::sin(pose.pitch),cp=std::cos(pose.pitch);
    const float sr=std::sin(pose.roll),cr=std::cos(pose.roll);
    std::transform(fitted.begin(),fitted.end(),projected.begin(),[&](Point3 v) {
        float x=v.x*cy-(v.z-20)*sy, z=v.x*sy+(v.z-20)*cy;
        float y=(v.y-51)*cp-z*sp;
        return Point3{w*.5f+1.24f*(x*cr-y*sr),h*.5f+1.24f*(x*sr+y*cr),(v.y-51)*sp+z*cp};
    });
    auto length=[](Point3 p){return std::max(.01f,std::hypot(p.x,p.y));};
    for (const auto& t:triangles) {
        auto a=projected[t.a], b=projected[t.b], c=projected[t.c];
        auto normal=cross(b-a,c-a);
        if (normal.z>=-.001f) continue;
        const float inv=1.f/normal.z;
        const float la=-normal.z/length(c-b), lb=-normal.z/length(a-c), lc=-normal.z/length(b-a);
        float light=std::clamp(dot(unit(normal),{-.38f,-.45f,-.8f}),0.f,1.f);
        int x0=std::max(0,int(std::floor(std::min({a.x,b.x,c.x}))));
        int x1=std::min(w,int(std::ceil(std::max({a.x,b.x,c.x}))));
        int y0=std::max(0,int(std::floor(std::min({a.y,b.y,c.y}))));
        int y1=std::min(h,int(std::ceil(std::max({a.y,b.y,c.y}))));
        for(int y=y0;y<y1;++y) for(int x=x0;x<x1;++x) {
            float u=area(b,c,x+.5f,y+.5f)*inv,v=area(c,a,x+.5f,y+.5f)*inv,r=1-u-v;
            if(std::min({u,v,r})<-.00001f) continue;
            float z=u*a.z+v*b.z+r*c.z;
            int i=y*w+x;
            if (z>=depth[i]) continue;
            depth[i]=z;
            float edge=std::clamp(.76f-std::min({u*la,v*lb,r*lc}),0.f,.76f);
            auto* p=dst+4*i;
            p[0]=static_cast<unsigned char>(24+43*light+142*edge);
            p[1]=static_cast<unsigned char>(66+95*light+114*edge);
            p[2]=static_cast<unsigned char>(87+80*light+109*edge);
            p[3]=255;
        }
    }
}

bool FaceMesh::draw(const Landmarks& model, const Landmarks& uv, const Ears& ears, const Scalp& scalp,
                    const unsigned char* texture, const Coverage& hidden, float pitch,
                    float turn, unsigned char* atlas, std::vector<Sample>& samples, float* eyeOffset) const {
    // Orthographic side cameras. A slight turn toward the viewer keeps the
    // near eye readable at sprite scale. X right, Y down, Z away from camera.
    constexpr float maxYaw=78.f * 3.14159265f / 180.f;
    const float angle = turn * maxYaw;
    const float cs=std::cos(angle), sn=std::sin(angle);
    // Move the pivot back through three-quarter poses, where the near
    // rim sweeps widest. Both endpoints keep their registration.
    const float pivot=23.f+15.f*std::max(0.f,cs-std::cos(maxYaw));
    constexpr float center=faceEdge*.5f, zoom=.69f*1.25f;
    const float cp=std::cos(pitch), sp=std::sin(pitch);
    auto project = [&](Point3 p) {
        // Give the temples and rear jaw more depth in profile. Keep the
        // nose and mouth fixed and preserve the front camera proportions.
        p.z += .24f * std::abs(sn) * std::max(0.f,p.z-3.f);
        p.z -= pivot;
        float z=sn*p.x+cs*(p.z+pivot-18.f), y=p.y-51.f;
        return Point3{center+zoom*(cs*p.x-sn*p.z), headroom+center+zoom*(cp*y-sp*z), sp*y+cp*z};
    };
    Landmarks screen;
    std::transform(model.begin(),model.end(),screen.begin(),project);
    if (eyeOffset) {
        // Eye corners barely move with a blink. Weight the visible eye
        // continuously as the opposite one turns out of sight. Measure in
        // the atlas itself so the brow follows the same camera as the face.
        auto eye=[&](int a,int b) {
            const float neutral=headroom+center+zoom*((reference[a].y+reference[b].y)*.5f-51.f);
            return (screen[a].y+screen[b].y)*.5f-neutral;
        };
        *eyeOffset=std::clamp(std::lerp(eye(33,133),eye(263,362),.5f-.5f*sn),-18.f,18.f);
    }
    std::fill(samples.begin(), samples.end(), Sample{10000.f,{}});
    auto rasterize = [&](Point3 a, Point3 b, Point3 c, Point3 ta, Point3 tb, Point3 tc, bool extension, const Triangle* mirror=nullptr) {
        Point3 normal=cross(b-a,c-a);
        if (normal.z>=-.001f) return; // back-facing or degenerate
        const float inv=1.f/normal.z;
        const float light=.86f+.24f*std::max(0.f,dot(unit(normal),{ .3f*turn,-.5f,-.81f}));
        const int x0=std::max(0,int(std::floor(std::min({a.x,b.x,c.x}))));
        const int x1=std::min(faceEdge,int(std::ceil(std::max({a.x,b.x,c.x}))));
        const int y0=std::max(0,int(std::floor(std::min({a.y,b.y,c.y}))));
        const int y1=std::min(viewHeight,int(std::ceil(std::max({a.y,b.y,c.y}))));
        for (int y=y0; y<y1; ++y) for (int x=x0; x<x1; ++x) {
            float fx=x+.5f, fy=y+.5f;
            float wa=area(b,c,fx,fy)*inv, wb=area(c,a,fx,fy)*inv, wc=1.f-wa-wb;
            if (std::min({wa,wb,wc}) < -.00001f) continue;
            auto& sample=samples[y*faceEdge+x];
            float z=wa*a.z+wb*b.z+wc*c.z;
            if (z>=sample.depth) continue;
            const Point3 texel=ta*wa + tb*wb + tc*wc;
            // A missing or partly cropped ear or hair must not erase skin
            // underneath or smear the camera's last column around the rim.
            if (extension && (texel.x<.5f || texel.x>side-.5f || texel.y<.5f || texel.y>side-.5f)) continue;
            Sample next{z,{}};
            textureSample(texture,texel.x,texel.y,light,next.rgba);
            if (mirror) {
                const auto [i,j,k]=*mirror;
                float mix=wa*hidden[i]+wb*hidden[j]+wc*hidden[k];
                Point3 other=uv[opposite[i]]*wa+uv[opposite[j]]*wb+uv[opposite[k]]*wc;
                unsigned char reflected[4];
                textureSample(texture,other.x,other.y,light,reflected);
                if (reflected[3]) {
                    if (!next.rgba[3]) mix=1.f;
                    mix=std::clamp(mix,0.f,1.f);
                    for (int channel=0;channel<4;++channel)
                        next.rgba[channel]=static_cast<unsigned char>(std::lerp(float(next.rgba[channel]),float(reflected[channel]),mix)+.5f);
                }
            }
            if (!next.rgba[3]) continue;
            if (extension && sample.rgba[3] && next.rgba[3]<255) {
                int inverse=255-next.rgba[3];
                for(int channel=0;channel<4;++channel)
                    next.rgba[channel]+=static_cast<unsigned char>((inverse*sample.rgba[channel]+127)/255);
            }
            sample=next;
        }
    };
    for (const auto& t : triangles) {
        bool mirror=hidden[t.a]+hidden[t.b]+hidden[t.c]>0;
        rasterize(screen[t.a],screen[t.b],screen[t.c],uv[t.a],uv[t.b],uv[t.c],false,mirror ? &t : nullptr);
    }
    for (int k=1;k<Scalp::rows;++k) for (int j=1;j<Scalp::columns;++j) {
        const auto &a=scalp.grid[k-1][j-1], &b=scalp.grid[k-1][j];
        const auto &c=scalp.grid[k][j-1], &d=scalp.grid[k][j];
        auto pa=project(a.shape), pb=project(b.shape), pc=project(c.shape), pd=project(d.shape);
        rasterize(pa,pb,pc,a.uv,b.uv,c.uv,true);
        rasterize(pc,pb,pd,c.uv,b.uv,d.uv,true);
    }
    for (int k=0;k<2;++k) {
        const auto& ear=ears[k];
        constexpr int n=Ear::rim;
        Point3 rim[n+1];
        std::transform(ear.shape,ear.shape+n+1,rim,project);
        for (int j=0;j<n;++j) {
            int a=j, b=(j+1)%n;
            if (k) std::swap(a,b);
            rasterize(rim[a],rim[b],rim[n],ear.uv[a],ear.uv[b],ear.uv[n],true);
        }
    }
    int visible=0;
    const float amount=std::abs(sn);
    for (int y=0; y<viewHeight; ++y) for (int x=0; x<faceEdge; ++x) {
        int i=y*faceEdge+x;
        const auto& s=samples[i];
        auto* dst=atlas+4*i;
        if (!s.rgba[3]) { std::fill_n(dst,4,0); continue; }
        // The temple follows the turn, with a curved overlap at the ear
        // and jaw. Keep a soft boundary along the projected silhouette.
        float h=(y-headroom-center)/center;
        float rear=(turn<0 ? -1.f : 1.f)*(x+.5f-center);
        float band=std::clamp((.53f-h)/.27f,0.f,1.f);
        float jaw=std::max(0.f,h);
        float fade=std::clamp((rear+center+1.f-amount*(24.f-24.f*band+10.f*jaw*jaw))/(10.f-6.f*band),0.f,1.f);
        float opacity=fade*fade*(3.f-2.f*fade);
        if (x>0 && x+1<faceEdge && y>0 && y+1<viewHeight) {
            int neighbors = samples[i-1].rgba[3]+samples[i+1].rgba[3]+
                            samples[i-faceEdge].rgba[3]+samples[i+faceEdge].rgba[3];
            opacity*=.2f+.8f*neighbors/(255.f*4);
        }
        for (int c=0;c<4;++c) dst[c]=static_cast<unsigned char>(s.rgba[c]*opacity+.5f);
        visible+=dst[3]>128;
    }
    return visible>600;
}
}
