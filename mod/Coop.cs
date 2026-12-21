using System.Reflection;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Network;

namespace FarmerFaceCam;

internal sealed class Coop : IDisposable
{
    private sealed class Peer
    {
        internal readonly ulong Steam;
        internal Presence State = new();
        internal long Updated;
        internal long Greeted, ResumeUntil;
        internal uint Sent;
        internal uint Accepted;
        internal Receiver? Feed;
        internal bool Open;
        internal Peer(ulong steam) => Steam = steam;
        internal void Reset()
        {
            Feed?.Dispose();
            Feed = null;
            Sent = Accepted = 0;
            Greeted = ResumeUntil = 0;
        }
    }

    private const string Roster = "Roster/1", State = "Presence/1";
    private readonly IMultiplayerHelper multiplayer;
    private readonly string mod;
    private readonly SteamVideo steam = new();
    private readonly Dictionary<long, Peer> peers = new();
    private readonly Presence self = new();
    private long nextSync, lastHost;
    private static readonly MethodInfo? SteamServer = FindSteamServer();
    internal int Audience { get; private set; }
    internal bool Ready => Context.IsMainPlayer || lastHost != 0;
    internal IEnumerable<KeyValuePair<long, Frame?>> Frames
    {
        get
        {
            long now = Environment.TickCount64;
            foreach (var (id, peer) in peers)
            {
                var frame = peer.Feed?.Latest;
                // Tick removes the feed on map exit, disabled camera, or
                // heartbeat timeout. Only an authorized live stream can hold.
                if (frame?.Visible(now, remoteHold: peer.State.Holding || now < peer.ResumeUntil) == true)
                    yield return new(id, frame);
            }
        }
    }

    internal Coop(IMultiplayerHelper multiplayer, string mod)
    {
        this.multiplayer = multiplayer;
        this.mod = mod;
    }

    private static MethodInfo? FindSteamServer()
    {
        // SteamNetServer is internal in 1.6.15. Ask GameServer for its real
        // authenticated connection map rather than accepting claimed Steam IDs.
        var type = typeof(GameServer).Assembly.GetType("StardewValley.SDKs.Steam.SteamNetServer");
        return type == null ? null : typeof(GameServer).GetMethod("GetServer")?.MakeGenericMethod(type);
    }

    private Dictionary<long, ulong> HostRoster()
    {
        var result = new Dictionary<long, ulong> { [Game1.player.UniqueMultiplayerID] = steam.Local };
        if (Game1.server == null || SteamServer?.Invoke(Game1.server, null) is not Server server) return result;
        foreach (var peer in multiplayer.GetConnectedPlayers())
        {
            if (peer.GetMod(mod) != null && ulong.TryParse(server.getUserId(peer.PlayerID), out var steamId)
                && steamId != 0 && !result.ContainsValue(steamId)) result.Add(peer.PlayerID, steamId);
        }
        return result;
    }

    private void Apply(Dictionary<long, ulong> roster)
    {
        if (roster.Count > 8 || !roster.TryGetValue(Game1.player.UniqueMultiplayerID, out var me)
            || me != steam.Local || roster.Values.Any(v => v == 0)
            || roster.Values.Distinct().Count() != roster.Count) return;
        foreach (var id in peers.Keys.ToArray())
            if (!roster.TryGetValue(id, out var next) || peers[id].Steam != next) Remove(id);
        foreach (var (id, steamId) in roster)
            if (id != Game1.player.UniqueMultiplayerID && !peers.ContainsKey(id) &&
                multiplayer.GetConnectedPlayer(id)?.GetMod(mod) != null)
            {
                peers.Add(id, new Peer(steamId));
                nextSync = 0;
            }
        lastHost = Environment.TickCount64;
    }

    internal void Message(ModMessageReceivedEventArgs e)
    {
        if (e.FromModID != mod || !Context.IsWorldReady) return;
        long id = e.FromPlayerID;
        if (e.Type == Roster && !Context.IsMainPlayer && id == Game1.MasterPlayer.UniqueMultiplayerID &&
            multiplayer.GetConnectedPlayer(id)?.IsHost == true)
        {
            var roster = e.ReadAs<Dictionary<long, ulong>>();
            if (roster != null && roster.ContainsKey(id)) Apply(roster);
        }
        if (e.Type != State || !peers.TryGetValue(id, out var peer)) return;
        var incoming = e.ReadAs<Presence>();
        if (incoming?.Map == null || incoming.Map.Length > 512 || incoming.Epoch == 0) return;
        if (peer.State.Epoch != incoming.Epoch || peer.State.Stream != incoming.Stream) peer.Reset();
        else if (peer.State.Holding && !incoming.Holding)
            peer.ResumeUntil = Environment.TickCount64 + Wire.ExpiryMs;
        peer.State = incoming;
        peer.Updated = Environment.TickCount64;
    }

