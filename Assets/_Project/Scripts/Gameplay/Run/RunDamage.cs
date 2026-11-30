using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Core.Common;
using Purge.Core.Cards;
using Purge.Core.Definitions;
using Purge.Core.Content;
using Purge.Core.Effects;
using Purge.Core.Monsters;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Level;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Player;
using UnityEngine;

namespace Purge.Gameplay.Run
{
    /// <summary>
    /// The cards' part of the player's damage (stage 6c), plugged into <see cref="CombatTargets.Modifier"/>: weapons ×
    /// <see cref="RunStats.WeaponDamageFactor"/>, explosions × <see cref="RunStats.ExplosionDamageFactor"/> (radius too),
    /// + the bonus against a monster's states (burning…), then a bullet or a melee blow may be critical
    /// (<see cref="RunStats.CritChance"/>, × <see cref="RunStats.CriticalFactor"/>). Zones, states and the monsters' own
    /// effects are never changed. Deterministic (its own random).
    /// </summary>
    public sealed class RunDamage : IDamageModifier, ILevelLoadStep, ILevelTickable, IDisposable
    {
        private readonly RunStats _stats;
        private readonly CombatTargets _targets;
        private readonly StatusSystem _statuses;
        private readonly HordeSystem _horde;
        private readonly PlayerHealth _health;
        private readonly EffectSystem _effects;
        private readonly StatusDefinition _burning;
        private readonly StatusDefinition _slow;
        private readonly StatusDefinition _poison;
        private readonly MonsterAbilities _abilities;
        private readonly List<CombatTarget> _behaviorTargets = new List<CombatTarget>();
        private readonly DeterministicRandom _random = new DeterministicRandom(0xc417);
        private readonly DeterministicRandom _ignition = new DeterministicRandom(0xc418);
        private readonly List<CombatTarget> _nearby = new List<CombatTarget>();
        private readonly List<(Vector2 Position, int Floor, bool Inferno)> _pending = new();
        private readonly ExplosionEffect _infernoLook = new ExplosionEffect();
        private readonly ExplosionEffect _pushLook = new ExplosionEffect();
        private float[] _cursedUntil;
        private int[] _cursedGeneration;
        private bool _applyingInferno;
        private float _vampireWindow;
        private float _vampireCredit;
        private int _vampireHealed;

        public RunDamage(RunStats stats, CombatTargets targets, StatusSystem statuses = null,
            HordeSystem horde = null, PlayerHealth health = null, EffectSystem effects = null, ContentCatalog content = null,
            MonsterAbilities abilities = null)
        {
            _stats = stats;
            _targets = targets;
            _statuses = statuses;
            _horde = horde;
            _health = health;
            _effects = effects;
            _burning = content?.Find<StatusDefinition>("status_burning");
            _slow = content?.Find<StatusDefinition>("status_slow");
            _poison = content?.Find<StatusDefinition>("status_poison");
            _abilities = abilities;
        }

        public LevelLoadStage Stage => LevelLoadStage.SpawnZombies;

        public float ExplosionRadiusFactor => _stats.ExplosionRadiusFactor;
        public bool CursesActive => _cursedUntil != null && _stats.Has(RunPerk.Cursed);

        public bool IsCursed(int agent) => _cursedUntil != null && agent >= 0 &&
            _cursedGeneration[agent] == _horde.Generations[agent] && _cursedUntil[agent] > _horde.Time;

        public UniTask ExecuteAsync(CancellationToken cancellation)
        {
            _targets.Modifier = this;
            _targets.WeaponDamageResolved += OnWeaponDamage;
            _targets.BulletHitSurvivor += OnBulletHit;
            _targets.BlastKilledMonster += OnBlastKill;
            if (_horde?.IsActive == true)
            {
                _cursedUntil = new float[_horde.Capacity];
                _cursedGeneration = new int[_horde.Capacity];
                _horde.Killed += OnKilled;
            }
            return UniTask.CompletedTask;
        }

        public void Dispose()
        {
            if (_targets.Modifier == this) _targets.Modifier = null;
            _targets.WeaponDamageResolved -= OnWeaponDamage;
            _targets.BulletHitSurvivor -= OnBulletHit;
            _targets.BlastKilledMonster -= OnBlastKill;
            if (_horde != null) _horde.Killed -= OnKilled;
        }

