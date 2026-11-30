using System;
using System.Collections.Generic;
using Purge.Core.Common;
using Purge.Core.Cards;
using Purge.Core.Definitions;
using Purge.Core.Grid;
using Purge.Core.Level;
using Purge.Gameplay.Doors;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Level;
using Purge.Gameplay.Player;
using Purge.Gameplay.Run;
using Purge.Gameplay.Sound;
using Purge.Gameplay.Spatial;
using Purge.Gameplay.Throwing;
using Purge.Gameplay.Weapons;
using UnityEngine;

namespace Purge.Gameplay.Combat
{
    /// <summary>
    /// The player's attacks with the weapon in hands, written once per attack module (<see cref="WeaponAttack"/>):
    /// <list type="bullet">
    /// <item><see cref="BulletAttack"/> — bullets or a fan of pellets (<see cref="BulletSystem"/>);
    /// <see cref="ExplosiveAttack"/> — a projectile that explodes where it ends.</item>
    /// <item><see cref="StreamAttack"/> — every target in a cone in front, each tick of the stream; with
    /// <see cref="IgniteCellsModule"/> the flammable cells in the cone catch fire (<see cref="ZoneSystem"/>).</item>
    /// <item><see cref="ChainAttack"/> — the first target in a cone, then jumps to the nearest ones
    /// (<see cref="ChainPoints"/> for views).</item>
    /// <item><see cref="MeleeAttack"/> — every target in a sector; also one hit on a frozen door in front.</item>
    /// </list>
    /// Targets — the horde and damageable objects (<see cref="CombatTargets"/>); walls and closed doors cover.
    /// <para>Shooting on the move (decision 2026-10-14): the player keeps walking; the body turns to the aim
    /// (<see cref="PlayerSystem.AimAt"/>) while attacking and for <see cref="StanceTime"/> after the last attack (combat
    /// stance: no turning back and forth between shots); on a computer it always faces the mouse. The weapon in hands
    /// sets the walking speed (<see cref="MobilityModule"/>: in hands, and while firing).</para>
    /// <para>Aim: the mouse on a computer (exactly at the pointer), the right stick of a gamepad, otherwise the movement
    /// stick or the facing — the latter two with aim assist (<see cref="IAimSettings"/>: the best living target within
    /// <see cref="AssistAngle"/>, in the attack's reach, not behind a wall; for the movement stick then the nearest one
    /// all around) or snapped (<see cref="Aim.Snap"/>).</para>
    /// <para>Two-stick scheme of a phone (decision 2026-10-19): the on-screen aim stick (<see cref="IPlayerInput.AimStick"/>)
    /// turns the body while slightly deflected and attacks past <see cref="StickFireFrom"/> — automatic weapons
    /// continuously, the rest at their own pace — exactly where it points,
    /// with only a slight turn to a target within <see cref="StickAssistAngle"/> (aim assist on, no snapping). Not while a
    /// throw is aimed: then the stick aims the throw (<see cref="PlayerThrowing"/>).</para>
    /// <para>Ammo (<see cref="AmmoModule"/>): an attack takes rounds from the magazine; an empty magazine reloads
    /// itself from the reserve (<see cref="AmmoStock"/>; the base pistol's is infinite). Reload (or the active slot's key
    /// again) reloads earlier. No rounds left anywhere — the attack only clicks (<see cref="DryFired"/>).</para>
    /// Must be registered before <see cref="PlayerSystem"/> (it sets this tick's aim and speed).
    /// </summary>
    public sealed class PlayerCombat : ILevelTickable, IDisposable
    {
        private const float DeadZone = 0.1f;

        /// <summary>Half-angle of the aim assist cone, degrees.</summary>
        public const float AssistAngle = 30f;

        /// <summary>Half-angle of the aim assist cone around the on-screen aim stick, degrees.</summary>
        public const float StickAssistAngle = 10f;

        /// <summary>
        /// Aim stick value (0..1) from which it fires; below it only turns the body (decision 2026-10-26). The stick
        /// draws this threshold as a ring (<c>TouchStick</c>).
        /// </summary>
        public const float StickFireFrom = 0.6f;

        /// <summary>Seconds after the last attack the player still counts as firing (weapon speed).</summary>
        public const float FiringLinger = 0.25f;

        /// <summary>
        /// Seconds after the last attack the body keeps facing the aim (combat stance, decision 2026-10-17): no turning
        /// to the run direction and back between shots while retreating.
        /// </summary>
        public const float StanceTime = 1f;

        public const int MaxChainPoints = 16;

        /// <summary>Most of a frame's remainder the next attack keeps (no double shot after a long frame).</summary>
        private const float MaxCooldownCarry = 0.05f;

