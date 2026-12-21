// AVFoundation runs as its own application so the game needs no plist edits.
#import <AppKit/AppKit.h>
#import <AVFoundation/AVFoundation.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>
#include <errno.h>
#include <signal.h>
#include <string.h>
#include <stdlib.h>

static int channel;
static AVCaptureSession *capture;
static void sendAll(const void *data,size_t size) {
    const uint8_t *bytes=data;
    while(size) {
        ssize_t n=send(channel,bytes,size,0);
        if(n<0 && errno==EINTR)continue;
        if(n<=0)_exit(0);
        bytes+=n;size-=n;
    }
}
@interface FaceCamSink : NSObject <AVCaptureVideoDataOutputSampleBufferDelegate>
@end
@implementation FaceCamSink
- (void)captureOutput:(AVCaptureOutput *)output didOutputSampleBuffer:(CMSampleBufferRef)sample
       fromConnection:(AVCaptureConnection *)connection {
    CVPixelBufferRef p=CMSampleBufferGetImageBuffer(sample);
    if(!p || CVPixelBufferGetPixelFormatType(p)!=kCVPixelFormatType_32BGRA ||
        CVPixelBufferLockBaseAddress(p,kCVPixelBufferLock_ReadOnly)!=0)return;
    size_t w=CVPixelBufferGetWidth(p),h=CVPixelBufferGetHeight(p);
    size_t stride=CVPixelBufferGetBytesPerRow(p);
    const uint8_t *base=CVPixelBufferGetBaseAddress(p);
    if(base && w>=2 && w<=1920 && h>=2 && h<=1080 && stride>=w*4) {
        uint32_t header[2]={(uint32_t)w,(uint32_t)h};
        sendAll(header,sizeof header);
        if(stride==w*4)sendAll(base,stride*h);
        else for(size_t y=0;y<h;y++)sendAll(base+y*stride,w*4);
    }
    CVPixelBufferUnlockBaseAddress(p,kCVPixelBufferLock_ReadOnly);
}
@end
static FaceCamSink *sink;
static void startCapture(void) {
    @autoreleasepool {
        AVCaptureDevice *device=[AVCaptureDevice defaultDeviceWithMediaType:AVMediaTypeVideo];
        if(!device)_exit(2);
        AVCaptureDeviceInput *input=[AVCaptureDeviceInput deviceInputWithDevice:device error:NULL];
        capture=[AVCaptureSession new];
        if(!input || ![capture canAddInput:input])_exit(3);
        [capture addInput:input];
        if([capture canSetSessionPreset:AVCaptureSessionPreset640x480])
            capture.sessionPreset=AVCaptureSessionPreset640x480;
        AVCaptureVideoDataOutput *output=[AVCaptureVideoDataOutput new];
        output.videoSettings=@{(__bridge id)kCVPixelBufferPixelFormatTypeKey:@(kCVPixelFormatType_32BGRA)};
        output.alwaysDiscardsLateVideoFrames=YES;
        sink=[FaceCamSink new];
        [output setSampleBufferDelegate:sink queue:dispatch_queue_create("facecam.video",DISPATCH_QUEUE_SERIAL)];
        if(![capture canAddOutput:output])_exit(4);
        [capture addOutput:output];
        AVCaptureConnection *c=[output connectionWithMediaType:AVMediaTypeVideo];
        if(c.isVideoMirroringSupported) {
            c.automaticallyAdjustsVideoMirroring=NO;
            c.videoMirrored=NO;
        }
        [capture startRunning];
    }
}
int main(int argc,char **argv) {
    @autoreleasepool {
        if(argc!=2 || strncmp(argv[1],"/tmp/facecam.",13)!=0)return 1;
        struct sockaddr_un addr={0};
        addr.sun_family=AF_UNIX;addr.sun_len=sizeof addr;
        if(strlen(argv[1])>=sizeof addr.sun_path)return 1;
        strcpy(addr.sun_path,argv[1]);
        signal(SIGPIPE,SIG_IGN);
        channel=socket(AF_UNIX,SOCK_STREAM,0);
        uid_t uid;gid_t gid;
        if(channel<0 || connect(channel,(struct sockaddr*)&addr,sizeof addr)!=0 ||
           getpeereid(channel,&uid,&gid)!=0 || uid!=geteuid())return 1;
        // Exit even if permission is pending or the camera stops delivering.
        dispatch_async(dispatch_get_global_queue(0,0),^{
            char byte;
            while(recv(channel,&byte,1,0)<0 && errno==EINTR){}
            _exit(0);
        });
        NSApplication *app=[NSApplication sharedApplication];
        [AVCaptureDevice requestAccessForMediaType:AVMediaTypeVideo completionHandler:^(BOOL allowed){
            if(!allowed)_exit(5);
            dispatch_async(dispatch_get_global_queue(0,0),^{startCapture();});
        }];
        [app run];
    }
    return 0;
}
