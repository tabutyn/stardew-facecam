#include "linux_camera.hpp"
#include <linux/videodev2.h>
#include <iostream>
#include <fstream>
#include <iterator>
using namespace superseller;
int main(int argc,char** argv) {
    constexpr unsigned char rows[]={16,128,235,128,91,92,81,90,81,240};
    VideoImage out;
    if(!camera_pixels(out,rows,V4L2_PIX_FMT_YUYV,2,2,6) || !out.valid()
        || int(out.bgra[0])!=0 || int(out.bgra[4])!=255 || int(out.bgra[10])<240
        || int(out.bgra[8])>4 || int(out.bgra[15])!=255) return 1;
    if(camera_pixels(out,rows,V4L2_PIX_FMT_YUYV,2,2,7) ||
       camera_pixels(out,rows,V4L2_PIX_FMT_YUYV,3,2,4) ||
       camera_pixels(out,rows,V4L2_PIX_FMT_MJPEG,2,2,0)) return 2;
    if(argc==2) {
        std::ifstream in(argv[1],std::ios::binary);
        std::vector<unsigned char> jpeg((std::istreambuf_iterator<char>(in)),{});
        if(!camera_pixels(out,jpeg,V4L2_PIX_FMT_MJPEG,820,1024,0) || !out.valid()) return 3;
    }
    std::cout<<"PASS V4L2 conversion, padding, bounds and malformed frame handling\n";
}
