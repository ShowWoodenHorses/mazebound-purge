using System;
using System.Collections.Generic;
using Purge.Core.Definitions;
using Purge.Core.Grid;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Spatial;
using UnityEngine;

namespace Purge.Gameplay.Combat
{
    /// <summary>
    /// Something the player's attacks can hurt: a monster of the horde (an array slot, <see cref="Agent"/>) or a
    /// spatial object (<see cref="Object"/>, the zombies of Maze until stage 5).
    /// </summary>
    public readonly struct CombatTarget : IEquatable<CombatTarget>
    {
        private readonly int _agentPlusOne; // default(CombatTarget) is "none", not slot 0

        private CombatTarget(int agent, IDamageable damageable)
        {
            _agentPlusOne = agent + 1;
            Object = damageable;
        }

        public static CombatTarget None => default;
        public static CombatTarget OfAgent(int agent) => new CombatTarget(agent, null);
        public static CombatTarget Of(IDamageable damageable) => new CombatTarget(-1, damageable);

        /// <summary>Horde slot; -1 when the target is an object or none.</summary>
        public int Agent => _agentPlusOne - 1;

        public IDamageable Object { get; }

        public bool IsValid => Agent >= 0 || Object != null;

        public bool Equals(CombatTarget other) => Agent == other.Agent && ReferenceEquals(Object, other.Object);
        public override bool Equals(object obj) => obj is CombatTarget other && Equals(other);
        public override int GetHashCode() => Agent ^ (Object?.GetHashCode() ?? 0);
    }

    public enum CombatHitKind
    {
        None = 0,
        Target = 1,
        /// <summary>Wall, closed door, obstacle that stops bullets, the edge of the grid.</summary>
        Blocker = 2,
    }

    public readonly struct CombatHit
    {
        public CombatHit(CombatHitKind kind, float t, Vector2 point, CombatTarget target, Vector2 wallNormal = default)
        {
            Kind = kind;
            T = t;
            Point = point;
            Target = target;
            WallNormal = wallNormal;
        }

        public CombatHitKind Kind { get; }

        /// <summary>Fraction 0..1 along the queried segment.</summary>
        public float T { get; }

        public Vector2 Point { get; }
        public CombatTarget Target { get; }
        public Vector2 WallNormal { get; }
    }

    /// <summary>What dealt a damage of the player (the run's cards change it, <see cref="IDamageModifier"/>).</summary>
    public enum PlayerDamage
    {
        /// <summary>Zones, states, the monsters' own effects: never changed.</summary>
        None = 0,

        /// <summary>A weapon's attack that cannot be critical (streams, chains).</summary>
        Weapon = 1,

        /// <summary>A weapon's bullet or melee blow: may be critical.</summary>
        Precise = 2,

        /// <summary>An explosion from the player's throwables.</summary>
        Explosion = 3,

        /// <summary>An explosion caused by a weapon, such as a launcher or an explosive bullet.</summary>
        WeaponExplosion = 4,

        /// <summary>A ballistic projectile, eligible for critical hits and bullet cards.</summary>
        Bullet = 5,
    }

    /// <summary>Changes the player's damage before it is dealt (the run's cards, stage 6c).</summary>
    public interface IDamageModifier
    {
        /// <summary>The damage to deal; <paramref name="critical"/> — the hit is critical.</summary>
        float Modify(in CombatTarget target, float amount, PlayerDamage kind, out bool critical);

        /// <summary>× the radius of the player's explosions.</summary>
        float ExplosionRadiusFactor { get; }
    }

    /// <summary>
    /// Every target of the player's attacks in one place: the horde (<see cref="HordeSystem"/>, flat arrays) and the
    /// damageable spatial objects (<see cref="ISpatialQueryService"/>). Queries take walls into account as bullets do
    /// (<see cref="CellFlags.BlocksBullets"/>); all damage goes through <see cref="Damage"/>, which raises
    /// <see cref="Damaged"/> for views. Allocation-free.
    /// </summary>
    public sealed class CombatTargets
    {
        private const int MaxAgents = 512;

        private readonly ISpatialQueryService _spatial;
        private readonly HordeSystem _horde;
        private readonly List<ISpatialObject> _objects = new List<ISpatialObject>();
        private readonly int[] _agents = new int[MaxAgents];
        private readonly List<CombatTarget> _blast = new List<CombatTarget>();

        private readonly IItemUpgrades _upgrades;
        public CombatTargets(ISpatialQueryService spatial, HordeSystem horde = null, IItemUpgrades upgrades = null)
        {
            _upgrades = upgrades;
            _spatial = spatial;
            _horde = horde;
        }

        public ISpatialQueryService Spatial => _spatial;

        /// <summary>Changes the player's damage (the run's cards); null = as dealt.</summary>
        public UpgradeCombat Upgrades { get; set; }
        public IDamageModifier Modifier { get; set; }

        /// <summary>(target, where, damage) after a critical hit (its number shows).</summary>
        public event Action<CombatTarget, Vector2, float> CriticalHit;

        /// <summary>(target, where, damage, direction, killed) after every damage dealt by the player.</summary>
        public event Action<CombatTarget, Vector2, float, Vector2, bool> Damaged;