        private readonly IPlayerInput _input;
        private readonly PlayerSystem _player;
        private readonly WeaponSystem _weapons;
        private readonly CombatTargets _targets;
        private readonly BulletSystem _bullets;
        private readonly SoundEventBus _sounds;
        private readonly IAimSettings _aim;
        private readonly DoorSystem _doors;
        private readonly AmmoStock _ammo;
        private readonly IAimPointer _pointer;
        private readonly PlayerThrowing _throwing;
        private readonly ZoneSystem _zones;
        private readonly RunStats _stats;
        private readonly Deployables _deployables;
        private readonly IItemUpgrades _upgrades;
        private bool Has(WeaponDefinition w, WeaponUpgrade u) => _upgrades != null && _upgrades.Has(w,u);
        private readonly List<CombatTarget> _found = new List<CombatTarget>();
        private readonly List<CombatTarget> _meleeTargets = new List<CombatTarget>();
        private readonly List<IDamageable> _meleeHits = new List<IDamageable>();
        private readonly Vector2[] _chainPoints = new Vector2[MaxChainPoints];
        private readonly CombatTarget[] _chainTargets = new CombatTarget[MaxChainPoints];
        private readonly DeterministicRandom _random = new DeterministicRandom(0x5eed);
        private WeaponRuntime _duetWeapon;
        private float _duetCooldown;
        private WeaponRuntime _chargingWeapon;
        private float _chargeElapsed;
        private float _firingLeft;
        private float _stanceLeft;
        private bool _stickWasFiring;
        private uint _aimStickReleaseCount;
        private bool _mortarFiredDuringAim;
        private WeaponRuntime _touchLobWeapon;
        private Vector2 _touchLobPoint;
        private bool _showTouchLobPoint;

        public bool TryGetTouchLobAim(out Vector2 point, out float radius)
        {
            point = _touchLobPoint;
            radius = 0f;
            if (!_showTouchLobPoint || !StickAiming() || _player.Down || _player.InVehicle || _player.IsOnStairs ||
                _weapons.Active != _touchLobWeapon || _touchLobWeapon?.Definition.Attack is not ExplosiveAttack lob)
                return false;

            radius = lob.Radius;
            return true;
        }

        public PlayerCombat(IPlayerInput input, PlayerSystem player, WeaponSystem weapons, CombatTargets targets,
            BulletSystem bullets, SoundEventBus sounds, IAimSettings aim, DoorSystem doors, AmmoStock ammo,
            IAimPointer pointer = null, PlayerThrowing throwing = null, ZoneSystem zones = null, RunStats stats = null, IItemUpgrades upgrades = null,
            Deployables deployables = null)
        {
            _zones = zones;
            _deployables = deployables;
            _stats = stats; _upgrades = upgrades;
            _input = input;
            _player = player;
            _weapons = weapons;
            _targets = targets;
            _bullets = bullets;
            _sounds = sounds;
            _aim = aim;
            _doors = doors;
            _ammo = ammo;
            _pointer = pointer;
            _throwing = throwing;
            if (_stats?.Has(CharacterSkills.Duet) == true) _weapons.Switched += OnWeaponSwitched;
        }

        /// <summary>(weapon, direction) after every attack — for views, animation and HUD.</summary>
        public event Action<WeaponRuntime, Vector2> Attacked;

        /// <summary>(weapon) when a reload starts or ends.</summary>
        public event Action<WeaponRuntime> ReloadChanged;

        /// <summary>(weapon) an attack was wanted, but there are no rounds left at all (the click of an empty gun).</summary>
        public event Action<WeaponRuntime> DryFired;

        /// <summary>Damageable objects hit by the last melee attack (the horde's monsters are in <see cref="LastMeleeTargets"/>).</summary>
        public IReadOnlyList<IDamageable> LastMeleeHits => _meleeHits;

        /// <summary>Every target hit by the last melee attack.</summary>
        public IReadOnlyList<CombatTarget> LastMeleeTargets => _meleeTargets;

        /// <summary>Frozen door whose ice the last melee attack hit; null if none.</summary>
        public DoorData LastIceHit { get; private set; }

        /// <summary>
        /// Path of the last chain lightning: the player's position, then every target it hit (or where a miss ended).
        /// Valid until the next chain attack.
        /// </summary>
        public ReadOnlySpan<Vector2> ChainPoints => new ReadOnlySpan<Vector2>(_chainPoints, 0, ChainCount);

        public int ChainCount { get; private set; }
        public Vector2 BeamEnd { get; private set; }

        /// <summary>The player attacked within <see cref="FiringLinger"/> (or holds an automatic attack).</summary>
        public bool IsFiring => _firingLeft > 0f && !_player.IsOnStairs;

        /// <summary>The body faces the aim: within <see cref="StanceTime"/> after an attack.</summary>
        public bool InStance => _stanceLeft > 0f;

        /// <summary>Direction of the last attack (or of the aim while the attack is held).</summary>
        public Vector2 AimDirection { get; private set; } = Vector2.up;

        public void Dispose() => _weapons.Switched -= OnWeaponSwitched;

        private void OnWeaponSwitched(WeaponSlot slot)
        {
            ClearTouchLobAim();
            _duetWeapon = _duetCooldown <= 0f ? _weapons.Get(slot) : null;
        }

