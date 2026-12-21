#include "capture.hpp"
#include "windows_camera_source.hpp"
#include "synthetic_video.hpp"
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <wrl/client.h>
#include <atomic>
#include <chrono>
#include <iostream>
#include <stdexcept>
#include <thread>
using namespace superseller;
using namespace std::chrono_literals;
using Microsoft::WRL::ComPtr;
void require(bool value,const char* why){if(!value)throw std::runtime_error(why);}
void check(HRESULT value,const char* why){if(FAILED(value))throw std::runtime_error(std::string(why)+": "+std::to_string(value));}
template<class F>void until(F ready,const char* why){const auto deadline=std::chrono::steady_clock::now()+3s;while(!ready()){if(std::chrono::steady_clock::now()>deadline)throw std::runtime_error(why);std::this_thread::sleep_for(5ms);}}
void buffers() {
    check(CoInitializeEx(nullptr,COINIT_MULTITHREADED),"COM");check(MFStartup(MF_VERSION),"MFStartup");
    const auto expected=test::video(4,3);
    for(const bool bottom:{false,true})for(const bool surface:{false,true}) {
        ComPtr<IMFMediaBuffer> buffer;BYTE* top=nullptr;LONG pitch=bottom?-24:24;
        ComPtr<IMF2DBuffer> pixels;
        if(surface){check(MFCreate2DMediaBuffer(4,3,MFVideoFormat_RGB32.Data1,bottom,&buffer),"2D RGB32 buffer");check(buffer.As(&pixels),"2D interface");check(pixels->Lock2D(&top,&pitch),"Lock2D");}
        else {check(MFCreateMemoryBuffer(72,&buffer),"Memory RGB32 buffer");check(buffer->SetCurrentLength(72),"Buffer length");check(buffer->Lock(&top,nullptr,nullptr),"Buffer lock");if(bottom)top+=48;}
        for(unsigned y=0;y<3;++y){std::memcpy(top+std::ptrdiff_t(y)*pitch,expected.bgra.data()+y*16,16);for(unsigned x=0;x<4;++x)top[std::ptrdiff_t(y)*pitch+x*4+3]=0;}
        if(surface)check(pixels->Unlock2D(),"Unlock2D");else check(buffer->Unlock(),"Unlock");
        ComPtr<IMFSample> sample;check(MFCreateSample(&sample),"Sample");check(sample->AddBuffer(buffer.Get()),"Add buffer");VideoImage image;
        check(camera_sample(sample.Get(),4,3,pitch,image),"Copy top-down or bottom-up frame");require(image.bgra==expected.bgra,"Stride, padding, row order and alpha correct");
        require(FAILED(camera_sample(sample.Get(),1921,3,pitch,image)),"Oversized dimensions rejected");
        if(!surface){require(FAILED(camera_sample(sample.Get(),4,3,8,image)),"Short stride rejected");require(FAILED(camera_sample(sample.Get(),4,3,std::numeric_limits<LONG>::min(),image)),"Stride arithmetic bounded");check(buffer->SetCurrentLength(16),"Truncate fixture");require(FAILED(camera_sample(sample.Get(),4,3,pitch,image)),"Short buffer rejected");}
    }
    VideoImage image;require(FAILED(camera_sample(nullptr,4,3,16,image)),"Missing sample rejected");
    check(MFShutdown(),"MFShutdown");CoUninitialize();
}
struct Counters {std::atomic<int> opened=0,alive=0,reads=0;std::atomic<bool> owner=false;};
const wchar_t* missing_module=nullptr;bool missing_export=false;unsigned loads=0;
HMODULE WINAPI optional_module(LPCWSTR name,HANDLE file,DWORD flags) {
    ++loads;require(file==nullptr&&flags==LOAD_LIBRARY_SEARCH_SYSTEM32,"Camera DLL search restricted to System32");
    if(std::wcscmp(name,missing_module)==0)return missing_export?LoadLibraryExW(L"kernel32.dll",nullptr,flags):nullptr;
    return LoadLibraryExW(name,file,flags);
}
void optional_media() {
    for(const auto module:{L"mfplat.dll",L"mf.dll",L"mfreadwrite.dll"})for(const bool missing:{false,true}) {
        missing_module=module;missing_export=missing;loads=0;
        auto source=make_windows_camera_source(optional_module);
        require(loads==0,"No optional DLL loading before camera opt-in");
        require(source->open()==HRESULT_FROM_WIN32(missing?ERROR_PROC_NOT_FOUND:ERROR_MOD_NOT_FOUND),"Missing camera DLL/export fails gracefully before opening a physical device");
    }
}
class FakeCamera final:public VideoCaptureSource {
    std::shared_ptr<Counters> counters_;int mode_;DWORD parent_;
public:
    FakeCamera(std::shared_ptr<Counters> c,int mode,DWORD parent):counters_(std::move(c)),mode_(mode),parent_(parent){++counters_->alive;}
    ~FakeCamera()override{--counters_->alive;}
    long open()override{++counters_->opened;counters_->owner=GetCurrentThreadId()!=parent_;return mode_==1?E_ACCESSDENIED:S_OK;}
    long read(VideoImage& image)override {++counters_->reads;if(mode_==2)return E_FAIL;if(mode_==3){image={4,3,{}};return S_OK;}if(mode_==4)return S_FALSE;image=test::video(128,128);return S_OK;}
};
int main()try {
    buffers();optional_media();const auto caller=GetCurrentThreadId();
    {auto inert=make_windows_camera_source();require(bool(inert),"Production source construction stays inert");}
    for(int mode=0;mode<=4;++mode) {
        auto counters=std::make_shared<Counters>();Camera camera([=]{return std::make_unique<FakeCamera>(counters,mode,caller);});
        require(!camera.status().enabled&&!camera.take()&&counters->opened==0,"No camera activation before opt-in");camera.start();
        until([&]{return !camera.status().pending;},"Camera permission completes");
        if(mode>=1&&mode<=3){until([&]{return camera.status().error!=0;},"Capture failure reported");require(!camera.status().enabled&&!camera.take(),"Failed camera exposes no frames");}
        else {
            camera.start();require(counters->opened==1,"Duplicate opt-in does not reopen camera");
            if(mode==0){until([&]{return camera.status().captured>=20;},"Synthetic capture active");const auto frame=camera.take();require(frame&&frame->valid()&&camera.status().dropped>0,"Capture queue retains one newest frame and throttles to 15fps");}
        }
        camera.stop();require(!camera.status().enabled&&!camera.status().pending&&!camera.take()&&counters->alive==0&&counters->owner,"Stop releases source on worker and clears frames");
        for(int i=0;i<8;++i){camera.start();until([&]{return !camera.status().pending;},"Repeated camera start");camera.stop();}require(counters->alive==0,"Repeated start/stop leaks no sources");
    }
    std::cout<<"Camera: real MF buffer conversion, negative/padded stride, bounds, opt-in/denial, async pending, frame throttling and cleanup passed; no physical device opened\n";
}catch(const std::exception& error){std::cerr<<error.what()<<'\n';return 1;}
