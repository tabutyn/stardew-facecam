using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FarmerFaceCam;

// One timeline per farmer, independent of camera and network cadence.
internal sealed class TurnMotion
{
    private float from, target, duration;
    private long start;
    private int direction = -1;
    internal float Angle { get; private set; }

    // One unit is a quarter turn. The two equivalent rear endpoints
    // (+2 and -2) let a turn go through the back without crossing front.
    internal float Advance(int facing, long now)
    {
        float next = facing switch { 0 => 2, 1 => 1, 3 => -1, _ => 0 };
        if (direction < 0)
        {
            direction = facing;
            start = now;
            return Angle = from = target = next;
        }
        float t = duration == 0 ? 1 : Math.Clamp((now - start) / duration, 0, 1);
        float ease = .55f * t + .45f * t * t * (3 - 2 * t);
        float raw = t == 1 ? target : from + (target - from) * ease;
        Angle = raw > 2 ? raw-4 : raw < -2 ? raw+4 : raw;
        if (facing != direction)
        {
            direction = facing;
            from = Angle;
            start = now;
            if (next-from > 2) next-=4;
            if (next-from < -2) next+=4;
            target = next;
            duration = Math.Min(315, 195 * Math.Abs(target - from));
        }
        return Angle;
    }
}

// Native pose and atlas are one snapshot. Radians, in image coordinates.
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct HeadPose(float Yaw,float Pitch,float Roll)
{
    internal bool Valid => Math.Abs(Yaw)<=1.2f && Pitch is >=-.58f and <=.4f && Math.Abs(Roll)<=.75f;
}

// Interpolate tilt and turn at game cadence. The front nod is already
// projected in the atlas, so its forehead offset uses that exact pitch.
internal sealed class HeadOrientation
{
    private long previous=-1;
    private float yaw,roll,pitch;
    internal float Inclination { get; private set; }
    internal float Angle { get; private set; }
    internal float Rotation { get; private set; }
    internal float SeatY { get; private set; }

    // Sample the same pair of projected views as ComposeFace. Values
    // are displacements from the canonical, level eye line in face texels.
    internal static float Eyes(float[] rows,float angle)
    {
        float view=HeadTurn.ViewIndex(angle);
        int a=(int)view, b=Math.Min(a+1,HeadTurn.ViewCount-1);
        return MathHelper.Lerp(rows[a],rows[b],view-a);
    }

    internal void AnchorEyes(float[]? rows,float[]? prior,float weight)
    {
        if(rows is not {Length:HeadTurn.ViewCount}) return;
        float eye=Eyes(rows,Angle);
        if(prior is {Length:HeadTurn.ViewCount} && weight<1)
            eye=MathHelper.Lerp(Eyes(prior,Angle),eye,weight);
        SeatY=eye*Math.Clamp(2-Math.Abs(Angle),0,1);
    }

    // Rotate the head's local up vector with the farmer. Its projection
    // gives in-plane tilt, and its depth selects crown versus underside.
    // The native face mesh uses the same inclination for each view.
    internal static (float Rotation,float Inclination) Project(float angle,float pitch,float roll)
    {
        float theta=angle*MathF.PI/2, c=MathF.Cos(theta), s=MathF.Sin(theta);
        float right=MathF.Sin(roll)*MathF.Cos(pitch), forward=MathF.Sin(pitch);
        float up=MathF.Cos(roll)*MathF.Cos(pitch);
        float rotation=MathF.Atan2(right*c+forward*s,up);
        float depth=forward*c-right*s;
        return (rotation,MathF.Asin(Math.Clamp(depth,-1,1)));
    }