        public void Tick(float deltaTime)
        {
            var releaseCount = _input.AimStickReleaseCount;
            var aimReleased = releaseCount > _aimStickReleaseCount;
            _aimStickReleaseCount = releaseCount;
            _duetCooldown = Mathf.Max(0f, _duetCooldown - deltaTime);
            _firingLeft = Mathf.Max(0f, _firingLeft - deltaTime);
            _stanceLeft = Mathf.Max(0f, _stanceLeft - deltaTime);
            if (_player.Down || _player.InVehicle || _player.IsOnStairs)
            {
                _chargingWeapon = null;
                _chargeElapsed = 0f;
                ClearTouchLobAim();
            }
            if (_player.Down) return; // dead: neither aims nor attacks until revived
            if (_player.InVehicle)
            {
                _player.WeaponSpeed = 1f;
                return; // no shooting from a vehicle (ТЗ 9)
            }
            if (_player.IsOnStairs)
            {
                _firingLeft = _stanceLeft = 0f;
                _player.WeaponSpeed = 1f;
                _stickWasFiring = StickAiming() && StickPastFireThreshold();
                return;
            }
            // A computer: the body always faces the mouse, the legs walk where the keys say (decision 2026-10-17).
            var pointerAim = TryPointerAim(out var toPointer);
            var weapon = _weapons.Active;
            if (weapon == null || !_player.IsSpawned)
            {
                ClearTouchLobAim();
                if (pointerAim) _player.AimAt(toPointer);
                _player.WeaponSpeed = 1f;
                return;
            }

            UpdateTimers(weapon, deltaTime);
            if (_input.WasPressed(PlayerAction.Reload) || _weapons.ReloadRequested)
                TryReload();

            var definition = weapon.Definition;
            var chargeTime = (definition.Attack as BeamAttack)?.ChargeTime ?? 0f;
            var stickAiming = !aimReleased && StickAiming();
            var stickFiring = stickAiming && StickPastFireThreshold();
            var wasFiring = _stickWasFiring;
            var stickPressed = stickFiring && !wasFiring;
            _stickWasFiring = stickFiring;
            // A slight deflection only turns the body; the stance keeps it there after the stick is let go.
            if (stickAiming) _stanceLeft = Mathf.Max(_stanceLeft, StanceTime);
            var touchLob = stickAiming && definition.Attack is ExplosiveAttack { FlightTime: > 0f };
            var mortar = definition.Id == "mortar";
            var releaseShot = mortar && aimReleased && !wasFiring &&
                !_mortarFiredDuringAim && _touchLobWeapon == weapon && (_throwing == null || !_throwing.IsAiming);
            Vector2? touchLanding = releaseShot ? _touchLobPoint : null;
            if (touchLob)
            {
                UpdateTouchLobAim(weapon, stickFiring);
                touchLanding = _touchLobPoint;
            }
            else if (!mortar || !_input.AimStickHeld || (_throwing != null && _throwing.IsAiming))
                ClearTouchLobAim();
            else
                _showTouchLobPoint = false;

            var wantsToAttack = releaseShot || (touchLob ? stickPressed : stickFiring || WantsToAttack(weapon));
            var canAttack = wantsToAttack && weapon.Cooldown <= 0f && !weapon.IsReloading && !_player.Stunned;
            if (!canAttack || _chargingWeapon != weapon)
                _chargeElapsed = 0f;
            _chargingWeapon = canAttack && chargeTime > 0f && HasRounds(weapon) ? weapon : null;
            if (_chargingWeapon != null)
                _chargeElapsed += deltaTime;
            if (wantsToAttack || _stanceLeft > 0f || pointerAim)
            {
                // In the stance without attacking, the aim stays where the last attack went (unless the mouse or the
                // right stick aims): the body does not follow the run direction.
                var direction = touchLanding.HasValue ? (touchLanding.Value - _player.Position).normalized
                    : stickAiming ? StickAim(definition, _input.AimStick.normalized)
                    : wantsToAttack || pointerAim || RightStick().sqrMagnitude > 0f ? AimFor(definition) : AimDirection;
                if (canAttack)
                {
                    if (HasRounds(weapon))
                    {
                        if (_chargeElapsed >= chargeTime)
                        {
                            if (Attack(weapon, direction, useInput: true, touchLanding: touchLanding))
                            {
                                direction = AimDirection;
                                if (mortar && touchLob) _mortarFiredDuringAim = true;
                            }
                            _chargeElapsed = 0f;
                        }
                    }
                    else if (!TryReload() && (stickPressed || releaseShot || _input.WasPressed(PlayerAction.Attack))) DryFired?.Invoke(weapon);
                }

                AimDirection = direction;
                _player.AimAt(direction);
            }

            var firing = IsFiring || (touchLob && stickFiring) ||
                (wantsToAttack && definition.Attack != null && (definition.Attack.Automatic || stickFiring));
            _player.WeaponSpeed = definition.SpeedInHands * (firing ? definition.SpeedWhileFiring : 1f);
        }

        /// <summary>Performs an attack with the active weapon now, ignoring input and aim (tests, tools).</summary>
        public bool TryAttack(Vector2 direction)
        {
            var weapon = _weapons.Active;
            if (weapon == null || !_player.IsSpawned || weapon.Cooldown > 0f || weapon.IsReloading || !HasRounds(weapon))
                return false;

            return Attack(weapon, direction.normalized);
        }

        /// <summary>
        /// Starts reloading the weapon in hands unless it needs no ammo, its magazine is full, it is reloading already or
        /// there is nothing in the reserve.
        /// </summary>
        public bool TryReload()
        {
            var weapon = _weapons.Active;
            if (weapon == null || !_player.IsSpawned || !weapon.Definition.UsesAmmo || weapon.IsReloading ||
                weapon.Ammo >= MagazineOf(weapon.Definition) || !HasReserve(weapon.Definition))
                return false;

            weapon.ReloadDuration = Mathf.Max(weapon.Definition.ReloadTime * (_stats != null ? _stats.ReloadFactor : 1f), 1e-4f);
            weapon.ReloadRemaining = weapon.ReloadDuration;
            ReloadChanged?.Invoke(weapon);
            return true;
        }

        /// <summary>Rounds of the weapon's full magazine, with the run's cards.</summary>
        public int MagazineOf(WeaponDefinition definition) =>
            WeaponRuntime.MagazineCapacity(definition, _upgrades, _stats?.MagazineOf(definition));

