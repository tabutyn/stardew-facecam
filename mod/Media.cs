using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace FarmerFaceCam;

internal record Frame(byte[] Rgba, long At, uint Sequence, byte[]? Payload = null, byte[]? Views = null, bool Frozen = false)
{
    internal HeadPose Pose { get; init; }
    internal float[]? EyeOffsets { get; init; }

    // Freeze the complete turn, including its view angles, without sending
    // the old payload again or claiming the picture is newly captured.
    internal static Frame? Hold(Frame? last) => last?.Views == null ? null :
        last.Frozen ? last : last with { Frozen = true, Payload = null };

    internal bool Visible(long now, long resetAt = -1, bool remoteHold = false) =>
        At > resetAt && (Frozen || remoteHold || now - At <= Wire.ExpiryMs);
}
internal record Incoming(byte[] Data, uint Sequence, long At);

internal static class Native
{
    private const string Lib = "FaceCamNative";
    internal const int RgbaSize = 128 * 128 * 4;
    internal const int MaxPacket = 32768;
    internal static string Assets { get; private set; } = "";

    internal static string? ModuleName(OSPlatform os,Architecture arch) =>
        os==OSPlatform.Windows && arch==Architecture.X64 ? "FaceCamNative.dll" :
        os==OSPlatform.Linux && arch==Architecture.X64 ? "libFaceCamNative.so" :
        os==OSPlatform.OSX && arch is Architecture.X64 or Architecture.Arm64 ? "libFaceCamNative.dylib" : null;

    internal static void Bind(string directory)
    {
        var os=OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ?
            OSPlatform.OSX : OperatingSystem.IsLinux() ? OSPlatform.Linux : default;
        var file=ModuleName(os,RuntimeInformation.ProcessArchitecture)
            ?? throw new PlatformNotSupportedException("Use x64 Windows/Linux or an Intel or Apple Silicon Mac.");
        var module=NativeLibrary.Load(Path.Combine(directory,file));
        Assets=directory;
        NativeLibrary.SetDllImportResolver(typeof(Native).Assembly,(name, _, _) =>
        {
            if(name==Lib) return module;
            if(name!=SteamVideo.Api || OperatingSystem.IsWindows()) return IntPtr.Zero;
            // Resolve against the game's own Steamworks.NET assembly and
            // platform search paths. Never ship or initialize a second client.
            string steam=OperatingSystem.IsMacOS() ? "libsteam_api.dylib" : "libsteam_api.so";
            var binding=typeof(Steamworks.SteamUser).Assembly;
            if(NativeLibrary.TryLoad(steam,binding,null,out var api)) return api;
            foreach(string? folder in new[]{AppContext.BaseDirectory,Path.GetDirectoryName(binding.Location)})
            {
                if(string.IsNullOrEmpty(folder)) continue;
                foreach(string sub in new[]{"","lib","osx","linux64","../Frameworks"})
                    if(NativeLibrary.TryLoad(Path.GetFullPath(Path.Combine(folder,sub,steam)),out api))return api;
            }
            throw new DllNotFoundException("The game's Steam networking library is unavailable.");
        });
    }

    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Auto)]
    internal static extern IntPtr fc_open_camera(string directory);
    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Auto)]
    internal static extern int fc_prepare(IntPtr session, string directory);
    [DllImport(Lib)] internal static extern int fc_capture(IntPtr session, [Out] byte[]? raw, int capacity);
    [DllImport(Lib)] internal static extern int fc_preview_mesh(IntPtr handle, [Out] byte[] pixels, int capacity);
    [DllImport(Lib)] internal static extern void fc_keyframe(IntPtr session);
    [DllImport(Lib)] internal static extern void fc_close(IntPtr session);
    [DllImport(Lib)] internal static extern int fc_track(IntPtr session,long timestamp,out float yaw);
    [DllImport(Lib)] internal static extern int fc_mask(IntPtr session,[Out] byte[] rgba,[Out] byte[] packet,
        [Out] float[] landmarks,out long timestamp);
    [DllImport(Lib)] internal static extern int fc_render_anchored(IntPtr handle,byte[] rgba,[Out] byte[] sides,
        int capacity,out HeadPose pose,float[]? landmarks,[Out] float[] eyes,int count);
    [DllImport(Lib)] internal static extern IntPtr fc_decoder();
    [DllImport(Lib)] internal static extern void fc_free(IntPtr decoder);
    [DllImport(Lib)] internal static extern int fc_decode(IntPtr decoder, byte[] data, int length, [Out] byte[] rgba);
    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Auto)]
    internal static extern IntPtr fc_profiles(string directory);
    [DllImport(Lib)] internal static extern void fc_release_profiles(IntPtr handle);
}