        /// <summary>(target, weapon) after a weapon's attack damaged a target that is still alive.</summary>
        public event Action<CombatTarget, WeaponDefinition> WeaponHit;

        /// <summary>(target, where, direction, weapon, killed) after every damage of a weapon's attack (sounds, feel).</summary>
        public event Action<CombatTarget, Vector2, Vector2, WeaponDefinition, bool> WeaponDamaged;
        public event Action<CombatTarget, WeaponDefinition, float, bool> WeaponDamageResolved;
        public event Action<CombatTarget, bool> BulletHitSurvivor;
        public event Action<Vector2, int> BlastKilledMonster;

        private bool HordeActive => _horde != null && _horde.IsActive;

        public bool IsAlive(in CombatTarget target) =>
            target.Agent >= 0
                ? HordeActive && target.Agent < _horde.HighWater && HordeSystem.IsAlive(_horde.States[target.Agent])
                : target.Object != null && target.Object.IsAlive;

        internal int AgentGeneration(int agent) => _horde.Generations[agent];

        public Vector2 PositionOf(in CombatTarget target) =>
            target.Agent >= 0 ? _horde.Positions[target.Agent] : target.Object?.Position ?? default;

        public float RadiusOf(in CombatTarget target) =>
            target.Agent >= 0 ? _horde.RadiusOf(target.Agent) : target.Object?.Radius ?? 0f;

        internal void PushMonster(in CombatTarget target, Vector2 velocity)
        {
            if (target.Agent >= 0) _horde.Push(target.Agent, velocity);
        }

        /// <summary>
        /// The first target or blocker on the segment (a bullet's flight this tick); <paramref name="ignore"/> is passed
        /// through (a piercing bullet inside the monster it has just hit).
        /// </summary>
        public CombatHit Segment(Vector2 from, Vector2 to, int floor, in CombatTarget ignore = default,
            GridPosition? ignoredWall = null)
        {
            var spatial = _spatial.QuerySegment(from, to, floor, ignoredWall);
            var bestT = 1f;
            var best = new CombatHit(CombatHitKind.None, 1f, to, CombatTarget.None);
            if (spatial.Kind == SegmentHitKind.Blocker)
            {
                bestT = spatial.T;
                best = new CombatHit(CombatHitKind.Blocker, spatial.T, spatial.Point, CombatTarget.None, spatial.WallNormal);
            }
            else if (spatial.Kind == SegmentHitKind.Object && spatial.Object is IDamageable damageable && damageable.IsAlive &&
                     !ReferenceEquals(damageable, ignore.Object))
            {
                bestT = spatial.T;
                best = new CombatHit(CombatHitKind.Target, spatial.T, spatial.Point, CombatTarget.Of(damageable));
            }

            if (HordeActive)
            {
                var agent = _horde.QuerySegment(from, to, out var t, ignore.Agent, floor);
                // A monster exactly at the wall: the bullet hits it first.
                if (agent >= 0 && t <= bestT)
                    best = new CombatHit(CombatHitKind.Target, t, from + (to - from) * t, CombatTarget.OfAgent(agent));
            }

            return best;
        }

        /// <summary>
        /// Living targets whose bodies reach into the circle (centre distance ≤ <paramref name="radius"/> + body radius),
        /// within <paramref name="cosHalfAngle"/> of <paramref name="direction"/> (−1 = all around). Walls are not checked.
        /// </summary>
        public void Collect(Vector2 origin, float radius, int floor, List<CombatTarget> results, Vector2 direction = default,
            float cosHalfAngle = -1f)
        {
            results.Clear();
            if (HordeActive)
            {
                var count = _horde.QueryCone(origin, direction.sqrMagnitude > 0f ? direction.normalized : Vector2.up, radius,
                    cosHalfAngle, _agents, floor);
                for (var i = 0; i < count; i++)
                    results.Add(CombatTarget.OfAgent(_agents[i]));
            }

            _spatial.QueryRadius(origin, radius + 1f, _objects, floor);
            foreach (var candidate in _objects)
            {
                if (!(candidate is IDamageable target) || !target.IsAlive) continue;
                var offset = target.Position - origin;
                var distance = offset.magnitude;
                if (distance > radius + target.Radius) continue;
                if (cosHalfAngle > -1f && distance > target.Radius &&
                    Vector2.Dot(offset / distance, direction.normalized) < cosHalfAngle) continue;
                results.Add(CombatTarget.Of(target));
            }

            _objects.Clear();
        }

        /// <summary>Nothing that stops bullets between the points.</summary>
        public bool IsClear(Vector2 from, Vector2 to, int floor) => _spatial.IsClear(from, to, CellFlags.BlocksBullets, floor);

        /// <summary>The point is under the safe dome (stage 7в): the monsters' strikes and landings there do nothing.</summary>
        public bool IsShielded(Vector2 at, int floor) => _spatial.Barrier != null && _spatial.Barrier.Contains(at, floor);

        /// <summary>(slot, where) a hit struck a monster's armored front (the ricochet's sound, stage 6e2).</summary>
        public event Action<int, Vector2> ArmoredHit;

