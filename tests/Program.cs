using Microsoft.Xna.Framework.Input;
using GameMenu = StardewValley.Menus.GameMenu;
using FarmerFaceCam;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;
using Layer = StardewValley.FarmerRenderer.FarmerSpriteLayers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

static void Require(bool ok, string area)
{
    if (!ok) throw new InvalidDataException(area);
}

static Presence On(string map = "Farm") => new() { Map = map, Epoch = Wire.Nonce(), Stream = Wire.Nonce(), Receiving = true };

static void Simulate(int players)
{
    var states = Enumerable.Range(0, players).Select(_ => On()).ToArray();
    int Routes() => states.Sum(from => states.Count(to => from != to &&
        Wire.CanSend(from, to, from.Map == to.Map, 10)));
    Require(Routes() == players * (players - 1), "join");
    var payload = new byte[] {1, 2, 3, 4, 5, 6};
    var packet = Wire.Pack(states[0].Stream, states[1].Epoch, 3, payload);
    Require(Wire.Read(packet, states[0].Stream, states[1].Epoch, out uint s) && s == 3, "current session");
    Require(!Wire.Read(packet, states[1].Stream, states[0].Epoch, out _), "wrong recipient");
    Require(!Wire.Read(packet[..^1], states[0].Stream, states[1].Epoch, out _), "short payload");
    states[1].Stream = 0;
    Require(Wire.Read(packet, states[0].Stream, states[1].Epoch, out _) && Wire.CanSend(states[0], states[1], true, 1),
        "viewer tracking loss leaves incoming stream intact");
    Require(!Wire.CanSend(states[1], states[0], true, 1), "empty stream after tracking loss");
    Require(!Wire.CanSend(states[0], states[1], false, 100), "remote location mismatch");
    Require(!Wire.CanSend(states[0], states[1], true, Wire.MaxAgeMs), "disconnected");
    states[1] = On("Mine");
    Require(Routes() == (players - 1) * (players - 2), "warp");
    states[1] = On();
    Require(!Wire.Read(packet, states[0].Stream, states[1].Epoch, out _), "stale replay on reconnect");
    states[1].Stream = 0;
    Require(Routes() == (players - 1) * (players - 1), "camera off, receive only");
    states[1].Receiving = false;
    Require(Routes() == (players - 1) * (players - 2), "opt out");
    Console.WriteLine($"PASS {players}-player simulated routing, warp, off, reconnect, stale and malformed data");
}

// Match SMAPI's local dependency resolution. Its bundled Harmony references
// a different build number of MonoMod.Common than the copy in smapi-internal.
AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
    new AssemblyName(request.Name).Name == "MonoMod.Common" ?
        Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "MonoMod.Common.dll")) : null;
Simulate(2);
Simulate(4);
var api = typeof(ModEntry).GetMethod("Entry");
Require(api != null && api.DeclaringType == typeof(ModEntry), "entry");
Require(typeof(Coop).GetField("SteamServer", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) is MethodInfo,
    "host Steam roster method");
Require(Marshal.SizeOf<Steamworks.SteamNetworkingIdentity>() == 136, "Steam identity ABI");
var harmony = new Harmony("BallRoller.FaceCam.Test");
FarmerDrawing.Install(harmony);
foreach (var method in FarmerDrawing.Targets())
{
    Require(Harmony.GetPatchInfo(method).Transpilers.Any(t => t.owner == harmony.Id), "transpiler registration");
    Console.WriteLine($"PASS real game IL patch {method.Name}");
}