    internal void Advance(float body,HeadPose target,long now)
    {
        float blend=previous<0 ? 1 : 1-MathF.Exp(-Math.Max(0,now-previous)/32f);
        previous=now;
        float Ease(float current,float next) =>
            Math.Abs(next-current)<.0005f ? next : current+(next-current)*blend;
        // Retain jitter damping while still, but let a quick reversal
        // reach the next displayed frame without another full filter lag.
        float delta=Math.Abs(target.Yaw-yaw);
        if(delta>.08f)
        {
            // Keep medium turns readable even after one long game frame.
            // A full shake can still reverse in a single camera interval.
            float follow=1-MathF.Pow(1-blend,Math.Clamp(delta*8,1,4));
            if(delta<.45f && blend<.98f) follow=Math.Min(follow,.85f);
            yaw=MathHelper.Lerp(yaw,target.Yaw,follow);
        }
        else yaw=Ease(yaw,target.Yaw);
        roll=Ease(roll,target.Roll);
        pitch=Ease(pitch,target.Pitch);
        // At the back, looking right goes from +2 toward +1. Use the
        // body heading (before webcam yaw) so crossing the rear seam
        // cannot switch the sign of the very movement driving the turn.
        float rear=Math.Clamp(Math.Abs(body)-1,0,1);
        rear=rear*rear*(3-2*rear);
        float turn=body+MathHelper.Lerp(yaw/(78f*MathF.PI/180f),-yaw/MathHelper.PiOver2,rear);
        Angle=turn>2 ? turn-4 : turn< -2 ? turn+4 : turn;
        // Keep sideways lean one-to-one in screen space from behind.
        // The nod still follows the neck as the head turns toward profile.
        float projected=Project(Angle,pitch,roll).Rotation;
        Rotation=rear==0 ? projected : MathHelper.Lerp(projected,roll+Project(Angle,pitch,0).Rotation,rear);
        // Spread upward nods over the extended tracking range without
        // changing the sensitivity of a sideways lean in either profile.
        float spritePitch=pitch<0 ? pitch*(PoseAtlas.PitchLimit/.56f) : pitch;
        Inclination=Project(Angle,spritePitch,roll).Inclination;
        // Match the unsmoothed tilt baked into the current webcam frame.
        // Fade the forehead adjustment as the pixel rear takes over.
        float nod=Math.Clamp(Project(Angle,target.Pitch,target.Roll).Inclination,-.56f,.38f);
        float rearFade=Math.Clamp(2-Math.Abs(Angle),0,1);
        SeatY=rearFade*.8625f*(51*(1-MathF.Cos(nod))+18*MathF.Cos(Angle*78f*MathF.PI/180f)*MathF.Sin(nod));
    }
}

// Keep the last texture only while easing out of a tracking gap.
// Sample both atlases at the current farmer angle, so walking or turning
// during a freeze never blends two different directions.
internal sealed class Reacquisition
{
    internal byte[]? Held { get; private set; }
    private long start;
    private int duration;
    private HeadPose from;
    internal void Begin(byte[] previous,HeadPose pose,long now,long gap)
    {
        if (Held!=null || previous.Length==0) return;
        Held=previous;
        from=pose;
        start=now;
        duration=(int)Math.Clamp(gap/2,85,180);
    }

    internal float Advance(long now,HeadPose target,out HeadPose pose)
    {
        if (Held==null || now-start>=duration) {
            Held=null;
            pose=target;
            return 1;
        }
        float t=Math.Clamp((now-start)/(float)duration,0,1);
        t=t*t*(3-2*t);
        pose=new(MathHelper.Lerp(from.Yaw,target.Yaw,t),MathHelper.Lerp(from.Pitch,target.Pitch,t),
            MathHelper.Lerp(from.Roll,target.Roll,t));
        return t;
    }

    // Align the eye/nose region during a large nod before crossfading.
    // Reduce the shift toward the collar so that the neck stays planted.
    internal void Blend(Color[] held,Color[] live,float t,float angle,HeadPose next)
    {
        float Depth(HeadPose p)=>HeadOrientation.Project(angle,p.Pitch,p.Roll).Inclination;
        float shift=Math.Clamp(30*(Depth(next)-Depth(from)),-20,20);
        const int w=HeadTurn.Size,h=HeadTurn.CanvasHeight;
        // Read the live rows in the direction that avoids overwriting
        // samples required by subsequent rows.
        for(int k=0;k<h;k++)
        {
            int y=shift>=0?k:h-1-k;
            float move=shift*Math.Clamp((w-y)/50f,0,1);
            int a=Math.Clamp((int)MathF.Round(y-move*t),0,h-1)*w;
            int b=Math.Clamp((int)MathF.Round(y+move*(1-t)),0,h-1)*w;
            for(int x=0;x<w;x++)
                live[y*w+x]=Color.Lerp(held[a+x],live[b+x],t);
        }
    }
}