        public float Modify(in CombatTarget target, float amount, PlayerDamage kind, out bool critical)
        {
            critical = false;
            var explosion = kind == PlayerDamage.Explosion || kind == PlayerDamage.WeaponExplosion;
            var factor = explosion ? _stats.ExplosionDamageFactor : _stats.WeaponDamageFactor;
            if (target.Agent >= 0 && _statuses != null && _statuses.IsActive)
            {
                var bonuses = _stats.StatusDamage;
                for (var i = 0; i < bonuses.Count; i++)
                    if (_statuses.Left(target.Agent, bonuses[i].Status) > 0f)
                        factor += bonuses[i].Bonus;
            }

            if (_stats.TacticianActive && kind != PlayerDamage.Explosion) factor *= 1.15f;
            if (kind != PlayerDamage.Explosion && IsCursed(target.Agent))
                factor *= 1.15f;
            amount *= factor;
            var chance = _stats.CritChance;
            if ((kind == PlayerDamage.Precise || kind == PlayerDamage.Bullet) && chance > 0f && _random.NextDouble() < chance)
            {
                critical = true;
                amount *= _stats.Has(RunPerk.Executioner) ? 3f : RunStats.CriticalFactor;
            }

            return amount;
        }

        private void OnWeaponDamage(CombatTarget target, WeaponDefinition weapon, float amount, bool killed)
        {
            if (target.Agent < 0 || amount <= 0f) return;
            if (!killed && _stats.Has(RunPerk.FreezeFrame)) _abilities?.DelayOfficerShot(target.Agent);
            if (killed && weapon.Attack is BulletAttack && _stats.Has(RunPerk.BrokenOrder) &&
                _horde.DefinitionOf(target.Agent)?.Rank == MonsterRank.Officer)
                ScatterRankAndFile(target.Agent);
            if (killed && weapon.IsMelee)
            {
                if (_stats.Has(RunPerk.Grinder)) _stats.GrindTime = 2f;
                if (_stats.Has(RunPerk.CircularDefense) && _stats.CircularDefenseCooldown <= 0f)
                {
                    _stats.CircularDefenseCooldown = 5f;
                    PushAround(_horde.Positions[target.Agent], _horde.FloorOf(target.Agent), 2f);
                }
            }
            if (!killed && _cursedUntil != null && _stats.Has(RunPerk.Cursed))
            {
                var agent = target.Agent;
                var generation = _horde.Generations[agent];
                if (_cursedGeneration[agent] != generation || _cursedUntil[agent] <= _horde.Time)
                {
                    _cursedGeneration[agent] = generation;
                    _cursedUntil[agent] = _horde.Time + 4f;
                }
            }

            if (_health == null || _health.IsDead || _health.IsFull || !_stats.Has(RunPerk.Vampire)) return;
            _vampireCredit += amount * 0.03f;
            var healing = Mathf.Min(10 - _vampireHealed, Mathf.FloorToInt(_vampireCredit));
            if (healing <= 0) return;
            _vampireCredit -= healing;
            _vampireHealed += healing;
            _health.Heal(healing);
        }

        private void OnBulletHit(CombatTarget target, bool critical)
        {
            var igniteChance = _stats.PerkValue(RunPerk.Ignite);
            if (_burning != null && igniteChance > 0f && _ignition.NextDouble() < igniteChance / 100f)
                _statuses?.Apply(target, _burning, 3f);
            var slowSeconds = _stats.PerkValue(RunPerk.ColdSteel);
            if (critical && _slow != null && slowSeconds > 0f)
                _statuses?.Apply(target, _slow, slowSeconds);
        }

        internal void PushAround(Vector2 origin, int floor, float radius)
        {
            _effects?.PushAway(origin, floor, radius, 8f, 0.4f);
            _effects?.ShowExplosion(origin, floor, radius, _pushLook);
        }

