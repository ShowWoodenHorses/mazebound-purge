using System;
using System.Collections.Generic;
using Purge.Core.Definitions;
using Purge.Core.Cards;
using Purge.Core.Common;
using Purge.Core.Content;
using Purge.Core.Effects;
using Purge.Core.Grid;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Level;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Spatial;
using Purge.Gameplay.Run;
using UnityEngine;

namespace Purge.Gameplay.Combat
{
    public enum BulletEnd
    {
        /// <summary>Wall, closed door or the edge of the grid.</summary>
        Blocked = 0,
        Hit = 1,
        /// <summary>Flew its range.</summary>
        Expired = 2,
        /// <summary>Level stopped.</summary>
        Cleared = 3,
        Intercepted = 4,
    }

    /// <summary>A flying bullet or projectile (runtime only). Reused from a pool: keep no references after it ended.</summary>
    public sealed class Bullet
    {
        public int Id { get; internal set; }

        /// <summary>Grid units.</summary>
        public Vector2 Position { get; internal set; }

        public Vector2 PreviousPosition { get; internal set; }
        public Vector2? TurnPoint { get; internal set; }

        /// <summary>Floor the bullet flies on (it never leaves it).</summary>
        public int Floor { get; internal set; }
        public Vector2 Direction { get; internal set; }
        public float Speed { get; internal set; }
        public float Damage { get; internal set; }
        public float BlastFactor { get; internal set; }
        public float Age { get; internal set; }

        /// <summary>Cells left to fly.</summary>
        public float RangeLeft { get; internal set; }

        /// <summary>Monsters it still passes through.</summary>
        public int Pierce { get; internal set; }
        public bool ExplosiveRound { get; internal set; }
        internal bool TracksPrecision { get; set; }
        internal bool ArmorPiercingLine { get; set; }
        internal bool RollsRicochet { get; set; }
        internal int RicochetsLeft { get; set; }
        internal bool WallPiercingShot { get; set; }
        internal GridPosition? PiercedWall { get; set; }
        internal bool HitOutbound { get; set; }
        internal bool Returning { get; set; }

        /// <summary>Explodes where it ends (grenade launcher); null for a plain bullet.</summary>
        public ExplosiveAttack Explosive { get; internal set; }

        /// <summary>Weapon that fired it (views pick the look); null in tests and for throwables.</summary>
        public WeaponDefinition Weapon { get; internal set; }

        /// <summary>
        /// A thrown item flying along an arc to its cell: over monsters (it never hits them), stopped only by what stops
        /// bullets; its effects happen where it ends (<see cref="BulletSystem.Ended"/>). Null for bullets.
        /// </summary>
        public ThrowableDefinition Throwable { get; internal set; }

        /// <summary>Cells it was to fly in all.</summary>
        public float Travel { get; internal set; }

        /// <summary>0 at the start, 1 at the end of its flight (the arc of a throwable).</summary>
        public float Progress => Travel > 0f ? Mathf.Clamp01(1f - RangeLeft / Travel) : 1f;
        public bool IsLobbed => Explosive != null && Explosive.FlightTime > 0f;
        public Vector2 LandingPoint { get; internal set; }

        internal CombatTarget Ignore { get; set; }
    }

    /// <summary>
    /// Bullets and projectiles of the level. Each tick a bullet moves from PreviousPosition to Position and the segment
    /// is queried (<see cref="CombatTargets.Segment"/>): the first wall, closed door or target ends it (open doors let it
    /// through); a target takes the damage, a piercing bullet flies on; an explosive one explodes where it ends
    /// (also at the end of its range) — every target in the radius not behind a wall takes damage, less towards the edge.
    /// A thrown item (<see cref="Bullet.Throwable"/>) flies over every target to the end of its range unless a wall,
    /// closed door or obstacle that stops bullets is in the way (it falls just short of it).
    /// No physics, no per-bullet allocations (pooled).
    /// </summary>
    public sealed class BulletSystem : ILevelTickable, IDisposable
    {
        public const float DefaultRange = 30f;

