#include "capture.hpp"
#ifdef _WIN32
#include "windows_camera_source.hpp"
#include <windows.h>
#include <objbase.h>
#endif
#include <atomic>
#include <algorithm>
#include <condition_variable>
#include <mutex>
#include <thread>
namespace superseller {
struct Camera::Impl {
    Factory factory;mutable std::mutex mutex;std::condition_variable_any wake;
    CameraStatus state;std::optional<VideoImage> frame;std::thread worker;std::atomic_bool stopping{false};std::chrono::steady_clock::time_point due{};
    const unsigned fps;
    const std::chrono::microseconds interval;
    Impl(Factory value,unsigned target):factory(std::move(value)),fps(std::clamp(target,1u,30u)),interval((1000000+fps/2)/fps){}
    void stop(){if(worker.joinable()){stopping=true;wake.notify_all();worker.join();}std::lock_guard lock(mutex);frame.reset();state.pending=state.enabled=false;}
    void run() noexcept {
#ifdef _WIN32
        const auto com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);long result=com;
        if(SUCCEEDED(com))
#else
        long result=0;
        constexpr long E_FAIL=-1, E_UNEXPECTED=-2;
#endif
        try {
#ifdef _WIN32
            auto source=factory?factory():make_windows_camera_source(&LoadLibraryExW,fps);
#else
            auto source=factory ? factory() : nullptr;
#endif
            result=source?source->open():E_FAIL;
            if(result>=0&&!stopping) {
                {std::lock_guard lock(mutex);state.pending=false;state.enabled=true;}
                while(!stopping) {
                    VideoImage image;result=source->read(image);if(result<0)break;
                    if(result==0) {
                        if(!image.valid()){result=E_UNEXPECTED;break;}
                        std::lock_guard lock(mutex);if(stopping)break;
                        ++state.captured;
                        if(frame)++state.dropped;frame=std::move(image);
                    }
                    std::unique_lock lock(mutex);wake.wait_for(lock,std::chrono::milliseconds(3),[this]{return stopping.load();});
                }
            }
            source.reset();
        }catch(...){result=E_FAIL;}
#ifdef _WIN32
        if(SUCCEEDED(com))CoUninitialize();
#endif
        std::lock_guard lock(mutex);frame.reset();state.enabled=state.pending=false;state.error=result<0?result:0;
    }
};
Camera::Camera(Factory factory,unsigned target_fps):impl_(std::make_unique<Impl>(std::move(factory),target_fps)){}
Camera::~Camera(){impl_->stop();}
void Camera::start() {
    {std::lock_guard lock(impl_->mutex);if(impl_->state.enabled||impl_->state.pending)return;}
    impl_->stop();{std::lock_guard lock(impl_->mutex);impl_->state={true,false};impl_->due={};}
    try{impl_->stopping=false;impl_->worker=std::thread([this]{impl_->run();});}catch(...){std::lock_guard lock(impl_->mutex);impl_->state={false,false,-1};}
}
void Camera::stop(){impl_->stop();}
CameraStatus Camera::status()const{std::lock_guard lock(impl_->mutex);return impl_->state;}
std::optional<VideoImage> Camera::take(){
    std::lock_guard lock(impl_->mutex);const auto now=std::chrono::steady_clock::now();if(!impl_->frame||now<impl_->due)return {};
    // Retain early arrivals until the next deadline so a callback just
    // before the pacing boundary doesn't halve the effective rate.
    const auto interval=impl_->interval;impl_->due+=interval;if(impl_->due<=now)impl_->due=now+interval;
    auto result=std::move(impl_->frame);impl_->frame.reset();return result;
}
}
