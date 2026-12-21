using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FarmerFaceCam;

// Hair and hat sample the same clockwise turn. The two rear endpoints
// coincide, and negative turns wrap from the front onto the left.
internal readonly record struct LayerBlend(int From,int To,float Amount,float HatWidth)
{
    internal static LayerBlend At(float angle)
    {
        float view=4*Math.Clamp(angle,-2,2);
        int first=(int)MathF.Floor(view);
        int index=(first+DirectionalLayer.Count)%DirectionalLayer.Count;
        return new(index,(index+1)%DirectionalLayer.Count,view-first,.86f+.14f*Math.Min(1,Math.Abs(angle)));
    }

    internal void Mix(ReadOnlySpan<Color> sheet,Span<Color> output)
    {
        // Mix premultiplied pixels before submitting a single layer. Two
        // translucent draws would let hair show through an opaque brim.
        int a=From*output.Length,b=To*output.Length;
        for(int i=0;i<output.Length;i++)
            output[i]=Color.Lerp(sheet[a+i],sheet[b+i],Amount);
    }
}

// Each farmer owns one small working texture. Read the four source
// tiles only when the equipped artwork changes, never on each turn.
internal sealed class DirectionalLayer : IDisposable
{
    internal const int Count=16;
    internal const int HatPixels=20*20,HairPixels=16*32;
    private static readonly int[] HatRows={0,1,3,2}; // clockwise from front
    private readonly bool hair;
    private readonly Color[] sheet,views,pixels;
    private Texture2D? source, blended;
    private Rectangle block;
    private LayerBlend? last;
    private bool failed;

    internal DirectionalLayer(bool hair)
    {
        this.hair=hair;
        int count=hair ? HairPixels : HatPixels;
        sheet=new Color[4*count];
        views=new Color[Count*count];
        pixels=new Color[count];
    }

    internal static void BuildViews(ReadOnlySpan<Color> original,Span<Color> result,bool hair)
    {
        int width=hair ? 16 : 20, height=hair ? 32 : 20;
        int size=width*height;
        // Most hairstyles have three rows. Fill the missing left from
        // the right without flipping the entire tile vertically.
        for(int q=0;q<4;q++)
        {
            var tile=result.Slice(4*q*size,size);
            if(hair && q==3 && original.Length==3*size)
            {
                for(int y=0;y<height;y++) for(int x=0;x<width;x++)
                    tile[y*width+x]=original[size+y*width+(width-1-x)];
            }
            else original.Slice((hair ? q : HatRows[q])*size,size).CopyTo(tile);
        }
        for(int q=0;q<4;q++)
        {
            var a=result.Slice(4*q*size,size);
            var b=result.Slice(4*((q+1)%4)*size,size);
            Interpolate(a,b,result.Slice((4*q+1)*size,3*size),width,height);
            if(hair)
                for(int n=1;n<4;n++)
                    TrimIslands(result.Slice((4*q+n)*size,size));
        }
    }

    // If a sideburn only appears on one side, the warp can leave a small
    // faded fragment on the cheek. Keep opaque pieces and every pixel
    // connected to them. Never edit the original four directions.
    private static void TrimIslands(Span<Color> tile)
    {
        Span<int> queue=stackalloc int[HairPixels];
        Span<bool> seen=stackalloc bool[HairPixels];
        seen.Clear();
        int next=0,count=0;
        for(int i=0;i<tile.Length;i++)
            if(tile[i].A==255) { queue[count++]=i; seen[i]=true; }
        if(count==0) return;
        while(next<count)
        {
            int i=queue[next++];
            for(int d=0;d<4;d++)
            {
                int j=d switch { 0=>i-16,1=>i+16,2=>i-1,_=>i+1 };
                if((uint)j>=tile.Length || (d>=2 && j/16!=i/16) || seen[j] || tile[j].A==0) continue;
                seen[j]=true;
                queue[count++]=j;
            }
        }
        for(int i=0;i<tile.Length;i++) if(!seen[i]) tile[i]=Color.Transparent;
    }

    // Match horizontal features (part, highlights, badges), then align
    // the vertical contours of the fringe and brim before blending them.
    private static void Interpolate(ReadOnlySpan<Color> a,ReadOnlySpan<Color> b,Span<Color> frames,int width,int height)
    {
        int size=width*height;
        Span<Color> left=stackalloc Color[3*size], right=stackalloc Color[3*size];
        Span<Color> colA=stackalloc Color[height], colB=stackalloc Color[height];
        Span<byte> path=stackalloc byte[32*32];
        Span<int> matches=stackalloc int[32];
        for(int y=0;y<height;y++)
        {
            int row=y*width;
            Match(a.Slice(row,width),b.Slice(row,width),path);
            for(int n=1;n<4;n++)
            {
                Sample(path,width,n,matches);
                for(int x=0;x<width;x++)
                {
                    int p=(n-1)*size+row+x;
                    left[p]=a[row+matches[x]%width];
                    right[p]=b[row+matches[x]/width];
                }
            }
        }
        for(int n=1;n<4;n++) for(int x=0;x<width;x++)
        {
            int start=(n-1)*size+x;
            for(int y=0;y<height;y++)
            {
                colA[y]=left[start+y*width];
                colB[y]=right[start+y*width];
            }
            Match(colA,colB,path);
            Sample(path,height,n,matches);
            for(int y=0;y<height;y++)
                frames[start+y*width]=Color.Lerp(colA[matches[y]%height],colB[matches[y]/height],n*.25f);
            if (height==32) ConnectHair(a,b,frames.Slice(start),width,x,n);
        }
    }

