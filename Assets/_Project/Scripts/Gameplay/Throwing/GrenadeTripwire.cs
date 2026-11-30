using System;
using Purge.Core.Cards;
using Purge.Core.Effects;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Level;
using Purge.Gameplay.Run;
using Purge.Gameplay.Waves;
using UnityEngine;

namespace Purge.Gameplay.Throwing
{
    public sealed class GrenadeTripwire : ILevelTickable, IDisposable
    {
        private const float HitDamage = 40f;
        private readonly RunStats _stats;
        private readonly HordeSystem _horde;
        private readonly WaveSystem _waves;
        private readonly CombatTargets _targets;
        private readonly EffectSystem _effects;
        private readonly ExplosionEffect _triggerLook = new ExplosionEffect();
        private bool _observing;
        private int _hitAgent = -1;
        private int _hitGeneration;
        private float _hitTime;
        private Vector2 _hitPoint;

        public GrenadeTripwire(RunStats stats, HordeSystem horde, WaveSystem waves, CombatTargets targets, EffectSystem effects)
        {
            _stats = stats;
            _horde = horde;
            _waves = waves;
            _targets = targets;
            _effects = effects;
            _waves.WaveCleared += OnWaveCleared;
        }

        public TripwireState State => _stats.Tripwire;

        internal void RecordBlast(Vector2 point, int floor)
        {
            var range = _stats.PerkValue(RunPerk.Tripwire);
            if (range <= 0f) return;
            var state = State;
            var distance = (point - state.PreviousBlast).sqrMagnitude;
            if (state.HasPreviousBlast && floor == state.PreviousFloor && distance > 1e-4f && distance <= range * range &&
                _targets.IsClear(state.PreviousBlast, point, floor))
            {
                state.Armed = true;
                state.Start = state.PreviousBlast;
                state.End = point;
                state.Floor = floor;
            }

            state.HasPreviousBlast = true;
            state.PreviousBlast = point;
            state.PreviousFloor = floor;
            _stats.Tripwire = state;
            Observe(state.Armed);
        }

        public void Tick(float deltaTime)
        {
            var state = State;
            if (_hitAgent >= 0 && state.Armed)
            {
                var target = CombatTarget.OfAgent(_hitAgent);
                if (_targets.IsAlive(target) && _targets.AgentGeneration(_hitAgent) == _hitGeneration)
                {
                    state.Armed = false;
                    _stats.Tripwire = state;
                    _targets.Damage(target, HitDamage, Vector2.zero);
                    _effects.ShowExplosion(_hitPoint, state.Floor, 0.5f, _triggerLook);
                }
            }

            _hitAgent = -1;
            Observe(state.Armed);
        }

        private void OnAgentMoved(int agent, int floor, Vector2 from, Vector2 to)
        {
            var state = State;
            if (!state.Armed || floor != state.Floor) return;
            var movement = to - from;
            var wire = state.End - state.Start;
            var denominator = Cross(movement, wire);
            if (Mathf.Abs(denominator) < 1e-6f) return;
            var offset = state.Start - from;
            var time = Cross(offset, wire) / denominator;
            if (time <= 0f || time > 1f || (_hitAgent >= 0 && time >= _hitTime)) return;
            var alongWire = Cross(offset, movement) / denominator;
            if (alongWire < 0f || alongWire > 1f) return;
            _hitAgent = agent;
            _hitGeneration = _targets.AgentGeneration(agent);
            _hitTime = time;
            _hitPoint = from + time * movement;
        }

        private static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        private void OnWaveCleared(int index)
        {
            _stats.Tripwire = default;
            _hitAgent = -1;
            Observe(false);
        }

        private void Observe(bool enabled)
        {
            if (_observing == enabled) return;
            _observing = enabled;
            if (enabled) _horde.AgentMoved += OnAgentMoved;
            else _horde.AgentMoved -= OnAgentMoved;
        }

        public void Dispose()
        {
            Observe(false);
            _waves.WaveCleared -= OnWaveCleared;
        }
    }
}
