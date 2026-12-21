using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;

namespace FarmerFaceCam;

public sealed class ModEntry : Mod
{
    private readonly Dictionary<long, Frame> uploaded = new();
    internal Settings Options { get; private set; } = new();
    internal bool CameraOn => camera != null;
    private string? cameraError;
    private long? saveAt;
    internal bool SaveFailed { get; private set; }
    private string assets = "";
    private Camera? camera;
    internal readonly MenuPreview Preview = new();
    private bool previewVisible;
    private bool loggedRaw, loggedMesh;
    private bool localPreview;
    private Coop? coop;
    private long retryAt;
    private bool warned;
    private Harmony? harmony;

    public override void Entry(IModHelper helper)
    {
        Options = helper.ReadConfig<Settings>();
        Options.Initialize(helper.DirectoryPath, message => Monitor.Log(message, LogLevel.Warn));
        FarmerDrawing.Fitting = Options;
        assets = Path.Combine(helper.DirectoryPath, "assets");
        try
        {
            Native.Bind(assets);
            harmony = new Harmony(ModManifest.UniqueID);
            FarmerDrawing.Install(harmony);
            FaceCamTab.Install(harmony, this);
        }
        catch (Exception ex)
        {
            Monitor.Log($"FaceCam disabled. Couldn't load the native library or install the game patches. {ex}", LogLevel.Error);
            return;
        }

        helper.Events.GameLoop.GameLaunched += (_,_) =>
        {
            PoseAtlas? Load(string name)
            {
                try { return new PoseAtlas(Game1.graphics.GraphicsDevice,assets,name); }
                catch(Exception ex)
                {
                    Monitor.Log($"Using standard views for {name}. {ex.Message}",LogLevel.Warn);
                    return null;
                }
            }
            PoseAtlas.Hat=Load("straw-hat");
            PoseAtlas.Hair=Load("swept-hair");
        };
        helper.Events.Display.MenuChanged += (_, e) =>
        {
            if (e.OldMenu is StardewValley.Menus.GameMenu) LeavePage();
        };
        helper.Events.GameLoop.UpdateTicked += Update;
        helper.Events.GameLoop.ReturnedToTitle += (_, _) => Stop();
        helper.Events.Player.Warped += (_, e) =>
        {
            if (e.IsLocalPlayer) { camera?.Invalidate(); coop?.Invalidate(); ClearHeads(); }
        };
        helper.Events.Multiplayer.ModMessageReceived += (_, e) =>
        {
            try { coop?.Message(e); }
            catch (Exception ex) { NetworkError(ex); }
        };
        helper.Events.Multiplayer.PeerDisconnected += (_, e) =>
        {
            Forget(e.Peer.PlayerID);
            try { coop?.Remove(e.Peer.PlayerID); }
            catch (Exception ex) { NetworkError(ex); }
        };
        Monitor.Log("FaceCam ready. Camera off. Open the FaceCam tab next to Exit.", LogLevel.Info);
    }

    internal void ToggleCamera()
    {
        if (camera != null) { StopCamera(); return; }
        if (!Context.IsWorldReady || Context.IsSplitScreen) return;
        cameraError = null;
        localPreview = !Context.IsMultiplayer;
        loggedRaw = loggedMesh = false;
        try { camera = new Camera(assets); }
        catch (Exception ex) { CameraFailed(ex.Message); }
    }

    private void CameraFailed(string reason)
    {
        StopCamera();
        cameraError = "Unavailable. Check camera access.";
        Monitor.Log($"Camera stopped. {reason}", LogLevel.Warn);
    }

    internal void RefreshPage()
    {
        previewVisible = true;
        if (camera != null) Preview.Refresh(camera);
    }

    private void LeavePage()
    {
        previewVisible = false;
        if (camera != null) camera.Monitor = null;
        Preview.Dispose();
        FlushOptions();
    }

    internal string CameraStatus()
    {
        if (Context.IsSplitScreen) return "Unavailable in split-screen";
        if (cameraError != null) return cameraError;
        if (camera == null) return Context.IsMultiplayer ? "Off  -  Enable to share on this map" : "Off";
        if (Preview.RawCount == 0) return "Starting camera...";
        if (!camera.Prepared) return "Loading face tracking...";
        string scope = localPreview ? "Local only" : $"Sharing on this map  -  {coop?.Audience ?? 0} viewers";
        if (camera.Latest is not { } frame) return "Looking for a face";
        return frame.Frozen ? $"Frame held  -  {scope}" : scope;
    }

    internal void OptionsChanged()
    {
        saveAt = Environment.TickCount64 + 300;
    }

    internal void FlushOptions()
    {
        if (saveAt == null) return;
        saveAt = null;
        try { Helper.WriteConfig(Options); SaveFailed = false; }
        catch (Exception ex)
        {
            SaveFailed = true;
            Monitor.Log($"Couldn't store FaceCam preferences. {ex.Message}", LogLevel.Warn);
        }
    }

    private void StopCamera()
    {
        camera?.Dispose();
        camera = null;
        Preview.Dispose();
        if (Context.IsWorldReady) Forget(Game1.player.UniqueMultiplayerID);
        coop?.StopPublishing();
    }