    internal void Remove(long id)
    {
        nextSync = 0;
        if (!peers.Remove(id, out var peer)) return;
        peer.Reset();
        if (peer.Open) steam.Close(peer.Steam);
    }

    internal void Invalidate()
    {
        self.Epoch = 0;
        StopPublishing();
        foreach (var peer in peers.Values) peer.Reset();
    }

    internal void StopPublishing()
    {
        self.Stream = 0;
        self.Holding = false;
        Audience = 0;
        nextSync = 0;
    }

    private void Send<T>(T value, string name) where T : class
    {
        if (peers.Count > 0) multiplayer.SendMessage(value, name, new[] {mod}, peers.Keys.ToArray());
    }

    internal void Tick(Frame? frame)
    {
        long now = Environment.TickCount64;
        var location = Game1.player.currentLocation;
        string map = location?.NameOrUniqueName ?? "";
        if (self.Map != map || !self.Receiving || self.Epoch == 0)
        {
            Invalidate();
            self.Map = map;
            self.Receiving = true;
            self.Epoch = Wire.Nonce();
        }
        if (self.Holding != (frame?.Frozen == true))
        {
            self.Holding = frame?.Frozen == true;
            nextSync = 0;
        }
        if ((self.Stream != 0) != (frame != null))
        {
            self.Stream = frame == null ? 0 : Wire.Nonce();
            nextSync = 0;
            foreach (var peer in peers.Values) peer.Sent = 0;
        }
        if (!Context.IsMainPlayer && lastHost != 0 && now - lastHost >= Wire.MaxAgeMs)
        {
            lastHost = 0;
            foreach (var id in peers.Keys.ToArray()) Remove(id);
        }
        if (now >= nextSync)
        {
            if (Context.IsMainPlayer)
            {
                var roster = HostRoster();
                Apply(roster);
                Send(roster, Roster);
            }
            Send(self, State);
            nextSync = now + Wire.HeartbeatMs;
        }

        Audience = 0;
        var eligible = new Dictionary<ulong, Peer>();
        foreach (var (id, peer) in peers)
        {
            bool nearby = location != null && location.farmers.Any(f => f.UniqueMultiplayerID == id)
                && multiplayer.GetConnectedPlayer(id)?.GetMod(mod) != null;
            var age = now - peer.Updated;
            bool sending = Wire.CanSend(self, peer.State, nearby, age);
            bool watching = Wire.CanSend(peer.State, self, nearby, age);
            if (!watching && peer.Feed != null) peer.Reset();
            if (!sending && !watching)
            {
                if (peer.Open) { steam.Close(peer.Steam); peer.Open = false; peer.Reset(); }
                continue;
            }
            if (!peer.Open || now - peer.Greeted >= Wire.HeartbeatMs)
            {
                steam.Send(peer.Steam, new byte[] {1}, true);
                peer.Open = true;
                peer.Greeted = now;
            }
            if (watching) eligible[peer.Steam] = peer;
            if (!sending || frame == null) continue;
            if (frame.Frozen)
            {
                if (peer.Sent != 0) ++Audience;
                continue;
            }
            if (frame.Payload == null) continue;
            ++Audience;
            if (frame.Sequence == peer.Sent) continue;
            peer.Sent = frame.Sequence;
            steam.Send(peer.Steam, Wire.Pack(self.Stream, peer.State.Epoch, frame.Sequence, frame.Payload));
        }

        steam.Poll((id, data) =>
        {
            if (!eligible.TryGetValue(id, out var peer) ||
                !Wire.Read(data, peer.State.Stream, self.Epoch, out uint seq) || seq <= peer.Accepted) return;
            peer.Accepted = seq;
            (peer.Feed ??= new Receiver()).Push(new Incoming(data[Wire.Header..], seq, now));
        });
    }

    public void Dispose()
    {
        foreach (var peer in peers.Values)
        {
            peer.Reset();
            try { if (peer.Open) steam.Close(peer.Steam); }
            catch (Exception) { /* Steam may already be shutting down. */ }
        }
        peers.Clear();
    }
}
