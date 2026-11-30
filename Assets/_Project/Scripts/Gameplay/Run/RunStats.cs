using System;
using System.Collections.Generic;
using Purge.Core.Cards;
using Purge.Core.Definitions;
using Purge.Core.Effects;
using Purge.Core.Grid;
using UnityEngine;

namespace Purge.Gameplay.Run
{
    [Serializable]
    public struct RunPerkState
    {
        public float CalmTime, EscapeTime, EscapeCooldown, RageTime, GrindTime;
        public int RageStacks;
        public bool ConverterPrimed;
        public bool EmergencySmokeUsed, VolleyUsed;
        public string PiercingWeaponFirst, PiercingWeaponSecond;
        public int PiercingRoundsFirst, PiercingRoundsSecond;
        public string PendingVolleyItem;
        public Vector2 PendingVolleyPosition;
        public int PendingVolleyFloor;
        public float PendingVolleyTime;
        public int PaybackKills;
        public float CircularDefenseCooldown, DefensivePulseCooldown;
        public int ReservedMedkit;
        public int FieldSurgeonBarrier;
        public int ThroughShotCount;
        public float ElectricChainCooldown;
        public SupplyRouteState SupplyRoute;
        public int ShrapnelBeltRefundedWave;
        public float BreakthroughTime;
        public TripwireState Tripwire;
        public float FalseTargetCooldown;
        public float InterceptCooldown;
        public int WallPiercingShotCount;
    }

    [Serializable]
    public struct SupplyRouteState
    {
        public GridPosition FirstCell, SecondCell;
        public float FirstTime, SecondTime;
        public bool Charged;
    }

    [Serializable]
    public struct TripwireState
    {
        public bool HasPreviousBlast, Armed;
        public Vector2 PreviousBlast, Start, End;
        public int PreviousFloor, Floor;
    }

    /// <summary>
    /// Stats of the run the cards changed (stage 6c; they last until the run's end): sums by <see cref="RunStat"/> and
    /// the bonus damage against monsters with a state. Read by the systems that use them (<see cref="Combat.PlayerCombat"/>:
    /// fire rate, reload, magazine; <see cref="RunDamage"/>: damage, crits, explosions); <see cref="CardSystem"/> pushes the
    /// rest into the player (speed, HP, magnet). Zero everywhere = no cards.
    /// </summary>
    public sealed class RunStats
    {
        /// <summary>× damage of a critical hit.</summary>
        public const float CriticalFactor = 2f;
        private readonly Level.LevelLaunchOptions _options;

        public RunStats(Level.LevelLaunchOptions options = null) => _options = options;

        public bool TacticianActive { get; set; }
        internal bool Has(CharacterSkills skill) => _options?.HasSkill(skill) == true;

        /// <summary>The shortest reload, × the weapon's (−12 % × 5 levels is −60 %).</summary>
        public const float MinReloadFactor = 0.25f;

        private static readonly int StatCount = Enum.GetValues(typeof(RunStat)).Length;

        private readonly float[] _values = new float[StatCount];
        private readonly Dictionary<RunPerk, float> _perks = new Dictionary<RunPerk, float>();
        public bool Has(RunPerk perk) => _perks.ContainsKey(perk);
        internal float PerkValue(RunPerk perk) => _perks.TryGetValue(perk, out var value) ? value : 0f;
        internal void Unlock(RunPerk perk, float value) => _perks[perk] = value;
        internal int PaybackKills { get; set; }
        internal float CircularDefenseCooldown { get; set; }
        internal float DefensivePulseCooldown { get; set; }
        internal float ElectricChainCooldown { get; set; }
        internal int ShrapnelBeltRefundedWave { get; set; }
        internal float BreakthroughTime { get; set; }
        internal TripwireState Tripwire { get; set; }
        internal float FalseTargetCooldown { get; set; }
        internal float InterceptCooldown { get; set; }
        private SupplyRouteState _supplyRoute;
        public bool HasSupplyReload => _supplyRoute.Charged;

        internal void RecordAmmoPickup(GridPosition cell)
        {
            if (!Has(RunPerk.SupplyRoute) || _supplyRoute.Charged) return;
            const float window = 10f;
            if (_supplyRoute.FirstTime > 0f && _supplyRoute.FirstCell.Equals(cell))
                _supplyRoute.FirstTime = window;
            else if (_supplyRoute.SecondTime > 0f && _supplyRoute.SecondCell.Equals(cell))
                _supplyRoute.SecondTime = window;
            else if (_supplyRoute.FirstTime <= 0f)
            {
                _supplyRoute.FirstCell = cell;
                _supplyRoute.FirstTime = window;
            }
            else if (_supplyRoute.SecondTime <= 0f)
            {
                _supplyRoute.SecondCell = cell;
                _supplyRoute.SecondTime = window;
            }
            else
                _supplyRoute = new SupplyRouteState { Charged = true };
        }