    private void Stop()
    {
        StopCamera();
        cameraError = null;
        FlushOptions();
        coop?.Dispose();
        coop = null;
        ClearHeads();
        retryAt = 0;
        warned = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Stop();
            PoseAtlas.Hat?.Dispose();
            PoseAtlas.Hair?.Dispose();
            PoseAtlas.Hat=PoseAtlas.Hair=null;
        }
        base.Dispose(disposing);
    }

    private void NetworkError(Exception ex)
    {
        coop?.Dispose();
        coop = null;
        retryAt = Environment.TickCount64 + 10000;
        if (!warned) Monitor.Log($"Steam face sharing unavailable. Local display only. {ex.Message}", LogLevel.Warn);
        warned = true;
    }

    private void Update(object? sender, UpdateTickedEventArgs e)
    {
        if (previewVisible && (Game1.activeClickableMenu is not StardewValley.Menus.GameMenu menu ||
            menu.GetCurrentPage() is not FaceCamPage)) LeavePage();
        if (saveAt is long due && Environment.TickCount64 >= due) FlushOptions();
        if (!Context.IsWorldReady || Context.IsSplitScreen)
        {
            if (camera != null || coop != null || uploaded.Count > 0) Stop();
            return;
        }
        // A solo preview must never start transmitting when a farm goes online.
        if(camera!=null && localPreview==Context.IsMultiplayer) StopCamera();
        if(!Context.IsMultiplayer && coop!=null) { coop.Dispose(); coop=null; }
        long now = Environment.TickCount64;
        if (camera?.Error is string reason)
        {
            CameraFailed(reason);
        }
        if (camera is { } activeCamera)
        {
            long raw = Interlocked.Read(ref activeCamera.FirstRaw);
            long mesh = Interlocked.Read(ref activeCamera.FirstMesh);
            if (!loggedRaw && raw != 0)
            {
                loggedRaw = true;
                Monitor.Log($"First camera frame in {raw-activeCamera.Started} ms.", LogLevel.Debug);
            }
            if (!loggedMesh && mesh != 0)
            {
                loggedMesh = true;
                Monitor.Log($"First fitted face in {mesh-activeCamera.Started} ms.", LogLevel.Debug);
            }
        }
        Frame? local = camera?.Latest;
        try
        {
            if (Context.IsMultiplayer && coop == null && now >= retryAt)
                coop = new Coop(Helper.Multiplayer, ModManifest.UniqueID);
            coop?.Tick(local);
        }
        catch (Exception ex) { NetworkError(ex); }

        try
        {
            long me = Game1.player.UniqueMultiplayerID;
            if (local != null)
            {
                Upload(me,local);
                if (!local.Frozen && FarmerDrawing.Profiles.TryGetValue(me,out var own))
                    own.LiveYaw=camera?.LiveYaw(now);
            }
            else Forget(me);
            var active = new HashSet<long> {me};
            if (coop != null)
            {
                foreach (var (id, frame) in coop.Frames)
                {
                    if (frame == null) continue;
                    active.Add(id);
                    Upload(id, frame);
                }
            }
            foreach (var id in uploaded.Keys.ToArray())
                if (!active.Contains(id)) Forget(id);
        }
        catch (Exception ex)
        {
            Monitor.Log($"FaceCam stopped after texture upload failed. {ex.Message}", LogLevel.Warn);
            Stop();
        }
    }

    private void Upload(long id, Frame frame)
    {
        if (uploaded.TryGetValue(id, out var last) && ReferenceEquals(last, frame)) return;
        // A decoded frame can be valid VP8 but lack a usable mesh. Leave
        // the last complete pose in place while this feed remains active.
        if (frame.Views == null) return;
        if (!FarmerDrawing.Heads.TryGetValue(id, out var texture) || texture.IsDisposed)
            FarmerDrawing.Heads[id] = new Texture2D(Game1.graphics.GraphicsDevice, HeadTurn.Size, HeadTurn.CanvasHeight);
        if (!FarmerDrawing.Profiles.TryGetValue(id, out var turn))
            FarmerDrawing.Profiles[id] = turn = new HeadTurn();
        if (last!=null && !frame.Frozen && !ReferenceEquals(last.Views,frame.Views) &&
            (last.Frozen || frame.At-last.At>170))
            turn.Resume(Environment.TickCount64,frame.At-last.At);
        turn.SetViews(frame.Views,frame.Pose);
        turn.EyeOffsets=frame.EyeOffsets;
        uploaded[id] = frame;
    }

    private void Forget(long id)
    {
        uploaded.Remove(id);
        if (FarmerDrawing.Heads.Remove(id, out var texture)) texture.Dispose();
        if (FarmerDrawing.Profiles.Remove(id, out var turn)) turn.Dispose();
    }

    private void ClearHeads()
    {
        foreach (var texture in FarmerDrawing.Heads.Values) texture.Dispose();
        FarmerDrawing.Heads.Clear();
        foreach (var turn in FarmerDrawing.Profiles.Values) turn.Dispose();
        FarmerDrawing.Profiles.Clear();
        uploaded.Clear();
    }
}
