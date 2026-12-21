using Microsoft.Xna.Framework;

namespace FarmerFaceCam;

// Keep a small, per-farmer lighting estimate. Sample only the pre-masked
// projections already needed for rendering, never the raw camera or GPU.
internal sealed class FacePalette
{
    internal Color Left { get; private set; }
    internal Color Right { get; private set; }
    internal Color Center => Color.Lerp(Left, Right, .5f);

    internal void Update(byte[] views)
    {
        if (views.Length != HeadTurn.ViewCount * HeadTurn.ViewBytes) return;
        Color left = Cheek(views,-1), right = Cheek(views,1);
        if (left.A == 0 && right.A == 0) return;
        Left = Smooth(Left,left.A == 0 ? right : left);
        Right = Smooth(Right,right.A == 0 ? left : right);
    }

    private static Color Smooth(Color old, Color sample)
    {
        if (old.A == 0) return sample;
        // Round to the nearest channel rather than truncating small changes.
        int Channel(int a,int b) => (int)MathF.Round(a+.22f*(b-a));
        return new Color(Channel(old.R,sample.R),Channel(old.G,sample.G),Channel(old.B,sample.B));
    }

    private static int Median(ReadOnlySpan<int> bins, int count)
    {
        int half = count/2;
        for (int i=0;i<bins.Length;i++) if ((half-=bins[i])<0) return i;
        return 0;
    }

    private static Color Cheek(byte[] views, int direction)
    {
        // The near cheek lies between the ear, eye and mouth. A median
        // rejects small shadows, highlights and stray hair along the jaw.
        Span<int> bins=stackalloc int[3*256];
        bins.Clear();
        int count=0;
        int offset=(HeadTurn.Center + direction*HeadTurn.Steps)*HeadTurn.ViewBytes;
        for (int y=49; y<67; ++y)
        for (int x=37; x<55; ++x)
        {
            int p=offset+4*((y+HeadTurn.Headroom)*HeadTurn.Edge+(direction>0 ? x : HeadTurn.Edge-1-x));
            if (views[p+3]<246) continue;
            for (int c=0;c<3;c++) ++bins[256*c+Math.Min(255,(255*views[p+c]+127)/views[p+3])];
            ++count;
        }
        if (count<64) return Color.Transparent;
        return new Color(Median(bins[..256],count),Median(bins[256..512],count),Median(bins[512..],count));
    }

    internal static void Shade(Color[] source, Color[] dest, Color tone)
    {
        // Preserve the original pixel clusters and outline, while replacing
        // the sprite's red skin ramp with highlights and shadows of the face.
        static int Light(Color c) => (54*c.R + 183*c.G + 19*c.B) >> 8;
        int mid=Light(source[4*12+5]);
        for(int i=0;i<source.Length;i++)
        {
            Color px=source[i];
            if (tone.A==0 || px.A==0) { dest[i]=px; continue; }
            float shade=Math.Clamp(1+(Light(px)-mid)*.0039f,.60f,1.14f);
            int Channel(int value) => Math.Min(px.A,(int)(.5f+value*shade*px.A/255f));
            dest[i]=new Color(Channel(tone.R),Channel(tone.G),Channel(tone.B),(int)px.A);
        }
    }
}