        /// <summary>Rounds in the reserve for this weapon (int.MaxValue — infinite).</summary>
        public int ReserveOf(WeaponDefinition definition)
        {
            var ammo = definition.Ammo;
            if (ammo == null) return 0;
            return ammo.InfiniteReserve ? int.MaxValue : _ammo.Get(ammo.Ammo);
        }

        /// <summary>A gun with no rounds in the magazine and none in the reserve (ТЗ: красная обводка).</summary>
        public bool IsOutOfAmmo(WeaponRuntime weapon) =>
            weapon != null && weapon.Definition.UsesAmmo && !weapon.IsReloading && !HasRounds(weapon) &&
            !HasReserve(weapon.Definition);

        /// <summary>Direction of an attack the player wants to make towards <paramref name="wanted"/> (assist or snap).</summary>
        public Vector2 AssistedDirection(WeaponDefinition definition, Vector2 wanted)
        {
            if (_aim.AimAssist && TryFindAssistTarget(definition, wanted, AssistAngle, out var toTarget))
                return toTarget;
            return Aim.Snap(wanted, _aim.AimMode);
        }

        /// <summary>The on-screen aim stick is deflected and not aiming a throw.</summary>
        private bool StickAiming() =>
            _input.AimStick.sqrMagnitude > 0f && (_throwing == null || !_throwing.IsAiming);

        private bool StickPastFireThreshold()
        {
            var threshold = _aim.TouchFireThreshold;
            return _input.AimStick.sqrMagnitude >= threshold * threshold;
        }

        private void ClearTouchLobAim()
        {
            _touchLobWeapon = null;
            _showTouchLobPoint = false;
            _mortarFiredDuringAim = false;
        }

        private void UpdateTouchLobAim(WeaponRuntime weapon, bool firing)
        {
            _showTouchLobPoint = !firing;
            var lob = (ExplosiveAttack)weapon.Definition.Attack;
            var origin = _player.Position;
            // Keep the point the player saw before crossing into the firing zone.
            if (firing && _touchLobWeapon == weapon &&
                (_touchLobPoint - origin).sqrMagnitude >= lob.MinimumRange * lob.MinimumRange)
                return;

            var stick = _input.AimStick;
            var range = Mathf.Lerp(lob.MinimumRange, Mathf.Max(lob.MinimumRange, lob.Range),
                stick.magnitude / _aim.TouchFireThreshold);
            _touchLobPoint = origin + stick.normalized * range;
            _touchLobWeapon = weapon;
        }

        /// <summary>Where the aim stick points, turned slightly to a target in a narrow cone (aim assist on).</summary>
        private Vector2 StickAim(WeaponDefinition definition, Vector2 wanted)
        {
            if (_aim.AimAssist && TryFindAssistTarget(definition, wanted, StickAssistAngle, out var toTarget))
                return toTarget;
            return wanted;
        }

        private Vector2 AimFor(WeaponDefinition definition)
        {
            if (TryPointerAim(out var toPointer)) return toPointer;

            var look = RightStick();
            if (look.sqrMagnitude > 0f) return AssistedDirection(definition, look.normalized);

            // The movement stick (a phone): the cone ahead first, then the nearest target all around — a player running
            // from the crowd shoots at it, not ahead.
            var move = _input.Move;
            var wanted = move.sqrMagnitude >= DeadZone * DeadZone ? move.normalized : _player.Facing;
            if (_aim.AimAssist && (TryFindAssistTarget(definition, wanted, AssistAngle, out var toTarget) ||
                                   TryFindAssistTarget(definition, wanted, 180f, out toTarget)))
                return toTarget;
            return Aim.Snap(wanted, _aim.AimMode);
        }

        /// <summary>Direction to the mouse on the floor; false without a mouse (touch, gamepad) or right at the player.</summary>
        private bool TryPointerAim(out Vector2 direction)
        {
            direction = default;
            if (!TryPointerGround(out var point)) return false;
            var offset = point - _player.Position;
            if (offset.sqrMagnitude <= 0.01f) return false;
            direction = offset.normalized;
            return true;
        }

        private bool TryPointerGround(out Vector2 point)
        {
            point = default;
            return _pointer != null && _input.LookIsPointer && _player.IsSpawned &&
                _pointer.TryGetGroundPoint(_input.Look, out point);
        }

        /// <summary>The gamepad's right stick past the dead zone; zero otherwise (and for a mouse).</summary>
        private Vector2 RightStick() =>
            !_input.LookIsPointer && _input.Look.sqrMagnitude >= DeadZone * DeadZone ? _input.Look : Vector2.zero;