        private readonly CombatTargets _targets;
        private readonly IItemUpgrades _upgrades;
        private readonly RunStats _stats;
        private readonly MonsterAbilities _monsterAbilities;
        private const float SniperDistance = 8f;
        private const int MaxCardJumpTargets = 11;
        private readonly StatusSystem _statuses;
        private readonly StatusDefinition _burning;
        private readonly StatusDefinition _electrified;
        private readonly DeterministicRandom _ricochetRandom = new DeterministicRandom(0xc419);
        private readonly DeterministicRandom _chainRandom = new DeterministicRandom(0xc41a);
        private readonly List<CombatTarget> _jumpCandidates = new List<CombatTarget>();
        private readonly CombatTarget[] _jumpTargets = new CombatTarget[MaxCardJumpTargets];
        private readonly Vector2[] _jumpPoints = new Vector2[MaxCardJumpTargets];
        private readonly List<Bullet> _active = new List<Bullet>();
        private readonly Stack<Bullet> _pool = new Stack<Bullet>();
        private int _nextId;
        private int _precisionAgent = -1;
        private int _precisionGeneration;
        private int _precisionHits;

        public BulletSystem(CombatTargets targets, IItemUpgrades upgrades = null, RunStats stats = null,
            StatusSystem statuses = null, ContentCatalog content = null, MonsterAbilities monsterAbilities = null)
        {
            _targets = targets; _upgrades=upgrades;
            _stats = stats;
            _monsterAbilities = monsterAbilities;
            _statuses = statuses;
            _burning = content?.Find<StatusDefinition>("status_burning");
            _electrified = content?.Find<StatusDefinition>("status_electrified");
        }

        public IReadOnlyList<Bullet> Active => _active;

        public event Action<Bullet> Spawned;

        /// <summary>(bullet, where it ended, how). Raised before the bullet returns to the pool.</summary>
        public event Action<Bullet, Vector2, BulletEnd> Ended;

        /// <summary>(where, radius, what exploded — its look) of an explosion.</summary>
        public event Action<Vector2, int, float, IExplosionLook> Exploded;

        public delegate void CardJumpHandler(ReadOnlySpan<Vector2> points, int floor, bool electric);
        public event CardJumpHandler CardJumped;
        public event Action<Bullet, Vector2, Vector2> WallRicocheted;

        public Bullet Spawn(Vector2 origin, Vector2 direction, float speed, float damage, int floor = 0, float range = DefaultRange,
            int pierce = 0, ExplosiveAttack explosive = null, WeaponDefinition weapon = null, ThrowableDefinition throwable = null,
            bool explosiveRound = false, float blastFactor = 1f, bool tracksPrecision = false,
            bool rollsRicochet = false, bool armorPiercingLine = false, bool wallPiercingShot = false)
        {
            var bullet = _pool.Count > 0 ? _pool.Pop() : new Bullet();
            bullet.ExplosiveRound = explosiveRound;
            bullet.TracksPrecision = tracksPrecision;
            bullet.ArmorPiercingLine = armorPiercingLine;
            bullet.RollsRicochet = rollsRicochet;
            bullet.RicochetsLeft = 0;
            bullet.WallPiercingShot = wallPiercingShot;
            bullet.PiercedWall = null;
            bullet.HitOutbound = false;
            bullet.Returning = false;
            bullet.Id = ++_nextId;
            bullet.Position = origin;
            bullet.PreviousPosition = origin;
            bullet.TurnPoint = null;
            bullet.Floor = floor;
            bullet.Direction = direction.normalized;
            bullet.Speed = speed;
            bullet.Damage = damage;
            bullet.BlastFactor = blastFactor;
            bullet.Age = 0f;
            bullet.RangeLeft = range;
            bullet.Travel = range;
            bullet.Pierce = pierce;
            bullet.Explosive = explosive;
            bullet.Weapon = weapon;
            bullet.Throwable = throwable;
            bullet.LandingPoint = origin + bullet.Direction * range;
            bullet.Ignore = CombatTarget.None;
            _active.Add(bullet);
            Spawned?.Invoke(bullet);
            return bullet;
        }

