#pragma once
#include "video_codec.hpp"
#include <array>
namespace superseller::test {
inline VideoImage video(unsigned w=640,unsigned h=360,unsigned offset=0) {
    const std::array<std::array<unsigned char,3>,8> bars{{{235,235,235},{235,235,16},{16,235,235},{16,235,16},{235,16,235},{235,16,16},{16,16,235},{16,16,16}}};
    VideoImage result{w,h,{}};result.bgra.resize(std::size_t(w)*h*4);
    for(unsigned y=0;y<h;++y)for(unsigned x=0;x<w;++x) {
        auto color=bars[std::min(7u,((x+offset)%w)*8/w)];
        if(y>h*3/4){const auto gray=static_cast<unsigned char>(x*255/w);color={gray,gray,gray};}
        const auto i=(std::size_t(y)*w+x)*4;result.bgra[i]=std::byte(color[2]);result.bgra[i+1]=std::byte(color[1]);result.bgra[i+2]=std::byte(color[0]);result.bgra[i+3]=std::byte{255};
    }
    return result;
}
}