        /// <summary>
        /// Best target within <paramref name="halfAngle"/> of <paramref name="wanted"/>: nearest, with off-axis targets
        /// counted farther (up to twice at the cone edge).
        /// </summary>
        private bool TryFindAssistTarget(WeaponDefinition definition, Vector2 wanted, float halfAngle, out Vector2 direction)
        {
            direction = default;
            if (wanted.sqrMagnitude <= 0f || definition.Attack == null) return false;
            wanted.Normalize();

            var origin = _player.Position;
            var floor = _player.Floor;
            var minCos = halfAngle >= 180f ? -1f : Mathf.Cos(halfAngle * Mathf.Deg2Rad);
            var bestScore = float.MaxValue;
            _targets.Collect(origin, definition.Attack.AimRange, floor, _found, wanted, minCos);
            foreach (var target in _found)
            {
                if (target.Object != null && !target.Object.IsAimTarget) continue; // barrels: shot only on purpose
                var offset = _targets.PositionOf(target) - origin;
                var distance = offset.magnitude;
                if (distance <= 1e-4f) continue;
                var toTarget = offset / distance;
                var cos = Vector2.Dot(toTarget, wanted);
                var offAxis = Mathf.Acos(Mathf.Clamp(cos, -1f, 1f)) * Mathf.Rad2Deg / halfAngle;
                var score = distance * (1f + offAxis);
                if (score >= bestScore || !_targets.IsClear(origin, origin + offset, floor)) continue;
                bestScore = score;
                direction = toTarget;
            }

            _found.Clear();
            return bestScore < float.MaxValue;
        }

        private bool WantsToAttack(WeaponRuntime weapon)
        {
            if (_throwing != null && _throwing.ConsumedAttack) return false; // that click threw
            if (_input.WasPressed(PlayerAction.Attack)) return true;
            return _input.AttackHeld && weapon.Definition.Attack != null && weapon.Definition.Attack.Automatic;
        }

        /// <summary>Whether an automatic stream should continue between damage ticks.</summary>
        public bool IsHoldingStream(WeaponRuntime weapon) =>
            weapon != null && weapon == _weapons.Active && weapon.Definition.Attack is StreamAttack { Automatic: true } &&
            _player.IsSpawned && !_player.Down && !_player.InVehicle && !_player.IsOnStairs && !_player.Stunned &&
            !weapon.IsReloading && HasRounds(weapon) &&
            ((_input.AttackHeld && _throwing?.ConsumedAttack != true) ||
             (StickAiming() && StickPastFireThreshold()));

        private static bool HasRounds(WeaponRuntime weapon) =>
            !weapon.Definition.UsesAmmo || weapon.Ammo >= weapon.Definition.Ammo.PerAttack;

        private bool HasReserve(WeaponDefinition definition) => ReserveOf(definition) > 0 || _stats?.HasSupplyReload == true;

        /// <summary>Seconds between attacks, with the run's cards.</summary>
        public float CooldownOf(WeaponDefinition definition) =>
            definition.Cooldown * (_stats != null ? _stats.CooldownFactor : 1f);

        private void UpdateTimers(WeaponRuntime weapon, float deltaTime)
        {
            weapon.IdleTime += deltaTime;
            // May go a frame below zero: the next attack keeps the remainder, so the fire rate does not depend on the
            // frame rate (0.1 s at 60 FPS would otherwise be 7 frames).
            var carry = Mathf.Min(deltaTime, MaxCooldownCarry);
            if (weapon.Cooldown > -carry)
                weapon.Cooldown = Mathf.Max(-carry, weapon.Cooldown - deltaTime);

            if (!weapon.IsReloading)
                return;

            weapon.ReloadRemaining = Mathf.Max(0f, weapon.ReloadRemaining - deltaTime);
            if (weapon.IsReloading) return;

            var definition = weapon.Definition;
            var wasEmpty = !HasRounds(weapon);
            var need = MagazineOf(definition) - weapon.Ammo;
            if (need > 0)
                weapon.Ammo += definition.Ammo.InfiniteReserve || _stats?.ConsumeSupplyReload() == true
                    ? need
                    : _ammo.Take(definition.Ammo.Ammo, need);
            if (wasEmpty && HasRounds(weapon) && !_player.Down && !_player.IsOnStairs &&
                _stats != null && _stats.FalseTargetCooldown <= 0f)
            {
                var duration = _stats.PerkValue(RunPerk.FalseTarget);
                if (duration > 0f && _deployables?.PlaceReloadDecoy(_player.Position, _player.Floor, _player.Facing, duration) == true)
                    _stats.FalseTargetCooldown = 15f;
            }
            ReloadChanged?.Invoke(weapon);
        }

        private float _attackDamageFactor = 1f;