        internal bool ConsumeSupplyReload()
        {
            if (!_supplyRoute.Charged) return false;
            _supplyRoute = default;
            return true;
        }

        internal void TickSupplyRoute(float deltaTime)
        {
            _supplyRoute.FirstTime = Mathf.Max(0f, _supplyRoute.FirstTime - deltaTime);
            _supplyRoute.SecondTime = Mathf.Max(0f, _supplyRoute.SecondTime - deltaTime);
        }
        private int _throughShotCount;

        private int _wallPiercingShotCount;

        public bool AdvanceThroughShot() => AdvanceShotCounter(RunPerk.ThroughShot, ref _throughShotCount);

        internal bool AdvanceWallPiercingShot() =>
            AdvanceShotCounter(RunPerk.WallPiercingShot, ref _wallPiercingShotCount);

        private bool AdvanceShotCounter(RunPerk perk, ref int count)
        {
            var interval = Mathf.RoundToInt(PerkValue(perk));
            if (interval <= 0 || ++count < interval) return false;
            count = 0;
            return true;
        }

        private int _reservedMedkit;
        public int ReservedMedkit => _reservedMedkit;
        public event Action<int> ReservedMedkitChanged;
        internal bool CanReserveMedkit => _reservedMedkit == 0 && Has(RunPerk.ReserveMedkit);

        internal void SetReservedMedkit(int value)
        {
            if (_reservedMedkit == value) return;
            _reservedMedkit = value;
            ReservedMedkitChanged?.Invoke(value);
        }
        internal float CalmTime { get; set; }
        internal float EscapeTime { get; set; }
        internal float EscapeCooldown { get; set; }
        internal float RageTime { get; set; }
        internal int RageStacks { get; set; }
        internal float GrindTime { get; set; }
        public bool ConverterPrimed { get; set; }

        internal bool EmergencySmokeUsed { get; set; }
        internal bool VolleyUsed { get; set; }
        internal string PendingVolleyItem { get; set; }
        internal Vector2 PendingVolleyPosition { get; set; }
        internal int PendingVolleyFloor { get; set; }
        internal float PendingVolleyTime { get; set; }
        internal int PiercingRoundsFirst { get; set; }
        internal int PiercingRoundsSecond { get; set; }
        internal string PiercingWeaponFirst { get; set; }
        internal string PiercingWeaponSecond { get; set; }

        internal bool ConsumePiercingRound(string weaponId)
        {
            if (PiercingRoundsFirst > 0 && PiercingWeaponFirst == weaponId)
            {
                PiercingRoundsFirst--;
                return true;
            }
            if (PiercingRoundsSecond > 0 && PiercingWeaponSecond == weaponId)
            {
                PiercingRoundsSecond--;
                return true;
            }
            return false;
        }

        internal RunPerkState CapturePerks() => new RunPerkState
        {
            CalmTime = CalmTime, EscapeTime = EscapeTime, EscapeCooldown = EscapeCooldown,
            RageTime = RageTime, RageStacks = RageStacks, GrindTime = GrindTime, ConverterPrimed = ConverterPrimed,
            EmergencySmokeUsed = EmergencySmokeUsed, VolleyUsed = VolleyUsed,
            PiercingWeaponFirst = PiercingWeaponFirst, PiercingWeaponSecond = PiercingWeaponSecond,
            PiercingRoundsFirst = PiercingRoundsFirst, PiercingRoundsSecond = PiercingRoundsSecond,
            PendingVolleyItem = PendingVolleyItem, PendingVolleyPosition = PendingVolleyPosition,
            PendingVolleyFloor = PendingVolleyFloor, PendingVolleyTime = PendingVolleyTime,
            PaybackKills = PaybackKills, CircularDefenseCooldown = CircularDefenseCooldown,
            DefensivePulseCooldown = DefensivePulseCooldown, ReservedMedkit = ReservedMedkit,
            ThroughShotCount = _throughShotCount, ElectricChainCooldown = ElectricChainCooldown,
            SupplyRoute = _supplyRoute, ShrapnelBeltRefundedWave = ShrapnelBeltRefundedWave,
            BreakthroughTime = BreakthroughTime, Tripwire = Tripwire, FalseTargetCooldown = FalseTargetCooldown,
            InterceptCooldown = InterceptCooldown, WallPiercingShotCount = _wallPiercingShotCount
        };

