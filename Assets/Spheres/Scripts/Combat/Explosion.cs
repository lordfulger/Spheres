using System.Collections.Generic;
using UnityEngine;

namespace Spheres
{
    /// <summary>Instant area damage with falloff and knockback.</summary>
    public static class Explosion
    {
        static Collider[] buffer = new Collider[128];
        const int MaxBuffer = 2048;

        // Explosions can chain (a blast breaks a barrel that explodes...), so scratch collections are kept per nesting depth.
        static int depth;
        static readonly List<Collider[]> hitArrays = new List<Collider[]>();
        static readonly List<HashSet<Player>> damagedSets = new List<HashSet<Player>>();
        static readonly List<HashSet<Prop>> propSets = new List<HashSet<Prop>>();

        /// <param name="selfDamage">Should the owner be hurt by their own blast?</param>
        public static void Create(Vector3 center, float radius, float damage, Player owner, float knockback, Color color, bool selfDamage = false, string cause = null, Bullet bullet = null)
        {
            if (radius <= 0f) return;
            // Fireball: hot core, colored shell, smoke and a scorch mark.
            var fire = Color.Lerp(color, new Color(1f, 0.55f, 0.15f), 0.6f);
            Fx.Pulse(center, new Color(fire.r, fire.g, fire.b, 0.75f), radius * 0.5f, radius * 2.2f, 0.35f, true, 2f);
            Fx.Pulse(center, new Color(1f, 0.9f, 0.7f, 0.9f), radius * 0.25f, radius * 0.9f, 0.12f, true, 2.8f);
            Fx.Smoke(center, Mathf.Clamp(Mathf.RoundToInt(radius * 2f), 3, 8), radius * 0.6f, new Color(0.22f, 0.22f, 0.25f, 0.5f));
            if (Physics.Raycast(center + Vector3.up * 0.2f, Vector3.down, out var ground, radius + 1f, ~(1 << 2), QueryTriggerInteraction.Ignore) && !ground.collider.TryGetComponent<Player>(out _))
                Fx.Decal(ground.point, ground.normal, radius * 1.8f, new Color(0.03f, 0.03f, 0.03f, 0.75f));
            Fx.Burst(center, color, Mathf.Clamp(Mathf.RoundToInt(radius * 5f), 4, 24), radius * 4f, 0.14f, 0.45f);
            Sfx.PlayAt("explode", center, Mathf.Clamp01(0.4f + radius * 0.12f));
            Fx.Light(center, Color.Lerp(color, new Color(1f, 0.7f, 0.3f), 0.5f), radius * 3f + 4f, 5f, 0.35f);
            CameraShake.Impulse(center, 0.25f + radius * 0.08f, radius * 4f + 10f);

            int n = Physics.OverlapSphereNonAlloc(center, radius, buffer, ~(1 << 2), QueryTriggerInteraction.Ignore);
            // A big blast in a block-built map can touch more colliders than the buffer holds; grow it so players aren't missed.
            while (n == buffer.Length && buffer.Length < MaxBuffer)
            {
                buffer = new Collider[buffer.Length * 2];
                n = Physics.OverlapSphereNonAlloc(center, radius, buffer, ~(1 << 2), QueryTriggerInteraction.Ignore);
            }
            // Copy: breaking blocks/props below can trigger further explosions that reuse the buffer.
            if (hitArrays.Count <= depth) { hitArrays.Add(null); damagedSets.Add(new HashSet<Player>()); propSets.Add(new HashSet<Prop>()); }
            var hits = hitArrays[depth];
            if (hits == null || hits.Length < n) hits = hitArrays[depth] = new Collider[Mathf.Max(n, 64)];
            System.Array.Copy(buffer, hits, n);
            var damaged = damagedSets[depth];
            var props = propSets[depth];
            damaged.Clear();
            props.Clear();
            depth++;
            try
            {
                Apply(hits, n, damaged, props, center, radius, damage, owner, knockback, selfDamage, cause, bullet);
            }
            finally
            {
                depth--;
                System.Array.Clear(hits, 0, n); // don't keep destroyed colliders alive
                damaged.Clear();
                props.Clear();
            }
        }

        static void Apply(Collider[] hits, int n, HashSet<Player> damaged, HashSet<Prop> props, Vector3 center, float radius, float damage,
            Player owner, float knockback, bool selfDamage, string cause, Bullet bullet)
        {
            for (int i = 0; i < n; i++)
            {
                var col = hits[i];
                if (col == null) continue;
                col.TryGetComponent<Player>(out var p);
                if (p != null)
                {
                    if (!p.IsAlive || damaged.Contains(p)) continue;
                    if (p == owner && !selfDamage) continue;
                    damaged.Add(p);
                    Vector3 to = p.Center - center;
                    float dist = to.magnitude;
                    float falloff = Mathf.Lerp(1f, 0.35f, Mathf.Clamp01(dist / radius));
                    var info = new DamageInfo
                    {
                        Amount = damage * falloff,
                        Source = owner,
                        Type = DamageType.Explosion,
                        Point = center,
                        Direction = dist > 0.01f ? (to / dist + Vector3.up * 0.3f) : Vector3.up,
                        Knockback = (knockback + radius * 2f) * falloff,
                        Cause = cause,
                    };
                    // Card explosions trigger your on-hit cards (poison bombs, freezing blasts...). Map hazards don't.
                    if (p.TakeDamage(info) && cause == null && p != owner) CardSynergy.Proc(owner, p, info, bullet);
                    continue;
                }
                var prop = col.GetComponentInParent<Prop>();
                if (prop != null)
                {
                    if (!props.Add(prop)) continue;
                    Vector3 to = prop.transform.position - center;
                    float falloff = Mathf.Lerp(1f, 0.35f, Mathf.Clamp01(to.magnitude / radius));
                    prop.Damage(damage * falloff, owner, to + Vector3.up * radius * 0.5f, prop.transform.position, (knockback + radius * 2f) * falloff * 0.35f * prop.Kind.Mass);
                    continue;
                }
                var block = col.GetComponent<BlockInfo>();
                if (block != null) block.Damage(damage * 0.5f, owner);
            }
        }
    }
}