        private bool Attack(WeaponRuntime weapon, Vector2 direction, bool useInput = false, Vector2? touchLanding = null)
        {
            if (_player.IsOnStairs) return false;

            var definition = weapon.Definition;
            var origin = _player.Position;
            var floor = _player.Floor;
            var lob = definition.Attack is ExplosiveAttack { FlightTime: > 0f };
            var landing = origin;
            if (lob)
            {
                var mortar = (ExplosiveAttack)definition.Attack;
                if (touchLanding.HasValue)
                    landing = touchLanding.Value;
                else if (useInput && TryPointerGround(out var point))
                {
                    var offset = point - origin;
                    var aim = offset.sqrMagnitude > 0.0001f ? offset.normalized : direction;
                    landing = origin + aim * Mathf.Max(offset.magnitude, mortar.MinimumRange);
                }
                else if (!TryFindLanding(mortar, origin, direction, floor, true, out landing))
                    return false;
                direction = (landing - origin).normalized;
            }

            weapon.Shots++;
            if(Has(definition,WeaponUpgrade.Ramp))
            {
                float reset=definition.UpgradeParameter("ramp_reset_seconds");
                weapon.BurstTime=weapon.IdleTime>reset?0f:weapon.BurstTime+weapon.IdleTime;
            }
            weapon.IdleTime=0f;
            weapon.Cooldown = Mathf.Min(weapon.Cooldown, 0f) + CooldownOf(definition) / (Has(definition,WeaponUpgrade.Ramp)?Mathf.Lerp(1f,definition.UpgradeParameter("ramp_max_rate_factor"),Mathf.Clamp01(weapon.BurstTime/Mathf.Max(0.01f,definition.UpgradeParameter("ramp_seconds")))):1f);
            _firingLeft = FiringLinger;
            if (definition.IsMelee && _stats != null) weapon.Cooldown /= _stats.ConsumeMeleeSpeed();
            _attackDamageFactor = definition.UsesAmmo && weapon.Ammo - definition.Ammo.PerAttack < definition.Ammo.PerAttack
                && _stats?.Has(RunPerk.LastRound) == true
                ? (MagazineOf(definition) <= definition.Ammo.PerAttack ? 1.15f : 1.5f) : 1f;
            if (_duetWeapon == weapon && !definition.IsMelee)
            {
                _attackDamageFactor *= 1.25f;
                _duetCooldown = 3f;
                _duetWeapon = null;
            }
            _stanceLeft = StanceTime;
            AimDirection = direction;
            _player.AimAt(direction);

            switch (definition.Attack)
            {
                case BulletAttack bullets:
                    var bonusPierce = _stats?.ConsumePiercingRound(definition.Id) == true ? 1 : 0;
                    var throughShot = _stats?.AdvanceThroughShot() == true;
                    var wallPiercingShot = _stats?.AdvanceWallPiercingShot() == true;
                    FireBullets(definition, bullets, origin, direction, floor, bonusPierce, primary: true,
                        throughShot: throughShot, wallPiercingShot: wallPiercingShot);
                    if (Has(definition, WeaponUpgrade.DoubleShot) && _random.NextDouble() < definition.UpgradeParameter("double_shot_chance"))
                        FireBullets(definition, bullets, origin, direction, floor, bonusPierce, primary: false);
                    break;
                case ExplosiveAttack explosive:
                    var range = lob ? Vector2.Distance(origin, landing) : explosive.Range;
                    var speed = lob ? range / explosive.FlightTime : explosive.Speed;
                    _bullets.Spawn(origin, direction, speed, explosive.DirectDamage * _attackDamageFactor, floor, range,
                        explosive: explosive, weapon: definition, blastFactor: _attackDamageFactor);
                    break;
                case StreamAttack stream:
                    Stream(definition, stream, origin, direction, floor);
                    break;
                case BeamAttack beam:
                    FireBeam(definition, beam, origin, direction, floor);
                    break;
                case ChainAttack chain:
                    Chain(definition, chain, origin, direction, floor);
                    break;
                case MeleeAttack melee:
                    Melee(definition, melee, origin, direction, floor);
                    break;
            }

            var soundRadius = definition.SoundRadius * (Has(definition, WeaponUpgrade.Silent) ? 0.5f : 1f);
            if (!definition.IsMelee && _stats?.Has(RunPerk.QuietHunt) == true) soundRadius *= 0.6f;
            _sounds.EmitPlayer(definition.IsMelee ? SoundType.Melee : SoundType.Ranged, origin, soundRadius, floor);
            if (definition.UsesAmmo)
            {
                if (_stats?.Has(RunPerk.Barrage) != true || _random.NextDouble() >= 0.2)
                    weapon.Ammo = Mathf.Max(0, weapon.Ammo - definition.Ammo.PerAttack);
                if (!HasRounds(weapon)) TryReload();
            }

            Attacked?.Invoke(weapon, direction);
            return true;
        }

        private bool TryFindLanding(ExplosiveAttack attack, Vector2 origin, Vector2 direction, int floor,
            bool autoTarget, out Vector2 landing)
        {
            landing = origin;
            if (autoTarget)
            {
                _targets.Collect(origin, attack.Range, floor, _found);
                var bestCount = 0;
                var bestDistance = float.PositiveInfinity;
                var radiusSquared = attack.Radius * attack.Radius;
                foreach (var target in _found)
                {
                    if (target.Agent < 0) continue;
                    var candidate = _targets.PositionOf(target);
                    var distance = Vector2.Distance(origin, candidate);
                    if (distance < attack.MinimumRange || distance > attack.Range) continue;
                    var count = 0;
                    foreach (var other in _found)
                    {
                        if (other.Agent < 0) continue;
                        var position = _targets.PositionOf(other);
                        if ((position - candidate).sqrMagnitude <= radiusSquared &&
                            _targets.IsClear(candidate, position, floor))
                            count++;
                    }
                    if (count < bestCount || count == bestCount && distance >= bestDistance) continue;
                    bestCount = count;
                    bestDistance = distance;
                    landing = candidate;
                }
                _found.Clear();
                if (bestCount > 0) return true;
            }

            if (direction.sqrMagnitude < 0.001f) return false;
            for (var range = attack.Range; range >= attack.MinimumRange; range -= 0.5f)
            {
                var candidate = origin + direction * range;
                if (!_targets.IsClear(candidate, candidate, floor)) continue;
                landing = candidate;
                return true;
            }
            return false;
        }

