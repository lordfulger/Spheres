using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Spheres
{
    /// <summary>
    /// A cube fighter. Driven by an <see cref="IPlayerInput"/> (human or bot).
    /// Handles movement, blocking, health, statuses, borders and fall damage.
    /// </summary>
    [DisallowMultipleComponent]
    public class Player : MonoBehaviour
    {
        public static readonly List<Player> All = new List<Player>();

        public const float Gravity = 25f;
        public const float GroundAccel = 110f;
        public const float AirAccel = 45f;
        /// <summary>Landing faster than this (m/s) causes landing damage.</summary>
        public static float SafeLandingSpeed = 19f;
        public static float BottomBounceSpeed = 27f;
        public static float SideBounceSpeed = 14f;

        public int Index;
        public PlayerSlot Slot;
        public int Team;
        /// <summary>The team this player signed up for. <see cref="Team"/> can differ temporarily (Infection rounds).</summary>
        public int HomeTeam;
        public string DisplayName;
        public Color Color;
        public IPlayerInput Input;
        public PlayerCamera Camera;

        public readonly PlayerStats Stats = new PlayerStats();
        public readonly List<CardDefinition> Cards = new List<CardDefinition>();
        public readonly List<CardEffect> Effects = new List<CardEffect>();
        /// <summary>Extra modifiers that are not from cards (mods can use these).</summary>
        public readonly List<StatModifier> ExtraModifiers = new List<StatModifier>();
        /// <summary>Free storage for mods.</summary>
        public readonly Dictionary<string, object> Data = new Dictionary<string, object>();

        public float Health;
        public bool IsAlive { get; private set; }
        public int LivesRemaining;
        /// <summary>Frozen players can look around but not move or shoot (countdowns, pick phases).</summary>
        public bool Frozen;

        public CharacterController Controller { get; private set; }
        public Weapon Weapon { get; private set; }
        public Vector3 Velocity;
        public bool Grounded { get; private set; }
        public Vector3 AimDirection { get; private set; } = Vector3.forward;

        public Transform Model { get; private set; }
        public Transform Head { get; private set; }
        public Transform Muzzle { get; private set; }

        public float BlockTimer;
        public float BlockCooldownTimer;
        public bool IsBlocking => BlockTimer > 0f;
        public float InvulnerableTimer;

        public int Kills, Deaths;
        public float DamageDealt;
        public Player LastAttacker;
        public float LastDamagedTime = -100f;

        float slowTimer, slowAmount;
        float poisonTimer, poisonDps, poisonTick;
        Player poisonSource;
        int airJumpsUsed;
        float lastGroundedTime;
        float borderCooldown;
        float hazardTick;
        float flashTimer;
        BlockInfo bounceBlock, hazardBlock, groundBlock;
        Mechanism groundMech;
        /// <summary>The moving part this player is standing on (carried along with it).</summary>
        public Mechanism RidingMech { get; private set; }

        GameObject shield;
        Material shieldMat;
        float shieldFlash;
        Transform hatRoot;

        /// <summary>Swap the cosmetic hat.</summary>
        public void SetHat(string id)
        {
            if (parts != null) FighterModel.SetHat(parts, Color, id);
        }

        /// <summary>Apply a new character look (face + hat).</summary>
        public void SetLook(CharacterLook look)
        {
            if (parts == null || look == null) return;
            FighterModel.BuildFace(parts, Color, look);
            FighterModel.SetHat(parts, Color, look.hat);
            if (parts.Body != null)
            {
                bodyMaterial = FighterModel.BodyMaterial(Color, look);
                parts.Body.sharedMaterial = bodyMaterial;
            }
            Cosmetics.ApplyTrail(parts.Rig, look.trail, Color);
            if (Slot != null) Slot.look = look.Encode();
        }
        Transform rig, footL, footR, gunRoot, shieldRing;
        FighterParts parts;
        static Vector3 GunRest => FighterModel.GunRest;
        float walkPhase, squash, squashVel, recoil, blinkTimer = 2f, blinkTime, spawnAnim = 1f, shieldPop = 1f, lastStepSign = 1f, animLastVy;
        bool animGrounded = true, wasBlocking;
        int animLastAmmo = -1;
        Renderer[] bodyRenderers;
        Material bodyMaterial;
        static Material flashMaterial;

        public float MaxHealth => GetStat(Stat.MaxHealth);
        public float Size => Stats[Stat.PlayerSize];
        public Vector3 Center => transform.position + Vector3.up * (0.7f * Size);
        public Vector3 Top => transform.position + Vector3.up * (1.45f * Size);
        public float Radius => 0.45f * Size;
        /// <summary>Radius of the 360-degree block bubble.</summary>
        public float ShieldRadius => 1.05f * Size;
        public bool IsBot => Input is BotBrain;
        public bool IsHuman => Input is HumanInput;
        /// <summary>Controlled by a remote client (host side).</summary>
        public bool IsRemote => Input is Net.NetworkInput;
        /// <summary>
        /// On network clients every player is a puppet: the host simulates, the client only displays
        /// the received state (the local player's Input still drives the camera and is sent to the host).
        /// </summary>
        public bool NetworkPuppet;
        public bool CanAirJump => airJumpsUsed < GetStatInt(Stat.ExtraJumps);
        public float SlowFactor => slowTimer > 0f ? 1f - slowAmount : 1f;
        public bool IsPoisoned => poisonTimer > 0f;
        public bool IsSlowed => slowTimer > 0f;

        static MatchSettings Settings => GameManager.Instance != null ? GameManager.Instance.Settings : FallbackSettings;
        static readonly MatchSettings FallbackSettings = MatchSettings.CreateDefault();

        // ------------------------------------------------------------------ creation

        public static Player Create(PlayerSlot slot, int index, IPlayerInput input)
        {
            var go = new GameObject("Player " + index + " (" + slot.name + ")");
            var p = go.AddComponent<Player>();
            p.Index = index;
            p.Slot = slot;
            p.Team = slot.team;
            p.HomeTeam = slot.team;
            p.DisplayName = slot.name;
            p.Color = Teams.GetColor(slot.team);
            p.Input = input;
            p.Build();
            p.RecalculateStats();
            p.Health = p.MaxHealth;
            p.IsAlive = true;
            return p;
        }

        void Build()
        {
            Controller = gameObject.AddComponent<CharacterController>();
            Controller.radius = 0.45f;
            Controller.height = 1.4f;
            Controller.center = new Vector3(0f, 0.7f, 0f);
            Controller.slopeLimit = 50f;
            Controller.stepOffset = 0.45f;
            Controller.skinWidth = 0.04f;
            Controller.minMoveDistance = 0f;

            Model = new GameObject("Model").transform;
            Model.SetParent(transform, false);
            var builtLook = CharacterLook.Decode(Slot != null ? Slot.look : "");
            parts = FighterModel.Build(Model, Color, builtLook);
            Cosmetics.ApplyTrail(parts.Rig, builtLook.trail, Color);
            rig = parts.Rig;
            Head = parts.Head;
            footL = parts.FootL;
            footR = parts.FootR;
            gunRoot = parts.Gun;
            Muzzle = parts.Muzzle;
            hatRoot = parts.HatRoot;
            bodyMaterial = parts.Body.sharedMaterial;

            Color sc = Color;
            sc.a = 0.28f;
            shieldMat = Mats.NewShield(Color);
            shield = Prim.Sphere("Shield", transform, new Vector3(0f, 0.7f, 0f), 2.1f, shieldMat);
            Color rc = Color.Lerp(Color, Color.white, 0.5f);
            rc.a = 0.35f;
            shieldRing = Prim.Sphere("Ring", shield.transform, Vector3.zero, 1f, Mats.GlowAvailable ? Mats.Glow(rc, 2f, 0.6f) : Mats.Transparent(rc)).transform;
            shieldRing.localScale = new Vector3(1.08f, 0.04f, 1.08f);
            shield.SetActive(false);

            bodyRenderers = Model.GetComponentsInChildren<Renderer>();
            Weapon = new Weapon(this);
        }

        void OnEnable() { if (!All.Contains(this)) All.Add(this); }
        void OnDisable() { All.Remove(this); }

        void OnDestroy()
        {
            All.Remove(this);
            if (shieldMat != null) Destroy(shieldMat);
            foreach (var e in Effects.ToArray()) SafeEffect(e, x => x.OnRemoved());
        }

        // ------------------------------------------------------------------ stats & cards

        /// <summary>Current stat value including dynamic effect adjustments.</summary>
        public float GetStat(Stat s)
        {
            float v = Stats[s];
            for (int i = 0; i < Effects.Count; i++)
            {
                try { Effects[i].ModifyStat(s, ref v); }
                catch (Exception e) { Debug.LogException(e); }
            }
            var d = StatInfo.Get(s);
            return Mathf.Clamp(v, d.Min, d.Max);
        }

        public int GetStatInt(Stat s) => Mathf.RoundToInt(GetStat(s));

        public void RecalculateStats()
        {
            float oldMax = Stats[Stat.MaxHealth];
            Stats.Recalculate(Cards, ExtraModifiers);
            float newMax = Stats[Stat.MaxHealth];
            if (IsAlive && oldMax > 0f) Health = Mathf.Min(Health * newMax / oldMax, MaxHealth);
            transform.localScale = Vector3.one * Size;
        }

        /// <param name="runHooks">False on network clients: effects are attached (for stat display) but
        /// OnApplied/OnApply code only runs on the host.</param>
        public void ApplyCard(CardDefinition card, bool runHooks = true)
        {
            if (card == null) return;
            Cards.Add(card);
            foreach (var id in card.Effects)
            {
                var effect = CardEffectRegistry.Create(id);
                if (effect == null) continue;
                effect.Player = this;
                effect.Card = card;
                Effects.Add(effect);
                if (runHooks) SafeEffect(effect, x => x.OnApplied());
            }
            if (runHooks && card.OnApply != null)
            {
                try { card.OnApply(this); }
                catch (Exception e) { Debug.LogException(e); }
            }
            RecalculateStats();
            GameEvents.RaiseCardPicked(this, card);
        }

        public bool RemoveCard(CardDefinition card)
        {
            int idx = Cards.LastIndexOf(card);
            if (idx < 0) return false;
            // Copies of this card before removal; each copy added the same number of effects (one per effect id
            // that the registry could create), so remove the last copy's share, newest first.
            int copies = 0;
            for (int i = 0; i < Cards.Count; i++) if (Cards[i] == card) copies++;
            Cards.RemoveAt(idx);
            int owned = 0;
            for (int i = 0; i < Effects.Count; i++) if (Effects[i].Card == card) owned++;
            int toRemove = owned / copies;
            for (int i = Effects.Count - 1; i >= 0 && toRemove > 0; i--)
            {
                var effect = Effects[i];
                if (effect.Card != card) continue;
                Effects.RemoveAt(i);
                toRemove--;
                SafeEffect(effect, x => x.OnRemoved());
            }
            RecalculateStats();
            return true;
        }

        public void ForEachEffect(Action<CardEffect> action)
        {
            for (int i = 0; i < Effects.Count; i++) SafeEffect(Effects[i], action);
        }

        static void SafeEffect(CardEffect e, Action<CardEffect> action)
        {
            try { action(e); }
            catch (Exception ex) { Debug.LogException(ex); }
        }

        // ------------------------------------------------------------------ round lifecycle

        /// <param name="newRound">False for mid-round respawns: keeps per-round card state and extra lives.</param>
        public void ResetForRound(Vector3 position, Vector3 lookDirection, bool newRound = true)
        {
            IsAlive = true;
            Model.gameObject.SetActive(true);
            Controller.enabled = true;
            RecalculateStats();
            Teleport(position);
            Velocity = Vector3.zero;
            Health = MaxHealth;
            if (newRound) LivesRemaining = GetStatInt(Stat.ExtraLives);
            Weapon.Reset();
            BlockTimer = 0f;
            BlockCooldownTimer = 0f;
            InvulnerableTimer = 0f;
            slowTimer = poisonTimer = 0f;
            slowAmount = poisonDps = poisonTick = 0f;
            poisonSource = null;
            stunTimer = 0f;
            Barrier = 0f;
            barrierTimer = 0f;
            airJumpsUsed = 0;
            borderCooldown = 0f;
            hazardTick = 0f;
            stepUpCooldown = 0f;
            RidingMech = null; // the old platform's motion must not carry us from the new spawn point
            groundMech = null;
            if (flashTimer > 0f) { flashTimer = 0f; SetBodyMaterial(null); }
            LastAttacker = null;
            if (newRound) LastDamagedTime = -100f;
            lookDirection.y = 0f;
            if (lookDirection.sqrMagnitude < 0.01f) lookDirection = Vector3.forward;
            AimDirection = lookDirection.normalized;
            transform.rotation = Quaternion.LookRotation(AimDirection);
            Head.localRotation = Quaternion.identity;
            shield.SetActive(false);
            PlaySpawnAnimation();
            Fx.Pulse(transform.position + Vector3.up * 0.7f, new Color(Color.r, Color.g, Color.b, 0.7f), 0.5f, 3.2f, 0.45f, true, 2.5f);
            Input?.OnSpawn(this, AimDirection);
            if (newRound) ForEachEffect(e => e.OnRoundStart());
            GameEvents.RaisePlayerSpawned(this);
        }

        public void Teleport(Vector3 position)
        {
            bool was = Controller.enabled;
            Controller.enabled = false;
            transform.position = position;
            Controller.enabled = was;
        }

        // ------------------------------------------------------------------ update

        GameObject infectedShell;

        /// <summary>Green glow on infected players (host and clients; driven by Team).</summary>
        void UpdateInfectedLook()
        {
            var gm = GameManager.Instance;
            bool infected = gm != null && gm.IsInfection && gm.InMatch && Team == GameManager.InfectedTeam && IsAlive;
            if (infected && infectedShell == null && Model != null)
            {
                var mat = Mats.GlowAvailable ? Mats.Glow(new Color(0.35f, 1f, 0.3f, 0.35f), 2f) : Mats.Transparent(new Color(0.35f, 1f, 0.3f, 0.35f));
                infectedShell = Prim.Sphere("Infected", Model.transform, new Vector3(0f, 0.7f, 0f), 1.25f, mat);
            }
            if (infectedShell != null && infectedShell.activeSelf != infected) infectedShell.SetActive(infected);
        }

        void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return;
            UpdateInfectedLook();
            if (NetworkPuppet)
            {
                PuppetUpdate(dt);
                return;
            }
            if (!IsAlive)
            {
                // Dead humans keep steering their spectator camera.
                if (Input is HumanInput) Input.Tick(this, dt);
                return;
            }

            if (flashTimer > 0f)
            {
                flashTimer -= dt;
                if (flashTimer <= 0f) SetBodyMaterial(null);
            }

            Input?.Tick(this, dt);
            UpdateAim();

            if (Frozen)
            {
                UpdateShield();
                return;
            }

            BlockTimer = Mathf.Max(0f, BlockTimer - dt);
            BlockCooldownTimer = Mathf.Max(0f, BlockCooldownTimer - dt);
            InvulnerableTimer = Mathf.Max(0f, InvulnerableTimer - dt);
            borderCooldown = Mathf.Max(0f, borderCooldown - dt);

            if (stunTimer > 0f) stunTimer -= dt;
            if (Input != null && Input.BlockPressed && !IsStunned) TryBlock();
            UpdateMovement(dt);
            if (!IsAlive) return;
            CheckBorders();
            if (!IsAlive) return;
            if (Input != null) Weapon.Tick(dt, Input.FireHeld && !IsStunned, Input.ReloadPressed);
            UpdateStatuses(dt);
            if (!IsAlive) return;
            for (int i = 0; i < Effects.Count; i++)
            {
                try { Effects[i].OnUpdate(dt); }
                catch (Exception e) { Debug.LogException(e); }
            }
            UpdateShield();
        }

        // ------------------------------------------------------------------ network puppet

        CapsuleCollider puppetCollider;

        /// <summary>
        /// Turn this player into a display-only puppet (network client). The CharacterController is replaced
        /// by a plain capsule so positions can be set directly while bullets/aim rays still hit the player.
        /// </summary>
        public void MakePuppet(bool predictLocally = false)
        {
            NetworkPuppet = true;
            Predicted = predictLocally;
            if (predictLocally) return; // keeps its CharacterController to simulate movement locally
            Controller.enabled = false;
            if (puppetCollider == null)
            {
                puppetCollider = gameObject.AddComponent<CapsuleCollider>();
                puppetCollider.center = new Vector3(0f, 0.7f, 0f);
                puppetCollider.radius = 0.45f;
                puppetCollider.height = 1.4f;
            }
        }

        /// <summary>Network client's own player: movement is simulated locally and corrected toward the host.</summary>
        public bool Predicted { get; private set; }
        Vector3 correction;
        readonly Vector3[] historyPos = new Vector3[64];
        readonly float[] historyTime = new float[64];
        int historyHead;

        bool wasPredicting;

        void ClearHistory()
        {
            System.Array.Clear(historyTime, 0, historyTime.Length);
            correction = Vector3.zero;
        }

        Vector3 HistoryAt(float time)
        {
            int best = historyHead;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < historyTime.Length; i++)
            {
                float d = Mathf.Abs(historyTime[i] - time);
                if (d < bestDiff) { bestDiff = d; best = i; }
            }
            return bestDiff == float.MaxValue || historyTime[best] == 0f ? transform.position : historyPos[best];
        }

        Vector3 netPosition;
        float netYaw, netPitch, netTime, netHealth = -1f;
        bool netHasState;

        void PuppetUpdate(float dt)
        {
            if (flashTimer > 0f)
            {
                flashTimer -= dt;
                if (flashTimer <= 0f) SetBodyMaterial(null);
            }
            Input?.Tick(this, dt);
            var gm = GameManager.Instance;
            bool predicting = Predicted && IsAlive && !Frozen && Controller.enabled && (gm == null || (!gm.Paused && !gm.HostPaused));
            if (predicting != wasPredicting) ClearHistory();
            wasPredicting = predicting;
            if (predicting)
            {
                UpdateAim();
                UpdateMovement(dt);
                if (correction.sqrMagnitude > 0.0001f)
                {
                    Vector3 step = correction * Mathf.Min(1f, dt * 6f);
                    Controller.Move(step);
                    correction -= step;
                    for (int i = 0; i < historyPos.Length; i++) historyPos[i] += step;
                }
                // Time-based sampling (~60 Hz) so the buffer covers ~1 s regardless of frame rate.
                if (Time.time - historyTime[historyHead] >= 1f / 60f)
                {
                    historyHead = (historyHead + 1) % historyPos.Length;
                    historyPos[historyHead] = transform.position;
                    historyTime[historyHead] = Time.time;
                }
                UpdateShield();
                return;
            }
            if (Input != null) UpdateAim();
            else
            {
                transform.rotation = Quaternion.Euler(0f, netYaw, 0f);
                Head.localRotation = Quaternion.Euler(netPitch, 0f, 0f);
                AimDirection = Quaternion.Euler(netPitch, netYaw, 0f) * Vector3.forward;
            }
            if (IsAlive && netHasState)
            {
                Vector3 target = netPosition + Velocity * Mathf.Min(Time.time - netTime, 0.15f);
                Vector3 pos = transform.position;
                transform.position = (target - pos).sqrMagnitude > 25f ? target : Vector3.Lerp(pos, target, 1f - Mathf.Exp(-dt * 20f));
            }
            UpdateShield();
        }

        /// <summary>Apply one player's state from a host snapshot (network clients only).</summary>
        public void NetApply(Vector3 position, Vector3 velocity, float yaw, float pitch, float health, bool alive,
            bool blocking, bool grounded, bool slowed, bool poisoned, bool invulnerable, int ammo, bool reloading,
            float reloadProgress, float blockCooldownFraction, int lives, int kills, int deaths, float damageDealt,
            bool stunned = false, float barrier = 0f)
        {
            stunTimer = stunned ? 0.2f : 0f;
            Barrier = barrier;
            if (alive != IsAlive) NetSetAlive(alive, position);
            if (Predicted && alive && !Frozen && netHasState)
            {
                // Compare the host's position with where we predicted we were one round trip ago.
                float rtt = Net.NetSession.Instance != null ? Net.NetSession.Instance.Rtt : 0.1f;
                Vector3 err = position - HistoryAt(Time.time - rtt - 0.5f / Net.NetConst.SnapshotRate);
                if (err.sqrMagnitude > 12f)
                {
                    Teleport(transform.position + err);
                    correction = Vector3.zero;
                    for (int i = 0; i < historyPos.Length; i++) historyPos[i] += err;
                }
                else correction = err;
                if ((velocity - Velocity).sqrMagnitude > 80f) Velocity = velocity; // knockback, bounces
            }
            else
            {
                if (!netHasState || Predicted) Teleport(position);
                Velocity = velocity;
            }
            netHasState = true;
            netPosition = position;
            netTime = Time.time;
            netYaw = yaw;
            netPitch = pitch;
            if (netHealth >= 0f && health < netHealth - 0.01f && alive) Flash();
            netHealth = health;
            Health = health;
            Grounded = grounded;
            BlockTimer = blocking ? 0.1f : 0f;
            BlockCooldownTimer = blockCooldownFraction * GetStat(Stat.BlockCooldown);
            slowTimer = slowed ? 0.2f : 0f;
            slowAmount = slowed ? 0.4f : 0f;
            poisonTimer = poisoned ? 0.2f : 0f;
            InvulnerableTimer = invulnerable ? 0.2f : 0f;
            Weapon.NetSet(ammo, reloading, reloadProgress);
            LivesRemaining = lives;
            Kills = kills;
            Deaths = deaths;
            DamageDealt = damageDealt;
        }

        void NetSetAlive(bool alive, Vector3 position)
        {
            IsAlive = alive;
            ClearHistory();
            Model.gameObject.SetActive(alive);
            if (puppetCollider != null) puppetCollider.enabled = alive;
            else Controller.enabled = alive;
            if (!alive) shield.SetActive(false);
            else
            {
                Teleport(position);
                netHealth = -1f;
                PlaySpawnAnimation();
            }
        }

        /// <summary>Reset puppet interpolation (new round on a network client).</summary>
        public void NetResetForRound()
        {
            ClearHistory();
            netHasState = false;
            netHealth = -1f;
            RecalculateStats();
        }

        void UpdateAim()
        {
            if (Input == null) return;
            Vector3 dir = Input.AimPoint - Head.position;
            if (dir.sqrMagnitude < 0.04f) return;
            AimDirection = dir.normalized;
            Vector3 flat = new Vector3(AimDirection.x, 0f, AimDirection.z);
            if (flat.sqrMagnitude > 0.0001f) transform.rotation = Quaternion.LookRotation(flat);
            float pitch = -Mathf.Asin(Mathf.Clamp(AimDirection.y, -1f, 1f)) * Mathf.Rad2Deg;
            Head.localRotation = Quaternion.Euler(Mathf.Clamp(pitch, -80f, 80f), 0f, 0f);
        }

        void UpdateMovement(float dt)
        {
            float speed = GetStat(Stat.MoveSpeed) * SlowFactor;
            Vector3 move = Input != null && !IsStunned ? Input.Move : Vector3.zero;
            move.y = 0f;
            if (move.sqrMagnitude > 1f) move.Normalize();
            Vector3 desired = move * speed;

            float accel = Grounded
                ? GroundAccel * (groundBlock != null && groundBlock.Type != null ? groundBlock.Type.GroundAccel : 1f)
                : AirAccel * GetStat(Stat.AirControl);
            Vector3 horizontal = new Vector3(Velocity.x, 0f, Velocity.z);
            bool knockback = horizontal.magnitude > speed + 0.5f;
            if (Grounded && !knockback)
            {
                // Tight ground control: stop almost immediately when you let go, and turn around without skidding.
                if (move.sqrMagnitude < 0.01f) accel *= 2f;
                else if (Vector3.Dot(desired, horizontal) < 0f) accel *= 1.6f;
            }
            // Preserve knockback: decelerate slowly when moving faster than we could run.
            if (knockback && Vector3.Dot(desired, horizontal) >= 0f) accel *= Grounded ? 0.5f : 0.25f;
            horizontal = Vector3.MoveTowards(horizontal, desired, accel * dt);
            Velocity.x = horizontal.x;
            Velocity.z = horizontal.z;

            Velocity.y = Mathf.Max(Velocity.y - Gravity * dt, -70f);

            if (Input != null && Input.JumpPressed && !IsStunned) TryJump();

            float preVy = Velocity.y;
            bounceBlock = null;
            hazardBlock = null;
            groundBlock = null;
            bool wasGrounded = Grounded;
            // Ride moving platforms, elevators and spinners.
            if (RidingMech != null && Grounded)
            {
                var carry = RidingMech.Carry(transform.position);
                if (carry.sqrMagnitude > 0f && carry.sqrMagnitude < 9f)
                {
                    if (carry.y > 0f)
                    {
                        transform.position += new Vector3(0f, carry.y, 0f);
                        Physics.SyncTransforms();
                    }
                    Controller.Move(new Vector3(carry.x, Mathf.Min(0f, carry.y), carry.z));
                }
            }
            groundMech = null;
            hitWall = false;
            var flags = Controller.Move(Velocity * dt);
            Grounded = (flags & CollisionFlags.Below) != 0;
            RidingMech = Grounded ? groundMech : null;

            if (bounceBlock != null && preVy <= 0f)
            {
                Velocity.y = Mathf.Max(bounceBlock.Type.BounceSpeed, -preVy * 0.85f);
                Grounded = false;
                airJumpsUsed = 0;
                Sfx.PlayAt("bounce", transform.position, 0.7f);
                Fx.Burst(transform.position, bounceBlock.Type.Color, 6, 5f, 0.12f, 0.4f);
            }
            else if (Grounded)
            {
                if (!wasGrounded) OnLand(preVy);
                if (Velocity.y < 0f) Velocity.y = -2f;
                airJumpsUsed = 0;
                lastGroundedTime = Time.time;
            }

            if ((flags & CollisionFlags.Above) != 0 && Velocity.y > 0f) Velocity.y = 0f;
            if ((flags & CollisionFlags.Sides) != 0)
            {
                // Bleed knockback when slamming into walls (but don't slow normal running along them).
                Vector3 hv = new Vector3(Velocity.x, 0f, Velocity.z);
                if (hv.magnitude > speed + 1f)
                {
                    hv *= Mathf.Pow(0.9f, dt * 60f); // 10% per 60 Hz frame, independent of frame rate
                    // The wall stops the part of the knockback that points into it, so you slide along it
                    // instead of staying pinned (and having to fight that leftover velocity to walk away).
                    if (hitWall)
                    {
                        float into = Vector3.Dot(hv, wallNormal);
                        if (into < 0f) hv -= wallNormal * into;
                    }
                    Velocity.x = hv.x;
                    Velocity.z = hv.z;
                }
                if (Grounded && move.sqrMagnitude > 0.2f) TryStepUp(move);
            }

            if (hazardBlock != null)
            {
                hazardTick -= dt;
                if (hazardTick <= 0f)
                {
                    hazardTick = 0.25f;
                    TakeDamage(new DamageInfo
                    {
                        Amount = hazardBlock.Type.DamagePerSecond * 0.25f,
                        Type = DamageType.Hazard,
                        Point = transform.position,
                        Direction = Vector3.up,
                        Knockback = 4f,
                        Blockable = true,
                    });
                }
            }
            else hazardTick = 0f;
        }

        static readonly System.Collections.Generic.Dictionary<Rigidbody, float> pushedAt = new System.Collections.Generic.Dictionary<Rigidbody, float>();

        // One-entry cache: the controller reports the same ground collider every frame.
        Collider hitCacheCol;
        BlockInfo hitCacheInfo;
        Mechanism hitCacheMech;
        bool hitWall;
        Vector3 wallNormal;

        void OnControllerColliderHit(ControllerColliderHit hit)
        {
            var col = hit.collider;
            if (col == null) return;
            if (!ReferenceEquals(col, hitCacheCol))
            {
                hitCacheCol = col;
                hitCacheInfo = col.GetComponent<BlockInfo>();
                hitCacheMech = col.GetComponentInParent<Mechanism>();
            }
            if (hit.normal.y > 0.6f && hitCacheMech != null) groundMech = hitCacheMech;
            // Shove loose props (crates, balls) when walking into them.
            var rb = col.attachedRigidbody;
            if (Mathf.Abs(hit.normal.y) < 0.5f && (rb == null || rb.isKinematic))
            {
                var n = new Vector3(hit.normal.x, 0f, hit.normal.z);
                if (n.sqrMagnitude > 0.0001f) { wallNormal = n.normalized; hitWall = true; }
            }
            if (rb != null && !rb.isKinematic && hit.moveDirection.y > -0.4f)
            {
                var push = new Vector3(hit.moveDirection.x, 0f, hit.moveDirection.z);
                float speed = new Vector3(Velocity.x, 0f, Velocity.z).magnitude;
                var prop = rb.GetComponent<Prop>();
                if (prop != null && prop.Kind.Kickable)
                {
                    // Dribble: the ball takes your speed plus a little lift.
                    var want = push.normalized * Mathf.Max(speed * 1.3f, 4f) + Vector3.up * 1.5f;
#if UNITY_6000_0_OR_NEWER
                    var dv = want - rb.linearVelocity;
#else
                    var dv = want - rb.velocity;
#endif
                    if (Vector3.Dot(dv, push) > 0f) rb.AddForce(dv * 0.6f, ForceMode.VelocityChange);
                    prop.LastAttacker = this;
                }
                else
                {
                    // Shove props along at walking pace (heavier ones move slower) instead of grinding against them.
                    // Once per physics step, so the push doesn't scale with frame rate.
                    if (pushedAt.TryGetValue(rb, out float at) && at == Time.fixedTime) return;
                    if (pushedAt.Count > 256) pushedAt.Clear();
                    pushedAt[rb] = Time.fixedTime;
                    float want = Mathf.Max(speed, 3f) * Mathf.Clamp(2.5f / Mathf.Max(0.1f, rb.mass), 0.3f, 1.1f);
#if UNITY_6000_0_OR_NEWER
                    float along = Vector3.Dot(rb.linearVelocity, push.normalized);
#else
                    float along = Vector3.Dot(rb.velocity, push.normalized);
#endif
                    if (along < want) rb.AddForceAtPosition(push.normalized * (want - along) * 0.6f, hit.point, ForceMode.VelocityChange);
                }
                if (prop != null && !prop.Kind.Kickable) prop.LastAttacker = this;
            }
            var info = hitCacheInfo;
            if (info == null || info.Type == null) return;
            if (info.Type.DamagePerSecond > 0f) hazardBlock = info;
            if (hit.normal.y > 0.6f)
            {
                groundBlock = info;
                if (info.Type.BounceSpeed > 0f) bounceBlock = info;
            }
        }

        float stepUpCooldown;

        /// <summary>
        /// Running into something knee-high (a step, a crate, a ledge up to about one block) hops you onto it,
        /// so you don't get stuck on small obstacles.
        /// </summary>
        void TryStepUp(Vector3 move)
        {
            if (Time.time < stepUpCooldown) return;
            stepUpCooldown = Time.time + 0.15f; // also throttles the checks while running along tall walls
            float size = Size;
            Vector3 dir = new Vector3(move.x, 0f, move.z).normalized;
            Vector3 feet = transform.position;
            float reach = Controller.radius * size + 0.35f;
            // Never higher than half a real jump (so jump-lowering cards still matter), scaled with size.
            float maxStep = Mathf.Min(1.15f * size, GetStat(Stat.JumpHeight) * 0.5f);
            // Is there an obstacle right in front at foot height?
            if (!Physics.Raycast(feet + Vector3.up * 0.2f, dir, out var front, reach + 0.1f, Bullet.CollisionMask, QueryTriggerInteraction.Ignore)) return;
            if (front.collider.GetComponent<Player>() != null || front.normal.y > 0.6f) return;
            // Props get pushed, not climbed.
            if (front.collider.GetComponentInParent<Prop>() != null || (front.collider.attachedRigidbody != null && !front.collider.attachedRigidbody.isKinematic)) return;
            // Only when running roughly into it, not when sliding along it.
            if (Vector3.Dot(dir, -new Vector3(front.normal.x, 0f, front.normal.z).normalized) < 0.6f) return;
            // Find its top a little past the edge, and make sure there's room to stand there.
            Vector3 probe = feet + dir * (reach + 0.25f) + Vector3.up * (maxStep + 0.1f);
            if (!Physics.Raycast(probe, Vector3.down, out var top, maxStep + 0.1f, Bullet.CollisionMask, QueryTriggerInteraction.Ignore)) return;
            float h = top.point.y - feet.y;
            if (h < 0.1f || h > maxStep || top.normal.y < 0.7f) return;
            // Never hop onto lava, spikes or other players.
            var topBlock = top.collider.GetComponent<BlockInfo>();
            if (topBlock != null && topBlock.Type != null && topBlock.Type.DamagePerSecond > 0f) return;
            if (top.collider.GetComponent<Player>() != null) return;
            if (Mechanism.All.Count > 0 && Mechanism.AnyDangerAt(top.point + Vector3.up * 0.5f, 0.6f)) return;
            // There must be somewhere to land: the top continues past the edge (not a thin wall over a drop).
            Vector3 beyond = feet + dir * (reach + 0.85f) + Vector3.up * (maxStep + 0.1f);
            if (!Physics.Raycast(beyond, Vector3.down, out var far, maxStep + 0.6f, Bullet.CollisionMask, QueryTriggerInteraction.Ignore)) return;
            if (Mathf.Abs(far.point.y - top.point.y) > 0.35f) return;
            var farBlock = far.collider.GetComponent<BlockInfo>();
            if (farBlock != null && farBlock.Type != null && farBlock.Type.DamagePerSecond > 0f) return;
            float headroom = Controller.height * size;
            if (Physics.CheckCapsule(top.point + Vector3.up * (Controller.radius * size + 0.05f), top.point + Vector3.up * (headroom - Controller.radius * size), Controller.radius * size * 0.9f, Bullet.CollisionMask, QueryTriggerInteraction.Ignore)) return;
            Velocity.y = Mathf.Sqrt(2f * Gravity * (h + 0.25f));
            Velocity += dir * 0.8f;
            Grounded = false;
            stepUpCooldown = Time.time + 0.25f;
        }

        void OnLand(float impactVelocity)
        {
            float speed = -impactVelocity;
            var s = Settings;
            if (speed > SafeLandingSpeed && s.fallDamage && s.landingDamage)
            {
                TakeDamage(new DamageInfo
                {
                    Amount = (speed - SafeLandingSpeed) * s.landingDamageScale,
                    Type = DamageType.Fall,
                    Point = transform.position,
                    Direction = Vector3.up,
                    Blockable = true,
                });
                Fx.Burst(transform.position, Color.Lerp(Color, Color.white, 0.5f), 10, 7f, 0.15f, 0.5f);
            }
        }

        public bool TryJump()
        {
            bool coyote = !Grounded && Time.time - lastGroundedTime < 0.1f && Velocity.y <= 0f;
            if (Grounded || coyote)
            {
                DoJump();
                return true;
            }
            if (CanAirJump)
            {
                airJumpsUsed++;
                DoJump();
                Fx.Burst(transform.position, Color, 5, 4f, 0.1f, 0.35f);
                return true;
            }
            return false;
        }

        void DoJump()
        {
            Velocity.y = Mathf.Sqrt(2f * Gravity * GetStat(Stat.JumpHeight));
            Grounded = false;
            lastGroundedTime = -10f;
            Sfx.PlayAt("jump", transform.position, 0.4f);
        }

        // ------------------------------------------------------------------ borders

        enum BorderKind { Bottom, Top, Side }

        void CheckBorders()
        {
            var map = GameManager.ActiveMap;
            if (map == null) return;
            Bounds b = map.CurrentBounds;
            Vector3 p = transform.position;
            Vector3 c = Center;
            float r = Radius;

            if (p.y < b.min.y) HitBorder(Vector3.up, new Vector3(p.x, b.min.y + 0.05f, p.z), BorderKind.Bottom);
            else if (Top.y > b.max.y) HitBorder(Vector3.down, new Vector3(p.x, b.max.y - 1.5f * Size, p.z), BorderKind.Top);

            p = transform.position;
            if (c.x - r < b.min.x) HitBorder(Vector3.right, new Vector3(b.min.x + r + 0.05f, p.y, p.z), BorderKind.Side);
            else if (c.x + r > b.max.x) HitBorder(Vector3.left, new Vector3(b.max.x - r - 0.05f, p.y, p.z), BorderKind.Side);

            p = transform.position;
            if (c.z - r < b.min.z) HitBorder(Vector3.forward, new Vector3(p.x, p.y, b.min.z + r + 0.05f), BorderKind.Side);
            else if (c.z + r > b.max.z) HitBorder(Vector3.back, new Vector3(p.x, p.y, b.max.z - r - 0.05f), BorderKind.Side);
        }

        void HitBorder(Vector3 normal, Vector3 clampedPosition, BorderKind kind)
        {
            Teleport(clampedPosition);
            float bounce = kind == BorderKind.Bottom ? BottomBounceSpeed : kind == BorderKind.Top ? 4f : SideBounceSpeed;
            float vn = Vector3.Dot(Velocity, normal);
            float newVn = Mathf.Max(bounce, -vn * 0.6f);
            Velocity += normal * (newVn - vn);
            if (kind == BorderKind.Bottom) airJumpsUsed = 0;

            if (borderCooldown > 0f) return;
            borderCooldown = 0.35f;

            var s = Settings;
            bool damaging = kind == BorderKind.Bottom ? s.fallDamage : s.damagingBorders;
            Vector3 contact = Center - normal * Radius;
            Fx.Burst(contact, damaging ? new Color(1f, 0.35f, 0.25f) : new Color(0.5f, 0.75f, 1f), 12, 8f, 0.14f, 0.5f);
            Sfx.PlayAt("border", contact, damaging ? 0.8f : 0.4f);
            CameraShake.Impulse(contact, damaging ? 0.3f : 0.12f, 6f);
            if (!damaging) return;
            TakeDamage(new DamageInfo
            {
                Amount = kind == BorderKind.Bottom ? s.bottomDamage : s.borderDamage,
                Type = kind == BorderKind.Bottom ? DamageType.Fall : DamageType.Border,
                Point = contact,
                Direction = normal,
                Blockable = true,
            });
        }

        // ------------------------------------------------------------------ blocking

        public bool TryBlock()
        {
            if (!IsAlive || BlockCooldownTimer > 0f) return false;
            BlockTimer = GetStat(Stat.BlockDuration);
            BlockCooldownTimer = GetStat(Stat.BlockCooldown);
            Sfx.PlayAt("block", Center, 0.5f, 0.03f);
            ForEachEffect(e => e.OnBlock());
            GameEvents.RaisePlayerBlocked(this);
            return true;
        }

        void UpdateShield()
        {
            bool on = IsBlocking || InvulnerableTimer > 0f;
            if (shield.activeSelf != on) shield.SetActive(on);
            if (on)
            {
                float pulse = 1f + Mathf.Sin(Time.time * 30f) * 0.04f;
                shield.transform.localScale = Vector3.one * 2.1f * pulse * EaseOutBack(shieldPop);
                shieldRing.localRotation = Quaternion.Euler(Mathf.Sin(Time.time * 3f) * 35f, Time.time * 240f, Mathf.Cos(Time.time * 2.3f) * 35f);
                shieldFlash = Mathf.Max(0f, shieldFlash - Time.deltaTime * 5f);
                if (shieldMat != null && shieldMat.HasProperty(FlashId)) shieldMat.SetFloat(FlashId, shieldFlash);
            }
        }

        static readonly int FlashId = Shader.PropertyToID("_Flash");

        static float EaseOutBack(float t)
        {
            const float c1 = 1.70158f, c3 = c1 + 1f;
            t = Mathf.Clamp01(t) - 1f;
            return 1f + c3 * t * t * t + c1 * t * t;
        }

        /// <summary>Pop the model in (spawns, revives).</summary>
        public void PlaySpawnAnimation() => spawnAnim = 0f;

        void LateUpdate()
        {
            float dt = Time.deltaTime;
            if (dt > 0f && IsAlive) Animate(dt);
        }

        /// <summary>Procedural animation: walk cycle, lean, squash and stretch, recoil, blinking, pops.</summary>
        void Animate(float dt)
        {
            if (rig == null || !Model.gameObject.activeSelf) return;
            Vector3 hv = new Vector3(Velocity.x, 0f, Velocity.z);
            float speed = hv.magnitude;
            bool moving = Grounded && speed > 0.6f;
            float amp = moving ? Mathf.Clamp01(speed / 8f) : 0f;
            if (moving) walkPhase += dt * (4f + speed * 1.3f);
            else walkPhase = Mathf.MoveTowards(walkPhase, Mathf.Round(walkPhase / Mathf.PI) * Mathf.PI, dt * 8f);
            float s = Mathf.Sin(walkPhase), c = Mathf.Cos(walkPhase);

            if (Grounded)
            {
                footL.localPosition = new Vector3(-0.22f, 0.09f + Mathf.Max(0f, c) * 0.12f * amp, s * 0.24f * amp);
                footR.localPosition = new Vector3(0.22f, 0.09f + Mathf.Max(0f, -c) * 0.12f * amp, -s * 0.24f * amp);
            }
            else
            {
                footL.localPosition = Vector3.Lerp(footL.localPosition, new Vector3(-0.22f, 0.17f, 0.1f), dt * 12f);
                footR.localPosition = Vector3.Lerp(footR.localPosition, new Vector3(0.22f, 0.12f, -0.08f), dt * 12f);
            }

            float sign = Mathf.Sign(s);
            if (moving && speed > 2f && sign != lastStepSign) Sfx.PlayAt("step", transform.position, 0.16f, 0.15f);
            lastStepSign = sign;

            // Landing squash with dust, take-off stretch.
            if (Grounded && !animGrounded)
            {
                float impact = Mathf.Clamp01(-animLastVy / 30f);
                squashVel -= 3f + impact * 9f;
                Fx.LocalOnly = true;
                Fx.Burst(transform.position + Vector3.up * 0.05f, new Color(0.75f, 0.75f, 0.8f), 3 + Mathf.RoundToInt(impact * 8f), 2f + impact * 4f, 0.12f, 0.45f, 3f);
                Fx.LocalOnly = false;
                if (impact > 0.25f) Sfx.PlayAt("land", transform.position, 0.3f + impact * 0.5f);
            }
            if (!Grounded && animGrounded && Velocity.y > 2f) squashVel += 4f;
            animGrounded = Grounded;
            animLastVy = Velocity.y;

            squashVel += (-squash * 220f - squashVel * 16f) * dt;
            squash = Mathf.Clamp(squash + squashVel * dt, -0.4f, 0.4f);
            float airStretch = Grounded ? 0f : Mathf.Clamp(Mathf.Abs(Velocity.y) / 60f, 0f, 0.12f);
            float sy = 1f + squash + airStretch;
            float sxz = 1f / Mathf.Sqrt(Mathf.Max(0.3f, sy));
            if (spawnAnim < 1f) spawnAnim = Mathf.Min(1f, spawnAnim + dt / 0.4f);
            rig.localScale = new Vector3(sxz, sy, sxz) * Mathf.Max(0.01f, EaseOutBack(spawnAnim));

            Vector3 local = transform.InverseTransformDirection(hv);
            rig.localPosition = new Vector3(0f, moving ? Mathf.Abs(s) * 0.06f * amp : 0f, 0f);
            float wobble = IsStunned ? Mathf.Sin(Time.time * 25f) * 8f : 0f;
            var lean = Quaternion.Euler(Mathf.Clamp(local.z * 1.1f, -12f, 12f), wobble, Mathf.Clamp(-local.x * 1.4f, -14f, 14f) + (moving ? s * 3f * amp : 0f));
            rig.localRotation = Quaternion.Slerp(rig.localRotation, lean, 1f - Mathf.Exp(-dt * 10f));

            // Gun recoil on every shot, spin while reloading.
            int ammo = Weapon.Ammo;
            if (animLastAmmo >= 0 && ammo < animLastAmmo) recoil = 1f;
            animLastAmmo = ammo;
            recoil = Mathf.MoveTowards(recoil, 0f, dt * 7f);
            gunRoot.localPosition = GunRest + new Vector3(0f, recoil * 0.03f, -recoil * 0.2f);
            gunRoot.localRotation = Weapon.Reloading
                ? Quaternion.Euler(-Weapon.ReloadProgress * 360f, 0f, 0f)
                : Quaternion.Euler(-recoil * 14f, 0f, 0f);

            // Blinking (eyes squint while stunned).
            blinkTimer -= dt;
            if (blinkTimer <= 0f)
            {
                blinkTime = 0.12f;
                blinkTimer = UnityEngine.Random.Range(2f, 5f);
            }
            float eye = 1f;
            if (blinkTime > 0f) { blinkTime -= dt; eye = 0.12f; }
            if (IsStunned) eye = 0.35f;
            for (int i = 0; i < parts.Eyes.Count; i++)
            {
                var b = parts.EyeScales[i];
                parts.Eyes[i].localScale = new Vector3(b.x, b.y * eye, b.z);
            }

            if (IsBlocking && !wasBlocking) shieldPop = 0f;
            wasBlocking = IsBlocking;
            shieldPop = Mathf.Min(1f, shieldPop + dt / 0.14f);
        }

        void OnBlockedDamage(DamageInfo info)
        {
            shieldFlash = 1f;
            Fx.Pulse(Center, new Color(Color.r, Color.g, Color.b, 0.5f), 1.6f, 3.2f, 0.25f);
            Sfx.PlayAt("block", Center, 0.8f, 0.05f);
            Fx.Light(Center, Color.Lerp(Color, Color.white, 0.5f), 5f, 2.5f, 0.15f);
            ForEachEffect(e => e.OnBlockedDamage(info));
            GameEvents.RaiseDamageBlocked(this, info);
        }

        /// <summary>
        /// Called by a bullet that hits this player while blocking.
        /// Returns true when an effect kept the bullet alive (e.g. reflected it).
        /// </summary>
        public bool BlockBullet(Bullet bullet)
        {
            OnBlockedDamage(new DamageInfo
            {
                Amount = bullet.Damage,
                Source = bullet.Owner,
                Type = DamageType.Bullet,
                Point = bullet.transform.position,
                Direction = bullet.Velocity.normalized,
                Bullet = bullet,
            });
            for (int i = 0; i < Effects.Count; i++)
            {
                try { if (Effects[i].TryReflectBullet(bullet)) return true; }
                catch (Exception e) { Debug.LogException(e); }
            }
            // Every block reflects: the bullet bounces off the bubble like a mirror and now belongs to the blocker.
            var s = Settings;
            if (s == null || s.reflectOnBlock)
            {
                Vector3 normal = bullet.Position - Center;
                if (normal.sqrMagnitude < 0.0001f) normal = -bullet.Velocity;
                normal.Normalize();
                Vector3 dir = Vector3.Reflect(bullet.Velocity.normalized, normal);
                if (Vector3.Dot(dir, normal) < 0.1f) dir = (dir + normal).normalized; // always leave the bubble
                bullet.Reflect(this, dir);
                Fx.Burst(bullet.Position, Color.Lerp(Color, Color.white, 0.5f), 5, 5f, 0.1f, 0.25f);
                return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ damage

        /// <summary>Applies damage. Returns true if any damage was dealt.</summary>
        public bool TakeDamage(DamageInfo info)
        {
            if (NetworkPuppet) return false; // only the host applies damage
            if (!IsAlive || info == null || info.Amount <= 0f) return false;
            var s = Settings;
            if (info.Source != null && info.Source != this && info.Source.Team == Team && !s.friendlyFire) return false;
            if (InvulnerableTimer > 0f) return false;
            if (IsBlocking && info.Blockable)
            {
                OnBlockedDamage(info);
                return false;
            }

            if (info.Source != null && info.Source != this)
            {
                var target = this;
                info.Source.ForEachEffect(e => e.OnBeforeDealDamage(target, info));
            }
            info.Amount *= GetStat(Stat.DamageTaken);
            if (info.IsEnvironmental) info.Amount *= GetStat(Stat.HazardDamageTaken);
            ForEachEffect(e => e.OnBeforeDamaged(info));
            var args = new DamageEventArgs { Target = this, Info = info };
            GameEvents.RaisePlayerDamaging(args);
            if (args.Cancel || info.Amount <= 0f) return false;

            if (Barrier > 0f)
            {
                float absorbed = Mathf.Min(Barrier, info.Amount);
                Barrier -= absorbed;
                info.Amount -= absorbed;
                Fx.Burst(Center, new Color(0.85f, 0.95f, 1f), 4, 4f, 0.1f, 0.3f);
                if (info.Amount <= 0f) { Sfx.PlayAt("block", Center, 0.4f); return false; }
            }
            Health -= info.Amount;
            LastDamagedTime = Time.time;
            if (info.Knockback > 0f && info.Direction.sqrMagnitude > 0.0001f)
            {
                Velocity += info.Direction.normalized * info.Knockback;
                if (Grounded && Velocity.y < 2f) Velocity.y = 2f + info.Knockback * 0.25f;
            }

            Flash();
            Sfx.PlayAt("hit", Center, 0.55f);
            SpheresHud.AddDamageNumber(Top, info.Amount, info.Source != null ? info.Source.Color : new Color(1f, 0.5f, 0.3f));

            var source = info.Source;
            if (source != null && source != this)
            {
                LastAttacker = source;
                source.DamageDealt += info.Amount;
                float steal = source.GetStat(Stat.Lifesteal);
                if (steal > 0f && source.IsAlive) source.Heal(info.Amount * steal);
                source.ForEachEffect(e => e.OnDealtDamage(this, info));
            }
            ForEachEffect(e => e.OnDamaged(info));
            GameEvents.RaisePlayerDamaged(this, info);

            if (Health <= 0f) Die(info);
            return true;
        }

        public void Heal(float amount)
        {
            if (!IsAlive || amount <= 0f) return;
            Health = Mathf.Min(MaxHealth, Health + amount);
        }

        public void Kill(DamageInfo info = null)
        {
            if (!IsAlive) return;
            LivesRemaining = 0;
            Health = 0f;
            Die(info ?? new DamageInfo { Type = DamageType.Generic });
        }

        void Die(DamageInfo info)
        {
            if (LivesRemaining > 0)
            {
                LivesRemaining--;
                Health = MaxHealth;
                InvulnerableTimer = 1.5f;
                Fx.Pulse(Center, new Color(1f, 0.95f, 0.6f, 0.6f), 1f, 6f, 0.5f);
                Sfx.PlayAt("revive", Center, 0.8f);
                PlaySpawnAnimation();
                ForEachEffect(e => e.OnRevive());
                return;
            }

            IsAlive = false;
            Health = 0f;
            Deaths++;
            // Statuses end with death (they were still sent to clients and shown on the corpse's HUD).
            slowTimer = poisonTimer = stunTimer = barrierTimer = 0f;
            Barrier = 0f;
            BlockTimer = 0f;
            RidingMech = null;
            var killer = info.Source != null && info.Source != this ? info.Source : LastAttacker;
            if (killer != null && killer != this)
            {
                killer.Kills++;
                var victim = this;
                killer.ForEachEffect(e => e.OnKill(victim));
            }
            Fx.Burst(Center, Color, 22, 11f, 0.28f, 1.1f);
            Fx.Pulse(Center, new Color(Color.r, Color.g, Color.b, 0.8f), 0.5f, 4.5f, 0.45f, true, 3f);
            Sfx.PlayAt("death", Center, 0.8f);
            Fx.Light(Center, Color, 8f, 4f, 0.35f);
            CameraShake.Impulse(Center, 0.35f, 15f);
            Model.gameObject.SetActive(false);
            shield.SetActive(false);
            Controller.enabled = false;
            Velocity = Vector3.zero;
            SpheresHud.AddKill(killer, this, info);
            GameEvents.RaisePlayerDied(this, info);
        }

        void Flash()
        {
            if (flashMaterial == null) flashMaterial = Mats.Solid(Color.white);
            flashTimer = 0.08f;
            SetBodyMaterial(flashMaterial);
        }

        void SetBodyMaterial(Material m)
        {
            if (bodyRenderers == null) return;
            foreach (var r in bodyRenderers)
                if (r != null && r.name == "Body") r.sharedMaterial = m != null ? m : bodyMaterial;
        }

        // ------------------------------------------------------------------ statuses

        public void ApplySlow(float amount, float duration)
        {
            slowAmount = slowTimer > 0f ? Mathf.Max(slowAmount, amount) : amount;
            slowAmount = Mathf.Clamp(slowAmount, 0f, 0.9f);
            slowTimer = Mathf.Max(slowTimer, duration);
        }

        public void ApplyPoison(float damagePerSecond, float duration, Player source)
        {
            poisonDps = poisonTimer > 0f ? Mathf.Max(poisonDps, damagePerSecond) : damagePerSecond;
            poisonTimer = Mathf.Max(poisonTimer, duration);
            poisonSource = source;
        }

        float stunTimer, barrierTimer;
        /// <summary>Temporary shield HP that absorbs damage before health.</summary>
        public float Barrier;
        public bool IsStunned => stunTimer > 0f;

        public void ApplyStun(float duration)
        {
            if (duration <= 0f) return;
            stunTimer = Mathf.Max(stunTimer, duration);
            Fx.Burst(Top, new Color(1f, 0.95f, 0.4f), 6, 3f, 0.1f, 0.5f, -2f);
        }

        public void AddBarrier(float amount, float duration)
        {
            Barrier = Mathf.Max(Barrier, 0f) + amount;
            barrierTimer = Mathf.Max(barrierTimer, duration);
        }

        void UpdateStatuses(float dt)
        {
            if (barrierTimer > 0f)
            {
                barrierTimer -= dt;
                if (barrierTimer <= 0f) Barrier = 0f;
            }
            if (slowTimer > 0f) slowTimer -= dt;
            float regen = GetStat(Stat.Regen);
            if (regen > 0f) Heal(regen * dt);

            if (poisonTimer > 0f)
            {
                poisonTimer -= dt;
                poisonTick -= dt;
                if (poisonTick <= 0f)
                {
                    poisonTick = 0.5f;
                    if (UnityEngine.Random.value < 0.6f) Fx.Burst(Center, new Color(0.5f, 1f, 0.3f), 3, 2f, 0.1f, 0.5f, -2f);
                    TakeDamage(new DamageInfo
                    {
                        Amount = poisonDps * 0.5f,
                        Source = poisonSource,
                        Type = DamageType.Effect,
                        Point = Center,
                        Blockable = false,
                    });
                }
            }
        }
    }
}
