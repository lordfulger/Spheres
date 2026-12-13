using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Spheres.Net
{
    public enum NetRole { Offline, Host, Client }

    /// <summary>
    /// Online play. The host is authoritative: it runs the whole simulation (including bots and card picks)
    /// and streams snapshots; clients render them and send their inputs and card choices.
    /// Mods only need to be installed on the host for gameplay, but clients need the same cards to show
    /// their names/stats (missing cards appear as placeholders).
    /// </summary>
    public class NetSession : MonoBehaviour
    {
        public static NetSession Instance { get; private set; }

        public NetRole Role { get; private set; }
        public bool IsHosting => Role == NetRole.Host;
        public bool IsClient => Role == NetRole.Client;
        public string Status { get; private set; } = "";
        public string LastError { get; set; } = "";
        public readonly LanDiscovery Lan = new LanDiscovery();

        /// <summary>Host: every Fx/Sfx call during a match is mirrored to clients.</summary>
        public static bool Mirroring =>
            Instance != null && Instance.Role == NetRole.Host && Instance.HasWelcomedRemote() &&
            GameManager.Instance != null && GameManager.Instance.InMatch;

        /// <summary>True while a host sync (full match rebuild) is re-applying cards on a client, so
        /// card-picked listeners can skip announcements for cards that were picked earlier.</summary>
        public static bool ApplyingSync { get; private set; }

        // Called for every Fx/Sfx on the host: no LINQ (it allocated an enumerator per effect).
        bool HasWelcomedRemote()
        {
            foreach (var r in remotes.Values) if (r.Welcomed) return true;
            return false;
        }

        public static readonly HashSet<string> MirroredSounds = new HashSet<string>
            { "shoot", "hit", "block", "jump", "bounce", "explode", "death", "border", "zap", "win" };

        GameManager Gm => GameManager.Instance;

        // ---- host state
        class Remote
        {
            public INetLink Conn;
            public string Name = "";
            public bool Welcomed;
            public int Token;
            /// <summary>Kicked/rejected: don't offer a reconnect, close after a short grace period.</summary>
            public bool Removed;
            public float CloseAt = -1f;
            /// <summary>Host-side rate limit for pings/chat (the client's own cooldown can't be trusted).</summary>
            public float NextSignalAt;
        }

        /// <summary>Reconnect token → player index for clients that dropped mid-match.</summary>
        readonly Dictionary<int, int> droppedPlayers = new Dictionary<int, int>();
        readonly System.Random tokenRng = new System.Random();

        /// <summary>Stable fingerprint of installed content, to warn about mod mismatches.</summary>
        public static string ContentHash()
        {
            uint h = 2166136261;
            foreach (var id in CardRegistry.All.Select(c => c.Id).OrderBy(x => x, StringComparer.Ordinal))
                foreach (char ch in id) { h ^= ch; h *= 16777619; }
            return CardRegistry.All.Count + "-" + h.ToString("x8");
        }

        NetServer server;
        readonly Dictionary<int, Remote> remotes = new Dictionary<int, Remote>();
        float snapshotTimer, lanTimer, lobbyTimer, pickSendTimer;
        string lastLobbyJson = "";
        NetWriter fxBody;
        int fxCount;
        public int Port => server != null ? server.Port : 0;
        public int ClientCount
        {
            get
            {
                int n = 0;
                foreach (var r in remotes.Values) if (r.Welcomed && r.Conn.Connected) n++;
                return n;
            }
        }
        readonly List<Remote> remoteScratch = new List<Remote>();
        readonly NetWriter snapshotWriter = new NetWriter(Msg.Snapshot);
        readonly NetWriter fxPacket = new NetWriter(Msg.Fx);
        readonly NetWriter inputWriter = new NetWriter(Msg.Input);

        // ---- client state
        NetConnector connector;
        INetLink host;
        public int MyId { get; private set; } = -1;
        public MatchSettings LobbySettings { get; private set; }
        public string HostName { get; private set; } = "";
        readonly Dictionary<int, NetBulletView> bulletViews = new Dictionary<int, NetBulletView>();
        int pendingButtons;
        float inputTimer, pingTimer, reconnectTimer;
        int reconnectToken, reconnectTries;
        string lastAddress;
        int lastPort;
        /// <summary>Smoothed round-trip time to the host in seconds (clients).</summary>
        public float Rtt { get; private set; }
        public bool Reconnecting => reconnectTries > 0 && reconnectTries <= 6;

        readonly List<byte[]> inbox = new List<byte[]>();

        void Awake()
        {
            Instance = this;
            GameEvents.MatchStarted += OnMatchStarted;
            GameEvents.RoundStarted += OnRoundStarted;
            GameEvents.CardPicked += OnCardPicked;
            GameEvents.PickPhaseStarted += OnPickPhaseStarted;
        }

        bool voteHooked;

        void OnVoteChanged()
        {
            if (!IsHosting || server == null) return;
            Broadcast(BuildVoteState());
        }

        byte[] BuildVoteState()
        {
            var w = new NetWriter(Msg.VoteState).Byte(Gm.VoteMaps.Count);
            for (int i = 0; i < Gm.VoteMaps.Count; i++) w.Str(Gm.VoteMaps[i]).Str(Gm.VoteNames[i]);
            w.Byte(Gm.Votes.Count);
            foreach (var kv in Gm.Votes) w.Byte(kv.Key).Byte(kv.Value);
            return w.ToArray();
        }

        public void SendSignal(int playerIndex, int kind, Vector3 pos, int phrase, int target) =>
            host?.Send(new NetWriter(Msg.Signal).Byte(playerIndex).Byte(kind).Vec3(pos).Byte(phrase).Byte(target).ToArray());

        public void MirrorSignal(int playerIndex, int kind, Vector3 pos, int phrase, int target) =>
            FxWriter.Byte((int)FxKind.Signal).Byte(playerIndex).Byte(kind).Vec3(pos).Byte(phrase).Byte(target);

        public void SendMapVote(int playerIndex, int choice) =>
            host?.Send(new NetWriter(Msg.MapVote).Byte(playerIndex).Byte(choice).ToArray());

        void OnDestroy()
        {
            GameEvents.MatchStarted -= OnMatchStarted;
            GameEvents.RoundStarted -= OnRoundStarted;
            GameEvents.CardPicked -= OnCardPicked;
            GameEvents.PickPhaseStarted -= OnPickPhaseStarted;
            if (voteHooked && GameManager.Instance != null) GameManager.Instance.VoteChanged -= OnVoteChanged;
            voteHooked = false;
            Shutdown();
            if (Instance == this) Instance = null;
        }

        void OnApplicationQuit() => Shutdown();

        void Shutdown()
        {
            server?.Stop();
            server = null;
            remotes.Clear();
            connector?.Cancel();
            host?.Close("quit");
            host = null;
            Lan.Stop();
            Role = NetRole.Offline;
        }

        // ================================================================== host

        public bool StartHost(int port)
        {
            Leave();
            try
            {
                server = new NetServer();
                server.Start(port);
            }
            catch (Exception e)
            {
                server = null;
                LastError = "Could not host on port " + port + ": " + e.Message;
                return false;
            }
            Role = NetRole.Host;
            LastError = "";
            Status = "Hosting on port " + server.Port;
            lastLobbyJson = "";
            return true;
        }

        public void StopHost()
        {
            if (!IsHosting) return;
            foreach (var r in remotes.Values) { SendReject(r.Conn, "Host closed the lobby"); r.Conn.Close("host closed"); }
            server.Stop();
            server = null;
            remotes.Clear();
            Gm.Settings.slots.RemoveAll(s => s.IsOnline);
            Role = NetRole.Offline;
            Status = "";
        }

        public void Kick(int owner)
        {
            if (!IsHosting || !remotes.TryGetValue(owner, out var r)) return;
            SendReject(r.Conn, "Removed by host");
            // Give the Reject time to arrive before closing (closing with unread data can reset the socket).
            r.Removed = true;
            r.CloseAt = Time.unscaledTime + 0.4f;
        }

        static void SendReject(INetLink c, string reason)
        {
            if (c == null || !c.Connected) return;
            c.Send(new NetWriter(Msg.Reject).Str(reason).ToArray());
        }

        void HostUpdate()
        {
            foreach (var c in server.Accept())
                remotes[c.Id] = new Remote { Conn = c };

            remoteScratch.Clear();
            remoteScratch.AddRange(remotes.Values);
            foreach (var r in remoteScratch)
            {
                if (r.CloseAt > 0f && Time.unscaledTime >= r.CloseAt) r.Conn.Close("removed by host");
                inbox.Clear();
                r.Conn.Poll(inbox);
                foreach (var m in inbox)
                {
                    if (!r.Conn.Connected) break;
                    try { HostHandle(r, new NetReader(m)); }
                    catch (Exception e) { Debug.LogWarning("[Spheres.Net] Bad message from " + r.Conn.EndPoint + ": " + e.Message); }
                }
                // Half-open connections: clients send input at 60 Hz and pings at 1 Hz. Checked after polling so a
                // long frame (map load, window drag, app paused) doesn't drop clients whose data is already waiting.
                if (r.Conn.Connected && r.Conn.IdleSeconds > (r.Welcomed ? 8.0 : 15.0)) r.Conn.Close("timed out");
                if (!r.Conn.Connected) HostDrop(r);
            }

            lanTimer -= Time.unscaledDeltaTime;
            if (lanTimer <= 0f)
            {
                lanTimer = 1f;
                Lan.Broadcast(Gm.Settings.onlineName + "'s game", server.Port, Gm.Settings.ActiveSlots.Count(), Gm.InMatch);
            }
        }

        void SendWelcome(Remote r, string clientContent)
        {
            string mine = ContentHash();
            r.Conn.Send(new NetWriter(Msg.Welcome).Int(r.Conn.Id).Int(r.Token).Bool(clientContent == mine).Int(CardRegistry.All.Count).ToArray());
        }

        void HostDrop(Remote r)
        {
            remotes.Remove(r.Conn.Id);
            if (!r.Welcomed) return;
            r.Welcomed = false; // only drop once (a reconnect can drop the stale link early)
            int id = r.Conn.Id;
            if (Gm.InMatch && !r.Removed)
                foreach (var p in Gm.Players)
                    if (p.Input is NetworkInput ni && ni.Owner == id) droppedPlayers[r.Token] = p.Index;
            Gm.Settings.slots.RemoveAll(s => s.IsOnline && s.netOwner == id);
            if (Gm.InMatch) Gm.ReplaceRemoteWithBot(id);
            SpheresHud.AddFeedText(r.Name + " left (" + r.Conn.CloseReason + ")");
        }

        void HostHandle(Remote r, NetReader m)
        {
            int id = r.Conn.Id;
            switch (m.Type)
            {
                case Msg.Hello:
                {
                    if (r.Welcomed || r.Removed) break; // duplicate Hello would add a second lobby slot
                    int protocol = m.Int();
                    string version = m.Str();
                    string name = m.Str().Trim();
                    string hat = m.Str(); // encoded CharacterLook
                    int token = m.Int();
                    string content = m.Str();
                    if (hat != null && hat.Length > 256) hat = hat.Substring(0, 256);
                    if (name.Length == 0) name = "Player " + id;
                    if (name.Length > 16) name = name.Substring(0, 16);
                    if (protocol != NetConst.Protocol || version != SpheresAPI.GameVersion)
                    {
                        SendReject(r.Conn, "Version mismatch: host runs " + SpheresAPI.GameVersion);
                        r.Conn.Close("version mismatch");
                        return;
                    }
                    if (Gm.InMatch && token != 0 && !droppedPlayers.ContainsKey(token))
                    {
                        // Reconnecting before we noticed the old link died: retire it now so the player is handed
                        // back instead of joining as a second fighter (and the old link later queuing a bot).
                        foreach (var old in remotes.Values)
                            if (old != r && old.Welcomed && old.Token == token) { remoteScratch2.Add(old); break; }
                        foreach (var old in remoteScratch2) { old.Conn.Close("replaced by reconnect"); HostDrop(old); }
                        remoteScratch2.Clear();
                    }
                    if (Gm.InMatch && token != 0 && droppedPlayers.TryGetValue(token, out int playerIndex))
                    {
                        // Reconnect: hand the player back from the bot that was covering for them.
                        droppedPlayers.Remove(token);
                        var p = Gm.Players.FirstOrDefault(x => x.Index == playerIndex);
                        r.Name = name;
                        r.Welcomed = true;
                        r.Token = token;
                        if (p != null)
                        {
                            var ni = new NetworkInput(id);
                            ni.OnSpawn(p, p.AimDirection);
                            p.Input = ni;
                            p.Slot.control = ControlType.Online;
                            p.Slot.netOwner = id;
                            p.DisplayName = name;
                            Gm.Settings.slots.Add(new PlayerSlot { name = name, control = ControlType.Online, team = p.Team, netOwner = id, look = p.Slot.look });
                        }
                        SendWelcome(r, content);
                        r.Conn.Send(BuildFullSync());
                        SpheresHud.AddFeedText(name + " reconnected");
                        return;
                    }
                    if (Gm.Settings.slots.Count >= 8)
                    {
                        SendReject(r.Conn, "Lobby is full");
                        r.Conn.Close("full");
                        return;
                    }
                    r.Name = name;
                    r.Welcomed = true;
                    r.Token = tokenRng.Next(1, int.MaxValue);
                    var slot = new PlayerSlot { name = name, control = ControlType.Online, team = PickTeam(), netOwner = id, look = hat ?? "" };
                    Gm.Settings.slots.Add(slot);
                    SendWelcome(r, content);
                    lastLobbyJson = "";
                    if (Gm.InMatch)
                    {
                        // Late join: spectate now, play from the next round.
                        Gm.QueueLateJoin(slot);
                        r.Conn.Send(BuildFullSync());
                        SpheresHud.AddFeedText(name + " joined (plays next round)");
                    }
                    else SpheresHud.AddFeedText(name + " joined");
                    Sfx.Play("pick", 0.5f, 0f);
                    break;
                }
                case Msg.TeamRequest:
                {
                    int team = Mathf.Clamp(m.Byte(), 0, Teams.Max - 1);
                    if (Gm.InMatch) break;
                    foreach (var s in Gm.Settings.slots)
                        if (s.IsOnline && s.netOwner == id) s.team = team;
                    break;
                }
                case Msg.Input:
                {
                    // Untrusted: a NaN here would poison the host's physics and every snapshot.
                    var move = m.FiniteVec3(10f);
                    var aim = m.FiniteVec3();
                    int buttons = m.Byte();
                    float rtt = m.FiniteFloat();
                    foreach (var p in Gm.Players)
                        if (p.Input is NetworkInput ni && ni.Owner == id)
                        {
                            ni.Receive(move, aim, buttons);
                            ni.Rtt = Mathf.Clamp(rtt, 0f, 1f);
                        }
                    break;
                }
                case Msg.Ping:
                    r.Conn.Send(new NetWriter(Msg.Pong).Float(m.Float()).ToArray());
                    break;
                case Msg.Signal:
                {
                    int playerIndex = m.Byte();
                    int kind = m.Byte();
                    var pos = m.FiniteVec3();
                    int phrase = m.Byte();
                    int target = m.Byte();
                    if (Time.unscaledTime < r.NextSignalAt) break;
                    var p = FindPlayer(playerIndex);
                    if (p == null || !(p.Input is NetworkInput owner) || owner.Owner != id) break;
                    r.NextSignalAt = Time.unscaledTime + 0.25f;
                    Signals.Receive(p, (SignalKind)Mathf.Clamp(kind, 0, 2), pos, phrase, FindPlayer(target));
                    break;
                }
                case Msg.MapVote:
                {
                    int playerIndex = m.Byte();
                    int choice = m.Byte();
                    var p = FindPlayer(playerIndex);
                    if (p == null || !(p.Input is NetworkInput owner) || owner.Owner != id) break;
                    Gm.CastVote(p, choice);
                    break;
                }
                case Msg.PickChoice:
                case Msg.PickHighlight:
                {
                    int playerIndex = m.Byte();
                    int card = m.Byte();
                    var st = Gm.Picks.FirstOrDefault(x => x.Player.Index == playerIndex);
                    if (st == null || !(st.Player.Input is NetworkInput owner) || owner.Owner != id) break;
                    if (m.Type == Msg.PickHighlight) st.Highlight = Mathf.Clamp(card, 0, Mathf.Max(0, st.Hand.Count - 1));
                    else Gm.Pick(st, card);
                    pickSendTimer = 0f;
                    break;
                }
            }
        }

        readonly List<Remote> remoteScratch2 = new List<Remote>();

        int PickTeam()
        {
            var counts = new int[Teams.Max];
            foreach (var s in Gm.Settings.ActiveSlots) counts[s.team]++;
            if (counts.Count(c => c > 0) < 2) return Array.FindIndex(counts, c => c == 0);
            int best = -1;
            for (int t = 0; t < Teams.Max; t++)
                if (counts[t] > 0 && (best < 0 || counts[t] < counts[best])) best = t;
            return Mathf.Max(0, best);
        }

        void HostLateUpdate()
        {
            float dt = Time.unscaledDeltaTime;
            FlushFx();
            if (remotes.Count == 0) return;

            if (!Gm.InMatch)
            {
                lobbyTimer -= dt;
                if (lobbyTimer <= 0f)
                {
                    lobbyTimer = 0.25f;
                    string json = JsonUtility.ToJson(Gm.Settings);
                    if (json != lastLobbyJson)
                    {
                        lastLobbyJson = json;
                        Broadcast(new NetWriter(Msg.Lobby).Str(json).Str(Gm.Settings.onlineName).ToArray());
                    }
                }
                return;
            }

            if (!voteHooked && Gm != null) { Gm.VoteChanged += OnVoteChanged; voteHooked = true; }
            snapshotTimer -= dt;
            if (snapshotTimer <= 0f)
            {
                snapshotTimer = 1f / NetConst.SnapshotRate;
                Broadcast(BuildSnapshot());
            }
            SendProps(dt);

            if (Gm.State == GameState.CardPick)
            {
                pickSendTimer -= dt;
                if (pickSendTimer <= 0f)
                {
                    pickSendTimer = 0.2f;
                    Broadcast(BuildPickState());
                }
            }
        }

        void OnMatchStarted(MatchSettings s)
        {
            if (!IsHosting || server == null) return;
            droppedPlayers.Clear();
            Broadcast(BuildFullSync());
            snapshotTimer = 0f;
        }

        /// <summary>Host: resend the whole match (roster changed after late joins).</summary>
        public void BroadcastFullSync()
        {
            if (!IsHosting || server == null) return;
            Broadcast(BuildFullSync());
        }

        /// <summary>Everything a client needs to (re)build the match: rules, map, roster with cards, scores.</summary>
        byte[] BuildFullSync()
        {
            var w = new NetWriter(Msg.MatchStart)
                .Str(JsonUtility.ToJson(Gm.Settings))
                .Str(Gm.Map != null ? Gm.Map.Data.ToJson(false) : "");
            w.Byte(Gm.Players.Count);
            foreach (var p in Gm.Players)
            {
                int owner = p.Input is NetworkInput ni ? ni.Owner : -1;
                w.Byte(p.Index).Str(p.DisplayName).Byte(p.HomeTeam).Int(owner).Bool(p.IsBot).Str(p.Slot != null ? p.Slot.look : "");
                int cardCount = Mathf.Min(p.Cards.Count, 255);
                w.Byte(cardCount);
                for (int k = 0; k < cardCount; k++) w.Str(p.Cards[k].Id);
            }
            w.UShort(Gm.RoundNumber);
            for (int i = 0; i < Teams.Max; i++) w.Byte(Gm.TeamScores[i]);
            return w.ToArray();
        }

        void OnRoundStarted(int round)
        {
            if (!IsHosting || server == null || Gm.Map == null) return;
            Broadcast(new NetWriter(Msg.RoundStart).UShort(round).Str(Gm.Map.Data.ToJson(false)).ToArray());
            snapshotTimer = 0f;
        }

        void OnCardPicked(Player p, CardDefinition card)
        {
            if (!IsHosting || server == null || !Gm.InMatch) return;
            Broadcast(new NetWriter(Msg.CardApplied).Byte(p.Index).Str(card.Id).ToArray());
            pickSendTimer = 0f;
        }

        void OnPickPhaseStarted() => pickSendTimer = 0f;

        void Broadcast(byte[] message)
        {
            foreach (var r in remotes.Values)
                if (r.Welcomed && r.Conn.Connected && !r.Removed) r.Conn.Send(message);
        }

        int nextLinkId = 100000;

        /// <summary>Host: accept a connection from another transport (Steam relay).</summary>
        public void AcceptLink(INetLink link)
        {
            if (!IsHosting) { link.Close("not hosting"); return; }
            link.Id = nextLinkId++;
            remotes[link.Id] = new Remote { Conn = link };
        }

        /// <summary>Client: use an already-connecting link (Steam relay) as the host connection.</summary>
        public void JoinLink(INetLink link, string description)
        {
            Leave();
            host = link;
            Role = NetRole.Client;
            LastError = "";
            Status = "Connecting via " + description + "...";
            MyId = -1;
            helloSent = false;
            rejected = false;
            lastAddress = null; // relay links can't be retried over TCP
            linkConnectTimeout = 15f;
        }

        bool helloSent, rejected;
        float linkConnectTimeout;

        public void BroadcastMatchAbort()
        {
            if (!IsHosting || server == null) return;
            Broadcast(new NetWriter(Msg.MatchAbort).ToArray());
            lastLobbyJson = "";
        }

        byte[] BuildSnapshot()
        {
            // Built 30 times a second: reuse one writer so only the final array is allocated.
            var w = snapshotWriter.Reset(Msg.Snapshot);
            w.Byte((int)Gm.State).Float(Gm.StateTime).UShort(Gm.RoundNumber).Float(Gm.RoundTime)
             .SByte(Gm.LastRoundWinner).SByte(Gm.MatchWinner);
            for (int i = 0; i < Teams.Max; i++) w.Byte(Gm.TeamScores[i]);
            w.Bool(Gm.Paused).Float(Gm.Map != null ? Gm.Map.Shrink : 0f);
            w.UShort(Gm.RoundsTarget).Bool(Gm.Endless);
            for (int i = 0; i < Teams.Max; i++) w.Byte(Gm.PointScores[i]);
            w.Bool(Gm.LastWasRoundWin);
            w.SByte(Gm.HillHolder);
            for (int i = 0; i < Teams.Max; i++) w.Float(Gm.HillProgress[i]).Byte(Gm.RoundKills[i]);

            w.Byte(Gm.Players.Count);
            foreach (var p in Gm.Players)
            {
                var aim = p.AimDirection;
                float yaw = Mathf.Atan2(aim.x, aim.z) * Mathf.Rad2Deg;
                float pitch = -Mathf.Asin(Mathf.Clamp(aim.y, -1f, 1f)) * Mathf.Rad2Deg;
                int flags = (p.IsAlive ? 1 : 0) | (p.IsBlocking ? 2 : 0) | (p.Grounded ? 4 : 0) | (p.IsSlowed ? 8 : 0)
                            | (p.IsPoisoned ? 16 : 0) | (p.InvulnerableTimer > 0f ? 32 : 0) | (p.Weapon.Reloading ? 64 : 0)
                            | (p.IsStunned ? 128 : 0);
                float cd = p.BlockCooldownTimer / Mathf.Max(0.01f, p.GetStat(Stat.BlockCooldown));
                var v = p.Velocity;
                w.Byte(p.Index).Vec3(p.transform.position).Half(v.x).Half(v.y).Half(v.z).Float(yaw).Float(pitch).Float(p.Health)
                 .Byte(flags).Byte(p.Weapon.Ammo).Unit(p.Weapon.ReloadProgress).Unit(cd).Byte(p.LivesRemaining)
                 .UShort(p.Kills).UShort(p.Deaths).Float(p.DamageDealt).Float(p.Barrier).Byte(p.Team).Byte(p.LastAttacker != null ? p.LastAttacker.Index : 255);
            }

            // Over the cap, send the newest bullets (Active is oldest-first): fresh shots matter most.
            var active = Bullet.Active;
            int count = Mathf.Min(active.Count, MaxSnapshotBullets);
            int first = active.Count - count;
            w.UShort(count);
            for (int i = first; i < active.Count; i++)
            {
                var b = active[i];
                var bv = b.Velocity;
                // 28 bytes per bullet: velocity and radius only steer client-side smoothing, so halves are plenty.
                w.Int(b.NetId).Vec3(b.Position).Half(bv.x).Half(bv.y).Half(bv.z).Half(b.Radius).Color(b.Color);
            }
            return w.ToArray();
        }

        const int MaxSnapshotBullets = 400;

        byte[] BuildPickState()
        {
            var w = new NetWriter(Msg.PickState).Bool(Gm.StartingPickPhase).Byte(Gm.Picks.Count);
            foreach (var st in Gm.Picks)
            {
                w.Byte(st.Player.Index).Byte(st.PicksRemaining).Byte(st.PicksTotal).Byte(st.Highlight).Float(st.TimeLeft);
                w.Byte(st.Hand.Count);
                foreach (var c in st.Hand) w.Str(c.Id);
                w.Byte(st.PickedThisPhase.Count);
                foreach (var c in st.PickedThisPhase) w.Str(c.Id);
            }
            return w.ToArray();
        }

        // ---- effect mirroring (called from Fx / Sfx / SpheresHud on the host)

        NetWriter FxWriter
        {
            get
            {
                if (fxBody == null) fxBody = new NetWriter(Msg.Fx);
                fxCount++;
                return fxBody;
            }
        }

        public void MirrorBurst(Vector3 pos, Color c, int count, float speed, float size, float life, float gravity) =>
            FxWriter.Byte((int)FxKind.Burst).Vec3(pos).Color(c).Byte(count).Float(speed).Float(size).Float(life).Float(gravity);

        public void MirrorPulse(Vector3 pos, Color c, float from, float to, float life, bool glow, float intensity) =>
            FxWriter.Byte((int)FxKind.Pulse).Vec3(pos).Color(c).Float(from).Float(to).Float(life).Bool(glow).Float(intensity);

        public void MirrorDecal(Vector3 point, Vector3 normal, float size, Color c) =>
            FxWriter.Byte((int)FxKind.Decal).Vec3(point).Vec3(normal).Float(size).Color(c);

        public void MirrorSmoke(Vector3 pos, int count, float size, Color c) =>
            FxWriter.Byte((int)FxKind.Smoke).Vec3(pos).Byte(count).Float(size).Color(c);

        public void MirrorLine(Vector3 a, Vector3 b, Color c, float width, float life) =>
            FxWriter.Byte((int)FxKind.Line).Vec3(a).Vec3(b).Color(c).Float(width).Float(life);

        public void MirrorSound(string id, float volume, Vector3? position)
        {
            var w = FxWriter.Byte((int)FxKind.Sound).Str(id).Float(volume).Bool(position.HasValue);
            if (position.HasValue) w.Vec3(position.Value);
        }

        public void MirrorLight(Vector3 pos, Color c, float range, float intensity, float life) =>
            FxWriter.Byte((int)FxKind.Light).Vec3(pos).Color(c).Float(range).Float(intensity).Float(life);

        public void MirrorShake(Vector3 pos, float strength, float radius) =>
            FxWriter.Byte((int)FxKind.Shake).Vec3(pos).Float(strength).Float(radius);

        public void MirrorDamageNumber(Vector3 pos, float amount, Color c) =>
            FxWriter.Byte((int)FxKind.DamageNumber).Vec3(pos).Float(amount).Color(c);

        public void MirrorBox(Vector3 pos, Quaternion rot, Vector3 size, Color c, float life) =>
            FxWriter.Byte((int)FxKind.Box).Vec3(pos).Vec3(rot.eulerAngles).Vec3(size).Color(c).Float(life);

        public void MirrorBanner(string text, Color c) =>
            FxWriter.Byte((int)FxKind.Banner).Str(text).Color(c);

        public void MirrorBlockGone(int index) =>
            FxWriter.Byte((int)FxKind.BlockGone).UShort(index);

        float propTimer, propFullTimer;
        readonly List<Prop> propSend = new List<Prop>();

        /// <summary>Host: stream moved / broken props (15 Hz) plus a full refresh every 2 s for late joiners.</summary>
        void SendProps(float dt)
        {
            var map = Gm.Map;
            if (map == null) return;
            propTimer -= dt;
            if (propTimer > 0f) return;
            propTimer = 1f / 15f;
            propFullTimer -= 1f / 15f;
            bool full = propFullTimer <= 0f;
            if (full) propFullTimer = 2f;
            propSend.Clear();
            foreach (var p in map.Props)
            {
                if (p == null) continue;
                if (p.Removed)
                {
                    if (full || !p.SentRemoved) propSend.Add(p);
                    continue;
                }
                var t = p.transform;
                if (full || (t.position - p.SentPos).sqrMagnitude > 0.0004f || Quaternion.Angle(t.rotation, p.SentRot) > 0.5f) propSend.Add(p);
            }
            if (!full && propSend.Count == 0) return;
            var w = new NetWriter(Msg.Props).Bool(full);
            if (full)
            {
                var broken = map.BrokenBlocks;
                int nb = Mathf.Min(broken.Count, 4000);
                w.UShort(nb);
                for (int i = 0; i < nb; i++) w.UShort(broken[i]);
            }
            int count = Mathf.Min(propSend.Count, 1000);
            w.UShort(count);
            for (int i = 0; i < count; i++)
            {
                var p = propSend[i];
                w.UShort(p.Index).Bool(!p.Removed);
                if (p.Removed) { p.SentRemoved = true; continue; }
                var t = p.transform;
                w.Vec3(t.position).Vec3(t.rotation.eulerAngles);
                p.SentPos = t.position;
                p.SentRot = t.rotation;
            }
            Broadcast(w.ToArray());
        }

        void ApplyProps(NetReader m)
        {
            var map = Gm.Map;
            bool full = m.Bool();
            if (full)
            {
                int nb = m.UShort();
                for (int i = 0; i < nb; i++)
                {
                    int idx = m.UShort();
                    if (map != null) map.NetBreakBlock(idx);
                }
            }
            int count = m.UShort();
            for (int i = 0; i < count; i++)
            {
                int idx = m.UShort();
                bool alive = m.Bool();
                var prop = map != null ? map.PropAt(idx) : null;
                if (!alive) { if (prop != null) prop.NetRemove(); continue; }
                var pos = m.Vec3();
                var euler = m.Vec3();
                if (prop != null) prop.NetTarget(pos, Quaternion.Euler(euler));
            }
        }

        public void MirrorFeed(string text) =>
            FxWriter.Byte((int)FxKind.Feed).Str(text);

        void FlushFx()
        {
            if (fxBody == null || fxCount == 0) return;
            int count = fxCount;
            fxCount = 0;
            var body = fxBody.ToArray();
            fxBody.Reset(Msg.Fx); // keep the buffer for the next frame
            if (remotes.Count == 0) return;
            Broadcast(fxPacket.Reset(Msg.Fx).UShort(count).Bytes(body, 1, body.Length - 1).ToArray());
        }

        // ================================================================== client

        public void Join(string address, int port) => Join(address, port, false);

        void Join(string address, int port, bool reconnect)
        {
            if (!reconnect) { Leave(); reconnectToken = 0; reconnectTries = 0; }
            lastAddress = address;
            lastPort = port;
            rejected = false;
            connector = new NetConnector();
            connector.Begin(address, port);
            if (connector.Error != null)
            {
                LastError = connector.Error;
                connector = null;
                return;
            }
            Role = NetRole.Client;
            LastError = "";
            Status = "Connecting to " + address + ":" + port + "...";
            MyId = -1;
            LobbySettings = null;
        }

        /// <summary>Leave whatever session we're in (client) or close the lobby (host).</summary>
        public void Leave()
        {
            if (IsHosting) StopHost();
            reconnectTries = 0;
            reconnectToken = 0;
            if (!IsClient) return;
            connector?.Cancel();
            connector = null;
            host?.Close("left");
            host = null;
            Role = NetRole.Offline;
            Status = "";
            MyId = -1;
            LobbySettings = null;
            if (Gm != null && Gm.NetClientMode) Gm.ClientExitMatch(GameState.Online);
            ClearBulletViews();
        }

        public void RequestTeam(int team)
        {
            host?.Send(new NetWriter(Msg.TeamRequest).Byte(team).ToArray());
        }

        public void SendPickChoice(int playerIndex, int cardIndex) =>
            host?.Send(new NetWriter(Msg.PickChoice).Byte(playerIndex).Byte(cardIndex).ToArray());

        public void SendPickHighlight(int playerIndex, int cardIndex) =>
            host?.Send(new NetWriter(Msg.PickHighlight).Byte(playerIndex).Byte(cardIndex).ToArray());

        void UpdateReconnect()
        {
            if (!Reconnecting || IsClient) return;
            reconnectTimer -= Time.unscaledDeltaTime;
            if (reconnectTimer > 0f) return;
            reconnectTimer = 3f;
            reconnectTries++;
            if (reconnectTries > 6) { LastError = "Could not reconnect to the host."; return; }
            Status = "Reconnecting (attempt " + (reconnectTries - 1) + ")...";
            Join(lastAddress, lastPort, true);
        }

        void ClientUpdate()
        {
            if (connector != null)
            {
                if (!connector.Poll()) return;
                if (connector.Connection == null)
                {
                    LastError = "Could not connect: " + connector.Error;
                    connector = null;
                    Role = NetRole.Offline;
                    Status = "";
                    return;
                }
                host = connector.Connection;
                connector = null;
                helloSent = false;
            }
            if (host == null) return;
            if (!helloSent && !host.Connected && host.CloseReason == null)
            {
                // Relay links connect asynchronously: wait (with a timeout) instead of treating this as a drop.
                linkConnectTimeout -= Time.unscaledDeltaTime;
                if (linkConnectTimeout > 0f) return;
                LastError = "Connection timed out";
                host.Close("connect timeout");
            }
            if (!helloSent && host.Connected)
            {
                helloSent = true;
                Status = "Connected, waiting for the host...";
                host.Send(new NetWriter(Msg.Hello).Int(NetConst.Protocol).Str(SpheresAPI.GameVersion).Str(Gm.Settings.onlineName)
                    .Str(Profile.Current.Look(-1).Encode()).Int(reconnectToken).Str(ContentHash()).ToArray());
            }
            if (host == null) return;

            inbox.Clear();
            host.Poll(inbox);
            foreach (var m in inbox)
            {
                try { ClientHandle(new NetReader(m)); }
                catch (Exception e) { Debug.LogWarning("[Spheres.Net] Bad message from host: " + e); }
                if (host == null) return;
            }
            // After polling, so a long local frame (loading, paused app) doesn't count as host silence.
            if (helloSent && host.Connected && host.IdleSeconds > 10.0) host.Close("host stopped responding");
            if (!host.Connected)
            {
                if (string.IsNullOrEmpty(LastError)) LastError = "Disconnected: " + host.CloseReason;
                // Dropped mid-match (not rejected/kicked): try to get back in with our token.
                if (Gm.NetClientMode && reconnectToken != 0 && !rejected && !string.IsNullOrEmpty(lastAddress))
                {
                    reconnectTries = 1;
                    reconnectTimer = 2f;
                    Toasts.Show("Connection lost", "Reconnecting...", UIKit.Bad);
                }
                var wasInGame = Gm.NetClientMode || Gm.State == GameState.Lobby;
                host = null;
                Role = NetRole.Offline;
                Status = "";
                if (Gm.NetClientMode) Gm.ClientExitMatch(GameState.Online);
                else if (wasInGame) Gm.SetState(GameState.Online);
                ClearBulletViews();
            }
        }

        void ClientHandle(NetReader m)
        {
            switch (m.Type)
            {
                case Msg.Welcome:
                {
                    MyId = m.Int();
                    reconnectToken = m.Int();
                    reconnectTries = 0;
                    bool same = m.Bool();
                    int hostCards = m.Int();
                    Status = "In lobby";
                    if (!same)
                        Toasts.Show("Mods differ from the host", "Host has " + hostCards + " cards, you have " + CardRegistry.All.Count + ". Missing cards show as placeholders.", UIKit.Bad);
                    break;
                }
                case Msg.Pong:
                {
                    float sample = Time.unscaledTime - m.Float();
                    Rtt = Rtt <= 0f ? sample : Mathf.Lerp(Rtt, sample, 0.25f);
                    break;
                }

                case Msg.Reject:
                    LastError = m.Str();
                    rejected = true;
                    host.Close("rejected");
                    break;

                case Msg.Lobby:
                {
                    var s = JsonUtility.FromJson<MatchSettings>(m.Str());
                    s?.Validate();
                    LobbySettings = s;
                    HostName = m.Str();
                    if (!Gm.InMatch && Gm.State != GameState.Lobby) Gm.SetState(GameState.Lobby);
                    break;
                }

                case Msg.MatchStart:
                {
                    var rules = JsonUtility.FromJson<MatchSettings>(m.Str());
                    string mapJson = m.Str();
                    var map = string.IsNullOrEmpty(mapJson) ? null : MapData.FromJson(mapJson);
                    int n = m.Byte();
                    var infos = new List<GameManager.NetPlayerInfo>();
                    var cards = new List<List<string>>();
                    for (int i = 0; i < n; i++)
                    {
                        var info = new GameManager.NetPlayerInfo { Index = m.Byte(), Name = m.Str(), Team = m.Byte() };
                        int owner = m.Int();
                        info.Bot = m.Bool();
                        info.Hat = m.Str();
                        info.Local = owner >= 0 && owner == MyId;
                        infos.Add(info);
                        var list = new List<string>();
                        int cc = m.Byte();
                        for (int k = 0; k < cc; k++) list.Add(m.Str());
                        cards.Add(list);
                    }
                    int round = m.UShort();
                    var scores = new int[Teams.Max];
                    for (int i = 0; i < Teams.Max; i++) scores[i] = m.Byte();
                    ClearBulletViews();
                    Gm.ClientStartMatch(rules, infos, map);
                    ApplyingSync = true;
                    try
                    {
                        for (int i = 0; i < infos.Count; i++)
                        {
                            var p = FindPlayer(infos[i].Index);
                            if (p != null) foreach (var id in cards[i]) p.ApplyCard(ResolveCard(id), false);
                        }
                    }
                    finally { ApplyingSync = false; }
                    Gm.ClientSetState(GameState.RoundIntro, 0f, round, 0f, -1, -1, scores, false);
                    reconnectTries = 0;
                    if (!infos.Any(x => x.Local)) Toasts.Show("Spectating", "You'll join the fight next round.");
                    break;
                }

                case Msg.RoundStart:
                {
                    m.UShort();
                    var map = MapData.FromJson(m.Str());
                    ClearBulletViews();
                    if (map != null) Gm.ClientLoadMap(map);
                    break;
                }

                case Msg.Snapshot:
                    ApplySnapshot(m);
                    break;

                case Msg.CardApplied:
                {
                    var p = FindPlayer(m.Byte());
                    var card = ResolveCard(m.Str());
                    if (p != null) p.ApplyCard(card, false);
                    break;
                }

                case Msg.PickState:
                {
                    bool starting = m.Bool();
                    int n = m.Byte();
                    var list = new List<PickState>();
                    for (int i = 0; i < n; i++)
                    {
                        var p = FindPlayer(m.Byte());
                        var st = new PickState { Player = p, PicksRemaining = m.Byte(), PicksTotal = m.Byte(), Highlight = m.Byte(), TimeLeft = m.Float() };
                        int hand = m.Byte();
                        for (int k = 0; k < hand; k++) st.Hand.Add(ResolveCard(m.Str()));
                        int picked = m.Byte();
                        for (int k = 0; k < picked; k++) st.PickedThisPhase.Add(ResolveCard(m.Str()));
                        st.LastPicked = st.PickedThisPhase.LastOrDefault();
                        if (p != null) list.Add(st);
                    }
                    if (Gm.NetClientMode) Gm.ClientSetPicks(list, starting);
                    break;
                }

                case Msg.Fx:
                    ApplyFx(m);
                    break;

                case Msg.Props:
                    if (Gm.NetClientMode) ApplyProps(m);
                    break;

                case Msg.VoteState:
                {
                    int n = m.Byte();
                    var ids = new List<string>();
                    var names = new List<string>();
                    for (int i = 0; i < n; i++) { ids.Add(m.Str()); names.Add(m.Str()); }
                    int nv = m.Byte();
                    var votes = new Dictionary<int, int>();
                    for (int i = 0; i < nv; i++) { int pi = m.Byte(); votes[pi] = m.Byte(); }
                    if (Gm.NetClientMode) Gm.ClientSetVote(ids, names, votes);
                    break;
                }

                case Msg.MatchAbort:
                    if (Gm.NetClientMode) Gm.ClientExitMatch(GameState.Lobby);
                    ClearBulletViews();
                    break;
            }
        }

        // Plain loop: called per player per snapshot, and LINQ allocated a closure each time.
        Player FindPlayer(int index)
        {
            var players = Gm.Players;
            for (int i = 0; i < players.Count; i++)
                if (players[i] != null && players[i].Index == index) return players[i];
            return null;
        }

        static readonly Dictionary<string, CardDefinition> missingCards = new Dictionary<string, CardDefinition>();

        static CardDefinition ResolveCard(string id)
        {
            var c = CardRegistry.Get(id);
            if (c != null) return c;
            // Cache placeholders: pick states re-send hands 5 times a second.
            if (!missingCards.TryGetValue(id ?? "", out c))
            {
                c = new CardDefinition(id, id, "This card comes from a mod you don't have installed.", Rarity.Common, Color.gray) { Source = "Missing mod" };
                missingCards[id ?? ""] = c;
            }
            return c;
        }

        void ApplySnapshot(NetReader m)
        {
            if (!Gm.NetClientMode) return;
            var state = (GameState)m.Byte();
            float stateTime = m.Float();
            int round = m.UShort();
            float roundTime = m.Float();
            int lastWinner = m.SByte();
            int matchWinner = m.SByte();
            var scores = new int[Teams.Max];
            for (int i = 0; i < Teams.Max; i++) scores[i] = m.Byte();
            bool paused = m.Bool();
            float shrink = m.Float();
            int target = m.UShort();
            bool endless = m.Bool();
            Gm.ClientSetTarget(target, endless);
            var points = new int[Teams.Max];
            for (int i = 0; i < Teams.Max; i++) points[i] = m.Byte();
            Gm.ClientSetPoints(points, m.Bool());
            int holder = m.SByte();
            var hill = new float[Teams.Max];
            var teamKills = new int[Teams.Max];
            for (int i = 0; i < Teams.Max; i++) { hill[i] = m.Float(); teamKills[i] = m.Byte(); }
            Gm.ClientSetModeState(holder, hill, teamKills);
            Gm.ClientSetState(state, stateTime, round, roundTime, lastWinner, matchWinner, scores, paused);
            if (Gm.Map != null) Gm.Map.SetShrink(shrink);

            int n = m.Byte();
            for (int i = 0; i < n; i++)
            {
                int index = m.Byte();
                var pos = m.Vec3();
                var vel = new Vector3(m.Half(), m.Half(), m.Half());
                float yaw = m.Float(), pitch = m.Float(), health = m.Float();
                int flags = m.Byte();
                int ammo = m.Byte();
                float reload = m.Unit(), cd = m.Unit();
                int lives = m.Byte(), kills = m.UShort(), deaths = m.UShort();
                float dmg = m.Float();
                float barrier = m.Float();
                int team = m.Byte();
                int attacker = m.Byte();
                var p = FindPlayer(index);
                if (p == null) continue;
                p.Team = team;
                p.LastAttacker = attacker == 255 ? null : FindPlayer(attacker);
                p.Frozen = state != GameState.Fighting;
                p.NetApply(pos, vel, yaw, pitch, health, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0,
                    (flags & 16) != 0, (flags & 32) != 0, ammo, (flags & 64) != 0, reload, cd, lives, kills, deaths, dmg,
                    (flags & 128) != 0, barrier);
            }

            int bullets = m.UShort();
            seenBullets.Clear();
            for (int i = 0; i < bullets; i++)
            {
                int id = m.Int();
                var pos = m.Vec3();
                var vel = new Vector3(m.Half(), m.Half(), m.Half());
                float radius = m.Half();
                Color32 color = m.Color();
                seenBullets.Add(id);
                if (!bulletViews.TryGetValue(id, out var view) || view == null)
                {
                    view = SpawnBulletView(pos, radius, color);
                    bulletViews[id] = view;
                }
                else if (Mathf.Abs(view.Radius - radius) > 0.01f || !SameColor(view.Tint, color))
                {
                    // Reflected (new owner's color) and growing/shrinking bullets change look mid-flight.
                    if (view.Visual != null) Bullet.UpdateVisual(view.Visual, view.gameObject, radius, color);
                    view.Radius = radius;
                    view.Tint = color;
                }
                view.Target = pos;
                view.Velocity = vel;
            }
            staleBullets.Clear();
            foreach (var kv in bulletViews)
                if (!seenBullets.Contains(kv.Key)) staleBullets.Add(kv.Key);
            foreach (var id in staleBullets)
            {
                RecycleBulletView(bulletViews[id]);
                bulletViews.Remove(id);
            }
        }

        readonly HashSet<int> seenBullets = new HashSet<int>();
        readonly List<int> staleBullets = new List<int>();
        readonly Stack<NetBulletView> bulletViewPool = new Stack<NetBulletView>();
        Transform bulletViewRoot;

        static bool SameColor(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        /// <summary>Client bullet visuals are pooled: busy fights spawn and retire hundreds per second.</summary>
        NetBulletView SpawnBulletView(Vector3 pos, float radius, Color32 color)
        {
            NetBulletView view = null;
            while (view == null && bulletViewPool.Count > 0) view = bulletViewPool.Pop();
            if (view == null)
            {
                if (bulletViewRoot == null) bulletViewRoot = new GameObject("NetBullets").transform;
                var go = new GameObject("NetBullet");
                go.transform.SetParent(bulletViewRoot, false);
                go.transform.position = pos;
                view = go.AddComponent<NetBulletView>();
                view.Visual = Bullet.CreateVisual(go, radius, color);
            }
            else
            {
                view.transform.position = pos;
                if (view.Visual != null) Bullet.UpdateVisual(view.Visual, view.gameObject, radius, color);
                view.gameObject.SetActive(true);
                var trail = view.GetComponent<TrailRenderer>();
                if (trail != null) trail.Clear();
            }
            view.Radius = radius;
            view.Tint = color;
            return view;
        }

        void RecycleBulletView(NetBulletView view)
        {
            if (view == null) return;
            if (bulletViewPool.Count >= 512) { Destroy(view.gameObject); return; }
            view.gameObject.SetActive(false);
            bulletViewPool.Push(view);
        }

        void ApplyFx(NetReader m)
        {
            int n = m.UShort();
            for (int i = 0; i < n; i++)
            {
                switch ((FxKind)m.Byte())
                {
                    case FxKind.Burst:
                    {
                        var pos = m.Vec3(); var c = m.Color(); int count = m.Byte();
                        float speed = m.Float(), size = m.Float(), life = m.Float(), gravity = m.Float();
                        Fx.Burst(pos, c, count, speed, size, life, gravity);
                        break;
                    }
                    case FxKind.Pulse:
                    {
                        var pos = m.Vec3(); var c = m.Color();
                        float from = m.Float(), to = m.Float(), life = m.Float();
                        bool glow = m.Bool();
                        float intensity = m.Float();
                        Fx.Pulse(pos, c, from, to, life, glow, intensity);
                        break;
                    }
                    case FxKind.Line:
                    {
                        var a = m.Vec3(); var b = m.Vec3(); var c = m.Color();
                        float width = m.Float(), life = m.Float();
                        Fx.Line(a, b, c, width, life);
                        break;
                    }
                    case FxKind.Sound:
                    {
                        string id = m.Str();
                        float vol = m.Float();
                        if (m.Bool())
                        {
                            var at = m.Vec3();
                            Player me = null;
                            foreach (var p in Gm.Players) if (p.Predicted) { me = p; break; }
                            bool own = me != null && (id == "jump" || id == "bounce") && (me.transform.position - at).sqrMagnitude < 4f;
                            if (!own) Sfx.PlayAt(id, at, vol);
                        }
                        else Sfx.Play(id, vol);
                        break;
                    }
                    case FxKind.Light:
                    {
                        var pos = m.Vec3(); var c = m.Color(); float range = m.Float(), intensity = m.Float(), life = m.Float();
                        Fx.Light(pos, c, range, intensity, life);
                        break;
                    }
                    case FxKind.Shake:
                    {
                        var pos = m.Vec3();
                        float strength = m.Float();
                        CameraShake.Impulse(pos, strength, m.Float());
                        break;
                    }
                    case FxKind.DamageNumber:
                    {
                        var pos = m.Vec3(); float amount = m.Float(); var c = m.Color();
                        SpheresHud.AddDamageNumber(pos, amount, c);
                        break;
                    }
                    case FxKind.Box:
                    {
                        var pos = m.Vec3(); var euler = m.Vec3(); var size = m.Vec3(); var c = m.Color(); float life = m.Float();
                        Fx.Box(pos, Quaternion.Euler(euler), size, c, life, false);
                        break;
                    }
                    case FxKind.Decal:
                    {
                        var p = m.Vec3(); var nrm = m.Vec3(); float size = m.Float(); var c = m.Color();
                        Fx.Decal(p, nrm, size, c);
                        break;
                    }
                    case FxKind.Smoke:
                    {
                        var p = m.Vec3(); int count = m.Byte(); float size = m.Float(); var c = m.Color();
                        Fx.Smoke(p, count, size, c);
                        break;
                    }
                    case FxKind.Feed:
                        SpheresHud.AddFeedText(m.Str());
                        break;
                    case FxKind.Signal:
                    {
                        int pi = m.Byte(), kind = m.Byte();
                        var pos = m.Vec3();
                        int phrase = m.Byte(), target = m.Byte();
                        var from = FindPlayer(pi);
                        if (from != null) Signals.Show(from, (SignalKind)Mathf.Clamp(kind, 0, 2), pos, phrase, FindPlayer(target));
                        break;
                    }
                    case FxKind.Banner:
                    {
                        string text = m.Str();
                        var c = m.Color();
                        SpheresHud.ShowBanner(text, c);
                        break;
                    }
                    case FxKind.BlockGone:
                    {
                        int idx = m.UShort();
                        if (Gm.Map != null) Gm.Map.NetBreakBlock(idx);
                        break;
                    }
                    default:
                        return; // unknown kind: can't continue parsing safely
                }
            }
        }

        public void ClearBulletViews()
        {
            foreach (var v in bulletViews.Values) RecycleBulletView(v);
            bulletViews.Clear();
        }

        void ClientLateUpdate()
        {
            if (host == null) return;
            pingTimer -= Time.unscaledDeltaTime;
            if (pingTimer <= 0f)
            {
                pingTimer = 1f;
                host.Send(new NetWriter(Msg.Ping).Float(Time.unscaledTime).ToArray());
            }
            if (!Gm.NetClientMode) return;
            HumanInput hi = null;
            foreach (var p in Gm.Players) if (p.Input is HumanInput h) { hi = h; break; }
            if (hi == null) return;
            bool blocked = Gm.Paused;
            if (!blocked)
            {
                if (hi.JumpPressed) pendingButtons |= NetworkInput.JumpBit;
                if (hi.BlockPressed) pendingButtons |= NetworkInput.BlockBit;
                if (hi.ReloadPressed) pendingButtons |= NetworkInput.ReloadBit;
            }
            inputTimer -= Time.unscaledDeltaTime;
            if (inputTimer > 0f) return;
            inputTimer = 1f / 60f;
            int buttons = pendingButtons | (!blocked && hi.FireHeld ? NetworkInput.FireBit : 0);
            pendingButtons = 0;
            host.Send(inputWriter.Reset(Msg.Input).Vec3(blocked ? Vector3.zero : hi.Move).Vec3(hi.AimPoint).Byte(buttons).Float(Rtt).ToArray());
        }

        // ================================================================== loop

        void Update()
        {
            if (Gm == null) return;
            if (IsHosting && server != null) HostUpdate();
            else if (IsClient) ClientUpdate();
            else UpdateReconnect();
            if (Gm.State == GameState.Online) Lan.Listen();
        }

        void LateUpdate()
        {
            if (Gm == null) return;
            if (IsHosting && server != null) HostLateUpdate();
            else if (IsClient) ClientLateUpdate();
        }

        /// <summary>This machine's IPv4 addresses, for telling friends where to connect.</summary>
        public static string LocalAddresses()
        {
            try
            {
                var list = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName()).AddressList
                    .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a))
                    .Select(a => a.ToString()).ToArray();
                return list.Length > 0 ? string.Join(", ", list) : "127.0.0.1";
            }
            catch (Exception) { return "unknown"; }
        }
    }
}