        private void OnKilled(int agent, Vector2 position)
        {
            var spread = (int)_stats.PerkValue(RunPerk.Epidemic);
            if (spread > 0 && _statuses != null && _statuses.TryGetTransfer(agent, _poison, out var duration, out var strength))
                SpreadPoison(agent, position, spread, duration, strength);
            if (_applyingInferno || !_stats.Has(RunPerk.Inferno) || _statuses == null) return;
            foreach (var bonus in _stats.StatusDamage)
            {
                if (_statuses.Left(agent, bonus.Status) <= 0f) continue;
                _pending.Add((position, _horde.FloorOf(agent), true));
                break;
            }
        }

        private void ScatterRankAndFile(int officer)
        {
            var floor = _horde.FloorOf(officer);
            var positions = _horde.Positions;
            var origin = positions[officer];
            Span<int> chosen = stackalloc int[3];
            for (var n = 0; n < chosen.Length; n++)
            {
                var best = -1;
                var closest = float.PositiveInfinity;
                for (var candidate = 0; candidate < _horde.HighWater; candidate++)
                {
                    if (!HordeSystem.IsAlive(_horde.States[candidate]) || _horde.FloorOf(candidate) != floor ||
                        !_horde.CanScatter(candidate) || chosen[..n].IndexOf(candidate) >= 0) continue;
                    var at = positions[candidate];
                    var distance = (at - origin).sqrMagnitude;
                    if (distance >= closest || !_targets.IsClear(origin, at, floor)) continue;
                    closest = distance;
                    best = candidate;
                }
                if (best < 0) break;
                chosen[n] = best;
                _horde.Scatter(best, origin);
            }
        }

        private void SpreadPoison(int agent, Vector2 position, int count, float duration, float strength)
        {
            const float radius = 2f;
            var floor = _horde.FloorOf(agent);
            _targets.Collect(position, radius, floor, _behaviorTargets);
            while (count > 0)
            {
                var best = -1;
                var closest = radius * radius;
                for (var i = 0; i < _behaviorTargets.Count; i++)
                {
                    var target = _behaviorTargets[i];
                    if (target.Agent < 0 || target.Agent == agent || !_targets.IsAlive(target) ||
                        _statuses.Left(target.Agent, _poison) > 0f) continue;
                    var at = _targets.PositionOf(target);
                    var distance = (at - position).sqrMagnitude;
                    if (distance > closest || distance == closest && best >= 0 ||
                        !_targets.IsClear(position, at, floor)) continue;
                    closest = distance;
                    best = i;
                }
                if (best < 0) break;
                var chosen = _behaviorTargets[best];
                _behaviorTargets.RemoveAt(best);
                if (_statuses.Transfer(chosen, _poison, duration, strength)) count--;
            }
            _behaviorTargets.Clear();
        }

        private void OnBlastKill(Vector2 position, int floor)
        {
            if (_stats.Has(RunPerk.ChainReaction)) _pending.Add((position, floor, false));
        }

        public void Tick(float deltaTime)
        {
            _vampireWindow += deltaTime;
            if (_vampireWindow >= 1f)
            {
                _vampireWindow %= 1f;
                _vampireCredit %= 1f;
                _vampireHealed = 0;
            }

            for (var i = 0; i < _pending.Count; i++)
            {
                var (position, floor, inferno) = _pending[i];
                if (inferno)
                {
                    _applyingInferno = true;
                    _targets.Blast(position, 60f, 1.5f, 1f, floor);
                    _applyingInferno = false;
                    _effects?.ShowExplosion(position, floor, 1.5f, _infernoLook);
                }
                else ApplyChain(position, floor);
            }
            _pending.Clear();
        }

        private void ApplyChain(Vector2 position, int floor)
        {
            _targets.Collect(position, 2f, floor, _nearby);
            var best = CombatTarget.None;
            var distance = 4f;
            foreach (var target in _nearby)
            {
                if (target.Agent < 0 || !_targets.IsAlive(target)) continue;
                var at = _targets.PositionOf(target);
                var candidate = (at - position).sqrMagnitude;
                if (candidate > distance || !_targets.IsClear(position, at, floor)) continue;
                best = target;
                distance = candidate;
            }
            _nearby.Clear();
            if (best.IsValid)
                _targets.Damage(best, 40f, (_targets.PositionOf(best) - position).normalized);
        }
    }
}