    // Solid locks can become disconnected when neighbouring scanlines
    // move different distances. Interpolate the two silhouette boundaries
    // as well. Leave deliberate gaps and translucent hairstyles alone.
    private static void ConnectHair(ReadOnlySpan<Color> a,ReadOnlySpan<Color> b,Span<Color> column,int width,int x,int n)
    {
        static (int Top,int End) Solid(ReadOnlySpan<Color> tile,int stride,int x)
        {
            int h=tile.Length/stride, top=0;
            while(top<h && tile[top*stride+x].A==0) top++;
            int end=top;
            while(end<h && tile[end*stride+x].A==255) end++;
            for(int y=end;y<h;y++) if(tile[y*stride+x].A!=0) return default;
            return (top,end);
        }
        var p=Solid(a,width,x);
        var q=Solid(b,width,x);
        if(p.Top==p.End || q.Top==q.End) return;
        int top=(p.Top*(4-n)+q.Top*n+2)/4;
        int end=(p.End*(4-n)+q.End*n+2)/4;
        for(int y=0;y<a.Length/width;y++)
        {
            ref var pixel=ref column[y*width];
            if(y<top || y>=end) { pixel=Color.Transparent; continue; }
            if(pixel.A==255) continue;
            float v=(y+.5f-top)/(end-top);
            int i=p.Top+(int)(v*(p.End-p.Top)), j=q.Top+(int)(v*(q.End-q.Top));
            pixel=Color.Lerp(a[i*width+x],b[j*width+x],n*.25f);
        }
    }

    // Dynamic time warping keeps neighbouring pixels in order. The
    // stretch penalty lets details change width without moving unrelated art.
    private static void Match(ReadOnlySpan<Color> a,ReadOnlySpan<Color> b,Span<byte> path)
    {
        int length=a.Length;
        const int stretch=26;
        Span<int> cost=stackalloc int[length*length];
        for(int j=0;j<length;j++) for(int i=0;i<length;i++)
        {
            int k=j*length+i;
            var x=a[i]; var y=b[j];
            int difference=Math.Abs(x.R-y.R)+Math.Abs(x.G-y.G)+Math.Abs(x.B-y.B)+2*Math.Abs(x.A-y.A);
            int best=k==0 ? 0 : int.MaxValue;
            int move=0;
            if(i>0 && j>0) { best=cost[k-length-1]; move=length+1; }
            if(i>0 && cost[k-1]+stretch<best) { best=cost[k-1]+stretch; move=1; }
            if(j>0 && cost[k-length]+stretch<best) { best=cost[k-length]+stretch; move=length; }
            cost[k]=best+difference+4*Math.Abs(i-j);
            path[k]=(byte)move;
        }
    }

    // Sample at a quarter, half or three quarters of the way between
    // two stock tiles. Nearest sampling preserves the game's pixel size.
    private static void Sample(ReadOnlySpan<byte> path,int length,int n,Span<int> matches)
    {
        int k=length*length-1;
        for(int x=length-1;x>=0;x--)
        {
            while(k>0)
            {
                int prior=k-path[k];
                int here=(k%length)*(4-n)+(k/length)*n;
                int there=(prior%length)*(4-n)+(prior/length)*n;
                if(8*x>=here+there) break;
                k=prior;
            }
            matches[x]=k;
        }
    }

    internal static (Rectangle Sheet,Rectangle Slice) HatRegions(Rectangle front)
    {
        // Both slices of a split mask sample the same interpolated hat.
        int skip=front.Height==9 ? 11 : 0;
        return (new Rectangle(front.X,front.Y-skip,20,80),new Rectangle(0,skip,20,front.Height));
    }

    // At cardinal angles draw directly from the game sheet. Unreadable
    // custom artwork can always use the original native draw as well.
    internal Texture2D? Resolve(Texture2D texture,Rectangle region,LayerBlend mix)
    {
        if (mix.From%4==0 && mix.Amount==0) return null;
        if (!texture.Bounds.Contains(region) || texture.Format!=SurfaceFormat.Color) return null;
        try
        {
            if (source!=texture || block!=region)
            {
                source=texture;
                block=region;
                last=null;
                failed=false;
                int count=region.Width*region.Height;
                texture.GetData(0,region,sheet,0,count);
                BuildViews(sheet.AsSpan(0,count),views,hair);
            }
            if (failed) return null;
            if (blended==null || blended.IsDisposed)
            {
                blended=new Texture2D(texture.GraphicsDevice,region.Width,pixels.Length/region.Width);
                last=null;
            }
            if (last!=mix)
            {
                mix.Mix(views,pixels);
                blended.SetData(pixels);
                last=mix;
            }
            return blended;
        }
        catch (Exception)
        {
            failed=true;
            return null;
        }
    }

    public void Dispose() => blended?.Dispose();
}