foreach(float basis in new[]{.001f,.2f,.54f,.97f})
{
    float D(Layer layer,bool dye=false)=>FarmerRenderer.GetLayerDepth(basis,layer,dye);
    float face=FarmerDrawing.PortraitDepth(basis);
    int order=Math.Sign(D(Layer.Hair)-D(Layer.Base));
    var rearBrim=FarmerDrawing.RearDepth(basis,false);
    var rearHair=FarmerDrawing.RearDepth(basis,true);
    Require((rearBrim-D(Layer.Shirt,true))*order>0 && (rearHair-rearBrim)*order>0 &&
        (face-rearHair)*order>0,"shirt < rear brim < rear hair < face");
    Require(order!=0 && new[]{D(Layer.Base),D(Layer.Pants),D(Layer.Shirt),D(Layer.Shirt,true)}
        .All(z=>(face-z)*order>0),"portrait in front of body and clothing");
    Require(new[]{D(Layer.Hair),D(Layer.HatMaskUp),D(Layer.Hat)}.All(z=>(z-face)*order>0),
        "portrait below hair and both hat slices");
}
Console.WriteLine("PASS body and shirt below video, hair and hat above video");
foreach (float menuScale in new[] { 1.35f, 1f, new Settings().PreviewScale(),
    new Settings { HatScale = 150, HatHeight = 60 }.PreviewScale() })
{
    var sample = new FarmerDrawing.PreviewDraw(menuScale, null, null);
    var body = new Vector2(433, 217);
    var torso = sample.Place(body, body + new Vector2(0, 4));
    var shirt = sample.Place(body, body + new Vector2(16, 60));
    var shirtOffset = (shirt - torso) / (4 * menuScale);
    Require(Vector2.Distance(shirtOffset, new Vector2(4, 14)) < .0001f,
        "8-pixel shirt centered on 16-pixel torso at preview scale " + menuScale);
}
Console.WriteLine("PASS menu shirt placement at stock, native and fitted preview sizes");
int anchors = 0;
for (int f = 0; f < FarmerRenderer.featureYOffsetPerFrame.Length; f++)
{
    int dx = FarmerRenderer.featureXOffsetPerFrame[f], dy = FarmerRenderer.featureYOffsetPerFrame[f];
    for (int d = 0; d < 4; d++)
    {
        var neck = FarmerDrawing.Neck(new Vector2(16, 20), Vector2.Zero, 0, 4, dx, dy, d, 0);
        Require(neck.X == 48 + (d == 3 ? -dx : dx) * 4 && neck.Y == 80 + dy * 4, "neck offsets");
        anchors++;
    }
}
Console.WriteLine($"PASS {anchors} direction/frame anchor calculations");
foreach (float hairOffset in new[] { -1f, 0f, .5f, 1f })
{
    var original = new Vector2(10, 18 + hairOffset);
    var pivot = FarmerDrawing.HatOrigin(original);
    Require(4 * FarmerDrawing.Scale == 10 && pivot.X == 10, "hat at shared 2.5x scale");
    Require(pivot.Y == 20.5f + hairOffset, "fixed hat height with hairstyle offset");
    var lower = FarmerDrawing.HatOrigin(new Vector2(10, 7 + hairOffset));
    Require(lower.X == pivot.X && lower.Y == pivot.Y - 11, "split hat alignment");
}
Console.WriteLine("PASS fixed hat seating, hairstyle offsets and split masks");
{
    var cells=new HashSet<Rectangle>();
    for(int y=0;y<16;y++)
    for(int x=0;x<16;x++)
    {
        float turn=(x>8 ? x-16 : x)*.25f;
        float pitch=(y-7)*.38f/(y<7 ? 7 : 8);
        var cell=PoseAtlas.Cell(turn,pitch);
        Require(cell==new Rectangle(16*x,16*y,16,16) && cells.Add(cell),"distinct nearest hat view");
        foreach (float epsilon in new[]{-.124f,.124f})
            Require(PoseAtlas.Cell(turn+epsilon,pitch)==cell,"nearest column with front wrap");
        foreach(float epsilon in new[]{-.022f,.022f})
            Require(PoseAtlas.Cell(turn,pitch+epsilon)==cell,"nearest pitch row");
    }
    Require(cells.Count==256 && PoseAtlas.Cell(-2,0)==PoseAtlas.Cell(2,0) &&
        PoseAtlas.Cell(0,-2).Y==0 && PoseAtlas.Cell(0,2).Y==240,"pitch limits and shared rear");
    foreach(float bodyTurn in new[]{-1f,0f,1f,2f})
    {
        var head=new HeadOrientation();
        head.Advance(bodyTurn,new HeadPose(0,.32f,-.23f),0);
        var neck=new Vector2(400,510);
        var origin=new Vector2(10,20.5f);
        var size=new Vector2(9,11);
        float angle=.1f+head.Rotation;
        var hat=PoseAtlas.HatPosition(neck,origin,size,angle);
        var anchor=hat-Vector2.Transform(new Vector2(0,(9.61f-20.5f)*size.Y),Matrix.CreateRotationZ(angle));
        Require(Vector2.Distance(neck,anchor)<.001f,"straw hat anchored at tilted neck");
    }
    foreach(int hairOffset in FarmerRenderer.hairstyleHatOffset)
    foreach(int dir in new[]{0,1,2,3})
    foreach(int dx in FarmerRenderer.featureXOffsetPerFrame)
    foreach(bool flip in new[]{false,true})
    {
        var expected=new Vector2(10+(dir==3?-dx:dx)-(flip?-dx:dx),20.5f-hairOffset/4f);
        Require(PoseAtlas.HatPivot(4,dx,dir,flip,hairOffset)==expected,"split hat follows game pivot");
    }
    var neckBase=new Vector2(0,100);
    var hairBase=PoseAtlas.HairPosition(neckBase,new Vector2(11,9),MathF.PI/2);
    Require(Vector2.Distance(hairBase,new Vector2(67.5f,100))<.001f,"3D hair rotates around neck with independent scale");
}
Console.WriteLine("PASS all 256 hair and hat cells, nearest sampling, tilt limits, fixed seat and no double nod");
foreach (var (angle,row) in new (float,int)[]{ (-2,3),(-1.5f,3),(-1.49f,2),(-1,2),(-.5f,2),
    (-.49f,0),(0,0),(.49f,0),(.5f,1),(1,1),(1.49f,1),(1.5f,3),(2,3) })
{
    Require(FarmerDrawing.StockRow(angle)==row,"nearest stock hair view");
    for(int facing=0;facing<4;facing++)
    foreach(var (skip,height) in new[]{(0,20),(0,11),(11,9)})
    {
        int sourceRow=new[]{3,1,0,2}[facing];
        var tile=new Rectangle(80,160+20*sourceRow+skip,20,height);
        var picked=FarmerDrawing.HatSource(tile,facing,row);
        Require(picked==new Rectangle(80,160+20*row+skip,20,height),"original directional art and mask slices");
        var (region,slice)=DirectionalLayer.HatRegions(FarmerDrawing.HatSource(tile,facing,0));
        Require(region==new Rectangle(80,160,20,80) && slice==new Rectangle(0,skip,20,height),
            "whole and split mask passes share the same hat views");
    }
}
Console.WriteLine("PASS four original hat views through left, right and rear turns, including split masks");
{
    // Use a travelling bright pin and one translucent edge. A simple
    // crossfade would leave two dim pins at the original locations.
    var stock=new Color[4*DirectionalLayer.HatPixels];
    var pins=new[]{4,8,8,12};
    for (int row=0;row<4;row++)
    {
        int start=row*DirectionalLayer.HatPixels;
        for(int x=0;x<20;x++) stock[start+200+x]=new Color(24,12,8,255);
        stock[start+200+pins[row]]=Color.White;
        stock[start+21]=new Color(16+row*5,8,0,64);
        stock[start+41]=new Color(40+row*52,0,0,255);
    }
    var ring=new Color[16*DirectionalLayer.HatPixels];
    var sampleHat=new Color[DirectionalLayer.HatPixels];
    DirectionalLayer.BuildViews(stock,ring,false);
    int[] order={0,1,3,2};
    for(int view=0;view<16;view++)
    {
        float turn=(view>8 ? view-16 : view)/4f;
        var mix=LayerBlend.At(turn);
        Require(mix.From==view && mix.To==(view+1)%16 && mix.Amount==0,"ordered 16-view ring");
        mix.Mix(ring,sampleHat);
        if (view%4==0)
            Require(sampleHat.AsSpan().SequenceEqual(stock.AsSpan(order[view/4]*400,400)),"unmodified cardinal hat");
        int pin=4+Math.Min(view,16-view);
        Require(sampleHat[200+pin]==Color.White && sampleHat.Count(c=>c==Color.White)==1,
            "hat detail moves one column per generated view");
        Require(sampleHat[21].A==64 && sampleHat[41].A==255,"mask opacity during interpolation");
        var halfway=LayerBlend.At(turn==2 ? -1.875f : turn+.125f);
        halfway.Mix(ring,sampleHat);
        Require(halfway.From==view && halfway.Amount==.5f && sampleHat[41]==
            Color.Lerp(ring[view*400+41],ring[((view+1)%16)*400+41],.5f),"linear blend between generated poses");
    }
    Require(LayerBlend.At(2)==LayerBlend.At(-2),"seamless hat rear wrap");
    for(int i=-2000;i<=2000;i++)
    {
        float angle=i*.001f;
        var mix=LayerBlend.At(angle);
        Require(Math.Abs(mix.HatWidth-(.86f+.14f*Math.Min(1,Math.Abs(angle))))<.00001f,"linear front-to-side width");
        Require(Math.Abs(MathF.IEEERemainder(mix.From+mix.Amount-4*angle,16))<.00001f,
            "continuous hat angle through the old half-turn switches");
    }
}
Console.WriteLine("PASS 16 hat directions, moving pin, 4001 yaw samples, smooth width, alpha and rear wrap");
foreach(var (facing,offset,flip) in new[] { (2,0,false), (1,32,false), (3,32,true), (3,96,false), (0,64,false) })
foreach(bool unique in new[]{false,true})
for(int row=0;row<4;row++)
{
    var source=new Rectangle(48,192+offset,16,32);
    var picked=FarmerDrawing.HairSource(source,facing,flip ? SpriteEffects.FlipHorizontally : SpriteEffects.None,row,unique);
    int target=new[]{0,32,unique ? 96 : 32,64}[row];
    Require(picked.Art==new Rectangle(48,192+target,16,32),"directional hair from any body direction");
    Require(picked.Flip==(row==2 && !unique ? SpriteEffects.FlipHorizontally : SpriteEffects.None),"left hair art");
    Require((facing==0 ? 14 : 15)+picked.PivotY==(row==3 ? 14 : 15),"original rear pivot");
}
Console.WriteLine("PASS all four hair views, including mirrored and unique left hairstyles");
foreach(bool unique in new[]{false,true})
{
    const int count=DirectionalLayer.HairPixels;
    var hairSheet=new Color[(unique ? 4 : 3)*count];
    for(int row=0;row<hairSheet.Length/count;row++)
    {
        int y=new[]{4,8,12,8}[row];
        for(int x=1;x<15;x++) hairSheet[row*count+y*16+x]=new Color(90+row*32,x*12,40,255);
    }
    var views=new Color[16*count];
    DirectionalLayer.BuildViews(hairSheet,views,true);
    var sampleHair=new Color[count];
    for(int v=0;v<16;v++)
    {
        var layer=LayerBlend.At((v>8 ? v-16 : v)/4f);
        layer.Mix(views,sampleHair);
        int y=4+Math.Min(v,16-v);
        Require(sampleHair[y*16+8].A==255 && sampleHair.Count(px=>px.A!=0)==14,
            "one moving fringe without ghost rows");
        if(v%4==0)
            for(int i=0;i<count;i++)
                Require(sampleHair[i]==(v==12 && !unique ? hairSheet[count+i/16*16+15-i%16] : hairSheet[v/4*count+i]),
                    "original and mirrored full-size hairstyle tiles");
    }
}
{
    const int size=DirectionalLayer.HairPixels;
    var fringe=new Color[3*size];
    var poses=new Color[16*size];
    for(int row=0;row<3;row++)
    for(int x=2;x<14;x++)
    for(int y=4;y<(x==4 ? 9+4*row : 9);y++)
        fringe[row*size+y*16+x]=Color.Brown;
    fringe[size+14*16+9]=Color.Brown;
    DirectionalLayer.BuildViews(fringe,poses,true);
    Require(poses[2*size+14*16+9].A==0 && poses[4*size+14*16+9]==Color.Brown,
        "no floating faded hair on the cheek, preserve original art");
    for(int view=0;view<=8;view++)
    for(int y=0;y<32;y++)
        Require(poses[view*size+y*16+4].A==(y>=4 && y<9+view ? 255 : 0),
            "connected sideburn without loose pixels");
}
foreach(int sign in new[]{-1,1})
for(int i=0;i<=100;i++)
{
    float t=i/100f;
    Require(Math.Abs(FarmerDrawing.HairPivot(2,sign*(1+t))-(1-2*t))<.00001f,
        "fringe and rear nape heights interpolate");
}
Console.WriteLine("PASS 16 hair views, moving fringe, continuous nape, native and mirrored left tiles");
FaceCamTab.Install(harmony, null!); // Patch against the isolated game's real menu methods without opening a game.
var drawMenu = AccessTools.Method(typeof(GameMenu), nameof(GameMenu.draw), new[] { typeof(SpriteBatch) });
Require(Harmony.GetPatchInfo(drawMenu).Transpilers.Any(t => t.owner == harmony.Id), "tab draw registration");
int cam = GameMenu.exitTab + 1;
Require(FaceCamTab.Neighbor(GameMenu.optionsTab,cam,Buttons.RightTrigger)==cam &&
    FaceCamTab.Neighbor(cam,cam,Buttons.RightTrigger)==GameMenu.exitTab &&
    FaceCamTab.Neighbor(GameMenu.exitTab,cam,Buttons.LeftTrigger)==cam &&
    FaceCamTab.Neighbor(cam,cam,Buttons.LeftTrigger)==GameMenu.optionsTab &&
    FaceCamTab.Neighbor(GameMenu.inventoryTab,cam,Buttons.RightTrigger)==-1 &&
    FaceCamTab.Neighbor(GameMenu.exitTab,-1,Buttons.LeftTrigger)==-1, "controller ordering and vanilla fallback");