        private void FireBullets(WeaponDefinition definition, BulletAttack attack, Vector2 origin, Vector2 direction,
            int floor, int bonusPierce, bool primary, bool throughShot = false, bool wallPiercingShot = false)
        {
            var pellets = Mathf.Max(1, attack.Pellets);
            var spread = attack.Spread * (Has(definition,WeaponUpgrade.Wide)?1.5f:1f);
            for (var i = 0; i < pellets; i++)
            {
                float degrees;
                if (pellets == 1)
                {
                    degrees = ((float)_random.NextDouble() - 0.5f) * spread;
                }
                else
                {
                    // An even fan, each pellet shaken within its share.
                    var share = spread / pellets;
                    degrees = -spread * 0.5f + share * (i + 0.5f) + ((float)_random.NextDouble() - 0.5f) * share * 0.6f;
                }

                _bullets.Spawn(origin, Rotate(direction, degrees * Mathf.Deg2Rad), attack.Speed, attack.Damage * _attackDamageFactor * (Has(definition,WeaponUpgrade.FullMagazineCritical) && _weapons.Active.Ammo>=MagazineOf(definition)?2f:1f), floor,
                    attack.Range * (Has(definition,WeaponUpgrade.Range)?definition.UpgradeParameter("range_factor"):1f), attack.Pierce + bonusPierce + (throughShot ? 1 : 0) + (Has(definition,WeaponUpgrade.Pierce)?definition.ArsenalClass==ArsenalClass.Snipers?2:1:0), weapon: definition, explosiveRound: Has(definition,WeaponUpgrade.ExplosiveRounds) && _weapons.Active.Shots % Mathf.Max(1,Mathf.RoundToInt(definition.UpgradeParameter("explosive_every"))) == 0,
                    tracksPrecision: primary && i == pellets / 2 && _stats?.Has(CharacterSkills.SteadyAim) == true,
                    rollsRicochet: primary && i == pellets / 2 && _stats?.Has(RunPerk.RicochetRounds) == true,
                    armorPiercingLine: throughShot && _stats?.Has(RunPerk.ArmorPiercingLine) == true,
                    wallPiercingShot: wallPiercingShot);
            }
        }

        private void Stream(WeaponDefinition weapon, StreamAttack stream, Vector2 origin, Vector2 direction, int floor)
        {
            _targets.Collect(origin, stream.Range * (Has(weapon,WeaponUpgrade.Range)?1.3f:1f), floor, _found, direction, Mathf.Cos(stream.Angle * (Has(weapon,WeaponUpgrade.Wide)?1.5f:1f) * 0.5f * Mathf.Deg2Rad));
            foreach (var target in _found)
                if (_targets.IsClear(origin, _targets.PositionOf(target), floor))
                    _targets.Damage(target, stream.DamagePerTick * _attackDamageFactor, direction, weapon);
            _found.Clear();

            var ignite = weapon.Ignite;
            if (ignite != null && ignite.Zone != null && _zones != null)
                PlaceStreamZones(weapon, ignite, stream, origin, direction, floor);
        }

        private void FireBeam(WeaponDefinition weapon, BeamAttack beam, Vector2 origin, Vector2 direction, int floor)
        {
            BeamEnd = _targets.Spatial.QueryBlocker(origin, origin + direction * beam.Range, floor).Point;
            if (!beam.Piercing)
            {
                var hit = _targets.Segment(origin, BeamEnd, floor, CombatTarget.None);
                if (hit.Kind == CombatHitKind.Target)
                {
                    BeamEnd = hit.Point;
                    _targets.Damage(hit.Target, beam.Damage * _attackDamageFactor, direction, weapon, PlayerDamage.Precise);
                }
                return;
            }

            var distance = Vector2.Distance(origin, BeamEnd);
            if (distance <= 0f) return;
            _targets.Collect((origin + BeamEnd) * 0.5f, distance * 0.5f, floor, _found);
            foreach (var target in _found)
            {
                var position = _targets.PositionOf(target);
                var along = Vector2.Dot(position - origin, direction);
                if (along < 0f || along > distance) continue;
                var offset = position - origin - direction * along;
                var radius = _targets.RadiusOf(target);
                if (offset.sqrMagnitude <= radius * radius && _targets.IsClear(origin, position, floor))
                    _targets.Damage(target, beam.Damage * _attackDamageFactor, direction, weapon, PlayerDamage.Precise);
            }
            _found.Clear();
        }

        private void PlaceStreamZones(WeaponDefinition weapon, IgniteCellsModule ignite, StreamAttack stream,
            Vector2 origin, Vector2 direction, int floor)
        {
            var grid = _zones.Grid;
            var cos = Mathf.Cos(stream.Angle * 0.5f * Mathf.Deg2Rad);
            var range = stream.Range;
            var source = ignite.MaxCells > 0 ? weapon.Id : null;
            var remainingCells = source == null ? 0 : _zones.RemainingWeaponCells(source, ignite.MaxCells);
            var duration = ignite.Duration * (1f + 0.5f * (_upgrades?.Count(weapon, WeaponUpgrade.Duration) ?? 0));
            var reach = Mathf.CeilToInt(range);
            var cx = Mathf.FloorToInt(origin.x + 0.5f);
            var cy = Mathf.FloorToInt(origin.y + 0.5f);
            for (var y = cy - reach; y <= cy + reach; y++)
            for (var x = cx - reach; x <= cx + reach; x++)
            {
                var cell = new GridPosition(x, y, floor);
                if (!grid.IsInside(cell) || !ignite.AllowNonFlammable && !grid.Has(cell, CellFlags.Flammable)) continue;
                var offset = new Vector2(x, y) - origin;
                var distance = offset.magnitude;
                // The player's own cell burns when they stand in a bush; the rest must be in the cone.
                if (distance < ignite.MinimumDistance || distance > range ||
                    distance > 0.5f && Vector2.Dot(offset / distance, direction) < cos) continue;
                if (distance > 0.5f && !_targets.IsClear(origin, new Vector2(x, y), floor)) continue;
                _zones.PlaceFromWeapon(cell, ignite.Zone, duration, ignite.Strength, source, ref remainingCells);
            }
        }

