using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FarmerFaceCam;

// Both halves of each model share a single nearest-neighbour tile and transform.
internal sealed class PoseAtlas : IDisposable
{
    internal const int Edge=16, Count=16, Level=7;
    internal const float PitchLimit=.38f;
    internal static readonly Vector2 Brim=new(8,9.61f), Crown=new(8,8);
    internal static PoseAtlas? Hat, Hair;
    internal readonly Texture2D Back, Front;
    private readonly float[] fringe=new float[Count*Count];

    internal PoseAtlas(GraphicsDevice device,string directory,string name)
    {
        Texture2D Read(string side)
        {
            using var file=File.OpenRead(Path.Combine(directory,$"{name}-{side}.png"));
            var sheet=Texture2D.FromStream(device,file);
            if(sheet.Width==Count*Edge && sheet.Height==Count*Edge) return sheet;
            sheet.Dispose();
            throw new InvalidDataException($"Expected a 256 by 256 sheet for {name}-{side}.");
        }
        Back=Read("back");
        try
        {
            Front=Read("front");
            if(name=="swept-hair")
            {
                var ink=new Color[Front.Width*Front.Height];
                Front.GetData(ink);
                MeasureFringe(ink,fringe);
            }
        }
        catch { Front?.Dispose(); Back.Dispose(); throw; }
    }

    // Read the fringe once at load, after rasterization and outlining.
    // Sample a small band above the near eye, away from the sideburn.
    // Its bottom edge moves by several pixels between inclination rows.
    internal static void MeasureFringe(Color[] ink,float[] heights)
    {
        const int stride=Count*Edge;
        for(int col=0;col<Count;col++)
        {
            float xEye=Crown.X+3.25f*MathF.Sin(col*MathF.PI/8);
            for(int row=0;row<Count;row++)
            {
                float sum=0,weight=0;
                for(int x=0;x<Edge;x++)
                {
                    float w=2.25f-Math.Abs(x+.5f-xEye);
                    if(w<=0) continue;
                    for(int y=Edge-1;y>=0;y--)
                    {
                        if(ink[(row*Edge+y)*stride+col*Edge+x].A<128) continue;
                        sum+=w*(y+1);
                        weight+=w;
                        break;
                    }
                }
                heights[row*Count+col]=weight>0 ? sum/weight : Crown.Y;
            }
        }
    }

    internal static float FringeShift(float[] heights,Rectangle cell,float angle)
    {
        // A common baseline prevents the brow jumping at a yaw boundary.
        // Fade out behind the ear where the nape replaces the fringe.
        float amount=Math.Clamp((1.5f-Math.Abs(angle))*2,0,1);
        return (heights[Level*Count]-heights[cell.Y/Edge*Count+cell.X/Edge])*amount;
    }
    internal float Hairline(Rectangle cell,float angle) => FringeShift(fringe,cell,angle);

    internal bool Ready => !Back.IsDisposed && !Front.IsDisposed;

    public void Dispose()
    {
        Back.Dispose();
        Front.Dispose();
    }

    internal static Rectangle Cell(float turn,float inclination,int offsetDegrees=0)
    {
        // Seven rows above level and eight below give neutral a real tile.
        int column=((int)MathF.Floor(turn*4+.5f)+Count)%Count;
        float fraction=inclination/PitchLimit;
        float nod=Math.Clamp(Math.Clamp(fraction,-1,1)+offsetDegrees/32f,-1,1);
        int row=(int)MathF.Round(Level+nod*(nod<0 ? Level : Count-1-Level));
        return new Rectangle(column*Edge,row*Edge,Edge,Edge);
    }

    // Account for the game's hairstyle offset at the hair pass, before the
    // normal hat pass. Vertical animation and character height cancel at the neck.
    internal static Vector2 HatPivot(float pixel,int dx,int facing,bool flipped,int hairOffset) =>
        FarmerDrawing.HatOrigin(new Vector2(10+(facing==3?-dx:dx)*4/pixel-(flipped?-dx:dx),
            19-(4+hairOffset)/pixel));

    // Both pieces now receive the same screen rotation as the portrait.
    // The atlas supplies only the out-of-plane component.
    internal static Vector2 HatPosition(Vector2 neck,Vector2 pivot,Vector2 scale,float tilt)
    {
        var offset=(new Vector2(10,Brim.Y)-pivot)*scale;
        return neck+Vector2.Transform(offset,Matrix.CreateRotationZ(tilt));
    }

    internal static Vector2 HairPosition(Vector2 neck,Vector2 scale,float tilt) =>
        neck+Vector2.Transform(new Vector2(0,-7.5f)*scale,Matrix.CreateRotationZ(tilt));
}