        public void Tick(float deltaTime)
        {
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                var bullet = _active[i];
                bullet.PreviousPosition = bullet.Position;
                bullet.Age += deltaTime;
                var distance = Mathf.Min(bullet.Speed * deltaTime, bullet.RangeLeft);
                var next = bullet.Position + bullet.Direction * distance;
                if (bullet.IsLobbed)
                {
                    bullet.RangeLeft = Mathf.Max(0f, bullet.RangeLeft - distance);
                    bullet.Position = bullet.RangeLeft > 0f ? next : bullet.LandingPoint;
                    if (bullet.RangeLeft <= 0f)
                    {
                        Explode(bullet, bullet.LandingPoint);
                        End(i, BulletEnd.Expired);
                    }
                    continue;
                }
                if (bullet.Throwable != null)
                {
                    TickThrown(i, bullet, next, distance);
                    continue;
                }

                var hit = _targets.Segment(bullet.PreviousPosition, next, bullet.Floor, bullet.Ignore, bullet.PiercedWall);
                var isBullet = bullet.Weapon?.Attack is BulletAttack;
                if (isBullet && distance > 0f && _monsterAbilities != null && _stats != null &&
                    _stats.InterceptCooldown <= 0f)
                {
                    var cooldown = _stats.PerkValue(RunPerk.Intercept);
                    if (cooldown > 0f && _monsterAbilities.TryIntercept(bullet.Position, next, bullet.Floor,
                            distance / bullet.Speed, hit.T, out var point))
                    {
                        _stats.InterceptCooldown = cooldown;
                        bullet.Position = point;
                        End(i, BulletEnd.Intercepted);
                        continue;
                    }
                }

                switch (hit.Kind)
                {
                    case CombatHitKind.Target:
                        bullet.Position = hit.Point;
                        var precisionFactor = ResolvePrecision(bullet, hit.Target);
                        var damageKind = isBullet ? PlayerDamage.Bullet : PlayerDamage.Precise;
                        var damage = bullet.Damage * precisionFactor;
                        if (isBullet && !bullet.Returning)
                        {
                            var traveled = bullet.Travel - bullet.RangeLeft + distance * hit.T;
                            if (traveled >= SniperDistance)
                            {
                                damage *= 1f + (_stats?.PerkValue(RunPerk.SniperCalculation) ?? 0f) * 0.01f;
                                if (bullet.ArmorPiercingLine) bullet.Pierce += 2;
                            }
                            bullet.ArmorPiercingLine = false;
                        }
                        bullet.HitOutbound = true;
                        var monsterHit = isBullet && hit.Target.Agent >= 0 && _stats != null;
                        var monsterPosition = monsterHit ? _targets.PositionOf(hit.Target) : default;
                        _targets.Damage(hit.Target, damage, bullet.Direction, bullet.Weapon, damageKind);
                        if (monsterHit) ApplyCardJumps(bullet, hit.Target, monsterPosition, damage);
                        if(bullet.ExplosiveRound && bullet.Weapon!=null)
                        {
                            var w=bullet.Weapon;
                            var r=_targets.Blast(hit.Point,bullet.Damage*w.UpgradeParameter("explosive_damage_share")*(_upgrades?.DamageFactor(w)??1f),w.UpgradeParameter("explosive_radius"),0.3f,bullet.Floor,kind:PlayerDamage.WeaponExplosion);
                            Exploded?.Invoke(hit.Point,bullet.Floor,r,w.UpgradeExplosion);
                            bullet.ExplosiveRound=false;
                        }

                        if (bullet.Explosive != null)
                        {
                            Explode(bullet, hit.Point);
                        }
                        else if (bullet.Pierce > 0)
                        {
                            bullet.Pierce--;
                            bullet.Ignore = hit.Target;
                            bullet.RangeLeft -= distance * hit.T;
                            continue;
                        }

                        bullet.RangeLeft -= distance * hit.T;
                        if (!TryReturn(bullet, onHit: true)) End(i, BulletEnd.Hit);
                        continue;
                    case CombatHitKind.Blocker:
                        if (bullet.WallPiercingShot && !bullet.PiercedWall.HasValue && !bullet.Returning &&
                            TryPierceWall(bullet, next, hit.Point, distance * hit.T))
                            continue;
                        if (isBullet && TryRicochetWall(bullet, hit, distance * hit.T))
                            continue;

                        // Just short of the wall: the blast is on this side.
                        bullet.Position = hit.Point - bullet.Direction * 0.05f;
                        if (bullet.Explosive != null) Explode(bullet, bullet.Position);
                        bullet.Position = hit.Point;
                        End(i, BulletEnd.Blocked);
                        continue;
                }

                bullet.Position = next;
                bullet.RangeLeft -= distance;
                if (bullet.RangeLeft <= 1e-4f)
                {
                    if (bullet.Explosive != null) Explode(bullet, next);
                    if (!TryReturn(bullet, onHit: false)) End(i, BulletEnd.Expired);
                }
            }
        }