        /// <summary>Hits a monster's armored front took (tests, metrics).</summary>
        public int ArmoredHits { get; private set; }

        /// <summary>
        /// Deals damage; true when it killed the target. <paramref name="direction"/> — where the hit travels (a monster's
        /// front armor takes its share off hits from the front); zero = no direction (zones, burning: always in full).
        /// </summary>
        public bool Damage(in CombatTarget target, float amount, Vector2 direction)
        {
            if (amount <= 0f || !IsAlive(target)) return false;
            var at = PositionOf(target);
            bool killed;
            if (target.Agent >= 0)
            {
                var armor = _horde.ArmorFactor(target.Agent, direction);
                if (armor < 1f)
                {
                    ArmoredHits++;
                    amount *= armor;
                    ArmoredHit?.Invoke(target.Agent, at);
                }

                killed = _horde.Damage(target.Agent, amount, out amount);
            }
            else
            {
                target.Object.ApplyDamage(amount, direction);
                killed = !target.Object.IsAlive;
            }

            Damaged?.Invoke(target, at, amount, direction, killed);
            return killed;
        }

        /// <summary>
        /// Damage of the player's attack: changed by <see cref="Modifier"/> as <paramref name="kind"/> says, dealt as
        /// <see cref="Damage(in CombatTarget, float, Vector2)"/>, then <see cref="WeaponHit"/> for a target that survived
        /// (states on hit) when a <paramref name="weapon"/> made it.
        /// </summary>
        public bool Damage(in CombatTarget target, float amount, Vector2 direction, WeaponDefinition weapon,
            PlayerDamage kind = PlayerDamage.Weapon)
        {
            if (amount <= 0f || !IsAlive(target)) return false;
            var at = PositionOf(target);
            if (weapon != null && _upgrades != null) amount *= _upgrades.DamageFactor(weapon);
            var critical = false;
            if (Modifier != null && kind != PlayerDamage.None) amount = Modifier.Modify(target, amount, kind, out critical);
            if(weapon!=null && Upgrades!=null)amount=Upgrades.Modify(target,weapon,amount);
            float before=target.Agent>=0?_horde.Health[target.Agent]:0f;
            var killed = Damage(target, amount, direction);
            float dealt=target.Agent>=0?Mathf.Max(0f,before-Mathf.Max(0f,_horde.Health[target.Agent])):0f;
            if(weapon!=null && Upgrades!=null)Upgrades.Hit(target,at,direction,weapon,dealt,killed);
            if (critical) CriticalHit?.Invoke(target, at, amount);
            if (!killed && weapon != null) WeaponHit?.Invoke(target, weapon);
            if (weapon != null) WeaponDamaged?.Invoke(target, at, direction, weapon, killed);
            if (weapon != null) WeaponDamageResolved?.Invoke(target, weapon, dealt, killed);
            if (kind == PlayerDamage.Bullet && dealt > 0f && !killed) BulletHitSurvivor?.Invoke(target, critical);
            return killed;
        }

        /// <summary>
        /// Damage to every living target whose body reaches into the circle and is not behind something that stops
        /// bullets: <paramref name="damage"/> at the centre, × <paramref name="edgeShare"/> at the edge. With the
        /// <paramref name="weapon"/> that fired it, each damage is that weapon's (feel: pushed away from the centre).
        /// The player's (<see cref="PlayerDamage.Explosion"/>) is changed by <see cref="Modifier"/>, radius too.
        /// Returns the radius it reached.
        /// </summary>
        public float Blast(Vector2 at, float damage, float radius, float edgeShare, int floor, WeaponDefinition weapon = null,
            PlayerDamage kind = PlayerDamage.None, bool hostile = false, Action<CombatTarget, bool> resolved = null)
        {
            if (Modifier != null && (kind == PlayerDamage.Explosion || kind == PlayerDamage.WeaponExplosion)) radius *= Modifier.ExplosionRadiusFactor;
            Collect(at, radius, floor, _blast);
            var killedMonster = false;
            var killedAt = Vector2.zero;
            foreach (var target in _blast)
            {
                // The monsters' blasts leave the level's objects alone (barrels take the player's damage only).
                if (hostile && target.Object != null && !target.Object.HurtByMonsters) continue;
                var position = PositionOf(target);
                if (!IsClear(at, position, floor)) continue;
                var offset = position - at;
                var share = Mathf.Clamp01((offset.magnitude - RadiusOf(target)) / radius);
                if (!IsAlive(target)) continue;
                var killed = Damage(target, damage * Mathf.Lerp(1f, edgeShare, share),
                    offset.sqrMagnitude > 1e-6f ? offset.normalized : Vector2.up, weapon, kind);
                if (target.Agent >= 0) resolved?.Invoke(target, killed);
                if (killed && target.Agent >= 0 && !killedMonster)
                {
                    killedMonster = true;
                    killedAt = position;
                }
            }

            _blast.Clear();
            if (killedMonster && (kind == PlayerDamage.Explosion || kind == PlayerDamage.WeaponExplosion))
                BlastKilledMonster?.Invoke(killedAt, floor);
            return radius;
        }
    }
}
