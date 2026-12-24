#include "media.hpp"
#include "face_mesh.hpp"
#ifdef _WIN32
#include <windows.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <psapi.h>
#else
#include <sys/resource.h>
#define STBI_ONLY_JPEG
#define STBI_NO_STDIO
#define STBI_MAX_DIMENSIONS 4096
#define STB_IMAGE_STATIC
#define STB_IMAGE_IMPLEMENTATION
#include "stb_image.h"
#endif
#include <chrono>
#include <iostream>
#include <thread>
#include <algorithm>
#include <fstream>
#include <sstream>
#include <iterator>
#include <cstring>

using namespace facecam;
using namespace std::chrono_literals;
#ifdef _WIN32
using Microsoft::WRL::ComPtr;
#else
constexpr long S_OK=0,E_ACCESSDENIED=-13,E_FAIL=-1;
#endif
void check(bool ok, const char* message) {
    if (!ok) throw std::runtime_error(message);
}

#ifdef _WIN32
VideoImage fixture(const wchar_t* file) {
    ComPtr<IWICImagingFactory> factory;
    ComPtr<IWICBitmapDecoder> decoder;
    ComPtr<IWICBitmapFrameDecode> frame;
    ComPtr<IWICFormatConverter> convert;
    check(SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))) &&
          SUCCEEDED(factory->CreateDecoderFromFilename(file, nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &decoder)) &&
          SUCCEEDED(decoder->GetFrame(0, &frame)) && SUCCEEDED(factory->CreateFormatConverter(&convert)) &&
          SUCCEEDED(convert->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom)), "test image");
    VideoImage image;
    convert->GetSize(&image.width, &image.height);
    image.bgra.resize(image.width * image.height * 4);
    check(SUCCEEDED(convert->CopyPixels(nullptr, 4 * image.width, UINT(image.bgra.size()), reinterpret_cast<BYTE*>(image.bgra.data()))), "read pixels");
    return image;
}
#else
VideoImage fixture(const char* path) {
    std::ifstream in(path,std::ios::binary);
    std::vector<unsigned char> bytes((std::istreambuf_iterator<char>(in)),{});
    int w,h,n;
    auto p=stbi_load_from_memory(bytes.data(),int(bytes.size()),&w,&h,&n,4);
    check(p!=nullptr,"JPEG fixture");
    VideoImage image{unsigned(w),unsigned(h),std::vector<std::byte>(size_t(w)*h*4)};
    for(int i=0;i<w*h;++i) std::swap(p[i*4],p[i*4+2]);
    std::memcpy(image.bgra.data(),p,image.bgra.size());
    stbi_image_free(p);
    return image;
}
#endif
struct FakeCamera final : superseller::VideoCaptureSource {
    VideoImage frame;
    explicit FakeCamera(const VideoImage& image) : frame(image) {}
    long open() override {return S_OK;}
    long read(VideoImage& result) override {result = frame; return S_OK;}
};
struct MissingCamera final : superseller::VideoCaptureSource {
    long open() override {return E_ACCESSDENIED;}
    long read(VideoImage&) override {return E_FAIL;}
};

// Project the public portrait into a 16:9 camera feed at a variety of
// distances. Slight motion changes the old full-frame detector's sampling.
VideoImage webcamFrame(const VideoImage& image, int height, int shift) {
    VideoImage out{640,360,std::vector<std::byte>(640*360*4, std::byte{92})};
    int width = int(image.width) * height / int(image.height);
    int left = (640-width)/2 + shift;
    for (int y=0; y<height; ++y) for (int x=0; x<width; ++x) {
        auto from = ((y*image.height/height)*image.width + x*image.width/width)*4;
        auto to = ((y+(360-height)/2)*640 + x+left)*4;
        std::copy_n(image.bgra.data()+from, 4, out.bgra.data()+to);
    }
    return out;
}

// Place a single close-up face across the seam between the detector's
// overlapping left and right crops on a 1080p camera.
VideoImage closeUp(const VideoImage& image, int height, int shift) {
    VideoImage out{1920,1080,std::vector<std::byte>(1920*1080*4,std::byte{95})};
    for (int y=0; y<1080; ++y) {
        int sy=350+(y-540)*int(image.height)/height;
        if (sy<0 || sy>=int(image.height)) continue;
        for (int x=0; x<1920; ++x) {
            int sx=int(image.width)/2+(x-960-shift)*int(image.height)/height;
            if (sx<0 || sx>=int(image.width)) continue;
            std::copy_n(&image.bgra[(sy*image.width+sx)*4],4,&out.bgra[(y*1920+x)*4]);
        }
    }
    return out;
}