        private bool TryPierceWall(Bullet bullet, Vector2 next, Vector2 entry, float traveled)
        {
            var blocker = _targets.Spatial.QueryBlocker(bullet.Position, next, bullet.Floor);
            if (blocker.Kind != SegmentHitKind.Blocker ||
                !_targets.Spatial.TryGetThinWallDepth(blocker.Cell, entry, bullet.Direction, out var depth) ||
                bullet.RangeLeft - traveled <= depth)
                return false;

            bullet.PiercedWall = blocker.Cell;
            bullet.Position = entry;
            bullet.RangeLeft -= traveled;
            bullet.Damage *= 0.5f;
            return true;
        }

        private bool TryReturn(Bullet bullet, bool onHit)
        {
            if (bullet.Returning || bullet.Weapon?.Attack is not BulletAttack ||
                _stats?.Has(RunPerk.ReturnBullet) != true)
                return false;

            var reverseWallShot = bullet.PiercedWall.HasValue && _stats.Has(RunPerk.ReverseWallShot);
            if ((onHit || bullet.HitOutbound) && !reverseWallShot) return false;

            var returnRange = bullet.TurnPoint is { } previousTurn
                ? Vector2.Distance(previousTurn, bullet.Position)
                : bullet.Travel - bullet.RangeLeft;
            if (returnRange <= 1e-4f) return false;

            if (bullet.TracksPrecision) _precisionHits = 0;
            bullet.TracksPrecision = false;
            bullet.RollsRicochet = false;
            bullet.RicochetsLeft = 0;
            bullet.Returning = true;
            bullet.TurnPoint = bullet.Position;
            bullet.Direction = -bullet.Direction;
            bullet.RangeLeft = returnRange;
            bullet.Damage *= 0.5f;
            bullet.Pierce = 0;
            bullet.Ignore = CombatTarget.None;
            if (!reverseWallShot) bullet.PiercedWall = null;
            return true;
        }

        private bool TryRicochetWall(Bullet bullet, in CombatHit hit, float traveled)
        {
            if (hit.WallNormal == Vector2.zero || bullet.RangeLeft - traveled <= 1e-4f) return false;
            RollRicochet(bullet);
            if (bullet.RicochetsLeft <= 0) return false;

            bullet.RicochetsLeft--;
            bullet.RangeLeft -= traveled;
            bullet.Damage *= 0.5f;
            bullet.Position = hit.Point + hit.WallNormal * 1e-4f;
            bullet.TurnPoint = bullet.Position;
            bullet.Direction = Vector2.Reflect(bullet.Direction, hit.WallNormal);
            bullet.Ignore = CombatTarget.None;
            WallRicocheted?.Invoke(bullet, hit.Point, hit.WallNormal);
            return true;
        }

