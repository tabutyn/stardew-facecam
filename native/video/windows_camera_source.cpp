#include "windows_camera_source.hpp"
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <wrl/client.h>
#include <atomic>
#include <cstring>
#include <mutex>
namespace superseller {
using Microsoft::WRL::ComPtr;
namespace {
// Camera support is optional on Windows. Resolve its system DLLs only after
// opt-in so a missing Media Feature Pack cannot prevent the game from loading.
struct MediaApi {
    HMODULE mf=nullptr,platform=nullptr,reader=nullptr;
    decltype(&MFStartup) startup=nullptr;
    decltype(&MFShutdown) shutdown=nullptr;
    decltype(&MFCreateAttributes) attributes=nullptr;
    decltype(&MFCreateMediaType) media_type=nullptr;
    decltype(&MFGetStrideForBitmapInfoHeader) stride=nullptr;
    decltype(&MFEnumDeviceSources) devices=nullptr;
    decltype(&MFCreateSourceReaderFromMediaSource) source_reader=nullptr;
    ~MediaApi(){if(reader)FreeLibrary(reader);if(mf)FreeLibrary(mf);if(platform)FreeLibrary(platform);}
    HRESULT load(CameraModuleLoader loader) {
        if(!(platform=loader(L"mfplat.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32)))return HRESULT_FROM_WIN32(ERROR_MOD_NOT_FOUND);
        if(!(mf=loader(L"mf.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32)))return HRESULT_FROM_WIN32(ERROR_MOD_NOT_FOUND);
        if(!(reader=loader(L"mfreadwrite.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32)))return HRESULT_FROM_WIN32(ERROR_MOD_NOT_FOUND);
        startup=reinterpret_cast<decltype(startup)>(GetProcAddress(platform,"MFStartup"));
        shutdown=reinterpret_cast<decltype(shutdown)>(GetProcAddress(platform,"MFShutdown"));
        attributes=reinterpret_cast<decltype(attributes)>(GetProcAddress(platform,"MFCreateAttributes"));
        media_type=reinterpret_cast<decltype(media_type)>(GetProcAddress(platform,"MFCreateMediaType"));
        stride=reinterpret_cast<decltype(stride)>(GetProcAddress(platform,"MFGetStrideForBitmapInfoHeader"));
        devices=reinterpret_cast<decltype(devices)>(GetProcAddress(mf,"MFEnumDeviceSources"));
        source_reader=reinterpret_cast<decltype(source_reader)>(GetProcAddress(reader,"MFCreateSourceReaderFromMediaSource"));
        return startup&&shutdown&&attributes&&media_type&&stride&&devices&&source_reader?S_OK:HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);
    }
};
constexpr DWORD first_video=static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM),all_streams=static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS);
bool bounded(unsigned w,unsigned h){return w>=2&&h>=2&&w<=1920&&h<=1080;}
HRESULT copy_rows(const BYTE* top,LONG pitch,const BYTE* start,DWORD length,unsigned width,unsigned height,VideoImage& image) {
    const auto low=reinterpret_cast<std::uintptr_t>(start),first=reinterpret_cast<std::uintptr_t>(top);
    const auto step=std::int64_t(pitch),bytes=std::int64_t(width)*4;
    if(!bounded(width,height)||!top||!start||std::abs(step)<bytes||first<low||first-low>=length)return MF_E_BUFFERTOOSMALL;
    const auto offset=std::int64_t(first-low),last=offset+step*(height-1);
    if(last<0||std::max(offset,last)+bytes>length)return MF_E_BUFFERTOOSMALL;
    image={width,height,{}};image.bgra.resize(std::size_t(width)*height*4);
    for(unsigned y=0;y<height;++y) {
        auto* dest=image.bgra.data()+std::size_t(y)*width*4;std::memcpy(dest,top+std::ptrdiff_t(y)*pitch,width*4);
        for(unsigned x=0;x<width;++x)dest[x*4+3]=std::byte{255};
    }return S_OK;
}
struct CaptureState {std::mutex mutex;bool stopped=false,pending=false;HRESULT error=S_OK;DWORD flags=0;ComPtr<IMFSample> sample;};
class ReaderCallback final:public IMFSourceReaderCallback {
    std::atomic<ULONG> refs_=1;std::shared_ptr<CaptureState> state_;
public:
    explicit ReaderCallback(std::shared_ptr<CaptureState> state):state_(std::move(state)){}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id,void** value)override {if(!value)return E_POINTER;*value=nullptr;if(id!=IID_IUnknown&&id!=__uuidof(IMFSourceReaderCallback))return E_NOINTERFACE;*value=static_cast<IMFSourceReaderCallback*>(this);AddRef();return S_OK;}
    ULONG STDMETHODCALLTYPE AddRef()override{return ++refs_;}
    ULONG STDMETHODCALLTYPE Release()override{const auto left=--refs_;if(!left)delete this;return left;}
    HRESULT STDMETHODCALLTYPE OnReadSample(HRESULT status,DWORD,DWORD flags,LONGLONG,IMFSample* sample)override {
        std::lock_guard lock(state_->mutex);if(state_->stopped)return S_OK;
        state_->pending=false;state_->error=status;state_->flags=flags;state_->sample=sample;return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnFlush(DWORD)override{return S_OK;}
    HRESULT STDMETHODCALLTYPE OnEvent(DWORD,IMFMediaEvent* event)override {HRESULT status=S_OK;if(event&&SUCCEEDED(event->GetStatus(&status))&&FAILED(status)){std::lock_guard lock(state_->mutex);if(!state_->stopped)state_->error=status;}return S_OK;}
};
class CameraSource final:public VideoCaptureSource {
    MediaApi api_;CameraModuleLoader loader_;unsigned target_fps_;
    bool mf_=false;ComPtr<IMFMediaSource> source_;ComPtr<IMFSourceReader> reader_;std::shared_ptr<CaptureState> state_=std::make_shared<CaptureState>();
    unsigned width_=0,height_=0;LONG stride_=0;
    HRESULT format() {
        ComPtr<IMFMediaType> type;auto result=reader_->GetCurrentMediaType(first_video,&type);if(FAILED(result))return result;
        GUID subtype{};result=type->GetGUID(MF_MT_SUBTYPE,&subtype);if(FAILED(result)||subtype!=MFVideoFormat_RGB32)return MF_E_INVALIDMEDIATYPE;
        result=MFGetAttributeSize(type.Get(),MF_MT_FRAME_SIZE,&width_,&height_);if(FAILED(result)||!bounded(width_,height_))return MF_E_INVALIDMEDIATYPE;
        UINT32 stride=0;result=type->GetUINT32(MF_MT_DEFAULT_STRIDE,&stride);if(SUCCEEDED(result))stride_=static_cast<LONG>(stride);
        else result=api_.stride(MFVideoFormat_RGB32.Data1,width_,&stride_);return result;
    }
public:
    explicit CameraSource(CameraModuleLoader loader,unsigned fps):loader_(loader),target_fps_(fps){}
    ~CameraSource()override {
        {std::lock_guard lock(state_->mutex);state_->stopped=true;state_->sample.Reset();}
        if(reader_)reader_->Flush(all_streams);
        if(source_)source_->Shutdown();reader_.Reset();source_.Reset();if(mf_)api_.shutdown();
    }
    long open()override {
        auto result=api_.load(loader_);if(FAILED(result))return result;
        result=api_.startup(MF_VERSION,MFSTARTUP_FULL);if(FAILED(result))return result;mf_=true;
        ComPtr<IMFAttributes> attributes;result=api_.attributes(&attributes,2);if(FAILED(result))return result;
        result=attributes->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE,MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);if(FAILED(result))return result;
        IMFActivate** devices=nullptr;UINT32 count=0;result=api_.devices(attributes.Get(),&devices,&count);if(FAILED(result))return result;
        if(count)result=devices[0]->ActivateObject(IID_PPV_ARGS(&source_));else result=MF_E_NOT_FOUND;
        for(UINT32 i=0;i<count;++i)devices[i]->Release();CoTaskMemFree(devices);if(FAILED(result))return result;
        attributes.Reset();result=api_.attributes(&attributes,3);if(FAILED(result))return result;
        ComPtr<IMFSourceReaderCallback> callback;callback.Attach(new ReaderCallback(state_));
        result=attributes->SetUnknown(MF_SOURCE_READER_ASYNC_CALLBACK,callback.Get());if(FAILED(result))return result;
        result=attributes->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING,TRUE);if(FAILED(result))return result;
        result=api_.source_reader(source_.Get(),attributes.Get(),&reader_);if(FAILED(result))return result;
        result=reader_->SetStreamSelection(all_streams,FALSE);if(FAILED(result))return result;
        result=reader_->SetStreamSelection(first_video,TRUE);if(FAILED(result))return result;
        ComPtr<IMFMediaType> best;double best_score=1e30;
        for(DWORD i=0;i<256;++i) {
            ComPtr<IMFMediaType> type;result=reader_->GetNativeMediaType(first_video,i,&type);if(FAILED(result))break;
            UINT32 w=0,h=0,n=0,d=0;MFGetAttributeSize(type.Get(),MF_MT_FRAME_SIZE,&w,&h);MFGetAttributeRatio(type.Get(),MF_MT_FRAME_RATE,&n,&d);
            if(!bounded(w,h)||!n||!d||double(n)/d>30)continue;
            const auto score=std::abs(double(w)-640)+std::abs(double(h)-360)+20*std::abs(double(n)/d-target_fps_);
            if(score<best_score){best_score=score;best=type;}
        }
        if(!best)return MF_E_INVALIDMEDIATYPE;
        result=reader_->SetCurrentMediaType(first_video,nullptr,best.Get());if(FAILED(result))return result;
        ComPtr<IMFMediaType> rgb;result=api_.media_type(&rgb);if(FAILED(result))return result;
        result=rgb->SetGUID(MF_MT_MAJOR_TYPE,MFMediaType_Video);if(FAILED(result))return result;
        result=rgb->SetGUID(MF_MT_SUBTYPE,MFVideoFormat_RGB32);if(FAILED(result))return result;
        result=reader_->SetCurrentMediaType(first_video,nullptr,rgb.Get());if(FAILED(result))return result;
        return format();
    }
    long read(VideoImage& image)override {
        ComPtr<IMFSample> sample;DWORD flags=0;bool request=false;
        {std::lock_guard lock(state_->mutex);if(FAILED(state_->error))return state_->error;flags=state_->flags;state_->flags=0;sample=std::move(state_->sample);if(!state_->pending){state_->pending=true;request=true;}}
        if(flags&MF_SOURCE_READERF_ENDOFSTREAM)return MF_E_END_OF_STREAM;
        if(flags&MF_SOURCE_READERF_ERROR)return E_FAIL;
        if(flags&MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED){const auto result=format();if(FAILED(result))return result;}
        if(request){const auto result=reader_->ReadSample(first_video,0,nullptr,nullptr,nullptr,nullptr);if(FAILED(result))return result;}
        return sample?camera_sample(sample.Get(),width_,height_,stride_,image):S_FALSE;
    }
};
}
long camera_sample(IMFSample* sample,unsigned width,unsigned height,long stride,VideoImage& image) {
    image={};if(!sample||!bounded(width,height))return E_INVALIDARG;
    ComPtr<IMFMediaBuffer> buffer;auto result=sample->ConvertToContiguousBuffer(&buffer);if(FAILED(result))return result;
    ComPtr<IMF2DBuffer2> surface;
    if(SUCCEEDED(buffer.As(&surface))) {
        BYTE* top=nullptr;BYTE* start=nullptr;LONG pitch=0;DWORD length=0;
        result=surface->Lock2DSize(MF2DBuffer_LockFlags_Read,&top,&pitch,&start,&length);if(FAILED(result))return result;
        try{result=copy_rows(top,pitch,start,length,width,height,image);}catch(...){result=E_OUTOFMEMORY;}
        surface->Unlock2D();return result;
    }
    BYTE* start=nullptr;DWORD length=0;result=buffer->Lock(&start,nullptr,&length);if(FAILED(result))return result;
    const auto offset=stride<0?-std::int64_t(stride)*(height-1):0;
    if(offset<0||offset>=length)result=MF_E_BUFFERTOOSMALL;
    else try{result=copy_rows(start+offset,stride,start,length,width,height,image);}catch(...){result=E_OUTOFMEMORY;}
    buffer->Unlock();return result;
}
std::unique_ptr<VideoCaptureSource> make_windows_camera_source(CameraModuleLoader loader,unsigned fps){return std::make_unique<CameraSource>(loader,fps);}
}