void checkMesh(const std::filesystem::path& dir) {
    FaceMesh renderer(dir);
    std::ifstream file(dir/"canonical_face_model.obj");
    Landmarks pose{};
    std::string line;
    size_t count=0;
    while (std::getline(file,line)) {
        if (!line.starts_with("v ")) continue;
        std::istringstream row(line.substr(2));
        float x=0,y=0,z=0;
        check(count<pose.size() && bool(row>>x>>y>>z), "test mesh data");
        pose[count++] = {64+4*x,60-4*y,-4*z};
    }
    check(count==pose.size(), "mesh vertex count");
    const auto uv=pose;
    std::vector<unsigned char> texture(rgbaSize), original(turnBytes), modified(turnBytes);
    // Paint the camera's two halves different colors. Only the near cheek
    // should dominate each side view, including where projections overlap.
    for (int i=0; i<pixels; ++i) {
        texture[4*i+(i%side<64 ? 0 : 1)]=220;
        texture[4*i+3]=255;
    }
    check(renderer.render(pose,uv,texture.data(),original.data()), "synthetic mesh");
    auto tip = [](const auto& data) {
        int rim=0;
        for (int y=38; y<67; ++y) for (int x=faceEdge/2; x<faceEdge; ++x)
            if (data[(centerView+turnSteps)*viewBytes+4*((y+headroom)*faceEdge+x)+3]>100) rim=std::max(rim,x);
        return rim;
    };
    int nearPixels=0, farPixels=0;
    for (int cheek=0; cheek<2; ++cheek) for (int i=0;i<faceEdge*viewHeight;++i) {
        int offset=(centerView+(cheek ? -turnSteps : turnSteps))*viewBytes+4*i;
        nearPixels+=original[offset+cheek]>128;
        farPixels+=original[offset+1-cheek]>128;
    }
    std::cout<<"Visible cheek samples near="<<nearPixels<<" far="<<farPixels<<std::endl;
    check(nearPixels>3000 && nearPixels>farPixels*6, "near cheek occlusion and independent UVs");
    int extended=0;
    for(int y=25;y<75;++y) for(int x=25;x<45;++x)
        extended += original[(centerView+turnSteps)*viewBytes+4*((y+headroom)*faceEdge+x)+3] > 128;
    check(extended>220, "not enough cheek behind the centerline");
    std::cout<<"PASS extended cheek samples behind centerline="<<extended<<std::endl;
    // Mark the two strips OUTSIDE the canonical face. Front must show
    // both, and a side camera may see only its own textured ear.
    auto marked=texture;
    for(int y=48;y<72;++y) for(int x=0;x<side;++x)
        if(x<33 || x>=95) marked[(y*side+x)*4+2]=240;
    check(renderer.render(pose,uv,marked.data(),modified.data()), "ear geometry");
    auto ears = [&](int view,int channel) {
        int count=0;
        for(int i=view*viewBytes; i<(view+1)*viewBytes; i+=4)
            count+=modified[i+2]>135 && modified[i+channel]>130;
        return count;
    };
    for (int k=0;k<2;++k) {
        int profile=centerView+(k ? -turnSteps : turnSteps);
        std::cout<<"Ear "<<k<<" front="<<ears(centerView,k)<<" profile="<<ears(profile,k)
                 <<" far="<<ears(profile,1-k)<<std::endl;
        check(ears(centerView,k)>40 && ears(profile,k)>65 && ears(profile,1-k)==0,
              "front and near ear coverage");
    }
    for(int i=0;i<rgbaSize;i+=4)
        if(marked[i+2]) std::fill_n(marked.data()+i,4,static_cast<unsigned char>(0));
    check(renderer.render(pose,uv,marked.data(),modified.data()), "missing ear fallback");
    for(int i=0;i<turnBytes;i+=4)
        check(!modified[i+2] && modified[i]<=modified[i+3] && modified[i+1]<=modified[i+3],
              "ear coverage must follow the cutout");
    std::cout<<"PASS visible ear textures, far-side occlusion and masked ear fallback"<<std::endl;
    // A distinct strip outside the landmark mesh must stay visible in the
    // front and both profiles, and disappear when it is outside the matte.
    marked=texture;
    for(int y=9;y<24;++y) for(int x=40;x<88;++x) marked[4*(y*side+x)+2]=240;
    for(int pass=0;pass<2;++pass) {
        check(renderer.render(pose,uv,marked.data(),modified.data()), "crown geometry");
        for(int view : {centerView-turnSteps,centerView,centerView+turnSteps}) {
            int hair=0;
            for(int i=0;i<faceEdge*(headroom+8);++i)
                hair+=modified[view*viewBytes+4*i+2]>120;
            check(pass ? hair==0 : hair>30, "textured hair must follow the cutout");
        }
        for(int i=0;i<rgbaSize;i+=4)
            if(marked[i+2]) std::fill_n(marked.data()+i,4,static_cast<unsigned char>(0));
    }
    std::cout<<"PASS live hair coverage and masked crown in front and profiles"<<std::endl;
    // Move the lower jaw down, forward and a little sideways while
    // keeping the ears, eyes and forehead fixed. Check every turn pose.
    auto lowest = [](const auto& atlas,int view) {
        for (int i=viewBytes-1;i>=3;i-=4)
            if (atlas[view*viewBytes+i]>128) return i/(4*faceEdge);
        return -1;
    };
    auto patterned=texture;
    for (int i=0;i<pixels;i++) patterned[4*i+2]=static_cast<unsigned char>((i*23)%227);
    std::vector<unsigned char> closed(turnBytes);
    check(renderer.render(pose,uv,patterned.data(),closed.data()),"neutral jaw");
    for (float opening : {4.f,8.f,12.f,8.f,4.f,0.f}) {
        auto opened=pose;
        for (auto& p:opened) {
            float travel=opening*std::clamp((p.y-76.f)/19.f,0.f,1.f);
            p.y+=travel;
            p.z-=travel*.2f;
            p.x+=travel*.1f;
        }
        check(earSpan(opened)==earSpan(pose),"expression changed sensor scale");
        check(renderer.render(opened,opened,patterned.data(),modified.data()),"opening mouth");
        for (int v=0;v<turnViews;++v) {
            int start=v*viewBytes;
            // Row 75 is where the first moving lower-cheek triangles
            // meet the ear. Their texture can change, their outline can't.
            check(std::equal(closed.begin()+start,closed.begin()+start+4*faceEdge*75,
                             modified.begin()+start),"mouth movement shifted the upper face");
            for (int x=0;x<faceEdge;++x) {
                int i=start+4*(75*faceEdge+x)+3;
                check(closed[i]==modified[i],"mouth movement changed ear coverage");
            }
            if (std::abs(v-centerView)<=turnSteps) {
                int y=lowest(modified,v);
                check(y<viewHeight-1 && y-lowest(original,v)>=int(opening*.8f),
                      "jaw should move without clipping or rescaling");
            }
        }
        if (opening==12.f) std::cout<<"Chin row closed="<<lowest(original,centerView)
            <<" open="<<lowest(modified,centerView)<<std::endl;
        if (!opening) check(closed==modified,"neutral expression did not return to baseline");
    }
    std::cout<<"PASS unchanged upper face and ear width throughout jaw movement in all "
             <<turnViews<<" views"<<std::endl;
    // Rigid poses with known ground truth. Unlike a 2D image rotation,
    // this also exercises the depth sign and simultaneous yaw/pitch/roll.
    auto rotate=[&](float yaw,float pitch,float roll) {
        auto out=pose;
        for (auto& p:out) {
            auto q=p-Point3{64,60,-10};
            float y=q.y*std::cos(pitch)-q.z*std::sin(pitch);
            float z=q.z*std::cos(pitch)+q.y*std::sin(pitch);
            float x=q.x*std::cos(yaw)-z*std::sin(yaw);
            p={64+x*std::cos(roll)-y*std::sin(roll),60+x*std::sin(roll)+y*std::cos(roll),
               -10+q.x*std::sin(yaw)+z*std::cos(yaw)};
        }
        return out;
    };
    for (float sign:{-1.f,1.f}) {
        HeadPose seen{};
        auto turned=rotate(sign*1.15f,.23f,sign*.46f);
        check(FaceMesh::measure(turned,seen) && std::abs(seen.yaw-sign*1.15f)<.002f &&
              std::abs(seen.pitch-.23f)<.003f && std::abs(seen.roll-sign*.46f)<.002f,
              "incorrect combined camera orientation");
        // Isolate the mirrored lookup with a two-colour landmark texture.
        // A far-facing game camera must see the near cheek's colour.
        check(renderer.render(turned,uv,texture.data(),modified.data()),"sideways head");
        int view=centerView-(sign>0 ? turnSteps : -turnSteps);
        int nearCount=0,farCount=0;
        for (int y=43;y<91;++y) for (int x=15;x<85;++x) {
            int i=view*viewBytes+4*(y*faceEdge+x);
            nearCount+=modified[i+(sign>0 ? 0 : 1)]>140;
            farCount+=modified[i+(sign>0 ? 1 : 0)]>140;
        }
        std::cout<<"Hidden cheek filled from opposite side: "<<nearCount<<" vs "<<farCount<<std::endl;
        check(nearCount>1350 && nearCount>farCount*6,"hidden eye and cheek not mirrored");
    }
    std::array<float,turnViews> neutralEyes{},eyes{};
    check(renderer.render(pose,uv,texture.data(),modified.data(),0,0,neutralEyes.data()),"level eye row");
    for(float pitch : {-.56f,-.35f,.38f}) {
        check(renderer.render(pose,uv,texture.data(),modified.data(),pitch,0,eyes.data()),"tilted eye row");
        for(int i=0;i<turnViews;i++) check(std::isfinite(eyes[i]) && std::abs(eyes[i])<=18.f,"unbounded hair seat");
        check((eyes[centerView]-neutralEyes[centerView])*pitch>.25f,"hair and eyes move in opposite directions");
    }
    check(renderer.render(pose,uv,texture.data(),modified.data(),0,.36f,eyes.data()),"lean eye row");
    check(eyes[centerView-turnSteps]>neutralEyes[centerView-turnSteps]+1 &&
        eyes[centerView+turnSteps]<neutralEyes[centerView+turnSteps]-1,"near eye on each profile");
    std::cout<<"PASS projected eye corners through nods and both profiles"<<std::endl;
    auto marker=texture;
    for(int y=60;y<69;++y) for(int x=60;x<68;++x) marker[4*(y*side+x)+2]=230;
    auto noseAt=[&](float pitch) {
        check(renderer.render(pose,uv,marker.data(),modified.data(),pitch),"nod render");
        int sum=0,count=0;
        for(int y=0;y<viewHeight;++y) for(int x=38;x<62;++x)
            if (modified[centerView*viewBytes+4*(y*faceEdge+x)+2]>140) {sum+=y;++count;}
        check(count>10,"nod lost the nose");
        return float(sum)/count;
    };
    float up=noseAt(-.3f),level=noseAt(0),down=noseAt(.3f);
    check(up+5<level && level+5<down,"pitch must project the nose vertically");
    // Feed known rigid upward poses through the same landmark checks used
    // on the sensor and on the received cutout. Keep collapsed data invalid.
    for(float pitch : {-.32f,-.44f,-.56f,-.63f}) {
        const auto raised=rotate(0,pitch,0);
        HeadPose observed;
        check(FaceMesh::measure(raised,observed) && FaceMesh::noseInBounds(raised,observed)
            && std::abs(observed.pitch-pitch)<.003f,"upward pose geometry");
        check(renderer.render(raised,uv,texture.data(),modified.data(),std::max(pitch,-.56f)),
              "upward pose projection");
    }
    auto shortNose=pose;
    shortNose[1].y=std::lerp(pose[10].y,pose[152].y,.09f);
    check(!FaceMesh::noseInBounds(shortNose,HeadPose{}) &&
          FaceMesh::noseInBounds(shortNose,HeadPose{0,-.56f,0}),"relax nose check only for verified upward pose");
    check(noseAt(-.56f)<noseAt(-.38f)-3,"upward nose travel past the old limit");
    for(float bank:{-.35f,.35f}) {
        check(renderer.render(pose,uv,texture.data(),modified.data(),0,bank),"side lean render");
        for(int view : {centerView-turnSteps,centerView,centerView+turnSteps}) {
            auto p=view*viewBytes;
            bool changed=!std::equal(original.begin()+p,original.begin()+p+viewBytes,modified.begin()+p);
            check(changed==(view!=centerView),"lean should change profile depth only");
        }
    }
    std::cout<<"PASS upward landmark geometry through -0.63 rad, extended projection and profile lean"<<std::endl;
    check(renderer.render(pose,uv,texture.data(),modified.data()),"pose recovery");
    check(modified==original,"hidden features leaked into the next frontal frame");
    std::cout<<"PASS bilateral profile fill, combined yaw/pitch/roll, nod and neutral recovery"<<std::endl;
    // Alter depth only. A flat crop or two-dimensional warp would not move.
    pose[4].z-=7; pose[1].z-=7;
    check(renderer.render(pose,uv,texture.data(),modified.data()) &&
          tip(modified)>tip(original)+2, "nose depth must change the projected silhouette");
    pose=uv;
    for (auto& p:pose)
        p={.96f*p.x-.28f*p.z+8.f,p.y-3.f,.28f*p.x+.96f*p.z};
    check(renderer.render(pose,uv,texture.data(),modified.data()), "camera pose compensation");
    int changed=0;
    for (size_t i=0;i<original.size();++i)
        changed+=std::abs(int(original[i])-int(modified[i]))>4;
    check(changed<150, "camera pose destabilized geometry");
    check(!renderer.render(Landmarks{},uv,texture.data(),modified.data()), "collapsed face");
    std::cout<<"PASS 3D projection, occlusion, nose depth and camera pose compensation"<<std::endl;
}

