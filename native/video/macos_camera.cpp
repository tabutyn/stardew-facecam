#include "capture.hpp"
#include <cerrno>
#include <cstring>
#include <fcntl.h>
#include <spawn.h>
#include <poll.h>
#include <chrono>
#include <sys/socket.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>
#include <cstdlib>
#include <crt_externs.h>

namespace superseller {
namespace {
// LaunchServices gives camera permission to the helper app without
// modifying the game bundle. The local channel lasts only while Camera is enabled.
class MacCamera final : public VideoCaptureSource {
    std::string app,folder,path;
    int listener=-1,peer=-1;
    pid_t opener=-1;
    std::uint32_t header[2]{};
    size_t received=0;
    VideoImage pending;
public:
    explicit MacCamera(const std::filesystem::path& assets):app((assets/"FaceCamCamera.app").string()){}
    ~MacCamera() override {
        if(peer>=0)::close(peer);
        if(listener>=0)::close(listener);
        if(!path.empty())unlink(path.c_str());
        if(!folder.empty())rmdir(folder.c_str());
        if(opener>0)while(waitpid(opener,nullptr,0)<0 && errno==EINTR){}
    }
    long open()override {
        char pattern[]="/tmp/facecam.XXXXXXXX";
        if(!mkdtemp(pattern))return -1;
        folder=pattern;path=folder+"/camera";
        sockaddr_un addr{};addr.sun_family=AF_UNIX;addr.sun_len=sizeof(addr);
        if(path.size()>=sizeof(addr.sun_path))return -1;
        std::memcpy(addr.sun_path,path.c_str(),path.size()+1);
        listener=socket(AF_UNIX,SOCK_STREAM,0);
        if(listener<0 || fcntl(listener,F_SETFD,FD_CLOEXEC)<0 ||
            fcntl(listener,F_SETFL,O_NONBLOCK)<0 || bind(listener,(sockaddr*)&addr,sizeof(addr))<0 ||
            listen(listener,1)<0)return -1;
        const char* args[]={"/usr/bin/open","-n","-g",app.c_str(),"--args",path.c_str(),nullptr};
        if(posix_spawn(&opener,args[0],nullptr,nullptr,const_cast<char**>(args),*_NSGetEnviron())!=0)return -1;
        return 0;
    }
    long read(VideoImage& out)override {
        if(opener>0) {
            int status=0;
            if(waitpid(opener,&status,WNOHANG)==opener) {
                opener=-1;
                if(!WIFEXITED(status) || WEXITSTATUS(status)!=0)return -1;
            }
        }
        if(peer<0) {
            peer=accept(listener,nullptr,nullptr);
            if(peer<0)return errno==EAGAIN || errno==EINTR ? 1:-1;
            uid_t uid;gid_t gid;
            if(getpeereid(peer,&uid,&gid)!=0 || uid!=geteuid() ||
                fcntl(peer,F_SETFD,FD_CLOEXEC)<0 || fcntl(peer,F_SETFL,O_NONBLOCK)<0)return -1;
            ::close(listener);listener=-1;
            unlink(path.c_str());
        }
        // A frame spans many small Unix socket buffers. Waiting for the next
        // chunk here avoids a full capture-loop sleep per buffer. Bound the
        // time in read() so the worker can still see a stop request promptly.
        const auto deadline=std::chrono::steady_clock::now()+std::chrono::milliseconds(20);
        for(;;) {
            bool prefix=received<sizeof header;
            void* target=prefix ? (void*)((unsigned char*)header+received) :
                (void*)(pending.bgra.data()+(received-sizeof header));
            size_t left=sizeof header+(prefix?0:pending.bgra.size())-received;
            auto count=recv(peer,target,left,0);
            if(count<0 && errno==EINTR)return 1;
            if(count<0 && (errno==EAGAIN || errno==EWOULDBLOCK)) {
                if(!received || std::chrono::steady_clock::now()>=deadline)return 1;
                pollfd fd{peer,POLLIN,0};
                int ready=poll(&fd,1,4);
                if(ready>0)continue;
                return ready==0 || errno==EINTR ? 1:-1;
            }
            if(count<=0)return -1;
            received+=size_t(count);
            if(received==sizeof header) {
                auto w=header[0],h=header[1];
                if(w<2 || h<2 || w>1920 || h>1080)return -1;
                pending={w,h,std::vector<std::byte>(size_t(w)*h*4)};
            } else if(received==sizeof header+pending.bgra.size()) {
                received=0;out=std::move(pending);return 0;
            }
        }
    }
};
}
std::unique_ptr<VideoCaptureSource> make_camera_source(const std::filesystem::path& assets,unsigned) {
    return std::make_unique<MacCamera>(assets);
}
}
