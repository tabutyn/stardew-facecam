#include "inference.hpp"
#include <array>
#include <fstream>
#include <iostream>
int main(int argc,char** argv) {
    if(argc!=3) return 2;
    try {
        std::ofstream out(argv[2], std::ios::binary);
        for(auto name:{"face.tflite","face_landmark.tflite","selfie.tflite"}) {
            int which=std::string(name)=="face.tflite"?0:std::string(name)=="face_landmark.tflite"?1:2;
            size_t side=std::array<size_t,3>{128,192,256}[which], count=side*side*3;
            auto model=facecam::Inference(std::filesystem::path(argv[1])/name,which==2?1:2);
            for(int pass=0;pass<3;++pass) {
                float* dst=model.tensor(-1,count);
                for(size_t i=0;i<count;++i) dst[i]=pass==0?0.f:pass==1?float(int(i*73%257)-128)/128.f:float(i/(side*3))/float(side);
                model.invoke();
                for(int k=0;k<(which==2?1:2);++k) {
                    auto n=k?std::array<size_t,3>{896,1,0}[which]:std::array<size_t,3>{896*16,468*3,256*256*6}[which];
                    out.write(reinterpret_cast<const char*>(model.tensor(k,n)), n*sizeof(float));
                }
            }
        }
        return out?0:1;
    } catch(const std::exception& e) { std::cerr<<e.what()<<std::endl;return 1; }
}