        private void RollRicochet(Bullet bullet)
        {
            if (!bullet.RollsRicochet) return;
            bullet.RollsRicochet = false;
            var chance = _stats?.PerkValue(RunPerk.RicochetRounds) ?? 0f;
            if (chance > 0f && _ricochetRandom.NextDouble() < chance / 100f)
                bullet.RicochetsLeft = Mathf.Clamp(Mathf.RoundToInt(chance / 10f), 1, 4);
        }

        private void ApplyCardJumps(Bullet bullet, CombatTarget source, Vector2 origin, float damage)
        {
            RollRicochet(bullet);
            var bouncedOffWall = bullet.TurnPoint.HasValue && !bullet.Returning;
            if (bullet.RicochetsLeft > 0 || bouncedOffWall)
            {
                var jumps = bullet.RicochetsLeft;
                bullet.RicochetsLeft = 0;
                var status = _stats.Has(RunPerk.FireRicochet) ? _burning : null;
                Jump(bullet, source, origin, damage, jumps, 4f, 0.5f, status, electric: false,
                    applyStatusOnSource: bouncedOffWall);
            }

            if (!_stats.Has(RunPerk.ElectricChain) || _stats.ElectricChainCooldown > 0f ||
                _chainRandom.NextDouble() >= 0.06) return;
            var thunder = _stats.Has(RunPerk.ThunderRoll);
            Jump(bullet, source, origin, damage, thunder ? 10 : 7, 7f, 0.75f,
                thunder ? _electrified : null, electric: true);
        }

        private void Jump(Bullet bullet, CombatTarget source, Vector2 from, float damage,
            int jumps, float range, float falloff, StatusDefinition status, bool electric, bool applyStatusOnSource = false)
        {
            _jumpTargets[0] = source;
            _jumpPoints[0] = from;
            var count = 1;
            damage *= _upgrades?.DamageFactor(bullet.Weapon) ?? 1f;
            while (count <= jumps)
            {
                var next = FindJumpTarget(from, bullet.Floor, range, count);
                if (!next.IsValid) break;
                var point = _targets.PositionOf(next);
                _jumpTargets[count] = next;
                _jumpPoints[count] = point;
                count++;
                damage *= falloff;
                var killed = _targets.Damage(next, damage, (point - from).normalized, null, PlayerDamage.Weapon);
                if (!killed && status != null) _statuses?.Apply(next, status, 3f);
                from = point;
            }

            if (status != null && (count > 1 || applyStatusOnSource) && _targets.IsAlive(source))
                _statuses?.Apply(source, status, 3f);
            if (count == 1) return;
            if (electric) _stats.ElectricChainCooldown = 3f;
            CardJumped?.Invoke(new ReadOnlySpan<Vector2>(_jumpPoints, 0, count), bullet.Floor, electric);
        }

        private CombatTarget FindJumpTarget(Vector2 from, int floor, float range, int visited)
        {
            _targets.Collect(from, range, floor, _jumpCandidates);
            var best = CombatTarget.None;
            var bestDistance = range * range;
            foreach (var candidate in _jumpCandidates)
            {
                if (candidate.Agent < 0 || !_targets.IsAlive(candidate) ||
                    Array.IndexOf(_jumpTargets, candidate, 0, visited) >= 0) continue;
                var point = _targets.PositionOf(candidate);
                var distance = (point - from).sqrMagnitude;
                if (distance > bestDistance || (best.IsValid && distance == bestDistance) ||
                    !_targets.IsClear(from, point, floor)) continue;
                best = candidate;
                bestDistance = distance;
            }
            return best;
        }