// Each worker has its own landmark history. Never infer on the draw thread.
internal sealed class ProfileProjector : IDisposable
{
    private readonly IntPtr handle = Native.fc_profiles(Native.Assets);

    internal byte[]? Project(byte[] rgba, out HeadPose pose,out float[] eyes,float[]? landmarks=null)
    {
        eyes=new float[HeadTurn.ViewCount];
        pose=default;
        if (handle == IntPtr.Zero || rgba.Length != Native.RgbaSize) return null;
        // Native rendering writes every pixel of a successful atlas.
        var atlas = GC.AllocateUninitializedArray<byte>(HeadTurn.ViewBytes * HeadTurn.ViewCount);
        int ok=Native.fc_render_anchored(handle,rgba,atlas,atlas.Length,out pose,
            landmarks is {Length:468*3} ? landmarks : null,eyes,eyes.Length);
        return ok!=0 && pose.Valid ? atlas : null;
    }

    internal bool Ready => handle != IntPtr.Zero;

    internal void RenderMesh(PreviewPlane plane)
    {
        var target = plane.WriteBuffer;
        if (Native.fc_preview_mesh(handle, target, target.Length) != 0) plane.Publish();
    }

    public void Dispose() => Native.fc_release_profiles(handle);
}

// Each worker publishes immutable snapshots. Neither native capture nor inference
// can block drawing. Disposing a worker detaches all pending work from the game.
internal sealed class Camera : IDisposable
{
    private static readonly SemaphoreSlim Device = new(1);
    private volatile bool cancelled, prepared;
    internal volatile MenuFrames? Monitor;
    internal readonly long Started = Environment.TickCount64;
    internal long FirstRaw, FirstMesh;
    internal bool Prepared => prepared;
    private volatile Frame? latest;
    private long resetAt = -1;
    internal Frame? Latest
    {
        get
        {
            var value = latest;
            return value?.Visible(Environment.TickCount64, Interlocked.Read(ref resetAt)) == true ? value : null;
        }
    }
    internal void Invalidate()
    {
        Interlocked.Exchange(ref resetAt, Environment.TickCount64);
        latest = null;
    }
    private sealed record Bearing(float Yaw,long At);
    private volatile Bearing? bearing;
    internal float? LiveYaw(long now)
    {
        var fresh=bearing;
        return fresh!=null && fresh.At>Interlocked.Read(ref resetAt) && now-fresh.At<110 ? fresh.Yaw : null;
    }

    // Capture and landmark fitting can keep up with quick turns even
    // while the segmenter is working on an earlier frame.
    private void Track(IntPtr session)
    {
        long last=Environment.TickCount64;
        int timeout = OperatingSystem.IsMacOS() ? 90000 : 20000;
        while (!cancelled)
        {
            var raw = Monitor?.Raw;
            var buffer = raw?.WriteBuffer;
            int state = Native.fc_capture(session, buffer, buffer?.Length ?? 0);
            long now = Environment.TickCount64;
            if (state < 0) { Error = "Camera unavailable"; return; }
            if (state == 0)
            {
                if (now-last > timeout) { Error = "No camera frames received"; return; }
                Thread.Sleep(2);
                continue;
            }
            raw?.Publish();
            Interlocked.CompareExchange(ref FirstRaw, now, 0);
            timeout = 6000;
            last = now;
            if (!prepared || cancelled) continue;
            int result = Native.fc_track(session, now, out float yaw);
            if (result == -1) { Error = "Tracking unavailable"; return; }
            if (result > 0 && float.IsFinite(yaw))
                bearing = new Bearing(MathF.CopySign(Math.Clamp(Math.Abs(yaw)-.04f,0,1.18f),yaw),now);
        }
    }

