#include "video_codec.hpp"
#include <vpx/vp8cx.h>
#include <vpx/vp8dx.h>
#include <vpx/vpx_encoder.h>
#include <vpx/vpx_decoder.h>
#include <algorithm>
#include <stdexcept>
namespace superseller {
namespace {
bool dimensions(unsigned w,unsigned h){return w>=2&&h>=2&&w<=1920&&h<=1080;}
unsigned char clamp(int n){return static_cast<unsigned char>(std::clamp(n,0,255));}
}
bool VideoImage::valid()const{return dimensions(width,height)&&bgra.size()==std::size_t(width)*height*4;}
struct VideoCodec::Impl {
    vpx_codec_ctx_t encoder{},decoder{};
    bool encoding=false,decoding=false;
    unsigned width=0,height=0,bitrate,duration;
    bool have_keyframe=false;
    std::uint64_t pts=0;
    Impl(unsigned rate,unsigned fps):bitrate(std::clamp(rate,32u,4000u)),duration(90000/std::clamp(fps,1u,30u)){}
    ~Impl(){if(encoding)vpx_codec_destroy(&encoder);if(decoding)vpx_codec_destroy(&decoder);}
    bool prepare(unsigned w,unsigned h) {
        if(encoding&&width==w&&height==h)return true;
        if(encoding){vpx_codec_destroy(&encoder);encoding=false;}
        vpx_codec_enc_cfg_t config{};
        if(vpx_codec_enc_config_default(vpx_codec_vp8_cx(),&config,0)!=VPX_CODEC_OK)return false;
        config.g_w=w;config.g_h=h;config.g_threads=2;config.g_timebase={1,90000};config.g_lag_in_frames=0;
        config.g_error_resilient=VPX_ERROR_RESILIENT_DEFAULT;config.rc_end_usage=VPX_CBR;config.rc_target_bitrate=bitrate;
        config.rc_min_quantizer=4;config.rc_max_quantizer=56;config.rc_dropframe_thresh=0;config.kf_max_dist=75;
        if(vpx_codec_enc_init(&encoder,vpx_codec_vp8_cx(),&config,0)!=VPX_CODEC_OK)return false;
        encoding=true;width=w;height=h;
        if(vpx_codec_control(&encoder,VP8E_SET_CPUUSED,8)!=VPX_CODEC_OK){vpx_codec_destroy(&encoder);encoding=false;return false;}
        return true;
    }
};
VideoCodec::VideoCodec(unsigned bitrate,unsigned fps):impl_(std::make_unique<Impl>(bitrate,fps)){}
VideoCodec::~VideoCodec()=default;
void VideoCodec::reset_decoder(){if(impl_->decoding)vpx_codec_destroy(&impl_->decoder);impl_->decoding=false;impl_->have_keyframe=false;}
std::optional<EncodedVideoFrame> VideoCodec::encode(const VideoImage& source,std::uint32_t timestamp,bool force) {
    if(!source.valid()||!impl_->prepare(source.width,source.height))return {};
    const auto release=[](vpx_image_t* p){if(p)vpx_img_free(p);};
    std::unique_ptr<vpx_image_t,decltype(release)> image(vpx_img_alloc(nullptr,VPX_IMG_FMT_I420,source.width,source.height,1),release);
    if(!image)return {};
    const auto* rgb=reinterpret_cast<const unsigned char*>(source.bgra.data());
    for(unsigned y=0;y<source.height;++y)for(unsigned x=0;x<source.width;++x) {
        const auto* p=rgb+(std::size_t(y)*source.width+x)*4;
        image->planes[0][y*image->stride[0]+x]=clamp(((66*p[2]+129*p[1]+25*p[0]+128)>>8)+16);
    }
    for(unsigned y=0;y<source.height;y+=2)for(unsigned x=0;x<source.width;x+=2) {
        int r=0,g=0,b=0,count=0;
        for(unsigned dy=0;dy<2&&y+dy<source.height;++dy)for(unsigned dx=0;dx<2&&x+dx<source.width;++dx) {
            const auto* p=rgb+(std::size_t(y+dy)*source.width+x+dx)*4;r+=p[2];g+=p[1];b+=p[0];++count;
        }
        r/=count;g/=count;b/=count;
        image->planes[1][(y/2)*image->stride[1]+x/2]=clamp(((-38*r-74*g+112*b+128)>>8)+128);
        image->planes[2][(y/2)*image->stride[2]+x/2]=clamp(((112*r-94*g-18*b+128)>>8)+128);
    }
    const auto pts=impl_->pts;impl_->pts+=impl_->duration; // RTP uses the caller's 90kHz timestamp.
    if(vpx_codec_encode(&impl_->encoder,image.get(),static_cast<vpx_codec_pts_t>(pts),impl_->duration,force?VPX_EFLAG_FORCE_KF:0,VPX_DL_REALTIME)!=VPX_CODEC_OK)return {};
    vpx_codec_iter_t iterator=nullptr;
    while(const auto* packet=vpx_codec_get_cx_data(&impl_->encoder,&iterator))if(packet->kind==VPX_CODEC_CX_FRAME_PKT) {
        const auto& frame=packet->data.frame;if(!frame.sz||frame.sz>2*1024*1024)return {};
        const auto* first=static_cast<const std::byte*>(frame.buf);
        return EncodedVideoFrame{timestamp,{first,first+frame.sz},bool(frame.flags&VPX_FRAME_IS_KEY)};
    }
    return {};
}
std::optional<VideoImage> VideoCodec::decode(std::span<const std::byte> frame) {
    if(frame.size()<3||frame.size()>2*1024*1024)return {};
    const auto* data=reinterpret_cast<const unsigned char*>(frame.data());
    if(!(data[0]&1)) {
        vpx_codec_stream_info_t info{};info.sz=sizeof(info);
        if(vpx_codec_peek_stream_info(vpx_codec_vp8_dx(),data,static_cast<unsigned>(frame.size()),&info)!=VPX_CODEC_OK||!dimensions(info.w,info.h))return {};
    }else if(!impl_->have_keyframe)return {};
    if(!impl_->decoding) {
        vpx_codec_dec_cfg_t config{};config.threads=2;
        if(vpx_codec_dec_init(&impl_->decoder,vpx_codec_vp8_dx(),&config,0)!=VPX_CODEC_OK)return {};
        impl_->decoding=true;
    }
    if(vpx_codec_decode(&impl_->decoder,data,static_cast<unsigned>(frame.size()),nullptr,0)!=VPX_CODEC_OK){reset_decoder();return {};}
    vpx_codec_iter_t iterator=nullptr;const auto* image=vpx_codec_get_frame(&impl_->decoder,&iterator);
    if(!image||image->fmt!=VPX_IMG_FMT_I420||!dimensions(image->d_w,image->d_h)){reset_decoder();return {};}
    impl_->have_keyframe=true;VideoImage result{image->d_w,image->d_h,{}};result.bgra.resize(std::size_t(result.width)*result.height*4);
    auto* rgb=reinterpret_cast<unsigned char*>(result.bgra.data());
    for(unsigned y=0;y<result.height;++y)for(unsigned x=0;x<result.width;++x) {
        const int c=image->planes[0][y*image->stride[0]+x]-16,d=image->planes[1][(y/2)*image->stride[1]+x/2]-128,e=image->planes[2][(y/2)*image->stride[2]+x/2]-128;
        auto* p=rgb+(std::size_t(y)*result.width+x)*4;p[2]=clamp((298*c+409*e+128)>>8);p[1]=clamp((298*c-100*d-208*e+128)>>8);p[0]=clamp((298*c+516*d+128)>>8);p[3]=255;
    }
    return result;
}
}
