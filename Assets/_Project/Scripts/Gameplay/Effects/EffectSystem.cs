using System;
using System.Collections.Generic;
using Purge.Core.Effects;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Player;
using Purge.Gameplay.Sound;
using UnityEngine;

namespace Purge.Gameplay.Effects
{
    /// <summary>
    /// Makes <see cref="EffectModule"/>s happen at a point, once each, in order (code written once per module): an
    /// explosion damages the monsters around (<see cref="CombatTargets.Blast"/>; walls cover) and is heard far, a zone
    /// covers the cells around (<see cref="ZoneSystem.PlaceArea"/>), a state goes on the monsters around
    /// (<see cref="StatusSystem.ApplyInRadius"/>), a push throws the monsters around back (the player's only). Used by
    /// thrown items, monsters' projectiles, abilities and deaths, the player's revive.
    /// <para>A <b>hostile</b> effect (the monsters', stage 5e) reaches the player too: an explosion hurts them (less
    /// towards the edge, walls cover) as well as the monsters around, a zone is the monsters' (it hurts the player), a
    /// state goes on the player instead of the monsters. <see cref="HordeSystem.GodMode"/> spares the player.</para>
    /// </summary>
    public sealed class EffectSystem
    {
        private const float PlayerRadius = 0.35f;

        private readonly List<CombatTarget> _found = new List<CombatTarget>();

        private readonly CombatTargets _targets;
        private readonly ZoneSystem _zones;
        private readonly Purge.Gameplay.Visibility.SmokeScreen _smoke;
        private readonly StatusSystem _statuses;
        private readonly SoundEventBus _sounds;
        private readonly PlayerSystem _player;
        private readonly PlayerHealth _health;
        private readonly PlayerStatusSystem _playerStatuses;
        private readonly HordeSystem _horde;

        public EffectSystem(CombatTargets targets, ZoneSystem zones, StatusSystem statuses, SoundEventBus sounds,
            PlayerSystem player = null, PlayerHealth health = null, PlayerStatusSystem playerStatuses = null,
            HordeSystem horde = null, Purge.Gameplay.Visibility.SmokeScreen smoke = null)
        {
            _targets = targets;
            _zones = zones;
            _smoke = smoke;
            _statuses = statuses;
            _sounds = sounds;
            _player = player;
            _health = health;
            _playerStatuses = playerStatuses;
            _horde = horde;
        }

        /// <summary>(where, floor, radius, what exploded — its look) of an explosion.</summary>
        public event Action<Vector2, int, float, IExplosionLook> Exploded;
        public event Action SmokeDeployed;
        public event Action<Vector2, int, float, SmokeEffect> SmokeShown;

        public void ShowExplosion(Vector2 position, int floor, float radius, IExplosionLook look)
        {
            if (look != null) Exploded?.Invoke(position, floor, radius, look);
        }

        /// <summary>(where, zone, radius) a zone was placed.</summary>
        public event Action<Vector2, ZoneDefinition, float> ZonePlaced;

        /// <summary>(where, floor, radius, look) of a look-only effect (<see cref="LookEffect"/>).</summary>
        public event Action<Vector2, int, float, IExplosionLook> LookShown;

        /// <param name="hostile">The monsters' effect: it reaches the player too (the player's own never do).</param>
        public void Apply(IReadOnlyList<EffectModule> effects, Vector2 at, int floor, bool hostile = false,
            float damageFactor = 1f, float radiusFactor = 1f, bool cluster = false,
            Action<CombatTarget, bool> blastResolved = null, Action blastStarted = null)
        {
            if (hostile) { damageFactor = 1f; radiusFactor = 1f; }
            if (effects == null) return;
            for (var i = 0; i < effects.Count; i++)
            {
                switch (effects[i])
                {
                    case ExplosionEffect explosion:
                        ApplyExplosion(explosion, at, floor, damageFactor, radiusFactor, hostile, cluster, blastResolved, blastStarted);
                        break;
                    case PlaceZoneEffect zone when zone.Zone != null:
                        PlaceZone(at, floor, zone.Zone, zone.Radius * radiusFactor, zone.Duration,
                            zone.Strength * damageFactor, hostile);
                        break;
                    case SmokeEffect smoke:
                        var smokeRadius = smoke.Radius * radiusFactor;
                        _smoke?.Place(at, floor, smokeRadius, smoke.Duration);
                        SmokeShown?.Invoke(at, floor, smokeRadius, smoke);
                        if (!hostile) SmokeDeployed?.Invoke();
                        break;
                    case LookEffect look:
                        LookShown?.Invoke(at, floor, look.Radius * radiusFactor, look);
                        break;
                    case AreaStatusEffect status when status.Status != null:
                        if (hostile) StatusOnPlayer(at, status, floor);
                        else _statuses.ApplyInRadius(at, status.Radius * radiusFactor, floor, status.Status, status.Duration, status.Delay);
                        break;
                    case PushEffect push when !hostile:
                        PushAway(at, push, floor);
                        break;
                }
            }
        }

        internal void PlaceZone(Vector2 at, int floor, ZoneDefinition zone, float radius, float duration,
            float strength = 1f, bool hostile = false)
        {
            _zones.PlaceArea(at, floor, radius, zone, duration, strength, hostile);
            ZonePlaced?.Invoke(at, zone, radius);
        }