        private void Chain(WeaponDefinition weapon, ChainAttack chain, Vector2 origin, Vector2 direction, int floor)
        {
            ChainCount = 0;
            _chainPoints[ChainCount++] = origin;
            var hits = 0;
            var from = origin;
            var damage = chain.Damage * _attackDamageFactor;
            var target = Nearest(from, chain.Range, floor, direction, Mathf.Cos(chain.AimAngle * Mathf.Deg2Rad), hits);
            if (!target.IsValid)
            {
                // A miss: the bolt goes straight until a wall or its reach.
                var end = origin + direction * chain.Range;
                var hit = _targets.Segment(origin, end, floor);
                _chainPoints[ChainCount++] = hit.Kind == CombatHitKind.Blocker ? hit.Point : end;
                return;
            }

            while (target.IsValid)
            {
                var at = _targets.PositionOf(target);
                _chainTargets[hits++] = target;
                _chainPoints[ChainCount++] = at;
                _targets.Damage(target, damage, (at - from).normalized, weapon);
                if (hits > chain.Jumps + (Has(weapon,WeaponUpgrade.Chain)?2:0) || ChainCount >= MaxChainPoints) break;
                damage *= chain.JumpFalloff;
                from = at;
                target = Nearest(from, chain.JumpRange, floor, Vector2.zero, -1f, hits);
            }
        }

        /// <summary>The nearest living target in the cone, not behind a wall and not among the first <paramref name="skip"/> chain targets.</summary>
        private CombatTarget Nearest(Vector2 from, float range, int floor, Vector2 direction, float cosHalfAngle, int skip)
        {
            _targets.Collect(from, range, floor, _found, direction, cosHalfAngle);
            var best = CombatTarget.None;
            var bestDistance = float.MaxValue;
            foreach (var candidate in _found)
            {
                var already = false;
                for (var i = 0; i < skip; i++)
                    if (_chainTargets[i].Equals(candidate)) already = true;
                if (already || !_targets.IsAlive(candidate)) continue;
                var distance = (_targets.PositionOf(candidate) - from).sqrMagnitude;
                if (distance >= bestDistance || !_targets.IsClear(from, _targets.PositionOf(candidate), floor)) continue;
                bestDistance = distance;
                best = candidate;
            }

            _found.Clear();
            return best;
        }

        private void Melee(WeaponDefinition weapon, MeleeAttack melee, Vector2 origin, Vector2 direction, int floor)
        {
            var breakthrough = _stats != null && _stats.BreakthroughTime > 0f;
            if (breakthrough) _stats.BreakthroughTime = 0f;
            var damage = melee.Damage * (breakthrough ? 1.75f : 1f);
            _meleeTargets.Clear();
            _meleeHits.Clear();
            _targets.Collect(origin, melee.Range, floor, _found, direction, Mathf.Cos(melee.Arc * (Has(weapon,WeaponUpgrade.Wide)?1.5f:1f) * 0.5f * Mathf.Deg2Rad));
            foreach (var target in _found)
                if (_targets.IsClear(origin, _targets.PositionOf(target), floor))
                    _meleeTargets.Add(target);
            _found.Clear();

            foreach (var target in _meleeTargets)
            {
                if (target.Object != null) _meleeHits.Add(target.Object);
                _targets.Damage(target, damage, direction, weapon, PlayerDamage.Precise);
                if (breakthrough) _targets.PushMonster(target, direction * 8f);
            }

            LastIceHit = null;
            var door = FrozenDoorInFront(melee, direction);
            if (door != null)
            {
                LastIceHit = door;
                _doors.HitIce(door.Id);
                _sounds.EmitPlayer(SoundType.Door, new Vector2(door.Position.X, door.Position.Y), melee.SoundRadius, door.Position.Floor);
            }
        }

        /// <summary>
        /// The frozen door in a neighbouring cell the attack points at (within the melee arc), whose near face is in
        /// melee range.
        /// </summary>
        private DoorData FrozenDoorInFront(MeleeAttack melee, Vector2 direction)
        {
            DoorData best = null;
            var bestDot = Mathf.Max(Mathf.Cos(melee.Arc * 0.5f * Mathf.Deg2Rad), 0.1f);
            var origin = _player.Position;
            foreach (var side in DirectionExtensions.All)
            {
                var cell = _player.Cell.Neighbour(side);
                if (!_doors.TryGetDoor(cell, out var door) || !_doors.IsFrozen(door.Id))
                    continue;

                var offset = new Vector2(cell.X, cell.Y) - origin;
                var face = Mathf.Max(Mathf.Abs(offset.x), Mathf.Abs(offset.y)) - 0.5f;
                var dot = Vector2.Dot(offset.normalized, direction);
                if (face > melee.Range || dot < bestDot)
                    continue;

                best = door;
                bestDot = dot;
            }

            return best;
        }

        private static Vector2 Rotate(Vector2 v, float radians)
        {
            var cos = Mathf.Cos(radians);
            var sin = Mathf.Sin(radians);
            return new Vector2(v.x * cos - v.y * sin, v.x * sin + v.y * cos);
        }
    }
}