internal sealed class HeadTurn : IDisposable
{
    internal const int Steps = 12, Center = Steps + 6, ViewCount = 2 * Center + 1, Edge = 100;
    internal const int Headroom = 18, JawRoom = 20, ViewHeight = Edge + Headroom + JawRoom;
    internal const int ViewBytes = Edge * ViewHeight * 4;
    // Enlarge the projected face independently of the sprite, hair and hat.
    // Size remains the neck pivot. Only the moving jaw uses the lower rows.
    internal const int SpritePixel = 10, Size = 12 * SpritePixel, CanvasHeight = Size + JawRoom;
    internal const int FaceTop = Size - Edge - 1, ViewTop = FaceTop - Headroom;
    internal static int FaceLeft(int view) => (Size - Edge)/2 + (view - Center)/2;
    internal readonly TurnMotion Motion = new();
    internal readonly HeadOrientation Orientation = new();
    internal readonly DirectionalLayer Hat = new(hair:false), Hair = new(hair:true);
    public void Dispose()
    {
        Hair.Dispose();
        Hat.Dispose();
    }
    private HeadPose target;
    private readonly Reacquisition recovery=new();
    private Color[]? heldOutput;
    internal float? LiveYaw;
    internal float[]? EyeOffsets;
    private float[]? heldEyes;
    internal void Resume(long now,long gap)
    {
        if(recovery.Held==null) heldEyes=EyeOffsets;
        recovery.Begin(views,target with { Yaw=LiveYaw??target.Yaw },now,gap);
    }
    internal bool Active;
    private readonly Color[] output = new Color[Size * CanvasHeight];
    private readonly FacePalette palette = new();
    private readonly Color[] rearBase = new Color[144], rear = new Color[144];
    private Texture2D? source;
    private int complexion;
    private bool dirty, failed;
    private float lastAngle;
    private byte[] views = Array.Empty<byte>();

    internal void SetViews(byte[] data,HeadPose pose)
    {
        target=pose.Valid ? pose : default;
        if (ReferenceEquals(views,data)) return;
        views = data;
        palette.Update(data);
        dirty = true;
    }

    // Extract just the rear head from Stardew's recolored body sheet.
    // The animation-specific neck position is applied at draw time. Read
    // the sprite once per appearance, never read back the webcam texture.
    internal bool Prepare(Texture2D body, Texture2D head, int skin, int facing, long now)
    {
        var current=target with { Yaw=LiveYaw??target.Yaw };
        bool recovering=recovery.Held!=null;
        float weight=recovery.Advance(now,current,out var pose);
        Orientation.Advance(Motion.Advance(facing,now),pose,now);
        Orientation.AnchorEyes(EyeOffsets,heldEyes,weight);
        if(recovery.Held==null) heldEyes=null;
        float angle=Orientation.Angle;
        if (views.Length != ViewCount * ViewBytes) return false;
        if (source != body || complexion != skin)
        {
            source = body;
            complexion = skin;
            failed = true;
            if (body.Width < 16 || body.Height < 80 || body.Format != SurfaceFormat.Color) return false;
            try
            {
                Color[] sheet = new Color[16 * 80];
                body.GetData(0, new Rectangle(0, 0, 16, 80), sheet, 0, sheet.Length);
                BuildRear(sheet,rearBase);
                failed = rearBase[6*12+6].A == 0;
                dirty = true;
            }
            catch (Exception) { return false; }
        }
        if (failed) return false;
        if (!recovering && !dirty && angle == lastAngle) return true;
        if (dirty) FacePalette.Shade(rearBase,rear,palette.Center);
        Color tone=Color.Lerp(palette.Center,angle<0 ? palette.Left : palette.Right,Math.Min(1,Math.Abs(angle)));
        if(tone.A==0) tone=rearBase[6*12+6];
        Compose(views,tone,angle,output,rear);
        if(recovery.Held is { } held)
        {
            heldOutput??=new Color[output.Length];
            Compose(held,tone,angle,heldOutput,rear);
            recovery.Blend(heldOutput,output,weight,angle,current);
        }
        else if(recovering && heldOutput!=null) Array.Clear(heldOutput);
        head.SetData(output);
        lastAngle = angle;
        dirty = false;
        return true;
    }