        internal void RestorePerks(RunPerkState state)
        {
            CalmTime = state.CalmTime;
            EscapeTime = state.EscapeTime;
            EscapeCooldown = state.EscapeCooldown;
            RageTime = state.RageTime;
            RageStacks = state.RageStacks;
            GrindTime = state.GrindTime;
            ConverterPrimed = state.ConverterPrimed;
            EmergencySmokeUsed = state.EmergencySmokeUsed;
            VolleyUsed = state.VolleyUsed;
            PiercingWeaponFirst = state.PiercingWeaponFirst;
            PiercingWeaponSecond = state.PiercingWeaponSecond;
            PiercingRoundsFirst = state.PiercingRoundsFirst;
            PiercingRoundsSecond = state.PiercingRoundsSecond;
            PendingVolleyItem = state.PendingVolleyItem;
            PendingVolleyPosition = state.PendingVolleyPosition;
            PendingVolleyFloor = state.PendingVolleyFloor;
            PendingVolleyTime = state.PendingVolleyTime;
            PaybackKills = state.PaybackKills;
            CircularDefenseCooldown = state.CircularDefenseCooldown;
            DefensivePulseCooldown = state.DefensivePulseCooldown;
            _throughShotCount = state.ThroughShotCount;
            ElectricChainCooldown = state.ElectricChainCooldown;
            _supplyRoute = state.SupplyRoute;
            ShrapnelBeltRefundedWave = state.ShrapnelBeltRefundedWave;
            BreakthroughTime = state.BreakthroughTime;
            Tripwire = state.Tripwire;
            FalseTargetCooldown = Mathf.Max(0f, state.FalseTargetCooldown);
            InterceptCooldown = Mathf.Max(0f, state.InterceptCooldown);
            _wallPiercingShotCount = Mathf.Max(0, state.WallPiercingShotCount);
            SetReservedMedkit(state.ReservedMedkit);
        }
        private readonly List<(StatusDefinition Status, float Bonus)> _statusDamage = new List<(StatusDefinition, float)>();

        /// <summary>After a stat changed.</summary>
        public event Action Changed;

        public float Get(RunStat stat) => _values[(int)stat];

        public void Add(RunStat stat, float value)
        {
            if (value == 0f) return;
            _values[(int)stat] += value;
            Changed?.Invoke();
        }

        /// <summary>+<paramref name="bonus"/> share of the damage to monsters with <paramref name="status"/>.</summary>
        public void AddStatusDamage(StatusDefinition status, float bonus)
        {
            if (status == null || bonus == 0f) return;
            for (var i = 0; i < _statusDamage.Count; i++)
            {
                if (_statusDamage[i].Status != status) continue;
                _statusDamage[i] = (status, _statusDamage[i].Bonus + bonus);
                Changed?.Invoke();
                return;
            }

            _statusDamage.Add((status, bonus));
            Changed?.Invoke();
        }

        /// <summary>(state, bonus share) of the damage against monsters with a state.</summary>
        public IReadOnlyList<(StatusDefinition Status, float Bonus)> StatusDamage => _statusDamage;

        public float WeaponDamageFactor => 1f + Get(RunStat.WeaponDamage);
        public float ExplosionDamageFactor => 1f + Get(RunStat.ExplosionDamage);
        public float ExplosionRadiusFactor => (1f + Get(RunStat.ExplosionRadius)) * (Has(CharacterSkills.Sapper) ? 1.15f : 1f);
        public float CritChance => Mathf.Clamp01(Get(RunStat.CritChance) + (Has(CharacterSkills.SharpEye) ? 0.05f : 0f)
            + (Has(RunPerk.CoolHead) && CalmTime >= 3f ? 0.1f : 0f));
        public float MoveSpeedFactor => 1f + Get(RunStat.MoveSpeed) + (EscapeTime > 0f ? 0.25f : 0f);

        /// <summary>× the time between attacks.</summary>
        public float CooldownFactor => 1f / Mathf.Max(0.1f, 1f + Get(RunStat.FireRate) + RageStacks * 0.04f);

        internal float ConsumeMeleeSpeed()
        {
            if (GrindTime <= 0f) return 1f;
            GrindTime = 0f;
            return 1.4f;
        }

        public float ReloadFactor => Mathf.Max(MinReloadFactor, (1f - Get(RunStat.ReloadTime)) * (Has(CharacterSkills.QuickHands) ? 0.85f : 1f));

        public int MaxHealthBonus => Mathf.RoundToInt(Get(RunStat.MaxHealth));
        public float PickupRadius => Mathf.Max(0f, Get(RunStat.PickupRadius));
        public int HealOnKill => Mathf.RoundToInt(Get(RunStat.HealOnKill));

        /// <summary>Rounds of the weapon's magazine with the cards (0 without ammo).</summary>
        public int MagazineOf(WeaponDefinition weapon)
        {
            if (weapon == null || !weapon.UsesAmmo) return 0;
            var size = weapon.MagazineSize;
            var bonus = Get(RunStat.Magazine);
            return bonus > 0f ? Mathf.Max(size, Mathf.RoundToInt(size * (1f + bonus))) : size;
        }

        /// <summary>Clears the run (tests).</summary>
        public void Reset()
        {
            Array.Clear(_values, 0, _values.Length);
            _statusDamage.Clear();
            _perks.Clear();
            RestorePerks(default);
            Changed?.Invoke();
        }
    }
}