        /// <summary>Removes every bullet (level stop).</summary>
        public void Clear()
        {
            for (var i = _active.Count - 1; i >= 0; i--)
                End(i, BulletEnd.Cleared);
        }

        public void Dispose() => Clear();

        /// <summary>Damage of an explosion at <paramref name="at"/> to every target in the radius not behind a wall.</summary>
        public void Explode(Vector2 at, ExplosiveAttack explosive, int floor, WeaponDefinition weapon = null, float damageFactor = 1f)
        {
            var radius = _targets.Blast(at, explosive.ExplosionDamage * damageFactor, explosive.Radius * (_upgrades!=null && weapon!=null && _upgrades.Has(weapon,WeaponUpgrade.Radius)?1.3f:1f), explosive.EdgeDamage, floor, weapon,
                PlayerDamage.WeaponExplosion);
            Exploded?.Invoke(at, floor, radius, explosive);
            if(weapon!=null && _upgrades!=null && _upgrades.Has(weapon,WeaponUpgrade.Cluster))
            {
                int count=Mathf.RoundToInt(weapon.UpgradeParameter("cluster_count"));
                for(int i=0;i<count;i++)
                {
                    float angle=i*Mathf.PI*2f/Mathf.Max(1,count);var point=at+new Vector2(Mathf.Cos(angle),Mathf.Sin(angle))*radius*0.5f;
                    if(!_targets.IsClear(at,point,floor))point=at;
                    float r=_targets.Blast(point,explosive.ExplosionDamage*damageFactor*weapon.UpgradeParameter("cluster_damage_share")*_upgrades.DamageFactor(weapon),explosive.Radius*(_upgrades.Has(weapon,WeaponUpgrade.Radius)?1.3f:1f)*weapon.UpgradeParameter("cluster_radius_share"),explosive.EdgeDamage,floor,kind:PlayerDamage.WeaponExplosion);
                    Exploded?.Invoke(point,floor,r,explosive);
                }
            }

        }

        private void TickThrown(int index, Bullet bullet, Vector2 next, float distance)
        {
            if (!_targets.IsClear(bullet.PreviousPosition, next, bullet.Floor))
            {
                // Falls where it is, just short of the wall.
                End(index, BulletEnd.Blocked);
                return;
            }

            bullet.Position = next;
            bullet.RangeLeft -= distance;
            if (bullet.RangeLeft <= 1e-4f)
                End(index, BulletEnd.Expired);
        }

        private void Explode(Bullet bullet, Vector2 at)
        {
            // The direct hit's extra damage is the bullet's own (applied before).
            Explode(at, bullet.Explosive, bullet.Floor, bullet.Weapon, bullet.BlastFactor);
        }

        private float ResolvePrecision(Bullet bullet, CombatTarget target)
        {
            if (!bullet.TracksPrecision) return 1f;
            bullet.TracksPrecision = false;
            if (target.Agent < 0)
            {
                _precisionHits = 0;
                return 1f;
            }
            var generation = _targets.AgentGeneration(target.Agent);
            if (_precisionAgent != target.Agent || _precisionGeneration != generation)
            {
                _precisionAgent = target.Agent;
                _precisionGeneration = generation;
                _precisionHits = 0;
            }
            if (++_precisionHits < 4) return 1f;
            _precisionHits = 0;
            return 1.35f;
        }

        private void End(int index, BulletEnd reason)
        {
            var bullet = _active[index];
            _active.RemoveAt(index);
            if (bullet.TracksPrecision) _precisionHits = 0;
            Ended?.Invoke(bullet, bullet.Position, reason);
            bullet.Explosive = null;
            bullet.Weapon = null;
            bullet.Throwable = null;
            bullet.Ignore = CombatTarget.None;
            _pool.Push(bullet);
        }
    }
}