        internal void ApplyExplosion(ExplosionEffect explosion, Vector2 at, int floor, float damageFactor,
            float radiusFactor, bool hostile = false, bool cluster = false, Action<CombatTarget, bool> blastResolved = null,
            Action blastStarted = null)
        {
            if (!hostile && cluster && explosion.AllowsClusterEvolution)
            {
                ApplyCluster(explosion, at, floor, damageFactor, radiusFactor, blastResolved, blastStarted);
                return;
            }

            var radius = explosion.Radius * radiusFactor;
            if (explosion.Damage > 0f)
            {
                blastStarted?.Invoke();
                radius = _targets.Blast(at, explosion.Damage * damageFactor, radius, explosion.EdgeDamage, floor,
                    kind: hostile ? PlayerDamage.None : PlayerDamage.Explosion, hostile: hostile, resolved: blastResolved);
            }
            if (hostile)
            {
                BlastPlayer(at, explosion, floor);
                _sounds.Emit(SoundType.Explosion, at, explosion.SoundRadius, floor);
            }
            else _sounds.EmitPlayer(SoundType.Explosion, at, explosion.SoundRadius, floor);
            Exploded?.Invoke(at, floor, radius, explosion);
        }

        internal void ApplySecondaryExplosion(ExplosionEffect source, Vector2 at, int floor, float damage, float radius)
        {
            _targets.Blast(at, damage, radius, source.EdgeDamage, floor);
            _sounds.EmitPlayer(SoundType.Explosion, at, source.SoundRadius, floor);
            ShowExplosion(at, floor, radius, source);
        }

        private void ApplyCluster(ExplosionEffect explosion, Vector2 at, int floor, float damageFactor, float radiusFactor,
            Action<CombatTarget, bool> blastResolved, Action blastStarted)
        {
            for (var i = 0; i < 3; i++)
            {
                var angle = i * (2f * Mathf.PI / 3f);
                var point = at + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * 0.8f;
                if (!_targets.IsClear(at, point, floor)) point = at;
                blastStarted?.Invoke();
                var radius = _targets.Blast(point, explosion.Damage * damageFactor * 0.45f, 1.25f * radiusFactor,
                    explosion.EdgeDamage, floor, kind: PlayerDamage.Explosion, resolved: blastResolved);
                Exploded?.Invoke(point, floor, radius, explosion);
            }
            _sounds.EmitPlayer(SoundType.Explosion, at, explosion.SoundRadius, floor);
        }

        /// <summary>Monsters in the radius not behind a wall are pushed away from the point, harder near it.</summary>
        private void PushAway(Vector2 at, PushEffect push, int floor) =>
            PushAway(at, floor, push.Radius, push.Speed, push.EdgeSpeed);

        internal void PushAway(Vector2 at, int floor, float radius, float speed, float edgeSpeed)
        {
            if (_horde == null || !_horde.IsActive || speed <= 0f) return;
            _targets.Collect(at, radius, floor, _found);
            foreach (var target in _found)
            {
                if (target.Agent < 0) continue;
                var position = _targets.PositionOf(target);
                if (!_targets.IsClear(at, position, floor)) continue;
                var offset = position - at;
                var distance = offset.magnitude;
                var direction = distance > 1e-4f ? offset / distance : Vector2.up;
                var share = Mathf.Lerp(1f, edgeSpeed, Mathf.Clamp01(distance / radius));
                _horde.Push(target.Agent, direction * (speed * share));
            }

            _found.Clear();
        }

        internal void PullToward(Vector2 at, int floor, float radius)
        {
            if (_horde?.IsActive != true) return;
            _targets.Collect(at, radius, floor, _found);
            foreach (var target in _found)
            {
                if (target.Agent < 0) continue;
                var from = _targets.PositionOf(target);
                var offset = at - from;
                if (offset.sqrMagnitude > radius * radius || !_targets.IsClear(at, from, floor)) continue;
                _targets.PushMonster(target, Vector2.ClampMagnitude(offset * HordeSystem.PushDamping, HordeSystem.MaxPush));
            }
            _found.Clear();
        }

        /// <summary>The player in reach of the point and not behind a wall (false without a player or in God mode).</summary>
        private bool PlayerInReach(Vector2 at, float radius, int floor, out float distance)
        {
            distance = 0f;
            if (_player == null || _health == null || !_player.IsSpawned || _player.Floor != floor || _health.IsDead) return false;
            if (_horde != null && _horde.IsActive && _horde.GodMode) return false;
            distance = (_player.Position - at).magnitude;
            return distance <= radius + PlayerRadius && _targets.IsClear(at, _player.Position, floor);
        }

        private void BlastPlayer(Vector2 at, ExplosionEffect explosion, int floor)
        {
            if (!PlayerInReach(at, explosion.Radius, floor, out var distance)) return;
            var share = Mathf.Clamp01((distance - PlayerRadius) / explosion.Radius);
            var amount = Mathf.RoundToInt(explosion.Damage * Mathf.Lerp(1f, explosion.EdgeDamage, share));
            if (amount > 0) _health.Damage(amount, at);
        }

        private void StatusOnPlayer(Vector2 at, AreaStatusEffect status, int floor)
        {
            if (_playerStatuses != null && PlayerInReach(at, status.Radius, floor, out _))
                _playerStatuses.Apply(status.Status, status.Duration);
        }
    }
}
