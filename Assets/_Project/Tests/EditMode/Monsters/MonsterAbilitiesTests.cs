using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using Purge.Core.Definitions;
using Purge.Core.Cards;
using Purge.Core.Content;
using Purge.Gameplay.Run;
using Purge.Gameplay.Throwing;
using Purge.Core.Effects;
using Purge.Core.Grid;
using Purge.Core.Horde;
using Purge.Core.Level;
using Purge.Core.Monsters;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Doors;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Grid;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Level;
using Purge.Gameplay.Player;
using Purge.Gameplay.Sound;
using Purge.Gameplay.Spatial;
using Purge.Tests.EditMode.Player;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Purge.Tests.EditMode.Monsters
{
    /// <summary>Stage 5c: abilities (warning, projectiles, strike, breaking), ranged tactics, states on the player.</summary>
    public class MonsterAbilitiesTests
    {
        private const float Dt = 1f / 60f;
        private static readonly Vector2 PlayerAt = new Vector2(5f, 10f);

        private readonly List<Object> _created = new List<Object>();
        private LevelData _level;
        private LevelGrid _grid;
        private PlayerDefinition _playerDefinition;
        private DoorSystem _doors;
        private LevelPassability _passability;
        private PlayerSystem _player;
        private FakePlayerInput _input;
        private PlayerHealth _health;
        private CombatTargets _targets;
        private StressTestDefinition _stress;
        private HordeDefinition _hordeData;
        private MonsterDefinition _monster;
        private HordeSystem _horde;
        private StatusSystem _statuses;
        private ZoneSystem _zones;
        private EffectSystem _effects;
        private PlayerStatusSystem _playerStatuses;
        private MonsterAbilities _abilities;

        private sealed class Aim : IAimSettings
        {
            public AimMode AimMode => AimMode.Free;
            public bool AimAssist => false;
        }

        /// <summary>40×21 open floor, a wall x = 3..8 at y = 13 (north of the player at (5, 10)).</summary>
        [SetUp]
        public void SetUp()
        {
            _level = ScriptableObject.CreateInstance<LevelData>();
            var geometry = new LevelGeometry(40, 21);
            for (var y = 1; y < 20; y++)
            for (var x = 1; x < 39; x++)
                geometry.SetCell(new GridPosition(x, y), y == 13 && x >= 3 && x <= 8 ? CellType.Wall : CellType.Floor);
            _level.ReplaceGeometry(geometry);
            _level.MutablePlayerStarts.Add(new PlayerStartData("start_1", new GridPosition(5, 10)));

            _stress = ScriptableObject.CreateInstance<StressTestDefinition>();
            _created.Add(_stress);
            _level.StressTest = _stress;
            _hordeData = ScriptableObject.CreateInstance<HordeDefinition>();
            _created.Add(_hordeData);
            _level.Horde = _hordeData;
            _monster = ScriptableObject.CreateInstance<MonsterDefinition>();
            _monster.Configure("shooter", MonsterRank.Officer, MonsterBiome.Common,
                new MonsterStats { MaxHp = 100f, Speed = 3f, AttackReach = 0.8f, Damage = 5 });
            _monster.SetPerception(MonsterPerception.Hunter);
            _created.Add(_monster);
            _stress.ConfigureSandbox(true, 0, 0);
            _hordeData.ConfigureMonsters(new[] { new HordeSpawn(_monster, 1f) });

            _playerDefinition = ScriptableObject.CreateInstance<PlayerDefinition>();
            _playerDefinition.Configure(moveSpeed: 3f, bodyHalfSize: 0.3f, cornerAssist: 0.35f);
            _grid = new LevelGrid(_level.Geometry);
            _doors = new DoorSystem(_level);
            _passability = new LevelPassability(_grid, _doors);
            _input = new FakePlayerInput();
            _player = new PlayerSystem(_level, _playerDefinition, _input, _passability, new OccupancyMap(_grid),
                new LevelLaunchOptions(startIndex: 0), new Aim());
            _health = new PlayerHealth(_playerDefinition);
            _player.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        [TearDown]
        public void TearDown()
        {
            _horde?.Dispose();
            _statuses?.Dispose();
            _horde = null;
            _statuses = null;
            Object.DestroyImmediate(_level);
            Object.DestroyImmediate(_playerDefinition);
            foreach (var created in _created) Object.DestroyImmediate(created);
            _created.Clear();
        }

        private void Build(RunStats runStats = null, Deployables deployables = null)
        {
            _horde = new HordeSystem(_level, _grid, _passability, _doors, _player, _health, new SoundEventBus(), deployables: deployables, runStats: runStats);
            _horde.GodMode = false;
            _targets = new CombatTargets(new SpatialQueryService(_grid, _doors), _horde);
            _statuses = new StatusSystem(_horde, _targets);
            _zones = new ZoneSystem(_grid, _doors, _targets, _horde, _statuses, _player, _health);
            _effects = new EffectSystem(_targets, _zones, _statuses, new SoundEventBus());
            _playerStatuses = new PlayerStatusSystem(_player, _health, _zones, _horde);
            _abilities = new MonsterAbilities(_horde, _targets, _player, _health, _playerStatuses, _effects, runStats, deployables);
            _horde.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
            _abilities.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
            _statuses.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
            _zones.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        private void Tick(float seconds)
        {
            for (var t = 0f; t < seconds; t += Dt)
            {
                _playerStatuses.Tick(Dt);
                _player.Tick(Dt);
                _horde.Tick(Dt);
                _abilities.Tick(Dt);
                _statuses.Tick(Dt);
                _zones.Tick(Dt);
            }
        }

        private int Spawn(float x, float y)
        {
            var agent = _horde.SpawnAt(new Vector2(x, y), MonsterPerception.Hunter);
            Assert.That(agent, Is.GreaterThanOrEqualTo(0));
            return agent;
        }

        private static ProjectileAbility Shot(ProjectileForm form = ProjectileForm.Straight) => new ProjectileAbility
        {
            Form = form, FirstDelay = 0f, Warning = 0.5f, Recovery = 0.2f, Cooldown = 10f, MinRange = 0f, MaxRange = 12f,
            Speed = 20f, Damage = 10f, Range = 14f,
        };

        private ZoneDefinition AcidZone(out StatusDefinition acid)
        {
            acid = ScriptableObject.CreateInstance<StatusDefinition>();
            acid.Configure("acid", new DamageOverTimeStatus { DamagePerSecond = 20f });
            _created.Add(acid);
            var zone = ScriptableObject.CreateInstance<ZoneDefinition>();
            zone.Configure("acid_zone", new ZoneStatus { Status = acid, Duration = 1f });
            _created.Add(zone);
            return zone;
        }

        [Test]
        public void Intercept_ConsumesTheBulletAndProjectileAndRestoresTheCooldown()
        {
            _monster.SetAbilities(Shot());
            var stats = new RunStats();
            using var cards = new CardSystem(null, stats, _health, _player, null, null, null);
            var card = ScriptableObject.CreateInstance<CardDefinition>();
            card.Configure("intercept", Rarity.Rare, 3,
                new CardPerk { Perk = RunPerk.Intercept, FirstLevelValue = 6f, ValuePerUpgrade = -2f });
            _created.Add(card);
            cards.Apply(card);
            cards.Apply(card);
            Build(stats);
            Spawn(PlayerAt.x + 7f, PlayerAt.y);
            for (var frame = 0; frame < 60 && _abilities.ProjectileCount == 0; frame++)
                Tick(Dt);
            Assert.That(_abilities.ProjectileCount, Is.EqualTo(1));

            var weapon = TrajectoryWeapon();
            using var bullets = new BulletSystem(_targets, stats: stats, monsterAbilities: _abilities);
            var reason = BulletEnd.Cleared;
            bullets.Ended += (_, _, end) => reason = end;
            bullets.Spawn(PlayerAt, Vector2.right, 30f, 10f, floor: 1, weapon: weapon);
            bullets.Tick(0.2f);
            Assert.That(_abilities.ProjectileCount, Is.EqualTo(1));
            bullets.Spawn(PlayerAt, Vector2.right, 30f, 10f, weapon: weapon);
            bullets.Tick(0.2f);

            Assert.That(reason, Is.EqualTo(BulletEnd.Intercepted));
            Assert.That(_abilities.ProjectileCount, Is.Zero);
            Assert.That(_health.Current, Is.EqualTo(_health.Max));
            Assert.That(cards.PerkState.InterceptCooldown, Is.EqualTo(4f));
            var saved = cards.PerkState;
            cards.RestorePerks(default);
            cards.RestorePerks(saved);
            cards.Tick(1f);
            Assert.That(cards.PerkState.InterceptCooldown, Is.EqualTo(3f));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WallPiercingShot_OneWallPasses_TwoCellsStopTheBullet(bool thick)
        {
            if (thick)
            {
                _level.Geometry.SetCell(new GridPosition(5, 14), CellType.Wall);
                _grid = new LevelGrid(_level.Geometry);
                _passability = new LevelPassability(_grid, _doors);
            }
            Build();
            using var bullets = new BulletSystem(_targets);
            var reason = BulletEnd.Cleared;
            bullets.Ended += (_, _, end) => reason = end;
            var bullet = bullets.Spawn(PlayerAt, Vector2.up, 10f, 20f, range: 8f,
                weapon: TrajectoryWeapon(), wallPiercingShot: true);
            bullets.Tick(0.5f);

            if (thick)
            {
                Assert.That(reason, Is.EqualTo(BulletEnd.Blocked));
                Assert.That(bullets.Active, Is.Empty);
                return;
            }

            bullets.Tick(0.25f);
            Assert.That(bullet.Position.y, Is.GreaterThan(13.5f));
            Assert.That(bullet.Damage, Is.EqualTo(10f));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReturnBullet_OnlyEvolutionReturnsThroughTheSameWall(bool evolved)
        {
            var stats = new RunStats();
            using var cards = new CardSystem(null, stats, _health, _player, null, null, null);
            GrantPerk(cards, RunPerk.ReturnBullet);
            if (evolved) GrantPerk(cards, RunPerk.ReverseWallShot);
            Build(stats);

            using var bullets = new BulletSystem(_targets, stats: stats);
            var reason = BulletEnd.Cleared;
            Vector2 endPoint = default;
            bullets.Ended += (_, point, end) => { reason = end; endPoint = point; };
            var bullet = bullets.Spawn(PlayerAt, Vector2.up, 10f, 20f, range: 6f,
                weapon: TrajectoryWeapon(), wallPiercingShot: true);
            bullets.Tick(0.5f);
            bullets.Tick(0.5f);
            Assert.That(bullet.Direction, Is.EqualTo(Vector2.down));
            Assert.That(bullet.Damage, Is.EqualTo(5f));
            bullets.Tick(0.75f);
            Assert.That(reason, Is.EqualTo(evolved ? BulletEnd.Expired : BulletEnd.Blocked));
            Assert.That(endPoint.y, Is.EqualTo(evolved ? PlayerAt.y : 13.5f).Within(0.001f));
        }

        private sealed class TrajectoryTarget : IDamageable
        {
            public string Id => "trajectory_target";
            public Vector2 Position => new Vector2(5f, 15f);
            public float Radius => 0.5f;
            public bool IsAlive => true;
            public float DamageTaken { get; private set; }

            public void ApplyDamage(float amount, Vector2 direction) => DamageTaken += amount;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReverseWallShot_CanHitTheSameTargetOnTheWayBack(bool evolved)
        {
            var stats = new RunStats();
            using var cards = new CardSystem(null, stats, _health, _player, null, null, null);
            GrantPerk(cards, RunPerk.ReturnBullet);
            if (evolved) GrantPerk(cards, RunPerk.ReverseWallShot);
            Build(stats);
            var target = new TrajectoryTarget();
            ((SpatialQueryService)_targets.Spatial).Add(target);

            using var bullets = new BulletSystem(_targets, stats: stats);
            bullets.Spawn(PlayerAt, Vector2.up, 10f, 20f, range: 8f,
                weapon: TrajectoryWeapon(), wallPiercingShot: true);
            bullets.Tick(0.5f);
            bullets.Tick(0.5f);
            Assert.That(target.DamageTaken, Is.EqualTo(10f));
            bullets.Tick(0.5f);
            Assert.That(target.DamageTaken, Is.EqualTo(evolved ? 15f : 10f));
            Assert.That(bullets.Active, Is.Empty);
        }

        private WeaponDefinition TrajectoryWeapon()
        {
            var weapon = ScriptableObject.CreateInstance<WeaponDefinition>();
            weapon.Configure("trajectory_weapon", new BulletAttack());
            _created.Add(weapon);
            return weapon;
        }

        [Test]
        public void FreezeFrame_DelaysTheOfficerOnce_AndTargetSwapRedirectsTheShot()
        {
            var shot = Shot();
            _monster.SetAbilities(shot);
            var stats = new RunStats();
            using var cards = new CardSystem(null, stats, _health, _player, null, null, null);
            GrantPerk(cards, RunPerk.FreezeFrame);
            GrantPerk(cards, RunPerk.TargetSwap);
            var decoy = ScriptableObject.CreateInstance<ThrowableDefinition>();
            decoy.Configure("decoy", 1, 8f, new DeployableEffect());
            _created.Add(decoy);
            var content = ScriptableObject.CreateInstance<ContentCatalog>();
            content.MutableItems.Add(decoy);
            _created.Add(content);
            var deployables = new Deployables(content: content);
            Build(stats, deployables);
            var shooter = Spawn(12f, 10f);
            var bait = new Vector2(12f, 7f);
            deployables.Restore(decoy, new DeployedItem
            {
                ThrowableId = decoy.Id, Position = bait, Remaining = 4f, Facing = Vector2.up, FromReload = true
            });
            var gun = ScriptableObject.CreateInstance<WeaponDefinition>();
            gun.Configure("gun", new BulletAttack { Damage = 1f, Speed = 50f });
            _created.Add(gun);
            using var damage = new RunDamage(stats, _targets, _statuses, _horde, abilities: _abilities);
            damage.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
            var impact = Vector2.zero;
            _abilities.ProjectileEnded += (at, _, _, _, _) => impact = at;

            Tick(0.3f);
            Assert.That(_abilities.Phases[shooter], Is.EqualTo(AbilityPhase.Warning));
            var target = CombatTarget.OfAgent(shooter);
            _targets.Damage(target, 1f, Vector2.right, gun, PlayerDamage.Bullet);
            _targets.Damage(target, 1f, Vector2.right, gun, PlayerDamage.Bullet);
            Tick(0.55f);
            Assert.That(_abilities.Casts, Is.Zero);
            Tick(0.85f);
            Assert.That(_abilities.Casts, Is.EqualTo(1));
            Assert.That(_health.Current, Is.EqualTo(_health.Max));
            Assert.That(Vector2.Distance(impact, bait), Is.LessThan(0.05f));
        }

        private void GrantPerk(CardSystem cards, RunPerk perk)
        {
            var card = ScriptableObject.CreateInstance<CardDefinition>();
            card.Configure(perk.ToString(), Rarity.Rare, 1, new CardPerk { Perk = perk });
            _created.Add(card);
            cards.Apply(card);
        }

        [Test]
        public void BlindSpot_EnemyFinishesTheSwingBeforeChasingAgain()
        {
            var stats = new RunStats();
            using var cards = new CardSystem(null, stats, _health, _player, null, null, null);
            GrantPerk(cards, RunPerk.BlindSpot);
            Build(stats);
            var agent = Spawn(PlayerAt.x + 0.7f, PlayerAt.y);
            Tick(0.05f);
            Assert.That(_horde.States[agent], Is.EqualTo(HordeAgentState.Attacking));
            _input.Move = Vector2.left;
            Tick(0.9f);
            _input.Move = Vector2.zero;
            Assert.That(_horde.PlayerHits, Is.Zero);
            Assert.That(_horde.States[agent], Is.EqualTo(HordeAgentState.Attacking), "the miss leaves a recovery window");
            Tick(0.9f);
            Assert.That(_horde.States[agent], Is.EqualTo(HordeAgentState.Moving));
        }

        [Test]
        public void BrokenOrder_OnlyBulletKillsScatterTheThreeClosestRankAndFile()
        {
            var stats = new RunStats();
            using var cards = new CardSystem(null, stats, _health, _player, null, null, null);
            GrantPerk(cards, RunPerk.BrokenOrder);
            var mass = ScriptableObject.CreateInstance<MonsterDefinition>();
            mass.Configure("mass", MonsterRank.Mass, MonsterBiome.Common, new MonsterStats { MaxHp = 30f, Speed = 3f });
            _created.Add(mass);
            _hordeData.ConfigureMonsters(new[] { new HordeSpawn(_monster, 1f), new HordeSpawn(mass, 1f) });
            Build(stats);
            var officer = _horde.SpawnAt(new Vector2(17f, 8f), MonsterPerception.Hunter, _horde.KindIndexOf(_monster));
            var officer2 = _horde.SpawnAt(new Vector2(17f, 10f), MonsterPerception.Hunter, _horde.KindIndexOf(_monster));
            var kind = _horde.KindIndexOf(mass);
            var nearest = _horde.SpawnAt(new Vector2(17f, 11f), MonsterPerception.Hunter, kind);
            var second = _horde.SpawnAt(new Vector2(17f, 12f), MonsterPerception.Hunter, kind);
            var third = _horde.SpawnAt(new Vector2(17f, 13f), MonsterPerception.Hunter, kind);
            var fourth = _horde.SpawnAt(new Vector2(17f, 14f), MonsterPerception.Hunter, kind);
            var gun = ScriptableObject.CreateInstance<WeaponDefinition>();
            gun.Configure("gun", new BulletAttack { Damage = 150f, Speed = 50f });
            _created.Add(gun);
            using var damage = new RunDamage(stats, _targets, _statuses, _horde, abilities: _abilities);
            damage.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();

            Assert.That(_horde.Damage(officer, 150f), Is.True);
            Assert.That(_horde.CannotAim(nearest), Is.False);
            Assert.That(_targets.Damage(CombatTarget.OfAgent(officer2), 150f, Vector2.right, gun, PlayerDamage.Bullet), Is.True);
            Assert.That(_horde.CannotAim(nearest), Is.True);
            Assert.That(_horde.CannotAim(second), Is.True);
            Assert.That(_horde.CannotAim(third), Is.True);
            Assert.That(_horde.CannotAim(fourth), Is.False);
            Tick(2.1f);
            Assert.That(_horde.CannotAim(nearest), Is.False);
        }

        [Test]
        public void StraightShot_WarnsWhileStanding_ThenHitsThePlayer_FromItsSide()
        {
            _monster.SetAbilities(Shot());
            Build();
            var shooter = Spawn(12f, 10f);
            var hurtFrom = Vector2.zero;
            _health.Hurt += (amount, source) => hurtFrom = source;

            Tick(0.3f);
            Assert.That(_abilities.Phases[shooter], Is.EqualTo(AbilityPhase.Warning));
            Assert.That(_horde.Casting[shooter], Is.True, "stands while it warns");
            Assert.That(_health.Current, Is.EqualTo(_health.Max), "nothing yet: only the warning");

            Tick(0.8f);
            Assert.That(_abilities.Casts, Is.EqualTo(1));
            Assert.That(_health.Current, Is.EqualTo(_health.Max - 10));
            Assert.That(hurtFrom.x, Is.GreaterThan(PlayerAt.x), "the blow came from the east");
            Assert.That(_horde.Casting[shooter], Is.False, "back to the chase after the recovery");
        }

        [Test]
        public void PlainAttack_HurtsThePlayer_FromItsSide()
        {
            // Stage 6e2: the HUD's damage arc also for an ordinary blow, not only abilities.
            _monster.SetAbilities();
            Build();
            Spawn(PlayerAt.x + 0.7f, PlayerAt.y);
            var hurts = 0;
            var hurtFrom = Vector2.zero;
            _health.Hurt += (amount, source) =>
            {
                hurts++;
                hurtFrom = source;
            };

            Tick(2f);
            Assert.That(hurts, Is.GreaterThan(0));
            Assert.That(hurtFrom.x, Is.GreaterThan(PlayerAt.x), "the blow came from the east");
        }

        [Test]
        public void NoCast_WithoutLineOfSight()
        {
            _monster.SetAbilities(Shot());
            Build();
            Spawn(5f, 16f); // behind the wall north of the player
            Tick(1f);
            Assert.That(_abilities.Casts, Is.Zero);
            Assert.That(_health.Current, Is.EqualTo(_health.Max));
        }

        [Test]
        public void Fan_ShootsItsCount()
        {
            var fan = Shot(ProjectileForm.Fan);
            fan.Count = 3;
            fan.Speed = 2f; // slow: still flying when counted
            _monster.SetAbilities(fan);
            Build();
            Spawn(14f, 10f);
            Tick(0.6f);
            Assert.That(_abilities.ProjectileCount, Is.EqualTo(3));
        }

        [Test]
        public void Wall_StopsAStraightShot()
        {
            var shot = Shot();
            shot.NeedsSight = false;
            _monster.SetAbilities(shot);
            Build();
            Spawn(5f, 16f);
            Tick(1.5f);
            Assert.That(_abilities.Casts, Is.EqualTo(1));
            Assert.That(_health.Current, Is.EqualTo(_health.Max), "the wall took it");
            Assert.That(_abilities.ProjectileCount, Is.Zero);
        }

        [Test]
        public void Arc_LandsWherePlayerStood_LeavesAHostileZoneThatEatsThePlayer()
        {
            var spit = Shot(ProjectileForm.Arc);
            spit.Damage = 0f;
            spit.SetImpact(new PlaceZoneEffect { Zone = AcidZone(out var acid), Duration = 3f });
            _monster.SetAbilities(spit);
            Build();
            Spawn(12f, 10f);

            Tick(1.2f);
            Assert.That(_abilities.Casts, Is.EqualTo(1));
            Assert.That(_zones.IsHostileAt(_grid.ToIndex(_player.Cell)), Is.True, "a monsters' puddle under the player");
            Tick(0.6f);
            Assert.That(_playerStatuses.Left(acid), Is.GreaterThan(0f));
            Assert.That(_health.Current, Is.LessThan(_health.Max), "acid eats away");
        }

        [Test]
        public void Stun_BreaksTheCast()
        {
            _monster.SetAbilities(Shot());
            Build();
            var shooter = Spawn(12f, 10f);
            var stun = ScriptableObject.CreateInstance<StatusDefinition>();
            stun.Configure("stun", new StunStatus());
            _created.Add(stun);

            Tick(0.2f);
            Assert.That(_abilities.Phases[shooter], Is.EqualTo(AbilityPhase.Warning));
            _statuses.Apply(CombatTarget.OfAgent(shooter), stun, 2f);
            Tick(0.6f);
            Assert.That(_abilities.Phases[shooter], Is.EqualTo(AbilityPhase.None));
            Assert.That(_abilities.Casts, Is.Zero);
            Assert.That(_health.Current, Is.EqualTo(_health.Max));
        }

        [Test]
        public void Strike_HitsThePlayerInFront_NotOneOutOfReach()
        {
            _monster.SetAbilities(new StrikeAbility
            {
                FirstDelay = 0f, Warning = 0.4f, Cooldown = 10f, MinRange = 0f, MaxRange = 2.5f, Reach = 2f, Angle = 90f, Damage = 20f,
            });
            Build();
            Spawn(6.6f, 10f);
            Tick(0.8f);
            Assert.That(_abilities.Casts, Is.EqualTo(1));
            Assert.That(_health.Current, Is.EqualTo(_health.Max - 20));
        }

        [Test]
        public void GodMode_SparesThePlayer()
        {
            _monster.SetAbilities(Shot());
            Build();
            _horde.GodMode = true;
            Spawn(12f, 10f);
            Tick(1.2f);
            Assert.That(_abilities.Casts, Is.EqualTo(1));
            Assert.That(_health.Current, Is.EqualTo(_health.Max));
        }

        [Test]
        public void Ranged_StopsAtItsHoldRange_AndStepsBackFromAClosePlayer()
        {
            _monster.Stats.HoldRange = 7f;
            _monster.Stats.RetreatRange = 3f;
            Build();
            var far = Spawn(20f, 10f);
            var near = Spawn(7f, 10f);
            Tick(4f);

            var farDistance = (_horde.Positions[far] - _player.Position).magnitude;
            var nearDistance = (_horde.Positions[near] - _player.Position).magnitude;
            Assert.That(farDistance, Is.InRange(5.5f, 7.2f), "came within its range and stood");
            Assert.That(nearDistance, Is.GreaterThanOrEqualTo(2.9f), "stepped back");
        }

        [Test]
        public void Ranged_CorneredAgainstAWall_FightsInMelee()
        {
            _monster.Stats.HoldRange = 7f;
            _monster.Stats.RetreatRange = 3f;
            Build();
            var cornered = Spawn(5f, 12f); // the wall at y = 13 behind it
            Tick(3f);
            Assert.That(_horde.States[cornered], Is.EqualTo(HordeAgentState.Attacking));
        }

        [Test]
        public void OnDemandKind_NeverInTheWaves_ButSpawnsWhenAsked()
        {
            var officer = ScriptableObject.CreateInstance<MonsterDefinition>();
            officer.Configure("officer", MonsterRank.Officer, MonsterBiome.Common, new MonsterStats());
            _created.Add(officer);
            _hordeData.SetOnDemandMonsters(new[] { officer });
            _stress.ConfigureSandbox(true, 0, 20);
            Build();

            var kind = _horde.KindIndexOf(officer);
            Assert.That(kind, Is.GreaterThan(0));
            for (var i = 0; i < _horde.HighWater; i++)
                Assert.That(_horde.Kinds[i], Is.Not.EqualTo(kind), "weight 0: not in the waves");
            var slot = _horde.SpawnKind(new Vector2(20f, 10f), kind);
            Assert.That(slot, Is.GreaterThanOrEqualTo(0));
            Assert.That(_horde.DefinitionOf(slot), Is.SameAs(officer));
        }

        [Test]
        public void PlayerStatuses_SlowAndStun_ThenImmunityToControl()
        {
            Build();
            var slow = ScriptableObject.CreateInstance<StatusDefinition>();
            slow.Configure("slow", new SlowStatus { SpeedFactor = 0.5f });
            var stun = ScriptableObject.CreateInstance<StatusDefinition>();
            stun.Configure("stun", new StunStatus());
            _created.Add(slow);
            _created.Add(stun);

            Assert.That(_playerStatuses.Apply(slow, 1f), Is.True);
            Assert.That(_player.StatusSpeed, Is.EqualTo(0.5f).Within(1e-4f));

            Assert.That(_playerStatuses.Apply(stun, 0.5f), Is.True);
            Assert.That(_player.Stunned, Is.True);
            Assert.That(_playerStatuses.Apply(stun, 2f), Is.False, "a control state is not renewed while it holds");

            Tick(0.6f);
            Assert.That(_player.Stunned, Is.False);
            Assert.That(_playerStatuses.IsImmune, Is.True);
            Assert.That(_playerStatuses.Apply(stun, 1f), Is.False, "immune for a while after it");
            Assert.That(_playerStatuses.Apply(slow, 1f), Is.True, "a slow is not control");

            Tick(PlayerStatusSystem.ControlImmunity + 0.1f);
            Assert.That(_playerStatuses.Apply(stun, 0.5f), Is.True);
        }
    }
}
