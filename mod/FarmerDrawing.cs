using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;
using Layer = StardewValley.FarmerRenderer.FarmerSpriteLayers;

namespace FarmerFaceCam;

// Restrict the patch to the two world farmer methods. Keep the game's draw
// ordering, facing logic, sleeve sprites, tool offsets, shirts and dye passes.
internal static class FarmerDrawing
{
    internal static readonly Dictionary<long, Texture2D> Heads = new();
    internal static readonly Dictionary<long, HeadTurn> Profiles = new();
    internal const float DefaultScale = 2.5f;
    internal const float Scale = DefaultScale;
    // Bound only for the nested call to draw the menu sample on the UI thread.
    internal readonly record struct PreviewDraw(float Scale, Texture2D? Head, HeadTurn? Turn)
    {
        internal Vector2 Place(Vector2 body, Vector2 position) => body + (position - body) * Scale;
    }
    internal static PreviewDraw? Preview;
    internal static Settings Fitting = new();
    private readonly record struct Depth(float Base, Layer Layer, bool Dye);

    internal static MethodInfo[] Targets() => new[] {
        typeof(FarmerRenderer).GetMethods().Single(m => m.Name == "draw" && m.GetParameters().Length == 12),
        typeof(FarmerRenderer).GetMethod("drawHairAndAccesories")!
    };

    internal static void Install(Harmony harmony)
    {
        var targets = Targets();
        var transpiler = new HarmonyMethod(typeof(FarmerDrawing), nameof(Transpile));
        // Validate both methods before rewriting either. If another mod changes
        // the drawing contract, disable this feature rather than hiding a head.
        foreach (var method in targets)
            Transpile(PatchProcessor.GetOriginalInstructions(method), method).ToList();
        foreach (var method in targets) harmony.Patch(method, transpiler: transpiler);
    }

    private static Depth Capture(float baseDepth, Layer layer, bool dye) => new(baseDepth, layer, dye);

    internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var parameters = original.GetParameters();
        int Arg(string name) => 1 + parameters.Single(p => p.Name == name).Position;
        var depth = AccessTools.Method(typeof(FarmerRenderer), nameof(FarmerRenderer.GetLayerDepth));
        var draw = AccessTools.Method(typeof(SpriteBatch), "Draw", new[] {typeof(Texture2D), typeof(Vector2),
            typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float)});
        int matches = 0;
        for (int i = 0; i < code.Count; ++i)
        {
            if (i + 1 < code.Count && code[i].Calls(depth) && code[i + 1].Calls(draw))
            {
                // Pass the actual semantic layer to the wrapper. Inferring it
                // from the float depth loses precision in back-to-front mode.
                code[i].operand = AccessTools.Method(typeof(FarmerDrawing), nameof(Capture));
                yield return code[i];
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                foreach (var name in new[] {"who", "currentFrame", "position", "facingDirection", "overrideColor"})
                    yield return new CodeInstruction(OpCodes.Ldarg, Arg(name));
                code[++i].opcode = OpCodes.Call;
                code[i].operand = AccessTools.Method(typeof(FarmerDrawing), nameof(Draw));
                matches++;
            }
            yield return code[i];
        }
        if (matches != (original.Name == "draw" ? 14 : 18))
            throw new InvalidOperationException($"Unsupported {original.Name} layout ({matches} draw calls).");
    }

    internal static Vector2 Neck(Vector2 anchor, Vector2 origin, float rotation, float pixel,
        int dx, int dy, int direction, int height)
    {
        var offset = new Vector2(8 * pixel + (direction == 3 ? -dx : dx) * 4,
            15 * pixel + dy * 4 + height) - origin * pixel;
        return anchor + Vector2.Transform(offset, Matrix.CreateRotationZ(rotation));
    }

    // Between the shirt (including its dye pass) and all hair and hat
    // slices, using the game's own depth convention in either sort mode.
    internal static float PortraitDepth(float basis) =>
        FarmerRenderer.GetLayerDepth(basis,Layer.AccessoryUnderHair);

    internal static float RearDepth(float basis,bool hair)
    {
        float shirt=FarmerRenderer.GetLayerDepth(basis,Layer.Shirt,true);
        return MathHelper.Lerp(shirt,PortraitDepth(basis),hair ? 2f/3f : 1f/3f);
    }

    internal static Vector2 HatOrigin(Vector2 originalPivot)
    {
        // Rotate the artwork around a fixed seat. Preserve the game's
        // hairstyle offset and the separation between split mask layers.
        originalPivot.Y += 2.5f;
        return originalPivot;
    }

    // Cardinal artwork and fallback for non-standard sprite sheets.
    internal static int StockRow(float angle) =>
        Math.Abs(angle) < .5f ? 0 : Math.Abs(angle) >= 1.5f ? 3 : angle > 0 ? 1 : 2;

    internal static float HairPivot(int facing,float angle) =>
        (facing==0 ? 1 : 0)+1-2*Math.Clamp(Math.Abs(angle)-1,0,1);

    internal static Rectangle HatSource(Rectangle tile, int facing, int row)
    {
        int original = facing switch { 0 => 3, 1 => 1, 3 => 2, _ => 0 };
        // Keep both the top and lower slices of the game's split masks.
        tile.Y += (row-original)*20;
        return tile;
    }

    // Undo the body-facing row and follow the animated head angle.
    // Some hairstyles have a dedicated left tile instead of a flipped right.
    internal static (Rectangle Art, SpriteEffects Flip, int PivotY) HairSource(
        Rectangle tile, int facing, SpriteEffects effects, int row, bool uniqueLeft)
    {
        int original = facing switch
        {
            0 => 2, 2 => 0,
            3 when !effects.HasFlag(SpriteEffects.FlipHorizontally) => 3,
            _ => 1
        };
        int target = row switch { 3 => 2, 2 when uniqueLeft => 3, 2 => 1, _ => row };
        tile.Y += 32*(target-original);
        var flip = row==2 && !uniqueLeft ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
        return (tile,flip,(facing==0 ? 1 : 0)-(row==3 ? 1 : 0));
    }

    private static bool UniqueLeft(Farmer who)
    {
        var style=Farmer.GetHairStyleMetadata(who.getHair());
        if (who.hat.Value?.hairDrawType.Value==1 && style!=null && style.coveredIndex!=-1)
            style=Farmer.GetHairStyleMetadata(style.coveredIndex);
        return style?.usesUniqueLeftSprite==true;
    }

    private static void TurnLayer(SpriteBatch batch, Texture2D texture, Vector2 neck, Rectangle? source,
        Color tint, float rotation, Vector2 pivot, float scale, SpriteEffects effects, float depth,
        bool hat, int facing, float angle, Farmer who, HeadFit fit, HeadTurn turn)
    {
        var size=scale*fit.Pixel*(hat ? fit.Hat : fit.Hair);
        var blend=LayerBlend.At(angle);
        int row=StockRow(angle);
        if (!hat)
        {
            if (source is not { } hair) return;
            bool unique=UniqueLeft(who);
            var picked=HairSource(hair,facing,effects,row,unique);
            if (!texture.Bounds.Contains(picked.Art)) return;
            var front=HairSource(hair,facing,effects,0,unique).Art;
            var region=new Rectangle(front.X,front.Y,16,unique ? 128 : 96);
            var hairTexture=hair.Width==16 && hair.Height==32 ? turn.Hair.Resolve(texture,region,blend) : null;
            pivot.Y+=HairPivot(facing,angle);
            neck+=fit.RotatedOffset(fit.HairOffset,scale,rotation);
            batch.Draw(hairTexture??texture,neck,hairTexture?.Bounds??picked.Art,tint,rotation,pivot,size,
                hairTexture!=null ? SpriteEffects.None : picked.Flip,depth);
            return;
        }

        pivot=HatOrigin(pivot);
        neck+=fit.RotatedOffset(fit.HatOffset,scale,rotation);
        if (source is not { } tile)
        {
            batch.Draw(texture,neck,source,tint,rotation,pivot,size,effects,depth);
            return;
        }
        var (sheet,slice)=DirectionalLayer.HatRegions(HatSource(tile,facing,0));
        var hatTexture=tile.Width==20 && tile.Height is 20 or 11 or 9 ? turn.Hat.Resolve(texture,sheet,blend) : null;
        var art=hatTexture!=null ? slice : HatSource(tile,facing,row);
        if (hatTexture==null && !texture.Bounds.Contains(art)) art=tile;
        size.X*=blend.HatWidth;
        batch.Draw(hatTexture??texture,neck,art,tint,rotation,pivot,size,SpriteEffects.None,depth);
    }

    private static void Draw(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source,
        Color tint, float rotation, Vector2 origin, float pixel, SpriteEffects effects, Depth pass,
        FarmerRenderer renderer, Farmer who, int currentFrame, Vector2 body, int facingDirection, Color overrideColor)
    {
        float depth = FarmerRenderer.GetLayerDepth(pass.Base, pass.Layer, pass.Dye);
        // Bed tiles still use the normal farmer frame. The bed's own
        // foreground pass draws the blanket over the farmer. Frame 5 is
        // the separate, horizontal pass-out pose.
        var preview = Preview.GetValueOrDefault();
        bool sample = Preview.HasValue && FarmerRenderer.isDrawingForUI && who == Game1.player;
        float nativePixel = pixel;
        if (sample)
        {
            position = preview.Place(body, position);
            pixel *= preview.Scale;
        }
        var head = sample ? preview.Head : Heads.GetValueOrDefault(who.UniqueMultiplayerID);
        var turn = sample ? preview.Turn : Profiles.GetValueOrDefault(who.UniqueMultiplayerID);
        if (pixel > 0 && (!FarmerRenderer.isDrawingForUI || sample) && currentFrame != 5 && facingDirection is >= 0 and <= 3 &&
            (uint)currentFrame < FarmerRenderer.featureYOffsetPerFrame.Length &&
            (uint)currentFrame < FarmerRenderer.featureXOffsetPerFrame.Length &&
            head is { IsDisposed:false } && turn != null &&
            (sample || (ReferenceEquals(who.currentLocation, Game1.currentLocation) && !who.swimming.Value)))
        {
            if (pass.Layer == Layer.Base)
                turn.Active = turn.Prepare(texture,head,who.skin.Value,facingDirection,Environment.TickCount64);
            if (!turn.Active)
            {
                batch.Draw(texture,position,source,tint,rotation,origin,pixel,effects,depth);
                return;
            }
            int dy = FarmerRenderer.featureYOffsetPerFrame[currentFrame];
            int height = renderer.heightOffset.Value;
            int dx = FarmerRenderer.featureXOffsetPerFrame[currentFrame];
            Vector2 anchor = body + origin + renderer.positionOffset;
            Vector2 neck = Neck(anchor, origin, rotation, nativePixel, dx, dy, facingDirection, height);
            if (sample) neck = preview.Place(body, neck);
            switch (pass.Layer)
            {
                case Layer.Base when source is { } rect:
                    // The back-facing sheet starts the shoulders one row
                    // earlier. Keep that row at the body's original scale.
                    int rows = Math.Clamp((facingDirection==0 ? 14 : 15) + dy + height / 4, 0, rect.Height);
                    if (rows == rect.Height) return;
                    rect.Y += rows;
                    rect.Height -= rows;
                    origin.Y -= rows;
                    source = rect;
                    break;
                case Layer.FaceSkin:
                case Layer.Eyes:
                case Layer.Accessory:
                case Layer.AccessoryUnderHair:
                    return;
                case Layer.Hat:
                case Layer.HatMaskUp:
                case Layer.Hair:
                    var unrotated = Neck(anchor, origin, 0, nativePixel, dx, dy, facingDirection, height);
                    if (sample) unrotated = preview.Place(body, unrotated);
                    var pivot = origin + (unrotated - position) / pixel;
                    bool hat = pass.Layer != Layer.Hair;
                    // Compute the neck from the unmodified body animation.
                    // The portrait, hair and every hat slice rotate around
                    // that same point, including their saved local offsets.
                    var orientation=turn.Orientation;
                    float angle=orientation.Angle;
                    float tilt=rotation+orientation.Rotation;
                    var fit = who == Game1.player ? Fitting.AtAngle(angle) : HeadFit.Default;
                    var seat=fit.RotatedOffset(new Vector2(0,orientation.SeatY*fit.Video),pixel*Scale,tilt);
                    var worn=who.hat.Value;
                    bool splitHat=worn?.ItemId=="4" && !worn.isMask && !who.bathingClothes.Value &&
                        renderer.hatSourceRect is { Width:20, Height:20 } && PoseAtlas.Hat is { Ready:true };
                    if(hat)
                    {
                        // The two-piece hat is submitted around the hair pass below.
                        if(!splitHat) TurnLayer(batch,texture,neck+seat,source,tint,tilt,pivot,pixel*Scale,effects,
                            depth,true,facingDirection,angle,who,fit,turn);
                        return;
                    }

                    // Keep submission and depth order identical in deferred and sorted batches.
                    // The rear layers occupy the gap between shirt dye and portrait.
                    var brim=splitHat ? PoseAtlas.Hat : null;
                    // getHair() can return the hat's covered variant. Match
                    // the selected haircut so equipping a hat keeps its mesh.
                    var hair=who.hair.Value==0 && source is { Width:16, Height:32 } &&
                        PoseAtlas.Hair is { Ready:true } ? PoseAtlas.Hair : null;
                    var cell=PoseAtlas.Cell(angle,orientation.Inclination,fit.HatInclination);
                    float scale=pixel*Scale;
                    var size=scale*fit.Pixel*fit.Hair;
                    var hatSize=scale*fit.Pixel*fit.Hat;
                    var hatAt=Vector2.Zero;
                    var hatColor=overrideColor;
                    if(brim!=null)
                    {
                        int offset=worn!.ignoreHairstyleOffset.Value ? 0 : FarmerRenderer.hairstyleHatOffset[who.hair.Value%16];
                        var hatOrigin=PoseAtlas.HatPivot(pixel,dx,facingDirection,who.FarmerSprite.CurrentAnimationFrame.flip,offset);
                        var center=neck+seat+fit.RotatedOffset(fit.HatOffset,scale,tilt);
                        hatAt=PoseAtlas.HatPosition(center,hatOrigin,hatSize,tilt);
                        if(worn.isPrismatic.Value) hatColor=Utility.GetPrismaticColor();
                        batch.Draw(brim.Back,hatAt,cell,hatColor,tilt,PoseAtlas.Brim,hatSize,
                            SpriteEffects.None,RearDepth(pass.Base,false));
                    }
                    var hairOffset=fit.HairOffset;
                    if(hair!=null)
                        hairOffset.Y+=hair.Hairline(cell,angle)*HeadTurn.SpritePixel*fit.Pixel.Y*fit.Hair;
                    var hairAt=PoseAtlas.HairPosition(neck+seat+fit.RotatedOffset(hairOffset,scale,tilt),size,tilt);
                    if(hair!=null)
                        batch.Draw(hair.Back,hairAt,cell,tint,tilt,PoseAtlas.Crown,size,
                            SpriteEffects.None,RearDepth(pass.Base,true));

                    batch.Draw(head,neck,null,overrideColor,tilt,
                        new Vector2(HeadTurn.Size/2,HeadTurn.Size),fit.PortraitScale(angle,scale),
                        SpriteEffects.None,PortraitDepth(pass.Base));

                    if(hair!=null)
                        batch.Draw(hair.Front,hairAt,cell,tint,tilt,PoseAtlas.Crown,size,SpriteEffects.None,depth);
                    else
                        TurnLayer(batch,texture,neck+seat,source,tint,tilt,pivot,scale,effects,depth,
                            false,facingDirection,angle,who,fit,turn);
                    if(brim!=null)
                        batch.Draw(brim.Front,hatAt,cell,hatColor,tilt,PoseAtlas.Brim,hatSize,
                            SpriteEffects.None,FarmerRenderer.GetLayerDepth(pass.Base,Layer.Hat));
                    return;
            }
        }
        batch.Draw(texture, position, source, tint, rotation, origin, pixel, effects, depth);
    }
}
