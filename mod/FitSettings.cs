using Microsoft.Xna.Framework;
using System.Text.Json;

namespace FarmerFaceCam;

// World and menu rendering only. A fit never changes a camera frame, packet or saved farmer.
internal readonly record struct HeadFit(Vector2 Pixel, float Video, int HatInclination,
    Vector2 HatOffset, Vector2 HairOffset, float Hair = 1, float Hat = 1)
{
    internal static readonly HeadFit Default = new(Vector2.One,1,0,Vector2.Zero,Vector2.Zero);

    internal Vector2 RotatedOffset(Vector2 offset, float scale, float rotation) =>
        Vector2.Transform(offset*(scale/HeadTurn.SpritePixel), Matrix.CreateRotationZ(rotation));

    internal Vector2 PortraitScale(float angle,float scale)
    {
        // Front and side are entirely video. Blend back to the pixel head's
        // dimensions and neck anchor only as the rear sprite takes over.
        float rear=Math.Clamp(Math.Abs(angle)-1,0,1);
        rear=rear*rear*(3-2*rear);
        var size=Vector2.Lerp(new Vector2(Video),Pixel,rear);
        return size*(scale/HeadTurn.SpritePixel);
    }
}

// Read legacy alignment once for existing installations. Never rewrite the old
// file or carry forward the temporary layer visibility switches.
internal readonly record struct Alignment(int HairX, int HairY, int HatX, int HatY)
{
    private static int Limit(int n) => Math.Clamp(n, -60, 60);
    internal Vector2 Hair => new(Limit(HairX), Limit(HairY));
    internal Vector2 Hat => new(Limit(HatX), Limit(HatY));
}

internal sealed class LegacyFit
{
    public Alignment Front { get; set; }
    public Alignment Right { get; set; }
    public Alignment Back { get; set; }
    public Alignment Left { get; set; }
    public int HatInclination { get; set; }
    public int HeadWidth { get; set; } = 100;
    public int HeadHeight { get; set; } = 100;
    public int VideoSize { get; set; } = 100;
}

public sealed class Settings
{
    public int VideoScale { get; set; } = 100;
    public int HairScale { get; set; } = 100;
    public int HatScale { get; set; } = 100;
    public int HatHeight { get; set; }
    public int HairHeight { get; set; }

    private LegacyFit alignment = new();
    internal void Initialize(string directory, Action<string> warn)
    {
        string path = Path.Combine(directory, "fit.json");
        alignment = new();
        try
        {
            if (File.Exists(path))
                alignment = JsonSerializer.Deserialize<LegacyFit>(File.ReadAllText(path))
                    ?? throw new JsonException("Empty fit file.");
        }
        catch (Exception ex) { warn($"Can't import previous fit. {ex.Message}"); }

        // Import the older video-size preference without restoring the receive switch.
        try
        {
            string config = Path.Combine(directory, "config.json");
            if (File.Exists(config))
            {
                using var old = JsonDocument.Parse(File.ReadAllText(config));
                if (!old.RootElement.TryGetProperty(nameof(VideoScale), out _))
                    VideoScale = old.RootElement.TryGetProperty("VideoSize", out var size) &&
                        size.TryGetInt32(out int previous) && previous > 0 ? previous : alignment.VideoSize;
            }
        }
        catch (Exception ex) { warn($"Can't import previous dimensions. {ex.Message}"); }
        for (int i=1; i<=5; i++) Set(i, Get(i));
    }

    internal static int Min(int i) => i <= 3 ? 50 : -60;
    internal static int Max(int i) => i <= 3 ? 150 : 60;
    internal static int Default(int i) => i <= 3 ? 100 : 0;
    internal int Get(int i) => i switch
    {
        1 => VideoScale, 2 => HairScale, 3 => HatScale, 4 => HatHeight, 5 => HairHeight,
        _ => throw new ArgumentOutOfRangeException(nameof(i))
    };
    internal void Set(int i, int n)
    {
        n = Math.Clamp(n, Min(i), Max(i));
        switch (i)
        {
            case 1: VideoScale = n; break;
            case 2: HairScale = n; break;
            case 3: HatScale = n; break;
            case 4: HatHeight = n; break;
            case 5: HairHeight = n; break;
            default: throw new ArgumentOutOfRangeException(nameof(i));
        }
    }

    internal float PreviewScale()
    {
        // Allow headroom above a 68 px body and keep the feet on the same ground line.
        float top = Math.Max(125f * VideoScale / 100, Math.Max(
            152f * HairScale / 100 + HairHeight - alignment.Front.Hair.Y,
            182f * HatScale / 100 + HatHeight - alignment.Front.Hat.Y));
        float width = Math.Max(180f * HatScale / 100, 155f * HairScale / 100);
        return Math.Min(.86f, Math.Min(219f / (68 + top), 182f / width));
    }

    internal HeadFit AtAngle(float angle)
    {
        float turn = Math.Min(2, Math.Abs(angle));
        var side = angle < 0 ? alignment.Left : alignment.Right;
        var a = turn < 1 ? alignment.Front : side;
        var b = turn < 1 ? side : alignment.Back;
        float t = turn < 1 ? turn : turn - 1;
        var dimensions = new Vector2(Math.Clamp(alignment.HeadWidth, 50, 150),
            Math.Clamp(alignment.HeadHeight, 50, 150)) / 100f;
        return new(dimensions, VideoScale / 100f, Math.Clamp(alignment.HatInclination, -32, 32),
            Vector2.Lerp(a.Hat, b.Hat, t) - new Vector2(0, HatHeight),
            Vector2.Lerp(a.Hair, b.Hair, t) - new Vector2(0, HairHeight),
            HairScale / 100f, HatScale / 100f);
    }
}
