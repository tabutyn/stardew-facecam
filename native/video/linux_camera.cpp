#include "linux_camera.hpp"
#include <algorithm>
#include <cerrno>
#include <fcntl.h>
#include <linux/videodev2.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>
#define STBI_ONLY_JPEG
#define STBI_NO_STDIO
#define STBI_MAX_DIMENSIONS 1920
#define STB_IMAGE_STATIC
#define STB_IMAGE_IMPLEMENTATION
#include "stb_image.h"

namespace superseller {
bool camera_pixels(VideoImage& out,std::span<const unsigned char> data,
                   unsigned fmt,unsigned w,unsigned h,unsigned stride) {
    if (w<2 || h<2 || w>1920 || h>1080 || (w&1)) return false;
    if (fmt==V4L2_PIX_FMT_MJPEG || fmt==V4L2_PIX_FMT_JPEG) {
        if (data.size()<8 || data.size()>16*1024*1024) return false;
        int x,y,c;
        std::unique_ptr<stbi_uc,decltype(&stbi_image_free)> p(
            stbi_load_from_memory(data.data(),int(data.size()),&x,&y,&c,4),stbi_image_free);
        if (!p || x!=int(w) || y!=int(h)) return false;
        out={w,h,std::vector<std::byte>(size_t(w)*h*4)};
        for (size_t i=0; i<out.bgra.size(); i+=4) {
            out.bgra[i]=std::byte(p.get()[i+2]); out.bgra[i+1]=std::byte(p.get()[i+1]);
            out.bgra[i+2]=std::byte(p.get()[i]); out.bgra[i+3]=std::byte{255};
        }
        return true;
    }
    if (fmt!=V4L2_PIX_FMT_YUYV || stride<w*2 || data.size()<size_t(stride)*(h-1)+w*2) return false;
    out={w,h,std::vector<std::byte>(size_t(w)*h*4)};
    auto clamp=[](int x){return std::byte(std::clamp((x+128)>>8,0,255));};
    for(unsigned y=0;y<h;y++) {
        auto p=data.data()+size_t(y)*stride;
        auto q=out.bgra.data()+size_t(y)*w*4;
        for(unsigned x=0;x<w;x+=2,p+=4) {
            int u=p[1]-128,v=p[3]-128;
            for(int k:{0,2}) {
                int l=298*(p[k]-16);
                *q++=clamp(l+516*u); *q++=clamp(l-100*u-208*v);
                *q++=clamp(l+409*v); *q++=std::byte{255};
            }
        }
    }
    return true;
}

namespace {
class LinuxCamera final:public VideoCaptureSource {
    struct Buffer {void* data; size_t size;};
    std::vector<Buffer> buffers;
    int fd=-1;
    bool streaming=false;
    v4l2_pix_format format{};
    unsigned fps;
    static constexpr auto type=V4L2_BUF_TYPE_VIDEO_CAPTURE;
    int control(unsigned long op,void* data) {
        int r; do {r=ioctl(fd,op,data);} while(r<0 && errno==EINTR);
        return r;
    }
    void release() {
        auto t=type;
        if(streaming)control(VIDIOC_STREAMOFF,&t);
        for(auto b:buffers)munmap(b.data,b.size);
        buffers.clear();
        if(fd>=0)::close(fd);
        fd=-1;streaming=false;
    }
    bool start(const std::string& path) {
        fd=::open(path.c_str(),O_RDWR|O_NONBLOCK|O_CLOEXEC);
        v4l2_capability cap{};
        if(fd<0 || control(VIDIOC_QUERYCAP,&cap)<0)return false;
        unsigned flags=(cap.capabilities&V4L2_CAP_DEVICE_CAPS)?cap.device_caps:cap.capabilities;
        if(!(flags&V4L2_CAP_VIDEO_CAPTURE) || !(flags&V4L2_CAP_STREAMING))return false;
        bool selected=false;
        for(auto code:{V4L2_PIX_FMT_YUYV,V4L2_PIX_FMT_MJPEG,V4L2_PIX_FMT_JPEG}) {
            v4l2_format f{};f.type=type;
            auto& p=f.fmt.pix;
            p.width=640;p.height=480;p.pixelformat=code;p.field=V4L2_FIELD_ANY;
            if(control(VIDIOC_S_FMT,&f)<0 || p.pixelformat!=code ||
               p.width<2 || p.width>1920 || p.height<2 || p.height>1080 || (p.width&1))continue;
            format=p;selected=true;break;
        }
        if(!selected)return false;
        v4l2_streamparm params{};params.type=type;
        params.parm.capture.timeperframe={1,fps};
        control(VIDIOC_S_PARM,&params); // Optional on fixed-rate webcams.
        v4l2_requestbuffers req{};req.count=3;req.type=type;req.memory=V4L2_MEMORY_MMAP;
        if(control(VIDIOC_REQBUFS,&req)<0 || req.count<2 || req.count>32)return false;
        buffers.reserve(req.count);
        for(unsigned i=0;i<req.count;i++) {
            v4l2_buffer b{};b.type=type;b.memory=req.memory;b.index=i;
            if(control(VIDIOC_QUERYBUF,&b)<0 || !b.length || b.length>16*1024*1024)return false;
            auto data=mmap(nullptr,b.length,PROT_READ|PROT_WRITE,MAP_SHARED,fd,b.m.offset);
            if(data==MAP_FAILED)return false;
            buffers.push_back({data,b.length});
            if(control(VIDIOC_QBUF,&b)<0)return false;
        }
        auto t=type;
        streaming=control(VIDIOC_STREAMON,&t)==0;
        return streaming;
    }
public:
    explicit LinuxCamera(unsigned rate):fps(rate){}
    ~LinuxCamera()override {release();}
    long open()override {
        for(int i=0;i<32;i++) {
            if(start("/dev/video"+std::to_string(i)))return 0;
            release();
        }
        return -1;
    }
    long read(VideoImage& out)override {
        v4l2_buffer b{};b.type=type;b.memory=V4L2_MEMORY_MMAP;
        if(control(VIDIOC_DQBUF,&b)<0)return errno==EAGAIN?1:-1;
        if(b.index>=buffers.size())return -1;
        auto [data,length]=buffers[b.index];
        bool ok=!(b.flags&V4L2_BUF_FLAG_ERROR) && b.bytesused<=length &&
            camera_pixels(out,{static_cast<unsigned char*>(data),b.bytesused},
                format.pixelformat,format.width,format.height,format.bytesperline);
        if(control(VIDIOC_QBUF,&b)<0)return -1;
        return ok?0:1;
    }
};
}
std::unique_ptr<VideoCaptureSource> make_camera_source(const std::filesystem::path&,unsigned fps) {
    return std::make_unique<LinuxCamera>(fps);
}
}