for(int i=1;i<=5;i++)
{
    Require(FaceCamPage.FromTrack(i,0)==Settings.Min(i) && FaceCamPage.FromTrack(i,999)==Settings.Max(i) &&
        FaceCamPage.FromTrack(i,359)==Settings.Default(i),"slider clamping and midpoint");
    for(int x=270;x<450;x++)
        Require(FaceCamPage.FromTrack(i,x+1)>=FaceCamPage.FromTrack(i,x),"monotone slider");
}
var windows = new MenuFrames();
long seen=0;
var screen=new byte[PreviewPlane.Bytes];
Require(!windows.Raw.Read(screen,ref seen),"no phantom camera image");
windows.Raw.WriteBuffer[0]=77;
windows.Raw.Publish();
windows.Raw.WriteBuffer[0]=119;
Require(windows.Raw.Read(screen,ref seen) && seen==1 && screen[0]==77 && !windows.Raw.Read(screen,ref seen)
    && windows.Mesh.Published==0,"camera and mesh slots are independent, no incomplete display");
windows.Raw.Publish();
Require(windows.Raw.Read(screen,ref seen) && screen[0]==119 && seen==2,"newest complete raw frame");
var fitDir=Path.Combine(Path.GetTempPath(),"facecam-menu-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fitDir);
var fitFile=Path.Combine(fitDir,"fit.json");
var config=Path.Combine(fitDir,"config.json");
var warnings=new List<string>();
var prefs=new Settings();
prefs.Initialize(fitDir,warnings.Add);
Require(prefs.AtAngle(0)==HeadFit.Default,"clean preferences");
string legacy="{\"Left\":{\"HairX\":-999},\"Front\":{\"HatY\":-16},\"HeadHeight\":88,\"HeadWidth\":99,\"VideoSize\":106,\"ShowHair\":false,\"HatInclination\":-13}";
File.WriteAllText(fitFile,legacy);
File.WriteAllText(config,"{\"VideoSize\":108,\"ReceiveVideo\":false}");
prefs.Initialize(fitDir,warnings.Add);
Require(prefs.VideoScale==108 && prefs.AtAngle(-.5f).HairOffset.X==-30 && prefs.AtAngle(.5f).HatOffset.Y==-8 &&
    prefs.AtAngle(-2)==prefs.AtAngle(2) && prefs.AtAngle(0).HatInclination==-13,"import previous calibration");
prefs.Set(1,80); prefs.Set(2,120); prefs.Set(3,130); prefs.Set(4,10); prefs.Set(5,-5);
string stored=System.Text.Json.JsonSerializer.Serialize(prefs);
File.WriteAllText(config,stored);
var restored=System.Text.Json.JsonSerializer.Deserialize<Settings>(stored)!;
restored.Initialize(fitDir,warnings.Add);
var fit=restored.AtAngle(0);
Require(fit.Video==.8f && fit.Hair==1.2f && fit.Hat==1.3f && fit.HatOffset.Y==-26 && fit.HairOffset.Y==5 &&
    fit.PortraitScale(0,HeadTurn.SpritePixel)==new Vector2(.8f) &&
    fit.PortraitScale(1,HeadTurn.SpritePixel)==new Vector2(.8f) &&
    Vector2.Distance(fit.PortraitScale(2,HeadTurn.SpritePixel),new Vector2(.99f,.88f))<.000001f &&
    File.ReadAllText(fitFile)==legacy && warnings.Count==0,"independent scales and upward height preserve alignment");
Require(typeof(Settings).GetProperties().Select(p=>p.Name).OrderBy(n=>n).SequenceEqual(
    new[]{"HairHeight","HairScale","HatHeight","HatScale","VideoScale"}),"only five public preferences");
File.WriteAllText(fitFile,"{bad");
prefs=new Settings{ VideoScale=900, HairScale=-4, HatHeight=90, HairHeight=-88 };
prefs.Initialize(fitDir,warnings.Add);
Require(warnings.Count==1 && prefs.VideoScale==150 && prefs.HairScale==50 && prefs.HatHeight==60 &&
    prefs.HairHeight==-60 && File.ReadAllText(fitFile)=="{bad","invalid preferences fail safely");
File.Delete(fitFile);
File.Delete(config);
Directory.Delete(fitDir);
Console.WriteLine("PASS menu patches, five fit controls, isolated preview buffers, navigation, preferences and legacy calibration");
var motion = new TurnMotion();
Require(motion.Advance(2, 0)==0 && motion.Advance(1, 10)==0, "no turn snap");
float prev=0;
for (int tick=1;tick<=12;++tick)
{
    float angle = motion.Advance(1, 10+tick*17);
    Require(angle>prev && angle-prev<.13f, "smooth turn");
    prev=angle;
}
Require(prev==1 && motion.Advance(2,250)==1, "side endpoint");
float during=motion.Advance(2,342);
Require(during>0 && during<1 && motion.Advance(1,342)==during, "continuous reversal");
Require(motion.Advance(1,550)==1 && motion.Advance(3,550)==1 &&
        Math.Abs(motion.Advance(3,708))<.01 && motion.Advance(3,900)==-1, "through front");
Require(motion.Advance(0,920)==-1 && motion.Advance(0,1020)<-1 && motion.Advance(0,1115)==-2,
    "left to rear is continuous");
Require(motion.Advance(1,1120)==-2 && motion.Advance(1,1220)>1 && motion.Advance(1,1320)==1,
    "rear to right takes the short arc");
Require(motion.Advance(0,1350)==1 && motion.Advance(0,1450)>1, "right to rear");
var reverse=motion.Angle;
Require(motion.Advance(1,1450)==reverse && motion.Advance(1,1650)==1, "mid-back reversal");
for (int from=0;from<4;from++) for (int to=0;to<4;to++)
{
    var arc=new TurnMotion();
    float last=arc.Advance(from,0);
    Require(arc.Advance(to,0)==last,"first frame must not snap");
    for (int ms=10;ms<=330;ms+=10)
    {
        float next=arc.Advance(to,ms);
        float diff=Math.Abs(next-last);
        Require(Math.Min(diff,4-diff)<.09f,"continuous shortest turn");
        last=next;
    }
    Require(to==0 ? Math.Abs(last)==2 : last==(to==1 ? 1 : to==3 ? -1 : 0),"cardinal endpoints");
}
Console.WriteLine("PASS 16 direction pairs, rear wrap and forward/back reversal");
var pixels = new Color[HeadTurn.Size*HeadTurn.CanvasHeight];
var viewData = new byte[HeadTurn.ViewCount*HeadTurn.ViewBytes];
var rear = new Color[144];
for (int i=0; i<viewData.Length; i+=4)
{
    viewData[i]=(byte)(Math.Clamp(i/HeadTurn.ViewBytes-HeadTurn.Center+HeadTurn.Steps,0,24)*10);
    viewData[i+3]=255;
}
for (int n=-48;n<=48;n++)
{
    float angle=n/48f;
    HeadTurn.Compose(viewData,Color.SandyBrown,angle,pixels,rear);
    for (int i=0;i<pixels.Length;++i)
    {
        var px=pixels[i];
        Require(px.R<=px.A && px.G<=px.A && px.B<=px.A, "premultiplied edge during turn");
    }
    Require(Math.Abs(pixels[HeadTurn.Size*60+60].R-(angle+1)*120)<1.01f,"view interpolation");
}
// The extra rows above the forehead contain live hair, not skin fill.
Array.Clear(viewData);
for(int view=0;view<HeadTurn.ViewCount;view++)
for(int y=5;y<45;y++) for(int x=30;x<90;x++)
{
    int i=view*HeadTurn.ViewBytes+4*((y-HeadTurn.ViewTop)*HeadTurn.Edge+x-HeadTurn.FaceLeft(view));
    viewData[i]=32; viewData[i+1]=15; viewData[i+2]=89; viewData[i+3]=255;
}
foreach(float angle in new[]{-1f,-.37f,0f,.37f,1f})
{
    HeadTurn.Compose(viewData,Color.Tan,angle,pixels,rear);
    Require(pixels[10*HeadTurn.Size+60]==new Color(32,15,89,255),"crown keeps its live texture");
    Require(pixels[10*HeadTurn.Size+20].A==0,"no skin cap outside hair");
}
HeadTurn.Compose(viewData,Color.Tan,2f,pixels,rear);
Require(pixels.All(px=>px.A==0),"fully rear-facing hides webcam hair");
Console.WriteLine("PASS live webcam crown, profile turns and pixel-only rear");
var drawScale = FarmerDrawing.Scale * 4 / HeadTurn.SpritePixel;
Require(HeadTurn.Size*drawScale==120 && HeadTurn.Edge*drawScale==80*1.25, "25% larger face, same sprite");
Require(HeadTurn.FaceLeft(6)==4 && HeadTurn.FaceLeft(18)==10 && HeadTurn.FaceLeft(30)==16,
    "centered face and symmetric profile offsets");
Require(Math.Abs(HeadTurn.FaceTop+HeadTurn.Edge*.5+.69*1.25*51-(38+5+.69*102))<1,
    "chin remains registered to the neck");
// Keep the projected face intact. The only contours should be the black
// outline of the mesh and the smoothly shaded connection to the collar.
foreach(int d in new[]{-1,0,1})
{
    Array.Clear(viewData);
    int offset=HeadTurn.Center+d*HeadTurn.Steps;
    for(int y=10;y<95;y++) for(int x=10;x<85;x++)
    {
        int i=offset*HeadTurn.ViewBytes+4*((y+HeadTurn.Headroom)*HeadTurn.Edge+(d<0?HeadTurn.Edge-1-x:x));
        viewData[i]=220;
        viewData[i+3]=255;
    }
    HeadTurn.Compose(viewData,Color.SandyBrown,d,pixels,rear);
    Color At(int x,int y)=>pixels[y*120+(d<0?119-x:x)];
    int tip=d==0 ? 94 : 100;
    Require(At(tip,78).R==220 && At(tip,78).A==255,"unclipped face and nose");
    Require(At(tip+1,78).R>0 && At(tip+2,78)==Color.Black && At(tip+3,78).A==0,
        "one black pixel outside the shaded edge");
    Require(At(60,113).R==220 && At(60,119).A==255,"chin joins the collar");
    Require(At(61,119).R<At(61,114).R+1 && At(61,119).R>0,"shaded nape");
    Require(At(60,28).A==0 && At(60,29)==Color.Black && At(60,30).R==220,
        "no invented upper forehead when camera coverage starts lower");
    for(int y=31;y<110;y++)
    {
        int from=Enumerable.Range(0,120).First(x=>At(x,y).A>0);
        int to=Enumerable.Range(0,120).Last(x=>At(x,y).A>0);
        Require(At(from,y)==Color.Black && At(to,y)==Color.Black,"outside contour");
        Require(Enumerable.Range(from,to-from+1).All(x=>At(x,y).A==255),"no holes inside the face contour");
    }
}
Console.WriteLine("PASS mesh silhouette, single black contour, shaded cheek and connected collar");
foreach(int d in new[]{-1,1})
{
    Array.Clear(viewData);
    int offset=HeadTurn.Center+d*HeadTurn.Steps;
    for (int x=0;x<32;x++)
    for (int y=72;y<=100+x/2;y++)
    {
        int u=(d>0 ? 60+x : 59-x)-HeadTurn.FaceLeft(offset);
        int i=offset*HeadTurn.ViewBytes+4*((y-HeadTurn.ViewTop)*HeadTurn.Edge+u);
        viewData[i]=190;
        viewData[i+3]=255;
    }
    HeadTurn.Compose(viewData,Color.Tan,d,pixels,rear);
    Color Jaw(int x,int y)=>pixels[y*120+(d>0 ? 60+x : 59-x)];
    Require(Jaw(14,109)==Color.Black && Jaw(14,110).A==0 && Jaw(14,108).R>0 &&
        Jaw(22,113)==Color.Black && Jaw(22,114).A==0,"angled jawline and one-pixel lower edge");
}
Console.WriteLine("PASS sloped jawline on both profiles");
// An open jaw can pass the original neck pivot. Only the webcam chin
// extends into these rows and turning away must clear them entirely.
foreach (int d in new[]{-1,0,1})
{
    Array.Clear(viewData);
    int view=HeadTurn.Center+d*HeadTurn.Steps;
    int mid=60+d*20;
    for (int y=80;y<=131;y++) for (int x=mid-8;x<=mid+8;x++)
    {
        int i=view*HeadTurn.ViewBytes+4*((y-HeadTurn.ViewTop)*HeadTurn.Edge+x-HeadTurn.FaceLeft(view));
        viewData[i]=201;
        viewData[i+3]=255;
    }
    HeadTurn.Compose(viewData,Color.Tan,d,pixels,rear);
    Require(pixels[130*HeadTurn.Size+mid].R==201 && pixels[131*HeadTurn.Size+mid]==Color.Black &&
        pixels[132*HeadTurn.Size+mid].A==0,"unclipped open jaw with outlined bottom");
    HeadTurn.Compose(viewData,Color.Tan,2f,pixels,rear);
    Require(pixels.Skip(HeadTurn.Size*HeadTurn.Size).All(c=>c.A==0),"no jaw below rear nape");
}
Console.WriteLine("PASS open jaw below the neck pivot in front and both profiles");
// A short, steep forehead must not trigger a skin-coloured cap.
foreach (int d in new[]{-1,1})
{
    Array.Clear(viewData);
    int offset=HeadTurn.Center+d*HeadTurn.Steps;
    for(int y=25;y<=68;y++) for(int x=82-(y-25);x<=86+Math.Min(4,(y-25)/4);x++)
    {
        int u=(d>0 ? x : 119-x)-HeadTurn.FaceLeft(offset);
        int i=offset*HeadTurn.ViewBytes+4*((y-HeadTurn.ViewTop)*HeadTurn.Edge+u);
        viewData[i]=210;
        viewData[i+3]=255;
    }
    HeadTurn.Compose(viewData,Color.Tan,d,pixels,rear);
    Color AtBrow(int x,int y)=>pixels[y*120+(d>0?x:119-x)];
    Require(Enumerable.Range(0,120).All(x=>AtBrow(x,24).A==0),"no false forehead above hairline");
    Require(AtBrow(84,25)==Color.Black && AtBrow(84,26).R==210 && AtBrow(84,50).R==210,
        "outline stays on actual forehead, no extra filled section");
}
Console.WriteLine("PASS timed turns, mid-turn reversal, 97 sub-frame poses");
var palette = new FacePalette();
void PaintCheek(int dir, Color sample)
{
    int start=(HeadTurn.Center+dir*HeadTurn.Steps)*HeadTurn.ViewBytes;
    for(int y=49;y<67;y++) for(int x=37;x<55;x++)
    {
        int p=start+4*((y+HeadTurn.Headroom)*HeadTurn.Edge+(dir>0 ? x : HeadTurn.Edge-1-x));
        var c=y==50 ? Color.White : y==52 ? Color.Transparent : sample;
        viewData[p]=c.R; viewData[p+1]=c.G; viewData[p+2]=c.B; viewData[p+3]=c.A;
    }
}
Array.Clear(viewData);
var warm=new Color(187,118,83);
var cool=new Color(109,83,71);
PaintCheek(1,warm);
PaintCheek(-1,cool);
palette.Update(viewData);
Require(palette.Right==warm && palette.Left==cool,"per-side color, transparent and highlight rejection");
var shaded=new Color[144];
var side=Enumerable.Repeat(Color.SandyBrown,144).ToArray();
side[0]=Color.Transparent;
side[1]=new Color(50,17,6);
FacePalette.Shade(side,shaded,palette.Right);
Require(shaded[0].A==0 && shaded[1].R<shaded[2].R && shaded[2]==warm,"pixel shading and alpha");
Array.Clear(viewData);
palette.Update(viewData);
Require(palette.Right==warm && palette.Left==cool,"no drift on missing sample");
PaintCheek(1,cool);
palette.Update(viewData);
Require(palette.Right.R<warm.R && palette.Right.R>160,"smooth light changes");
Console.WriteLine("PASS independent cheek samples, shading, outlier rejection and stable lighting");
var sheet=new Color[16*80];
for(int y=69;y<78;y++) for(int x=5;x<11;x++) sheet[y*16+x]=warm;
for(int x=4;x<12;x++) sheet[78*16+x]=Color.Magenta;
HeadTurn.BuildRear(sheet,rear);
Require(rear.Count(c=>c==Color.Magenta)==0 && rear.Skip(132).Count(c=>c.A!=0)==2,
    "no magnified shoulder stripe across nape");
foreach(int dir in new[]{-1,1})
{
    int stages=0;
    for(int n=0;n<=24;n++)
    {
        HeadTurn.Compose(viewData,cool,dir*(1+n/24f),pixels,rear);
        if(n>0 && n<24 && pixels[60*120+62]!=warm) stages++;
        Require(pixels.All(c=>c.R<=c.A && c.G<=c.A && c.B<=c.A),"rear premultiplication");
    }
    Require(stages>=10 && pixels.Skip(119*120).Count(c=>c.A>0)==20 &&
        pixels.All(c=>c==Color.Transparent || c==warm),"rear fully pixelated from each side");
}
Console.WriteLine("PASS smooth rear coverage, no camera at back and no magnified shoulders");
Require(Marshal.SizeOf<HeadPose>()==12 && !new HeadPose(float.NaN,0,0).Valid,"native pose layout and bounds");
var tracked=new HeadPose(.82f,.31f,-.27f);
foreach(float body in new[]{-2f,-1f,0,1f,2f})
{
    var orientation=new HeadOrientation();
    orientation.Advance(body,default,0);
    Require(orientation.Angle==body && orientation.Rotation==0 && orientation.SeatY==0,"neutral pose preserves saved fit");
    orientation.Advance(body,tracked,16);
    bool back=Math.Abs(body)==2;
    float expected=back ? -tracked.Yaw/MathHelper.PiOver2 : tracked.Yaw/(78f*MathF.PI/180);
    Require(MathF.IEEERemainder(orientation.Angle-body,4)/expected is >.8f and <.95f,"responsive but interpolated webcam yaw");
    orientation.Advance(body,tracked,520);
    float delta=MathF.IEEERemainder(orientation.Angle-body,4);
    Require(Math.Abs(delta-expected)<.001f && Math.Abs(orientation.Angle)<=2,"independent head turn and rear wrap");
    var projected=HeadOrientation.Project(orientation.Angle,tracked.Pitch,tracked.Roll);
    float expectedTilt=back ? tracked.Roll+HeadOrientation.Project(orientation.Angle,tracked.Pitch,0).Rotation : projected.Rotation;
    Require(Math.Abs(orientation.Rotation-expectedTilt)<.001f &&
        Math.Abs(orientation.Inclination-projected.Inclination)<.001f,"shared tilt");
    if (body==0) Require(LayerBlend.At(orientation.Angle).From==2 && orientation.SeatY>0,"turn interpolates toward right hat and nod lowers seat");
}
foreach(int sign in new[]{-1,1})
{
    var tilt=new HeadOrientation();
    tilt.Advance(sign,new HeadPose(0,.3f,0),0);
    Require(Math.Abs(tilt.Rotation-sign*.3f)<.001f && Math.Abs(tilt.SeatY)<.001f,"profile nod around neck");
    tilt.Advance(sign,new HeadPose(0,0,.33f),300);
    Require(Math.Abs(tilt.Rotation)<.001f && Math.Abs(tilt.Inclination+sign*.33f)<.001f,
        "sideways lean changes inclination instead of nodding in profile");
    tilt.Advance(2*sign,new HeadPose(0,0,.33f),600);
    Require(Math.Abs(tilt.Rotation-.33f)<.001f && Math.Abs(tilt.Inclination)<.001f,"rear lean follows the player");
    tilt.Advance(0,new HeadPose(0,0,.33f),900);
    Require(Math.Abs(tilt.Rotation-.33f)<.001f && Math.Abs(tilt.Inclination)<.001f,"front lean stays level");
    tilt.Advance(0,new HeadPose(0,sign*.3f,sign*.4f),1200);
    Require(Math.Abs(tilt.Rotation-sign*.4f)<.001f && sign*tilt.SeatY>0,"frontal tilt and hat seating");
}
{
    foreach(int approach in new[]{-1,1})
    foreach(float yaw in new[]{-.96f,-.45f,0,.45f,.96f})
    foreach(float roll in new[]{-.36f,.36f})
    {
        var orientation=new HeadOrientation();
        for(int i=0;i<=128;i++)
        {
            float lastAngle=orientation.Angle,lastRoll=orientation.Rotation;
            orientation.Advance(approach*(1+i/128f),new HeadPose(yaw,0,roll),16*i);
            if(i>0) Require(Math.Abs(MathF.IEEERemainder(orientation.Angle-lastAngle,4))<.03f &&
                Math.Abs(orientation.Rotation-lastRoll)<.025f,"discontinuity from side to rear");
        }
        float change=MathF.IEEERemainder(orientation.Angle-2*approach,4)*MathHelper.PiOver2;
        Require(Math.Abs(change+yaw)<.0001f && Math.Abs(orientation.Rotation-roll)<.0001f,
            "rear yaw and lean must each follow the player one-to-one");
        if (yaw!=0) Require(Math.Sign(orientation.Angle)==Math.Sign(yaw),"wrong profile from behind");
    }
    Console.WriteLine("PASS rear one-to-one yaw and lean, profile direction and smooth transitions from both sides");
    var rows=Enumerable.Range(0,HeadTurn.ViewCount).Select(i=>(i-HeadTurn.Center)*.5f).ToArray();
    var prior=rows.Select(x=>x-6).ToArray();
    var atlas=new Color[256*256];
    for(int y=0;y<256;y++)for(int x=0;x<256;x++)
        if(y%16<=4+y/48+(x/16)%3)atlas[y*256+x]=Color.White;
    var fringe=new float[256];
    PoseAtlas.MeasureFringe(atlas,fringe);
    for(int i=-48;i<=48;i++)
    {
        float angle=i/48f;
        var eyePose=new HeadOrientation();
        eyePose.Advance(angle,default,0);
        eyePose.AnchorEyes(rows,prior,.25f);
        Require(Math.Abs(eyePose.SeatY-(angle*6-4.5f))<.001f,"interpolated near eye after hold");
        for(int row=0;row<16;row++)
        {
            var cell=PoseAtlas.Cell(angle,(row-7)*.38f/(row<7?7:8));
            float edge=fringe[row*16+cell.X/16];
            float corrected=edge+PoseAtlas.FringeShift(fringe,cell,angle);
            Require(Math.Abs(corrected-fringe[7*16])<.001f,"eye to fringe distance changed");
        }
    }
    Require(PoseAtlas.FringeShift(fringe,PoseAtlas.Cell(2,.38f),2)==0,"rear sprite retains its nape");
    Console.WriteLine("PASS anchored fringe through 97 angles, 16 inclinations and recovery");
}
var upwards=new HeadOrientation();
upwards.Advance(0,new HeadPose(0,-.38f,0),0);
int before=PoseAtlas.Cell(0,upwards.Inclination).Y;
upwards.Advance(0,new HeadPose(0,-.56f,0),500);
Require(new HeadPose(0,-.56f,0).Valid && before>0 && PoseAtlas.Cell(0,upwards.Inclination).Y==0,
    "upward tracking extends beyond the old limit");
Console.WriteLine("PASS facing-relative lean, nod, extended upward range, rear wrap and hat seating");
var live = new Frame(new byte[4], 100, 5, new byte[]{1,2}, viewData) {Pose=tracked};
var held = Frame.Hold(live)!;
Require(Frame.Hold(null)==null && Frame.Hold(live with {Views=null})==null, "no face before acquisition");
Require(held.Frozen && held.Pose==tracked && held.Payload==null && ReferenceEquals(held.Views,live.Views) &&
    ReferenceEquals(Frame.Hold(held),held), "reuse last good pose without duplicate video");
Require(held.Visible(60000) && !held.Visible(60000,101) && !live.Visible(60000) &&
    live.Visible(60000,remoteHold:true), "hold only on current map with active publisher");
var resumed = new Frame(new byte[4],60001,6,new byte[]{3},new byte[viewData.Length]);
Require(resumed.Visible(60002,101) && !resumed.Frozen && resumed.Payload!=null, "resume live video");
Console.WriteLine("PASS freeze, no repeated payload, map reset, stale timeout and recovery");
{
    var moderate=new HeadOrientation();
    moderate.Advance(0,default,0);
    moderate.Advance(0,new HeadPose(.34f,0,0),35);
    Require(moderate.Angle is >.15f and <.22f,"medium turn snapped after one long render");
    moderate.Advance(0,new HeadPose(.34f,0,0),250);
    Require(Math.Abs(moderate.Angle-.25f)<.002f,"medium turn did not settle");
    var quick=new HeadOrientation();
    quick.Advance(0,default,0);
    for(int i=1;i<=12;i++)
    {
        float direction=i%2==0 ? 1 : -1;
        quick.Advance(0,new HeadPose(direction*.6f,0,0),33*i);
        Require(quick.Angle*direction>.4f,"quick alternating head turn lost to smoothing");
    }
    var fade=new Reacquisition();
    var oldPose=new HeadPose(.31f,-.5f,0);
    fade.Begin(viewData,oldPose,50,700);
    var start=fade.Advance(50,default,out var frozenPose);
    var half=fade.Advance(140,default,out var middle);
    Require(start==0 && frozenPose==oldPose && Math.Abs(half-.5f)<.001f &&
        Math.Abs(middle.Pitch+.25f)<.001f,"resume eases from the held orientation");
    var retained=Enumerable.Repeat(Color.Red,pixels.Length).ToArray();
    Array.Fill(pixels,Color.Blue);
    fade.Blend(retained,pixels,half,0,default);
    Require(pixels.All(c=>c.R is >=126 and <=129 && c.B is >=126 and <=129 && c.A==255),"resume blends live texture");
    Require(fade.Advance(231,default,out var final)==1 && final==default && fade.Held==null,
        "release held image once recovery finishes");
    Console.WriteLine("PASS 12 rapid turn reversals, recovery pose, texture ramp and release");
}
Require(Native.ModuleName(OSPlatform.Windows,Architecture.X64)=="FaceCamNative.dll" &&
    Native.ModuleName(OSPlatform.Linux,Architecture.X64)=="libFaceCamNative.so" &&
    Native.ModuleName(OSPlatform.OSX,Architecture.X64)=="libFaceCamNative.dylib" &&
    Native.ModuleName(OSPlatform.OSX,Architecture.Arm64)=="libFaceCamNative.dylib" &&
    Native.ModuleName(OSPlatform.Linux,Architecture.X86)==null,"native library by game architecture");
Native.Bind(Path.GetFullPath(args[0]));
using (var projector = new ProfileProjector())
    Require(projector.Project(new byte[Native.RgbaSize],out _,out _) == null, "blank profile fallback");
IntPtr decoder = Native.fc_decoder();
Require(decoder != IntPtr.Zero, "native bind");
Require(Native.fc_decode(decoder, new byte[7], 7, new byte[Native.RgbaSize]) == 0, "native reject");
Native.fc_free(decoder);
using var input = new BinaryReader(File.OpenRead(args[1]));
var frames = Enumerable.Range(0, 12).Select(_ => input.ReadBytes(input.ReadInt32())).ToArray();
foreach (int count in new[] {2, 4})
{
    using var first = new Receiver();
    var decoders = new List<Receiver> {first};
    for (int i = 2; i < count; ++i) decoders.Add(new Receiver());
    var me = On();
    var friends = decoders.Select(_ => On()).ToArray();
    long elapsed = 0;
    for (int i = 0; i < frames.Length; ++i)
    {
        if (i == 2) continue; // deliberate packet loss before two dependent frames
        long now = Environment.TickCount64;
        for (int j = 0; j < decoders.Count; ++j)
        {
            byte[] data = Wire.Pack(me.Stream, friends[j].Epoch, (uint)i + 1, frames[i]);
            Require(Wire.Read(data, me.Stream, friends[j].Epoch, out uint seq), "loopback header");
            decoders[j].Push(new Incoming(data[Wire.Header..], seq, now));
        }
        if (i == 3 || i == 4)
        {
            Thread.Sleep(20);
            Require(decoders.All(d => d.Latest?.Sequence == 2), "wait for keyframe after loss");
            continue;
        }
        Require(SpinWait.SpinUntil(() => decoders.All(d => d.Latest?.Sequence == i + 1), 1500), "loopback delivery");
        elapsed += Environment.TickCount64 - now;
        foreach (var feed in decoders)
        {
            // Loopback sends solid circles. No face or pose should be invented.
            Require(feed.Latest!.Views==null && feed.Latest.Pose==default,"non-face video has no pose");
            var rgba = feed.Latest.Rgba;
            Require(rgba[3] == 0 && rgba[0] == 0 && rgba[1] == 0 && rgba[2] == 0 &&
                rgba[(64*128+64)*4+3] == 255, "mask decode");
        }
    }
    foreach (var feed in decoders) feed.Dispose();
    Console.WriteLine($"PASS {count}-player VP8 loopback including packet loss. Mean fan-out + decode {elapsed/9.0:F1} ms");
}
Console.WriteLine($"PASS native DLL interop. Test process peak {Process.GetCurrentProcess().PeakWorkingSet64/1048576} MiB");