#ifdef _WIN32
int wmain(int argc, wchar_t** argv) try {
    check((argc == 4 || argc == 5) && SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)), "usage: media_test assets portrait.jpg synthetic.bin [fixture.rgba]");
#else
int main(int argc, char** argv) try {
    check(argc==4 || argc==5,"usage: media_test assets portrait.jpg synthetic.bin [fixture.rgba]");
#endif
    checkMesh(argv[1]);
    Tracker tracker(argv[1]);
    auto image = fixture(argv[2]);
    std::cout << "fixture " << image.width << "x" << image.height << std::endl;
    check(image.valid(), "fixture size");
    VideoImage blank{640,360,std::vector<std::byte>(640*360*4, std::byte{127})};
    check(!tracker.frame(blank).valid(), "no face");
    std::vector<unsigned char> monitor(monitorBytes);
    // Even with no detectable face, the raw preview must show the full scene.
    for(unsigned y=0;y<blank.height;y++) for(unsigned x=0;x<blank.width;x++)
        blank.bgra[(y*blank.width+x)*4+2]=std::byte(x<320 ? 33 : 211);
    check(!monitorCamera(blank,monitor.data(),monitorBytes-1) &&
          monitorCamera(blank,monitor.data(),monitorBytes) && monitor[0]==211 && monitor[3]==255 &&
          monitor[monitorBytes-4]==33 && monitor[monitorBytes-1]==255, "mirrored raw preview, no tracking");
    check(monitorCamera(image,monitor.data(),monitorBytes) && !monitor[3] &&
          monitor[(monitorWidth/2)*4+3]==255, "monitor letterbox preserves portrait aspect");
    std::fill(blank.bgra.begin(),blank.bgra.end(),std::byte{127});
    superseller::Camera missing([] {return std::make_unique<MissingCamera>();});
    missing.start();
    for (int n = 0; n < 100 && !missing.status().error; ++n) std::this_thread::sleep_for(10ms);
    check(missing.status().error == E_ACCESSDENIED, "camera denied");
    missing.stop();
    superseller::Camera cam([&] {return std::make_unique<FakeCamera>(image);});
    cam.start();
    std::optional<VideoImage> sample;
    for (int n = 0; n < 100 && !sample; ++n) {std::this_thread::sleep_for(10ms); sample = cam.take();}
    cam.stop();
    check(sample.has_value(), "generated camera capture");
    // Feed the same wide camera format to both pacing paths without
    // opening a physical camera. The capture queue must keep the newest.
    auto wideFrame=webcamFrame(image,336,0);
    auto rate=[&](unsigned fps) {
        superseller::Camera timed([&]{return std::make_unique<FakeCamera>(wideFrame);},fps);
        timed.start();
        auto until=std::chrono::steady_clock::now()+1s;
        int delivered=0;
        while (std::chrono::steady_clock::now()<until) {
            if (timed.take()) ++delivered;
            std::this_thread::sleep_for(1ms);
        }
        timed.stop();
        return delivered;
    };
    int regular=rate(15), fast=rate(cameraFps);
    std::cout<<"Generated capture samples per second: default="<<regular<<" FaceCam="<<fast<<std::endl;
    check(regular>0 && regular<=16 && fast>regular && fast<=cameraFps+1, "capture rate selection");
    auto head = tracker.frame(*sample);
    check(head.valid(), "portrait tracking");
    Profiles profiles(argv[1]);
    std::vector<unsigned char> front(rgbaSize), atlas(turnBytes);
    check(!profiles.render(front.data(), atlas.data()), "blank face mesh must be rejected");
    preview(head, front.data());
    HeadPose detected{};
    check(profiles.render(front.data(), atlas.data(),&detected), "portrait mesh");
    auto originalAtlas=atlas, originalFront=front;
    profiles.monitorMesh(monitor.data());
    int coverage=0,bright=0;
    for(int i=0;i<monitorBytes;i+=4) {
        coverage+=monitor[i+3]==255;
        bright+=monitor[i+1]>178;
    }
    check(coverage>3200 && coverage<20000 && bright>80 && !monitor[3] &&
          originalAtlas==atlas && originalFront==front,"mesh and raw previews never change masked payload");
    std::cout<<"PASS mirrored unmasked preview, aspect ratio, fitted mesh pixels="<<coverage
             <<", unchanged masked image and turn atlas"<<std::endl;
    std::cout<<"Fixture yaw/pitch/roll radians "<<detected.yaw<<" "<<detected.pitch<<" "<<detected.roll<<std::endl;
    // Optional QA output comes only from the supplied fixture. The mod and
    // camera worker have no image export path.
    if (argc == 5) {
        std::ofstream fixtureFile(std::filesystem::path(argv[4]), std::ios::binary);
        fixtureFile.write(reinterpret_cast<const char*>(front.data()), front.size());
        fixtureFile.write(reinterpret_cast<const char*>(atlas.data()), atlas.size());
        check(bool(fixtureFile), "write fixture render");
    }
    for (int angle=0;angle<turnViews;++angle) {
        int visible=0, first=viewHeight, last=-1;
        for (int j=3;j<viewBytes;j+=4) {
            if (atlas[angle*viewBytes+j]<=128) continue;
            int x=(j/4)%faceEdge, y=(j/4)/faceEdge;
            check(x>0 && x<faceEdge-1, "portrait ear clipped during turn");
            first=std::min(first,y);
            last=std::max(last,y);
            ++visible;
        }
        if (angle==centerView) std::cout<<"Portrait crown="<<first<<" chin="<<last<<std::endl;
        if (std::abs(angle-centerView)<=turnSteps)
            check(last>=headroom+97 && last<=headroom+101 && first<headroom,
                  "live crown and extended chin within view");
        check(visible>600, "empty turn angle");
        if(angle) check(!std::equal(atlas.begin()+angle*viewBytes,atlas.begin()+(angle+1)*viewBytes,
                                    atlas.begin()+(angle-1)*viewBytes), "duplicate turn angles");
    }
    std::cout<<"PASS "<<turnViews<<" individually projected views"<<std::endl;
    // Exercise both signs through the bundled landmark model. Each
    // isolated sensor test has a known optical axis and no pose history.
    for (float bank:{-.42f,.42f}) {
        std::vector<unsigned char> sensor(rgbaSize);
        for (int y=0;y<side;++y) for (int x=0;x<side;++x) {
            float dx=x-63.5f,dy=y-63.5f;
            int u=int(64+dx*std::cos(bank)+dy*std::sin(bank));
            int v=int(64-dx*std::sin(bank)+dy*std::cos(bank));
            if (u>=0 && u<side && v>=0 && v<side)
                std::copy_n(front.data()+4*(v*side+u),4,sensor.data()+4*(y*side+x));
        }
        Profiles isolated(argv[1]);
        HeadPose reading;
        check(isolated.render(sensor.data(),atlas.data(),&reading),"banked camera lost tracking");
        std::cout<<"Sensor roll input="<<bank<<" measured="<<reading.roll<<std::endl;
        check(std::abs(reading.roll-bank)<.10f,"banked image roll direction or magnitude");
    }
    // Check the complete sensor-to-head path. A clockwise lean in the
    // original sensor must become counterclockwise in both projections.
    for (float bank:{-.32f,.32f}) {
        VideoImage tilted{image.width,image.height,std::vector<std::byte>(image.bgra.size())};
        float cx=image.width*.5f,cy=image.height*.2f;
        float cs=std::cos(bank),sn=std::sin(bank);
        for (unsigned y=0;y<image.height;++y) for (unsigned x=0;x<image.width;++x) {
            int u=int(cx+(x-cx)*cs+(y-cy)*sn+.5f);
            int v=int(cy-(x-cx)*sn+(y-cy)*cs+.5f);
            if (unsigned(u)<image.width && unsigned(v)<image.height)
                std::copy_n(image.bgra.data()+4*(v*image.width+u),4,tilted.bgra.data()+4*(y*image.width+x));
        }
        auto tracked=tracker.track(tilted);
        check(tracked.has_value(),"tilted landmarks");
        Landmarks cropped;
        auto cutout=tracker.mask(tilted,*tracked,&cropped);
        check(cutout.valid(),"tilted sensor detection");
        std::vector<unsigned char> local(rgbaSize), received(rgbaSize), encoded(maxPacket);
        preview(cutout,local.data());
        Encoder send;
        Decoder receive;
        int length=send.encode(cutout,encoded.data(),true);
        check(length>0 && receive.decode({encoded.data(),size_t(length)},received.data()),"mirrored VP8 frame");
        Profiles projection(argv[1]);
        HeadPose here{},there{};
        check(projection.render(local.data(),atlas.data(),&here,&cropped),"mirrored local pose");
        Profiles peer(argv[1]);
        check(peer.render(received.data(),atlas.data(),&there),"mirrored decoded pose");
        std::cout<<"Mirror sensor="<<bank<<" local="<<here.roll<<" decoded="<<there.roll<<std::endl;
        check(std::abs(here.roll+bank)<.12f && std::abs(there.roll+bank)<.12f,"mirror lean direction");
        for (int p=3;p<rgbaSize;p+=4) check(local[p]==received[p],"mirror mask registration");
    }
    std::cout<<"PASS mirrored left and right leans in local and decoded video"<<std::endl;
    VideoImage two{image.width * 2, image.height, std::vector<std::byte>(image.bgra.size() * 2)};
    for (unsigned y=0; y<image.height; ++y) for(unsigned x=0;x<2;++x)
        std::copy_n(image.bgra.data()+y*image.width*4, image.width*4, two.bgra.data()+(2*y+x)*image.width*4);
    check(two.valid() && !tracker.frame(two).valid(), "ambiguous tracking");
    int acquired = 0, drops = 0, projected = 0;
    bool hadFace = false;
    for (int i=0; i<30; ++i) {
        int offset = i < 15 ? i : 29-i;
        auto sensor=webcamFrame(image,350-12*offset,3*offset-22);
        auto observed=tracker.track(sensor);
        Landmarks crop;
        auto live=observed ? tracker.mask(sensor,*observed,&crop) : VideoImage{};
        if (live.valid()) {
            ++acquired;
            preview(live, front.data());
            if (profiles.render(front.data(),atlas.data(),nullptr,&crop)) ++projected;
        }
        else if (hadFace) ++drops;
        hadFace = live.valid();
    }
    std::cout << "Tracking motion: " << acquired << "/30 new frames, " << drops << " interruptions" << std::endl;
    check(acquired == 30 && drops == 0, "widescreen motion regression");
    std::cout << "Moving face meshes: " << projected << "/30" << std::endl;
    check(projected == acquired, "profile lost during motion");
    check(!tracker.frame(blank).valid(), "empty camera after tracking");
    auto left = webcamFrame(image, 304, -150);
    auto right = webcamFrame(image, 304, 150);
    check(tracker.frame(left).valid(), "off-centre acquisition");
    for (int y = 0; y < 360; ++y)
        std::copy_n(&right.bgra[(y*640+320)*4], 320*4, &left.bgra[(y*640+320)*4]);
    check(!tracker.frame(left).valid(), "second face outside local crop");
    check(tracker.frame(image).valid(), "reacquire after loss");
    check(!tracker.frame(two).valid(), "reject second face while tracking");
    for (int height : {1680,1920}) {
        for (int shift : {-80,-40,0,200,280,360,400}) {
            auto sensor=closeUp(image,height,shift);
            auto face=tracker.track(sensor);
            check(face.has_value(),"lost single face at a widescreen crop seam");
            Landmarks crop;
            auto masked=tracker.mask(sensor,*face,&crop);
            check(masked.valid(),"invalid close-up mask");
            preview(masked,front.data());
            check(profiles.render(front.data(),atlas.data(),nullptr,&crop),"missing close-up mesh");
        }
    }
    check(!tracker.track(left) && !tracker.track(two), "reject two faces after close-up tracking");
    check(!tracker.track(blank), "clear close-up tracking on empty frame");
    std::cout << "PASS 14 close-up meshes at 1080p, two-face rejection and blank scene" << std::endl;
    int clear = 0, top = side, bottom = 0;
    auto contaminated = head;
    for (int i = 0; i < pixels; ++i) if (head.bgra[4*i+3] == std::byte{}) {
        ++clear;
        for(int c = 0; c < 3; ++c) {
            check(head.bgra[4*i+c] == std::byte{}, "outside-mask RGB retained");
            contaminated.bgra[4*i+c] = std::byte{215};
        }
    } else {
        top = std::min(top, i / side);
        bottom = std::max(bottom, i / side);
    }
    std::cout<<"Matte clear="<<clear<<" top="<<top<<" bottom="<<bottom<<std::endl;
    check(clear > 3000 && clear < 13500 && top < 38 && bottom >= 125 && bottom <= 126,
          "hair and chin crop bounds");
    auto alphaAt = [&](int x, int y){return int(head.bgra[4*(y*side+x)+3]);};
    check(alphaAt(64,64)>230 && alphaAt(64,bottom-6)>100 &&
          !alphaAt(39,bottom-3) && !alphaAt(89,bottom-3), "mask must narrow around the chin");
    check(!alphaAt(3,60) && !alphaAt(124,60) && !alphaAt(15,15) && !alphaAt(112,15),
          "background retained along contour");
    for (int y=124; y<side; ++y) for (int x=0; x<side; ++x)
        if (y==side-1 || x<42 || x>86) check(alphaAt(x,y)==0,"neck retained outside chin margin");
    std::cout<<"PASS background removal, jawline taper and chin registration"<<std::endl;
    std::vector<unsigned char> packet(maxPacket), other(maxPacket), rgba(rgbaSize);
    Encoder encoder, test;
    Decoder decoder;
    int n = encoder.encode(head, packet.data(), true);
    check(n > 0 && test.encode(contaminated, other.data(), true) == n &&
          std::equal(packet.begin(), packet.begin()+n, other.begin()), "hidden RGB affected wire payload");
    check(decoder.decode({packet.data(), size_t(n)}, rgba.data()), "decode");
    HeadPose remote{};
    check(profiles.render(rgba.data(), atlas.data(), &remote) &&
          std::abs(remote.yaw-detected.yaw)<.1f && std::abs(remote.pitch-detected.pitch)<.1f &&
          std::abs(remote.roll-detected.roll)<.1f,"remote VP8 face mesh and orientation");
    for(int view : {centerView-turnSteps,centerView,centerView+turnSteps}) {
        int hair=0;
        for(int i=0;i<faceEdge*headroom;++i)
            hair+=atlas[view*viewBytes+4*i+3]>128;
        check(hair>30,"remote VP8 crown coverage");
    }
    for (int p=0; p<pixels; ++p)
        check(rgba[p*4+3]==unsigned(head.bgra[p*4+3]), "remote head coverage differs from local preview");
    check(!decoder.decode({packet.data(), size_t(n-1)}, rgba.data()), "truncated alpha");
    packet[8] = 255;
    check(!decoder.decode({packet.data(), size_t(n)}, rgba.data()), "bad VP8 dimensions");
    TrackingTimes stages{};
    double projection=0,codec=0;
    int bytes = 0;
    auto start = std::chrono::steady_clock::now();
    for (int i = 0; i < 20; ++i) {
        auto next = tracker.frame(image,&stages);
        auto encodedAt = std::chrono::steady_clock::now();
        n = encoder.encode(next, packet.data(), false);
        check(n > 0 && decoder.decode({packet.data(), size_t(n)}, rgba.data()), "round trip");
        auto projectedAt=std::chrono::steady_clock::now();
        codec+=std::chrono::duration<double,std::milli>(projectedAt-encodedAt).count();
        check(profiles.render(rgba.data(), atlas.data()), "decoded profile projection");
        projection+=std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-projectedAt).count();
        bytes += n;
    }
    double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now()-start).count()/20;
    std::cout << "Stage ms: detect=" << stages.detect/20 << " landmarks=" << stages.landmarks/20
              << " segment=" << stages.segment/20 << " matte=" << stages.matte/20
              << " codec=" << codec/20 << " projection=" << projection/20 << std::endl;