    internal static void BuildRear(Color[] sheet, Color[] tile)
    {
        // The idle back sprite begins at row 64. Row 14 is the top of the
        // shoulders. Expand only the skull, tapering to a two-pixel nape.
        for (int y=0;y<11;y++)
            Array.Copy(sheet,(67+y)*16+2,tile,y*12,12);
        for (int x=0;x<12;x++)
            tile[11*12+x] = x is 5 or 6 ? tile[10*12+x] : Color.Transparent;
    }

    internal static void Compose(byte[] views, Color tone, float angle, Color[] output, Color[] rear)
    {
        float depth = Math.Clamp(Math.Abs(angle)-1,0,1);
        if (depth < 1) ComposeFace(views,tone,angle,output);
        if (depth > 0) CoverWithRear(rear,angle,depth,output);
    }

    internal static float ViewIndex(float angle) =>
        Center + Math.Clamp(angle,-1,1)*Steps + Math.Sign(angle)*Math.Clamp(Math.Abs(angle)-1,0,1)*(Center-Steps);

    private static void ComposeFace(byte[] views, Color tone, float angle, Color[] output)
    {
        float pose=ViewIndex(angle);
        int a = (int)pose, b = Math.Min(a + 1, ViewCount - 1);
        float blend = pose-a;
        int leftA = FaceLeft(a), leftB = FaceLeft(b);
        Span<int> first = stackalloc int[CanvasHeight];
        Span<int> last = stackalloc int[CanvasHeight];
        Span<int> bottom = stackalloc int[Size];
        bottom.Fill(Size);
        Array.Clear(output);

        // A small rounded backing joins the temples to the nape.
        // It stays inside the live cheeks and recedes on the nose side, so
        // the projected forehead, ears, lips and chin define the silhouette.
        float side = Math.Clamp(angle,-1,1);
        // The chin projects forward of the neck in profile. Track its
        // underside by column so horizontal fill can't flatten the jaw.
        int floor=Size-(int)MathF.Round(24*Math.Clamp((Math.Abs(side)-.4f)/.6f,0,1));
        for (int x=0;x<Size;x++)
            if ((x+.5f-Size*.5f)*Math.Sign(side)>10) bottom[x]=floor;
        for (int y=0; y<CanvasHeight; y++)
        {
            int lo=Size, hi=-1;
            if (y<Size && y>=42)
            {
                float crown=Math.Clamp((58-y)/44f,0,1);
                float radius=MathF.Sqrt(1-crown*crown);
                float jaw=Math.Clamp((y-70)/42f,0,1);
                float taper=1-jaw*jaw*(3-2*jaw);
                float mid=(10+18*taper)*radius;
                float shift=12*side*taper*radius;
                lo=(int)MathF.Round(Size*.5f-mid-shift);
                hi=(int)MathF.Round(Size*.5f+mid-shift)-1;
            }
            int scan=(y-ViewTop)*Edge;
            if ((uint)(y-ViewTop)<ViewHeight)
            {
                for (int x=Math.Min(leftA,leftB); x<Math.Max(leftA,leftB)+Edge; x++)
                {
                    int u=x-leftA, v=x-leftB;
                    int p=a*ViewBytes+4*(scan+Math.Clamp(u,0,Edge-1));
                    int q=b*ViewBytes+4*(scan+Math.Clamp(v,0,Edge-1));
                    float wa=(uint)u<Edge ? 1-blend : 0, wb=(uint)v<Edge ? blend : 0;
                    int Channel(int c) => (int)(.5f+views[p+c]*wa+views[q+c]*wb);
                    int alpha=Channel(3);
                    if (alpha==0) continue;
                    var sample=new Color(Channel(0),Channel(1),Channel(2),alpha);
                    output[y*Size+x]=sample;
                    if (alpha<96) continue;
                    int margin=y<42 ? 1 : 2;
                    lo=Math.Min(lo,x-margin);
                    hi=Math.Max(hi,x+margin);
                    bottom[x]=Math.Max(bottom[x],y+2);
                }
            }
            first[y]=Math.Max(0,lo);
            last[y]=Math.Min(Size-1,hi);
        }
        FrameFace(tone,output,first,last,bottom);
    }

