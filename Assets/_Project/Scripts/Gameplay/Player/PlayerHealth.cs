using System;
using Purge.Core.Definitions;
using UnityEngine;

namespace Purge.Gameplay.Player
{
    /// <summary>Something that takes the player's damage instead of them (<see cref="PlayerHealth.Shield"/>).</summary>
    public interface IPlayerShield
    {
        /// <summary>True when it took the <paramref name="amount"/> (the player is not hurt).</summary>
        bool Absorb(int amount);
    }

    /// <summary>
    /// The player's HP (runtime state, ТЗ §86). Starts full; damage comes with combat, healing with medkits. The dead are
    /// not healed — only <see cref="Revive"/> brings them back (stage 6d); <see cref="Invulnerable"/> takes no damage.
    /// </summary>
    public sealed class PlayerHealth
    {
        private readonly Level.LevelLaunchOptions _options;
        private readonly int _minimumHealth;

        public PlayerHealth(PlayerDefinition definition, Level.LevelLaunchOptions options = null, Purge.Core.Level.LevelData level = null)
        {
            _options = options;
            _minimumHealth = level != null && level.Tutorial != null ? 1 : 0;
            Max = definition.MaxHealth;
            Current = Max;
        }

        public int Max { get; private set; }
        public int Current { get; private set; }
        public bool IsFull => Current >= Max;
        public bool IsDead => Current <= 0;
        public int Barrier { get; private set; }
        public int FieldSurgeonBarrier { get; private set; }
        public int TotalBarrier => Barrier + FieldSurgeonBarrier;
        public event Action<int> BarrierChanged;
        public void RefillBarrier() => RestoreBarrier(Mathf.RoundToInt(Max * 0.1f));

        public void RestoreBarrier(int value)
        {
            value = Math.Max(0, value);
            if (value == Barrier) return;
            Barrier = value;
            BarrierChanged?.Invoke(TotalBarrier);
        }

        internal void RestoreFieldSurgeonBarrier(int amount)
        {
            amount = Mathf.Clamp(amount, 0, Max / 10);
            if (amount == FieldSurgeonBarrier) return;
            FieldSurgeonBarrier = amount;
            BarrierChanged?.Invoke(TotalBarrier);
        }

        /// <summary>No damage gets through (the revived player's seconds, <c>PlayerDeathRule</c>).</summary>
        public bool Invulnerable { get; set; }

        /// <summary>(current, max) after every change.</summary>
        public event Action<int, int> Changed;

        /// <summary>(damage, where the blow came from) after a hit with a direction (the HUD's damage arc).</summary>
        public event Action<int, Vector2> Hurt;

        /// <summary>Actual HP lost after damage, including attacks without a source position.</summary>
        public event Action<int> HealthLost;

        public void HealToFull()
        {
            if (!IsDead) Set(Max);
        }

        /// <summary>The dead player back with full HP.</summary>
        public void Revive() => Set(Max);

        /// <summary>A new maximum (the run's cards); the current HP stays, cut to it when above.</summary>
        public void SetMax(int max)
        {
            max = Math.Max(1, max);
            if (max == Max) return;
            Max = max;
            RestoreFieldSurgeonBarrier(FieldSurgeonBarrier);
            if (Current > Max) Current = Max;
            Changed?.Invoke(Current, Max);
        }

        /// <summary>A continued run's HP (stage 6e), 1..<see cref="Max"/>.</summary>
        public void Restore(int current) => Set(Math.Max(1, Math.Min(Max, current)));

        /// <summary>Restores <paramref name="amount"/> (0 or less — to full).</summary>
        public void Heal(int amount)
        {
            if (!IsDead) Set(amount <= 0 ? Max : Math.Min(Max, Current + amount));
        }

        /// <summary>Takes the player's damage first (the vehicle they drive, stage 9b); null — none.</summary>
        public IPlayerShield Shield { get; set; }
        internal float IncomingDamageFactor { get; set; } = 1f;

        public void Damage(int amount)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount), amount, null);
            amount = ScaleIncomingDamage(amount);
            if (Invulnerable || amount > 0 && Shield != null && Shield.Absorb(amount)) return;
            var remaining = Math.Max(_minimumHealth, Current - ThroughBarrier(amount));
            var lost = Current - remaining;
            Set(remaining);
            if (lost > 0) HealthLost?.Invoke(lost);
        }

        /// <summary>Damage of a blow from <paramref name="source"/> (grid units): <see cref="Hurt"/> shows where it came from.</summary>
        public void Damage(int amount, Vector2 source)
        {
            if (amount <= 0 || IsDead || Invulnerable) return;
            amount = ScaleIncomingDamage(amount);
            if (Shield != null && Shield.Absorb(amount)) return;
            var remaining = Math.Max(_minimumHealth, Current - ThroughBarrier(amount));
            var lost = Current - remaining;
            Set(remaining);
            Hurt?.Invoke(amount, source);
            if (lost > 0) HealthLost?.Invoke(lost);
        }

        private int ScaleIncomingDamage(int amount)
        {
            if (IncomingDamageFactor == 1f) return amount;
            var scaled = Math.Round(amount * (double)IncomingDamageFactor);
            return (int)Math.Min(int.MaxValue, scaled);
        }

        private int ThroughBarrier(int amount)
        {
            if ((long)Current * 10 <= (long)Max * 3 && _options?.HasSkill(CharacterSkills.LastStand) == true)
                amount = Mathf.RoundToInt(amount * 0.8f);
            var absorbed = Math.Min(amount, Barrier);
            RestoreBarrier(Barrier - absorbed);
            amount -= absorbed;
            var fieldSurgeonAbsorbed = Math.Min(amount, FieldSurgeonBarrier);
            RestoreFieldSurgeonBarrier(FieldSurgeonBarrier - fieldSurgeonAbsorbed);
            return amount - fieldSurgeonAbsorbed;
        }

        private void Set(int value)
        {
            if (value == Current) return;
            Current = value;
            Changed?.Invoke(Current, Max);
        }
    }
}
