using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;

namespace FarmerFaceCam;

// Local to one visit to the page. The native worker and the UI never access
// the same buffer concurrently. No per-frame allocation or GPU work on capture.
internal sealed class PreviewPlane
{
    internal const int Width = 288, Height = 162, Bytes = Width * Height * 4;
    private readonly object gate = new();
    private byte[] latest = new byte[Bytes];
    internal byte[] WriteBuffer { get; private set; } = new byte[Bytes];
    internal long Published { get; private set; }
    internal void Publish()
    {
        lock (gate)
        {
            (latest, WriteBuffer) = (WriteBuffer, latest);
            Published++;
        }
    }

    internal bool Read(byte[] destination, ref long seen)
    {
        lock (gate)
        {
            if (Published == seen) return false;
            latest.CopyTo(destination, 0);
            seen = Published;
            return true;
        }
    }
}

internal sealed class MenuFrames
{
    internal readonly PreviewPlane Raw = new(), Mesh = new();
}

// The tab has a separate head pose and texture so drawing a front-facing
// example never rotates the actual farmer or alters the world turn timeline.
internal sealed class MenuPreview : IDisposable
{
    private readonly byte[] scratch = new byte[PreviewPlane.Bytes];
    private Texture2D? raw, mesh, head;
    private HeadTurn? turn;
    internal long RawCount, MeshCount;
    internal int FarmerDraws;
    internal Texture2D? Raw => raw;
    internal Texture2D? Mesh => mesh;

    private void Update(PreviewPlane plane, ref Texture2D? texture, ref long seen)
    {
        if (!plane.Read(scratch, ref seen)) return;
        texture ??= new Texture2D(Game1.graphics.GraphicsDevice, PreviewPlane.Width, PreviewPlane.Height);
        texture.SetData(scratch);
    }

    internal void Refresh(Camera camera)
    {
        var frames = camera.Monitor ??= new MenuFrames();
        Update(frames.Raw, ref raw, ref RawCount);
        Update(frames.Mesh, ref mesh, ref MeshCount);
        if (camera.Latest is not { Views: { } views } frame) return;
        head ??= new Texture2D(Game1.graphics.GraphicsDevice, HeadTurn.Size, HeadTurn.CanvasHeight);
        turn ??= new HeadTurn();
        turn.SetViews(views, frame.Pose);
        turn.EyeOffsets = frame.EyeOffsets;
        turn.LiveYaw = frame.Frozen ? null : camera.LiveYaw(Environment.TickCount64);
    }

    internal void DrawFarmer(SpriteBatch b, Rectangle area, Settings options)
    {
        var who = Game1.player;
        // Fit the largest moving layer into the frame, with extra room for
        // the top of the brim. Normal sizes share the same body reference.
        float scale = head == null ? 1.35f : options.PreviewScale();
        int feet = area.Bottom - 12;
        var origin = new Vector2(area.Center.X - 32 * scale, feet - 128 * scale);
        bool prior = FarmerRenderer.isDrawingForUI;
        var priorPreview = FarmerDrawing.Preview;
        bool bath = who.bathingClothes.Value;
        int frame = bath ? 108 : 0;
        try
        {
            FarmerRenderer.isDrawingForUI = true;
            // Stardew scales the shirt texture but leaves its offset in full-size
            // pixels. Lay out at native size, then scale all layers about the body.
            FarmerDrawing.Preview = new(scale, head, turn);
            who.FarmerRenderer.draw(b, new FarmerSprite.AnimationFrame(0, frame, false, false),
                frame, new Rectangle(0, bath ? 576 : 0, 16, 32), origin, Vector2.Zero, .8f, 2,
                Color.White, 0f, 1f, who);
            if (turn?.Active == true) FarmerDraws++;
        }
        finally
        {
            FarmerDrawing.Preview = priorPreview;
            FarmerRenderer.isDrawingForUI = prior;
        }
    }

    public void Dispose()
    {
        raw?.Dispose();
        mesh?.Dispose();
        head?.Dispose();
        turn?.Dispose();
        raw = mesh = head = null;
        turn = null;
        RawCount = MeshCount = FarmerDraws = 0;
    }
}