    internal volatile string? Error;
    internal Camera(string directory)
    {
        Monitor = new MenuFrames();
        _ = Task.Factory.StartNew(() => Run(directory), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Run(string directory)
    {
        Device.Wait();
        IntPtr session = IntPtr.Zero;
        try
        {
            if (cancelled) return;
            session = Native.fc_open_camera(directory);
            if (session == IntPtr.Zero) { Error = "Camera unavailable"; return; }
            var tracking = Task.Factory.StartNew(() => Track(session), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            ProfileProjector? profiles = null;
            Task<bool>? pending = null;
            try
            {
                if (Native.fc_prepare(session, directory) == 0) { Error = "Tracking models unavailable"; return; }
                if (cancelled || tracking.IsCompleted) return;
                profiles = new ProfileProjector();
                if (!profiles.Ready) { Error = "Face mesh unavailable"; return; }
                prepared = true;
                uint sequence = 0;
                var rgba = new byte[Native.RgbaSize];
                var payload = new byte[Native.MaxPacket];
                var samples = new float[468*3];
                var nextSamples = new float[samples.Length];
                // One outstanding projection keeps history ordered without queuing frames.
                while (!cancelled && !tracking.IsCompleted)
                {
                    int count=Native.fc_mask(session,rgba,payload,samples,out long now);
                    if (count == -1) { Error = "Camera unavailable"; return; }
                    if (count == 0) { Thread.Sleep(2); continue; }
                    bool send=true;
                    if (pending != null)
                    {
                        bool projected = pending.GetAwaiter().GetResult();
                        pending = null;
                        if (!projected)
                        {
                            // This VP8 delta may reference the discarded pose.
                            Native.fc_keyframe(session);
                            send=count>2 && (payload[2]&1)==0;
                        }
                    }
                    if (count < 0)
                    {
                        latest = Frame.Hold(latest);
                        continue;
                    }
                    var input = rgba;
                    var packet = send ? payload[..count] : null;
                    var crop=samples;
                    (samples,nextSamples)=(nextSamples,samples);
                    uint number = ++sequence;
                    rgba = new byte[Native.RgbaSize];
                    pending = Task.Run(() =>
                    {
                        var views = profiles.Project(input,out var pose,out var eyes,crop);
                        if (!cancelled && now > Interlocked.Read(ref resetAt))
                        {
                            if (views != null)
                            {
                                if (Monitor?.Mesh is { } mesh) profiles.RenderMesh(mesh);
                                Interlocked.CompareExchange(ref FirstMesh, Environment.TickCount64, 0);
                            }
                            latest = views == null ? Frame.Hold(latest) :
                                new Frame(input,now,number,packet,views) { Pose=pose, EyeOffsets=eyes };
                        }
                        return views != null;
                    });
                }
            }
            finally
            {
                cancelled=true;
                try { tracking.GetAwaiter().GetResult(); }
                finally
                {
                    try { pending?.GetAwaiter().GetResult(); }
                    finally { profiles?.Dispose(); }
                }
            }
        }
        catch (Exception ex) { Error = $"Camera worker unavailable ({ex.GetType().Name})"; }
        finally
        {
            latest = null;
            if (session != IntPtr.Zero) Native.fc_close(session);
            Device.Release();
        }
    }

    public void Dispose() { cancelled = true; Monitor = null; latest = null; }
}

internal sealed class Receiver : IDisposable
{
    private readonly Channel<Incoming> queue = Channel.CreateBounded<Incoming>(
        new BoundedChannelOptions(3) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private volatile bool cancelled;
    internal volatile Frame? Latest;
    internal Receiver() => Task.Run(Decode);
    internal void Push(Incoming frame) => queue.Writer.TryWrite(frame);

    private async Task Decode()
    {
        IntPtr decoder = IntPtr.Zero;
        try
        {
            decoder = Native.fc_decoder();
            if (decoder == IntPtr.Zero) return;
            using var profiles = new ProfileProjector();
            uint? last = null;
            await foreach (var frame in queue.Reader.ReadAllAsync())
            {
                if (cancelled) break;
                if (Environment.TickCount64 - frame.At > Wire.ExpiryMs || frame.Data.Length < 5) continue;
                if (last.HasValue && frame.Sequence <= last) continue;
                if ((frame.Data[2] & 1) != 0 && (last == null || frame.Sequence != last + 1)) continue;
                var rgba = new byte[Native.RgbaSize];
                if (Native.fc_decode(decoder, frame.Data, frame.Data.Length, rgba) == 0) { last = null; continue; }
                last = frame.Sequence;
                var views=profiles.Project(rgba,out var pose,out var eyes);
                Latest = new Frame(rgba, frame.At, frame.Sequence, Views: views) {Pose=pose,EyeOffsets=eyes};
            }
        }
        catch (Exception) { Latest = null; }
        finally { if (decoder != IntPtr.Zero) Native.fc_free(decoder); }
    }

    public void Dispose() { cancelled = true; Latest = null; queue.Writer.TryComplete(); }
}