#ifdef _WIN32
    PROCESS_MEMORY_COUNTERS memory{};
    GetProcessMemoryInfo(GetCurrentProcess(), &memory, sizeof(memory));
    const auto peak=memory.PeakWorkingSetSize/1048576;
#else
    rusage memory{};
    getrusage(RUSAGE_SELF,&memory);
#ifdef __APPLE__
    const auto peak=memory.ru_maxrss/1048576;
#else
    const auto peak=memory.ru_maxrss/1024;
#endif
#endif
    std::cout << "PASS clear pixels=" << clear << " vertical bounds=" << top << ".." << bottom
              << " mean processing ms=" << ms << " bytes/frame=" << bytes/20
              << " kbps@maxFPS=" << bytes*.0004*cameraFps << " peak MiB=" << peak << std::endl;

    // The managed transport tests consume only generated pixels. No camera
    // samples or photographic inputs are ever written by this harness.
    std::ofstream output(std::filesystem::path(argv[3]), std::ios::binary);
    Encoder animation;
    VideoImage synthetic{side,side,std::vector<std::byte>(rgbaSize)};
    for (int f=0; f<12; ++f) {
        for (int y=0; y<side; ++y) for (int x=0; x<side; ++x) {
            auto* p = synthetic.bgra.data() + (y*side+x)*4;
            const int dx = x - 56 - f, dy = y - 64;
            p[0]=std::byte{220}; p[1]=std::byte{80}; p[2]=std::byte{40};
            p[3]=std::byte(dx*dx + dy*dy < 1800 ? 255 : 0);
        }
        int len = animation.encode(synthetic, packet.data(), false);
        check(len > 0, "synthetic stream");
        output.write(reinterpret_cast<char*>(&len), sizeof(len));
        output.write(reinterpret_cast<char*>(packet.data()), len);
    }
    check(bool(output), "write synthetic stream");
    return 0;
} catch(const std::exception& ex) {std::cerr << ex.what() << std::endl; return 1;}