    private static void FrameFace(Color tone, Color[] output, ReadOnlySpan<int> first,
        ReadOnlySpan<int> last, ReadOnlySpan<int> bottom)
    {
        // The one-texel outside contour includes horizontal lips and the
        // underside of the chin. Leave the collar open against the body.
        for (int y=0;y<CanvasHeight;y++)
        {
            int row=y*Size, lo=first[y], hi=last[y];
            if (lo>hi) { Array.Clear(output,row,Size); continue; }
            Array.Clear(output,row,lo);
            Array.Clear(output,row+hi+1,Size-hi-1);
            int up=Math.Max(y-1,0), down=Math.Min(y+1,CanvasHeight-1);
            if (y==Size-1 && first[down]>last[down]) down=y;
            int innerLo=Math.Max(lo+1,Math.Max(first[up],first[down]));
            int innerHi=Math.Min(hi-1,Math.Min(last[up],last[down]));
            float shadow=.25f*Math.Clamp((y-74)/40f,0,1);
            for (int x=lo;x<=hi;x++)
            {
                int i=row+x;
                if (y>bottom[x]) { output[i]=Color.Transparent; continue; }
                if (x<innerLo || x>innerHi || y==bottom[x] || y>bottom[x-1] || y>bottom[x+1])
                {
                    output[i]=Color.Black;
                    continue;
                }
                Color live=output[i];
                // Above the temples the webcam matte alone defines the
                // silhouette. Never fill space above the brow with skin.
                if(y<42 && live.A<96) { output[i]=Color.Transparent; continue; }
                if (live.A==255) continue;
                // Shade inward from the contour, using the actual cheek
                // colour under the premultiplied, feathered camera edge.
                int distance=Math.Min(x-lo,hi-x);
                if (bottom[x]<Size) distance=Math.Min(distance,bottom[x]-y);
                float light=1-shadow-.24f*Math.Clamp(1-distance/7f,0,1);
                float under=light*(255-live.A)/255f;
                int Channel(int c,int skin) => Math.Min(255,(int)(.5f+c+skin*under));
                output[i]=new Color(Channel(live.R,tone.R),Channel(live.G,tone.G),Channel(live.B,tone.B),255);
            }
        }
    }

    private static void CoverWithRear(Color[] rear, float angle, float depth, Color[] output)
    {
        // As the farmer turns away, the rear skull covers the near ear
        // first and the nose last. At the rear there is no video at all.
        for (int x=0;x<Size;x++)
        {
            float forward=(angle<0 ? Size-x-.5f : x+.5f)/Size;
            float t=Math.Clamp(1.85f*depth-.85f*forward,0,1);
            t=t*t*(3-2*t);
            for(int y=0;y<CanvasHeight;y++)
            {
                int i=y*Size+x;
                Color back=y<Size ? rear[y/SpritePixel*12+x/SpritePixel] : Color.Transparent;
                output[i]=t>=1 ? back : Color.Lerp(output[i],back,t);
            }
        }
    }
}
