using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using Purge.Core.Cards;
using Purge.Core.Content;
using Purge.Core.Definitions;
using Purge.Core.Effects;
using Purge.Core.Grid;
using Purge.Core.Horde;
using Purge.Core.Level;
using Purge.Core.Monsters;
using Purge.Core.Waves;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Doors;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Grid;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Level;
using Purge.Gameplay.Pickups;
using Purge.Gameplay.Player;
using Purge.Gameplay.Run;
using Purge.Gameplay.Sound;
using Purge.Gameplay.Spatial;
using Purge.Gameplay.Throwing;
using Purge.Gameplay.Waves;
using Purge.Gameplay.Weapons;
using Purge.Tests.EditMode.Player;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Purge.Tests.EditMode.Monsters
{
    /// <summary>Stage 6c: experience of the run, the cards' offer, their stats, damage and the magnet.</summary>
    public class CardTests
    {
        private const float Dt = 1f / 30f;

        private readonly List<Object> _created = new List<Object>();
        private LevelData _level;
        private PlayerDefinition _playerDefinition;
        private CardDeck _deck;
        private RunExperience _experience;
        private CardSystem _cards;
        private RunStats _stats;
        private PlayerSystem _player;
        private PlayerHealth _health;
        private PickupSystem _pickups;
        private ThrowableSlot _slot;
        private AmmoStock _ammo;
        private LevelRuntime _runtime;
        private HordeSystem _horde;
        private CombatTargets _targets;
        private StatusSystem _statuses;
        private RunDamage _damage;
        private StatusDefinition _burning;
        private StatusDefinition _slow;
        private StatusDefinition _poison;

        private sealed class Aim : IAimSettings
        {
            public AimMode AimMode => AimMode.Free;
            public bool AimAssist => false;
        }

        [SetUp]
        public void SetUp()
        {
            _level = ScriptableObject.CreateInstance<LevelData>();
            var geometry = new LevelGeometry(30, 30);
            for (var y = 1; y < 29; y++)
            for (var x = 1; x < 29; x++)
                geometry.SetCell(new GridPosition(x, y), CellType.Floor);
            _level.ReplaceGeometry(geometry);
            _level.MutablePlayerStarts.Add(new PlayerStartData("start_1", new GridPosition(15, 15)));
            _playerDefinition = Create<PlayerDefinition>();
            _playerDefinition.Configure(moveSpeed: 3f, bodyHalfSize: 0.3f, cornerAssist: 0.35f);
            _deck = Create<CardDeck>();
            _deck.Configure(10f, 1.25f, 3);
        }

        [TearDown]
        public void TearDown()
        {
            _cards?.Dispose();
            _experience?.Dispose();
            _pickups?.Dispose();
            _statuses?.Dispose();
            _damage?.Dispose();
            _cards = null;
            _experience = null;
            _pickups = null;
            Object.DestroyImmediate(_level);
            foreach (var created in _created) Object.DestroyImmediate(created);
            _created.Clear();
        }

        private T Create<T>() where T : ScriptableObject
        {
            var created = ScriptableObject.CreateInstance<T>();
            _created.Add(created);
            return created;
        }

        private CardDefinition Card(string id, Rarity rarity, int maxLevel, params CardModule[] modules)
        {
            var card = Create<CardDefinition>();
            card.Configure(id, rarity, maxLevel, modules);
            return card;
        }

        private CardDefinition StatCard(string id, RunStat stat, float perLevel, int maxLevel = 5) =>
            Card(id, Rarity.Common, maxLevel, new StatCard { Stat = stat, PerLevel = perLevel });

        /// <summary>A run level (waves) with the deck's cards.</summary>
        private void Run(params CardDefinition[] cards) => Run(CharacterSkills.None, cards);

        private void Run(CharacterSkills skills, params CardDefinition[] cards)
        {
            _deck.SetCards(cards);
            var mass = Create<MonsterDefinition>();
            mass.Configure("mass", MonsterRank.Mass, MonsterBiome.Common, new MonsterStats { MaxHp = 30f, Speed = 2f });
            var scenario = Create<WaveScenario>();
            scenario.Configure(new[] { new WaveDefinition(5f, new[] { new WaveMonster(mass, 1f) }) }, pauseTime: 5f, firstDelay: 100f);
            var horde = Create<HordeDefinition>();
            horde.ConfigureCapacity(50, 4);
            horde.SetWaves(scenario);
            _level.Horde = horde;

            var grid = new LevelGrid(_level.Geometry);
            var doors = new DoorSystem(_level);
            var passability = new LevelPassability(grid, doors);
            _player = new PlayerSystem(_level, _playerDefinition, new FakePlayerInput(), passability, new OccupancyMap(grid),
                new LevelLaunchOptions(startIndex: 0), new Aim());
            _health = new PlayerHealth(_playerDefinition);
            var system = new HordeSystem(_level, grid, passability, doors, _player, _health, options: new LevelLaunchOptions(seed: 5));
            _horde = system;
            _slot = new ThrowableSlot();
            _ammo = new AmmoStock();
            _stats = new RunStats();
            _pickups = new PickupSystem(_level, _player, _health, new PlayerInventory(),
                new WeaponSystem(new FakePlayerInput(), _playerDefinition), new SoundEventBus(), _ammo, _slot, stats: _stats);
            _targets = new CombatTargets(new SpatialQueryService(grid, doors), system);
            _statuses = new StatusSystem(system, _targets);
            var content = Create<ContentCatalog>();
            _burning = Create<StatusDefinition>();
            _burning.Configure("status_burning");
            _slow = Create<StatusDefinition>();
            _slow.Configure("status_slow");
            content.MutableItems.Add(_burning);
            content.MutableItems.Add(_slow);
            _poison = Create<StatusDefinition>();
            _poison.Configure("status_poison", new DamageOverTimeStatus { DamagePerSecond = 3f });
            content.MutableItems.Add(_poison);
            var effects = new EffectSystem(_targets, null, _statuses, new SoundEventBus(), horde: system);
            _damage = new RunDamage(_stats, _targets, _statuses, system, _health, effects, content);
            _experience = new RunExperience(system, _deck);
            _cards = new CardSystem(_experience, _stats, _health, _player, _slot, _pickups, system,
                new LevelLaunchOptions(seed: 3, skills: skills), _deck, _damage);
            _runtime = new LevelRuntime(_level, new ILevelLoadStep[] { _player, _pickups, system, _statuses, _damage, _experience, _cards },
                new ILevelTickable[] { _pickups, system });
            _runtime.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            _runtime.StartGameplay();
        }

        private int Spawn(float x, float y)
        {
            var agent = _horde.SpawnAt(new Vector2(x, y), MonsterPerception.Hunter);
            Assert.That(agent, Is.GreaterThanOrEqualTo(0));
            return agent;
        }

        private void KillMonsters(int count)
        {
            for (var i = 0; i < count; i++)
                _horde.Damage(Spawn(20 + i, 20), 100f);
        }

        private void IndexMonsters()
        {
            _horde.Frozen = true;
            _horde.Tick(Dt);
        }

        [Test]
        public void BallisticCards_UseNextRankAndIgnoreNonBulletCriticals()
        {
            var ignite = Card("ignite", Rarity.Uncommon, 3,
                new CardPerk { Perk = RunPerk.Ignite, FirstLevelValue = 80f, ValuePerUpgrade = 10f });
            var cold = Card("cold", Rarity.Rare, 3,
                new CardPerk { Perk = RunPerk.ColdSteel, FirstLevelValue = 1f, ValuePerUpgrade = 0.5f });
            Run(ignite, cold);
            _stats.Add(RunStat.CritChance, 1f);
            _cards.Restore(new[] { ignite, cold, ignite, cold, ignite });

            var target = Spawn(18, 15);
            IndexMonsters();
            _targets.Damage(CombatTarget.OfAgent(target), 1f, Vector2.right, null, PlayerDamage.Precise);
            Assert.That(_statuses.Left(target, _burning), Is.Zero);
            Assert.That(_statuses.Left(target, _slow), Is.Zero);
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("bullet_weapon", new BulletAttack());
            var bullets = new BulletSystem(_targets);
            bullets.Spawn(_player.Position, Vector2.right, 100f, 1f, weapon: weapon);
            bullets.Tick(0.05f);
            Assert.That(_statuses.Left(target, _burning), Is.EqualTo(3f));
            Assert.That(_statuses.Left(target, _slow), Is.EqualTo(1.5f));
        }

        [Test]
        public void ThroughShot_RestoresTheCounterAndUsesTheCurrentRank()
        {
            Run();
            var card = Card("through", Rarity.Uncommon, 3,
                new CardPerk { Perk = RunPerk.ThroughShot, FirstLevelValue = 5, ValuePerUpgrade = -1 });
            _cards.Apply(card);
            Assert.That(_stats.AdvanceThroughShot(), Is.False);
            Assert.That(_stats.AdvanceThroughShot(), Is.False);
            var snapshot = _cards.PerkState;
            _cards.RestorePerks(default);
            _cards.Apply(card);
            _cards.Apply(card);
            _cards.RestorePerks(snapshot);
            Assert.That(_stats.AdvanceThroughShot(), Is.True);
            Assert.That(_stats.AdvanceThroughShot(), Is.False);
        }

        [TestCase(7f, 0, 20f)]
        [TestCase(9f, 2, 15.5f)]
        public void ArmorPiercingLine_UsesDistanceToTheFirstTarget(float offset, int remainingPierce, float health)
        {
            Run();
            _cards.Apply(Card("sniper", Rarity.Rare, 1,
                new CardPerk { Perk = RunPerk.SniperCalculation, FirstLevelValue = 45 }));
            var origin = _player.Position;
            var target = Spawn(origin.x + offset, origin.y);
            IndexMonsters();
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("bullet_weapon", new BulletAttack());
            using var bullets = new BulletSystem(_targets, stats: _stats);
            var bullet = bullets.Spawn(origin, Vector2.right, 100f, 10f, pierce: 1,
                weapon: weapon, armorPiercingLine: true);

            bullets.Tick(0.05f);
            bullets.Tick(0.05f);

            Assert.That(bullet.Pierce, Is.EqualTo(remainingPierce));
            Assert.That(_horde.Health[target], Is.EqualTo(health).Within(0.001f));
        }

        [Test]
        public void Ricochet_VisitsVisibleMonstersOnceAndBurnsSurvivors()
        {
            Run();
            _cards.Apply(Card("ricochet", Rarity.Rare, 1,
                new CardPerk { Perk = RunPerk.RicochetRounds, FirstLevelValue = 40 }));
            _cards.Apply(Card("fire", Rarity.Legendary, 1, new CardPerk { Perk = RunPerk.FireRicochet }));
            var content = Create<ContentCatalog>();
            content.MutableItems.Add(_burning);
            var source = Spawn(18, 15);
            var nearest = Spawn(18, 17);
            var next = Spawn(20, 17);
            IndexMonsters();
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("bullet_weapon", new BulletAttack());
            using var bullets = new BulletSystem(_targets, stats: _stats, statuses: _statuses, content: content);
            Vector2[] path = null;
            bullets.CardJumped += (points, _, _) => path = points.ToArray();

            for (var i = 0; i < 32 && path == null; i++)
            {
                bullets.Spawn(_player.Position, Vector2.right, 100f, 0.1f, weapon: weapon, rollsRicochet: true);
                bullets.Tick(0.05f);
            }

            Assert.That(path, Is.EqualTo(new[] { _horde.Positions[source], _horde.Positions[nearest], _horde.Positions[next] }));
            Assert.That(_statuses.Left(source, _burning), Is.EqualTo(3f));
            Assert.That(_statuses.Left(nearest, _burning), Is.EqualTo(3f));
            Assert.That(_statuses.Left(next, _burning), Is.EqualTo(3f));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Ricochet_WallFaceReflectsTheEligibleBullet(bool eligible)
        {
            _level.Geometry.SetCell(new GridPosition(17, 16), CellType.Wall);
            Run();
            _cards.Apply(Card("ricochet", Rarity.Rare, 1,
                new CardPerk { Perk = RunPerk.RicochetRounds, FirstLevelValue = 100 }));
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("bullet_weapon", new BulletAttack());
            using var bullets = new BulletSystem(_targets, stats: _stats);
            var direction = new Vector2(1f, 0.4f).normalized;
            var bullet = bullets.Spawn(_player.Position, direction, 10f, 20f, range: 8f,
                weapon: weapon, rollsRicochet: eligible);
            var ricochets = 0;
            bullets.WallRicocheted += (_, point, normal) =>
            {
                ricochets++;
                Assert.That(point.x, Is.EqualTo(16.5f).Within(0.001f));
                Assert.That(normal, Is.EqualTo(Vector2.left));
            };
            BulletEnd? end = null;
            bullets.Ended += (_, _, reason) => end = reason;

            bullets.Tick(0.25f);
            Assert.That(ricochets, Is.EqualTo(eligible ? 1 : 0));
            if (!eligible)
            {
                Assert.That(end, Is.EqualTo(BulletEnd.Blocked));
                return;
            }

            Assert.That(Vector2.Distance(bullet.Direction, new Vector2(-direction.x, direction.y)), Is.LessThan(0.001f));
            Assert.That(bullet.Damage, Is.EqualTo(10f));
            Assert.That(bullet.RangeLeft, Is.EqualTo(8f - 1.5f / direction.x).Within(0.001f));
            var turn = bullet.Position;
            bullets.Tick(0.1f);
            Assert.That(Vector2.Distance(bullet.Position, turn + bullet.Direction), Is.LessThan(0.001f));
        }

        [Test]
        public void ThunderRoll_VisitsTenExtraMonstersAndRestoresItsCooldown()
        {
            Run();
            _cards.Apply(Card("chain", Rarity.Legendary, 1, new CardPerk { Perk = RunPerk.ElectricChain }));
            _cards.Apply(Card("thunder", Rarity.Legendary, 1, new CardPerk { Perk = RunPerk.ThunderRoll }));
            var content = Create<ContentCatalog>();
            var electrified = Create<StatusDefinition>();
            electrified.Configure("status_electrified");
            content.MutableItems.Add(electrified);
            var source = Spawn(18, 15);
            for (var y = 16; y <= 27; y++) Spawn(18, y);
            IndexMonsters();
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("bullet_weapon", new BulletAttack());
            using var bullets = new BulletSystem(_targets, stats: _stats, statuses: _statuses, content: content);
            var jumps = 0;
            bullets.CardJumped += (points, _, electric) =>
            {
                Assert.That(electric, Is.True);
                Assert.That(points.Length, Is.EqualTo(11));
                jumps++;
            };

            for (var i = 0; i < 256 && jumps == 0; i++)
            {
                bullets.Spawn(_player.Position, Vector2.right, 100f, 0.01f, weapon: weapon);
                bullets.Tick(0.05f);
            }

            Assert.That(jumps, Is.EqualTo(1));
            Assert.That(_statuses.Left(source, electrified), Is.EqualTo(3f));
            var snapshot = _cards.PerkState;
            _cards.RestorePerks(default);
            _cards.RestorePerks(snapshot);
            Assert.That(_cards.PerkState.ElectricChainCooldown, Is.EqualTo(3f));
            _cards.Tick(1f);
            Assert.That(_cards.PerkState.ElectricChainCooldown, Is.EqualTo(2f));
        }

        [Test]
        public void Payback_ResumesTheSeriesAndResetsAtTheHealthThreshold()
        {
            var payback = Card("payback", Rarity.Rare, 1, new CardPerk { Perk = RunPerk.Payback });
            Run(payback);
            _cards.Apply(payback);
            _health.Damage(80);
            KillMonsters(3);
            var snapshot = _cards.PerkState;
            Assert.That(snapshot.PaybackKills, Is.EqualTo(3));
            _cards.RestorePerks(default);
            _cards.RestorePerks(snapshot);
            KillMonsters(2);
            Assert.That(_health.Current, Is.EqualTo(55));

            _health.Damage(35);
            KillMonsters(4);
            _health.Heal(10);
            _health.Damage(10);
            KillMonsters(1);
            Assert.That(_health.Current, Is.EqualTo(20));
            Assert.That(_cards.PerkState.PaybackKills, Is.EqualTo(1));
        }

        [Test]
        public void FieldSurgeon_OnlyStoresOverflowAndKeepsItSeparateFromTheWaveBarrier()
        {
            var payback = Card("payback", Rarity.Rare, 1, new CardPerk { Perk = RunPerk.Payback });
            var heal = StatCard("heal", RunStat.HealOnKill, 5f, maxLevel: 3);
            var surgeon = Card("surgeon", Rarity.Legendary, 1,
                new CardPerk { Perk = RunPerk.FieldSurgeon, First = heal, Second = payback });
            Run(payback, heal, surgeon);
            _cards.Restore(new[] { heal, heal, heal, payback, surgeon });
            _health.Damage(17);
            KillMonsters(1);
            Assert.That(_health.FieldSurgeonBarrier, Is.Zero);
            KillMonsters(1);
            Assert.That(_health.FieldSurgeonBarrier, Is.EqualTo(10));

            var saved = _cards.PerkState;
            _cards.RestorePerks(default);
            _cards.RestorePerks(saved);
            _health.RefillBarrier();
            _health.Damage(12);
            Assert.That(_health.Current, Is.EqualTo(100));
            Assert.That(_health.Barrier, Is.Zero);
            Assert.That(_health.FieldSurgeonBarrier, Is.EqualTo(8));
        }

        [Test]
        public void SpareMedkit_RestoresAndWaitsForSurvivingDamage()
        {
            var reserve = Card("reserve", Rarity.Uncommon, 1, new CardPerk { Perk = RunPerk.ReserveMedkit });
            Run(reserve);
            _cards.Apply(reserve);
            var medkit = Create<MedkitDefinition>();
            medkit.Configure("field_medkit", 45);
            var pickup = _pickups.DropMedkit(_player.Position, 0, medkit, 100f);
            _runtime.Tick(Dt);
            Assert.That(pickup.WasTaken, Is.True);
            Assert.That(_stats.ReservedMedkit, Is.EqualTo(45));

            var saved = _cards.PerkState;
            _cards.RestorePerks(default);
            _cards.RestorePerks(saved);
            _health.Damage(59);
            Assert.That(_stats.ReservedMedkit, Is.EqualTo(45));
            _health.RestoreBarrier(10);
            _health.Damage(10, Vector2.right);
            Assert.That(_stats.ReservedMedkit, Is.EqualTo(45), "barrier absorbed the whole hit");
            _health.Damage(1, Vector2.right);
            Assert.That(_stats.ReservedMedkit, Is.Zero);
            Assert.That(_health.Current, Is.EqualTo(85));
        }

        [Test]
        public void PushCards_TriggerFromDamageAndMeleeWithSeparateCooldowns()
        {
            var pulse = Card("pulse", Rarity.Uncommon, 1, new CardPerk { Perk = RunPerk.DefensivePulse });
            var circle = Card("circle", Rarity.Uncommon, 1, new CardPerk { Perk = RunPerk.CircularDefense });
            Run(pulse, circle);
            _cards.Restore(new[] { pulse, circle });
            var nearby = Spawn(17, 15);
            var target = Spawn(18, 15);
            _runtime.Tick(Dt);
            _health.Damage(1);
            Assert.That(_horde.PushVelocities[nearby].x, Is.GreaterThan(0f));
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("knife", new MeleeAttack());
            _targets.Damage(CombatTarget.OfAgent(target), 100f, Vector2.right, weapon, PlayerDamage.Precise);
            Assert.That(_horde.PushVelocities[nearby].x, Is.LessThan(0f));
            Assert.That(_cards.PerkState.DefensivePulseCooldown, Is.EqualTo(12f));
            Assert.That(_cards.PerkState.CircularDefenseCooldown, Is.EqualTo(5f));
        }

        [Test]
        public void Experience_ByRank_AndCurve()
        {
            Assert.That(MonsterDefinition.ExperienceOf(MonsterRank.Mass), Is.EqualTo(1f));
            Assert.That(MonsterDefinition.ExperienceOf(MonsterRank.Officer), Is.EqualTo(4f));
            Assert.That(MonsterDefinition.ExperienceOf(MonsterRank.Elite), Is.EqualTo(15f));
            Assert.That(MonsterDefinition.ExperienceOf(MonsterRank.Boss), Is.EqualTo(50f));
            Assert.That(_deck.ExperienceFor(1), Is.EqualTo(10));
            Assert.That(_deck.ExperienceFor(3), Is.EqualTo(16), "10 × 1.25²");
        }

        [Test]
        public void LevelUp_OffersDistinctCards_ChoiceApplies()
        {
            Run(StatCard("a", RunStat.WeaponDamage, 0.1f), StatCard("b", RunStat.FireRate, 0.1f),
                StatCard("c", RunStat.Magazine, 0.2f), StatCard("d", RunStat.CritChance, 0.05f));
            Assert.That(_experience.IsActive, "a wave level with a deck");

            _experience.Add(9.5f);
            Assert.That(_experience.Pending, Is.EqualTo(0));
            _experience.Add(0.5f);
            Assert.That(_experience.Level, Is.EqualTo(2));
            Assert.That(_experience.Pending, Is.EqualTo(1));

            Assert.That(_cards.OpenNext());
            Assert.That(_cards.Offer.Count, Is.EqualTo(3));
            Assert.That(new HashSet<CardDefinition>(_cards.Offer).Count, Is.EqualTo(3), "no card twice");
            var chosen = _cards.Offer[0];
            _cards.Choose(0);
            Assert.That(_cards.HasOffer, Is.False);
            Assert.That(_experience.Pending, Is.EqualTo(0));
            Assert.That(_cards.LevelOf(chosen), Is.EqualTo(1));
            var stat = ((StatCard)chosen.Modules[0]).Stat;
            Assert.That(_stats.Get(stat), Is.GreaterThan(0f));
        }

        [Test]
        public void Evolution_RequiresBothMaxLevels_AndSurvivesReroll()
        {
            var damage = StatCard("damage", RunStat.WeaponDamage, 0.1f, maxLevel: 2);
            var crit = StatCard("crit", RunStat.CritChance, 0.1f, maxLevel: 2);
            var speed = StatCard("speed", RunStat.MoveSpeed, 0.1f);
            var evolution = Card("evolution", Rarity.Legendary, 1,
                new CardPerk { Perk = RunPerk.Executioner, First = damage, Second = crit });
            Run(damage, crit, speed, evolution);
            _cards.Apply(damage);
            _cards.Apply(damage);
            _cards.Apply(crit);
            _experience.AddPending(2);
            Assert.That(_cards.OpenNext(), Is.True);
            Assert.That(_cards.Offer, Has.No.Member(evolution));
            var index = _cards.Offer[0] == crit ? 0 : 1;
            _cards.Choose(index);
            Assert.That(_cards.LevelOf(crit), Is.EqualTo(2));
            Assert.That(_cards.OpenNext(), Is.True);
            Assert.That(_cards.Offer[0], Is.SameAs(evolution));
            Assert.That(_cards.Reroll(), Is.True);
            Assert.That(_cards.Offer[0], Is.SameAs(evolution));
            _cards.Choose(0);
            Assert.That(_stats.Has(RunPerk.Executioner), Is.True);
        }

        [Test]
        public void SeveralLevelUps_WaitInTurn()
        {
            Run(StatCard("a", RunStat.WeaponDamage, 0.1f), StatCard("b", RunStat.FireRate, 0.1f));
            _experience.Add(10f + 13f); // 1 → 2 → 3 (12.5 rounds to 12)
            Assert.That(_experience.Pending, Is.EqualTo(2));
            Assert.That(_cards.OpenNext());
            _cards.Choose(0);
            Assert.That(_cards.OpenNext(), "the second level-up's cards");
            _cards.Choose(0);
            Assert.That(_experience.Pending, Is.EqualTo(0));
        }

        [Test]
        public void LastLevel_LeavesTheChoice_NothingLeft_SpendsLevelUps()
        {
            var once = StatCard("once", RunStat.WeaponDamage, 0.1f, maxLevel: 1);
            var twice = StatCard("twice", RunStat.FireRate, 0.1f, maxLevel: 2);
            Run(once, twice);

            for (var pick = 0; pick < 3; pick++)
            {
                _experience.Add(_experience.Next);
                Assert.That(_cards.OpenNext(), $"pick {pick}");
                Assert.That(_cards.Offer.Count, Is.EqualTo(pick == 0 ? 2 : 1));
                _cards.Choose(new List<CardDefinition>(_cards.Offer).IndexOf(pick == 0 ? once : twice));
            }

            Assert.That(_cards.LevelOf(once), Is.EqualTo(1));
            Assert.That(_cards.LevelOf(twice), Is.EqualTo(2));
            _experience.Add(_experience.Next);
            Assert.That(_cards.OpenNext(), Is.False, "every card at its last level");
            Assert.That(_experience.Pending, Is.EqualTo(0), "the level-up is spent");
        }

        [Test]
        public void Banish_ReplacesCardInWideOffer_AndExcludesItFromLaterOffers()
        {
            Run(CharacterSkills.WideChoice | CharacterSkills.CardControl,
                StatCard("a", RunStat.WeaponDamage, 0.1f), StatCard("b", RunStat.FireRate, 0.1f),
                StatCard("c", RunStat.Magazine, 0.2f), StatCard("d", RunStat.CritChance, 0.05f),
                StatCard("e", RunStat.MoveSpeed, 0.05f));
            _experience.Add(10f);
            Assert.That(_cards.OpenNext(), Is.True);
            Assert.That(_cards.Offer.Count, Is.EqualTo(4));
            var card = _cards.Offer[0];
            Assert.That(_cards.Banish(0), Is.True);
            Assert.That(_cards.Offer.Count, Is.EqualTo(4));
            CollectionAssert.DoesNotContain(_cards.Offer, card);
            Assert.That(_cards.CanBanish, Is.False);
            _cards.Choose(0);
            _experience.Add(_experience.Next);
            Assert.That(_cards.OpenNext(), Is.True);
            CollectionAssert.DoesNotContain(_cards.Offer, card);
        }

        [Test]
        public void Banish_LastCard_ConsumesTheEmptyOffer()
        {
            Run(CharacterSkills.CardControl, StatCard("only", RunStat.WeaponDamage, 0.1f));
            _experience.Add(10f);
            Assert.That(_cards.OpenNext(), Is.True);
            Assert.That(_cards.Banish(0), Is.True);
            Assert.That(_cards.HasOffer, Is.False);
            Assert.That(_cards.OpenNext(), Is.False);
            Assert.That(_experience.Pending, Is.Zero);
        }

        [Test]
        public void Reroll_OtherCards_OncePerOffer()
        {
            Run(StatCard("a", RunStat.WeaponDamage, 0.1f), StatCard("b", RunStat.FireRate, 0.1f),
                StatCard("c", RunStat.Magazine, 0.2f), StatCard("d", RunStat.CritChance, 0.05f),
                StatCard("e", RunStat.MoveSpeed, 0.05f), StatCard("f", RunStat.ReloadTime, 0.1f));
            _experience.Add(10f);
            _cards.OpenNext();
            var first = new List<CardDefinition>(_cards.Offer);
            Assert.That(_cards.Reroll());
            foreach (var card in _cards.Offer)
                Assert.That(first.Contains(card), Is.False, "the deck has others");
            Assert.That(_cards.Reroll(), Is.False, "once per offer");

            _cards.Choose(0);
            _experience.Add(_experience.Next);
            _cards.OpenNext();
            Assert.That(_cards.RerollUsed, Is.False, "a new offer — a new reroll");
        }

        [Test]
        public void Cards_IntoThePlayer_HealthSpeedMagnetThrowables()
        {
            var grenade = Create<ThrowableDefinition>();
            grenade.Configure("grenade", 5, 8f);
            var health = StatCard("health", RunStat.MaxHealth, 15f);
            var speed = StatCard("speed", RunStat.MoveSpeed, 0.06f);
            var magnet = StatCard("magnet", RunStat.PickupRadius, 1f);
            var throwables = Card("throwables", Rarity.Uncommon, 5, new ThrowablesCard { Count = 2, Fallback = grenade });
            Run(health, speed, magnet, throwables);

            _health.Damage(30);
            _cards.Apply(health);
            Assert.That(_health.Max, Is.EqualTo(_playerDefinition.MaxHealth + 15));
            Assert.That(_health.Current, Is.EqualTo(_playerDefinition.MaxHealth - 30 + 15), "heals as much");
            _cards.Apply(speed);
            Assert.That(_player.BonusSpeed, Is.EqualTo(1.06f).Within(1e-4f));
            _cards.Apply(magnet);
            _cards.Apply(magnet);
            Assert.That(_pickups.MagnetRadius, Is.EqualTo(2f));
            _cards.Apply(throwables);
            Assert.That(_slot.Definition, Is.SameAs(grenade), "an empty slot gets the fallback");
            Assert.That(_slot.Count, Is.EqualTo(2));
            _cards.Apply(throwables);
            Assert.That(_slot.Count, Is.EqualTo(4));
        }

        [Test]
        public void Magnet_DropsFlyToThePlayer()
        {
            Run(StatCard("a", RunStat.PickupRadius, 1f));
            var ammo = Create<AmmoDefinition>();
            ammo.Configure("ammo_9mm", 8f);
            var near = _pickups.DropAmmo(new Vector2(17f, 15f), 0, ammo, 10, 100f);
            var far = _pickups.DropAmmo(new Vector2(22f, 15f), 0, ammo, 10, 100f);
            for (var t = 0f; t < 1f; t += Dt) _runtime.Tick(Dt);
            Assert.That(_ammo.Get(ammo), Is.EqualTo(0), "no magnet without the card");

            _pickups.MagnetRadius = 3f;
            for (var t = 0f; t < 1f; t += Dt) _runtime.Tick(Dt);
            Assert.That(_ammo.Get(ammo), Is.EqualTo(10), "the near one flew in");
            Assert.That(near.WasTaken);
            Assert.That(far.WasTaken, Is.False, "the far one stays");
            Assert.That(_pickups.AttractedCount, Is.EqualTo(0));
        }

        [Test]
        public void FalseTarget_RequiresAnEmptyMagazineAndRestoresItsCooldown()
        {
            var card = Card("false_target", Rarity.Uncommon, 3,
                new CardPerk { Perk = RunPerk.FalseTarget, FirstLevelValue = 2f, ValuePerUpgrade = 1f });
            Run(card);
            _cards.Apply(card);
            _cards.Apply(card);
            _cards.Apply(card);

            var decoy = Create<ThrowableDefinition>();
            decoy.Configure("decoy", 3, 8f, new DeployableEffect());
            var content = Create<ContentCatalog>();
            content.MutableItems.Add(decoy);
            var deployables = new Deployables(content: content);
            var gun = Create<WeaponDefinition>();
            gun.Configure("gun", new BulletAttack { Damage = 1f, Speed = 50f },
                new AmmoModule { InfiniteReserve = true, Magazine = 2, ReloadTime = 1f });
            var input = new FakePlayerInput();
            var weapons = new WeaponSystem(input, _playerDefinition);
            var weapon = new WeaponRuntime(new WeaponPickupData("test_gun", default, gun));
            weapons.Equip(weapon);
            using var bullets = new BulletSystem(_targets);
            using var combat = new PlayerCombat(input, _player, weapons, _targets, bullets, new SoundEventBus(),
                new Aim(), new DoorSystem(_level), _ammo, stats: _stats, deployables: deployables);

            Assert.That(combat.TryAttack(Vector2.right), Is.True);
            Assert.That(weapon.Ammo, Is.EqualTo(1));
            Assert.That(combat.TryReload(), Is.True);
            combat.Tick(1.1f);
            Assert.That(deployables.Decoy.Remaining, Is.Zero);

            Assert.That(combat.TryAttack(Vector2.right), Is.True);
            combat.Tick(1.1f);
            Assert.That(combat.TryAttack(Vector2.right), Is.True);
            Assert.That(weapon.Ammo, Is.Zero);
            Assert.That(weapon.IsReloading, Is.True);
            Assert.That(deployables.Decoy.Remaining, Is.Zero);
            combat.Tick(1.1f);
            Assert.That(deployables.Decoy.Remaining, Is.EqualTo(4f));
            Assert.That(deployables.Decoy.FromReload, Is.True);
            Assert.That(deployables.Decoy.Position, Is.EqualTo(_player.Position));

            var checkpoint = _cards.PerkState;
            _cards.RestorePerks(default);
            _cards.RestorePerks(checkpoint);
            Assert.That(_cards.PerkState.FalseTargetCooldown, Is.EqualTo(15f));
            var resumed = new Deployables(content: content);
            resumed.Restore(decoy, deployables.Decoy);
            Assert.That(resumed.Decoy.FromReload, Is.True);
            Assert.That(resumed.Decoy.Remaining, Is.EqualTo(4f));
        }

        [Test]
        public void Epidemic_TransfersToTheNearestTargetOnlyOnce()
        {
            var card = Card("epidemic", Rarity.Rare, 3,
                new CardPerk { Perk = RunPerk.Epidemic, FirstLevelValue = 1f, ValuePerUpgrade = 1f });
            Run(card);
            _cards.Apply(card);
            var source = Spawn(20f, 20f);
            var nearest = Spawn(21f, 20f);
            var farther = Spawn(21.8f, 20f);
            IndexMonsters();

            _statuses.Apply(CombatTarget.OfAgent(source), _poison, 3f);
            _horde.Damage(source, 100f);
            Assert.That(_statuses.Left(nearest, _poison), Is.EqualTo(3f));
            Assert.That(_statuses.Left(farther, _poison), Is.Zero);
            _horde.Damage(nearest, 100f);
            Assert.That(_statuses.Left(farther, _poison), Is.Zero);
        }

        [Test]
        public void SupplyRoute_CountsDistinctCellsAndRestoresAnUnusedReload()
        {
            var route = Card("supply", Rarity.Uncommon, 1, new CardPerk { Perk = RunPerk.SupplyRoute });
            var magnet = StatCard("magnet", RunStat.PickupRadius, 4f);
            Run(route, magnet);
            _cards.Apply(route);
            _cards.Apply(magnet);
            var collectedAmmo = Create<AmmoDefinition>();
            collectedAmmo.Configure("ammo_supply", 8f);
            _pickups.DropAmmo(new Vector2(16f, 15f), 0, collectedAmmo, 10, 100f);
            _pickups.DropAmmo(new Vector2(16f, 15f), 0, collectedAmmo, 10, 100f);
            _pickups.DropAmmo(new Vector2(17f, 15f), 0, collectedAmmo, 10, 100f);
            for (var t = 0f; t < 1f; t += Dt) _runtime.Tick(Dt);
            Assert.That(_stats.HasSupplyReload, Is.False);

            var progress = _cards.PerkState;
            _cards.RestorePerks(default);
            _cards.RestorePerks(progress);
            _pickups.DropAmmo(new Vector2(18f, 15f), 0, collectedAmmo, 10, 100f);
            for (var t = 0f; t < 1f; t += Dt) _runtime.Tick(Dt);
            Assert.That(_stats.HasSupplyReload, Is.True);

            var weaponAmmo = Create<AmmoDefinition>();
            weaponAmmo.Configure("ammo_gun", 8f);
            var gun = Create<WeaponDefinition>();
            gun.Configure("gun", new BulletAttack { Damage = 1f, Speed = 50f },
                new AmmoModule { Ammo = weaponAmmo, Magazine = 2, ReloadTime = 1f });
            var input = new FakePlayerInput();
            var weapons = new WeaponSystem(input, _playerDefinition);
            var weapon = new WeaponRuntime(new WeaponPickupData("test_gun", default, gun));
            weapons.Equip(weapon);
            using var bullets = new BulletSystem(_targets);
            using var combat = new PlayerCombat(input, _player, weapons, _targets, bullets, new SoundEventBus(),
                new Aim(), new DoorSystem(_level), _ammo, stats: _stats);
            Assert.That(combat.TryAttack(Vector2.right), Is.True);
            Assert.That(combat.TryReload(), Is.True, "a free reload can start with no reserve");
            Assert.That(_stats.HasSupplyReload, Is.True);
            combat.Tick(1.1f);
            Assert.That(weapon.Ammo, Is.EqualTo(2));
            Assert.That(_ammo.Get(weaponAmmo), Is.Zero);
            Assert.That(_stats.HasSupplyReload, Is.False);
        }

        [Test]
        public void ShrapnelBelt_RefundsOnlyOnceAndRestoresBreakthrough()
        {
            var belt = Card("belt", Rarity.Rare, 1, new CardPerk { Perk = RunPerk.ShrapnelBelt });
            var breakthrough = Card("breakthrough", Rarity.Legendary, 1, new CardPerk { Perk = RunPerk.Breakthrough });
            Run(belt, breakthrough);
            _cards.Apply(belt);
            _cards.Apply(breakthrough);
            Spawn(19, 20);
            Spawn(21, 20);
            Spawn(20, 19);
            Spawn(20, 21);
            IndexMonsters();
            var throwing = GrenadeEffects(out var grenade, out var tripwire);
            using (tripwire)
            {
                throwing.Detonate(grenade, new Vector2(20, 20), 0, cluster: false);
                Assert.That(_slot.Count, Is.EqualTo(1));
                var perks = _cards.PerkState;
                Assert.That(perks.BreakthroughTime, Is.EqualTo(8f));
                _cards.RestorePerks(default);
                _cards.RestorePerks(perks);
                _cards.Tick(2f);
                throwing.Detonate(grenade, new Vector2(20, 20), 0, cluster: false);
                Assert.That(_slot.Count, Is.EqualTo(1));
                Assert.That(_cards.PerkState.BreakthroughTime, Is.EqualTo(6f));
            }
        }

        [Test]
        public void Tripwire_OnlyCrossingTheSegmentTriggersIt()
        {
            var card = Card("tripwire", Rarity.Rare, 1,
                new CardPerk { Perk = RunPerk.Tripwire, FirstLevelValue = 5 });
            Run(card);
            _cards.Apply(card);
            var approaching = Spawn(20, 15);
            var throwing = GrenadeEffects(out var grenade, out var tripwire);
            using (tripwire)
            {
                throwing.Detonate(grenade, new Vector2(18, 13), 0, cluster: false);
                Assert.That(tripwire.State.Armed, Is.False);
                throwing.Detonate(grenade, new Vector2(18, 17), 0, cluster: false);
                Assert.That(tripwire.State.Armed, Is.True);
                for (var t = 0f; t < 4f && tripwire.State.Armed; t += Dt)
                {
                    _horde.Tick(Dt);
                    tripwire.Tick(Dt);
                }

                Assert.That(tripwire.State.Armed, Is.False);
                Assert.That(_horde.Health[approaching], Is.LessThanOrEqualTo(0f));
            }
        }

        [Test]
        public void AmmoInTheFire_DetonatesOnlyTheClosestEligiblePack()
        {
            var card = Card("ammo_fire", Rarity.Rare, 1, new CardPerk { Perk = RunPerk.AmmoInTheFire });
            Run(card);
            _cards.Apply(card);
            var ammo = Create<AmmoDefinition>();
            ammo.Configure("ammo_foreign", 8f);
            var near = _pickups.DropAmmo(new Vector2(21, 20), 0, ammo, 10, 100f);
            var far = _pickups.DropAmmo(new Vector2(22, 20), 0, ammo, 10, 100f);
            var throwing = GrenadeEffects(out var grenade, out var tripwire);
            using (tripwire)
            {
                throwing.Detonate(grenade, new Vector2(20, 20), 0, cluster: false);
                Assert.That(_pickups.IsLying(near.Id), Is.False);
                Assert.That(near.WasTaken, Is.False);
                Assert.That(_pickups.IsLying(far.Id), Is.True);
                Assert.That(_ammo.Get(ammo), Is.Zero);
            }
        }

        private ThrowableRunEffects GrenadeEffects(out ThrowableDefinition grenade, out GrenadeTripwire tripwire)
        {
            grenade = Create<ThrowableDefinition>();
            grenade.Configure("grenade", 5, 10f, new ExplosionEffect { Damage = 1f });
            var waves = new WaveSystem(_level, _horde, _player);
            var effects = new EffectSystem(_targets, null, _statuses, new SoundEventBus(), horde: _horde);
            tripwire = new GrenadeTripwire(_stats, _horde, waves, _targets, effects);
            return new ThrowableRunEffects(new LevelLaunchOptions(), _stats, effects, _statuses, _horde, waves,
                _slot, _pickups, Create<ContentCatalog>(), _targets, tripwire);
        }

        [Test]
        public void Damage_WeaponsExplosionsCritsAndStates()
        {
            var stats = new RunStats();
            var damage = new RunDamage(stats, new CombatTargets(null));
            stats.Add(RunStat.WeaponDamage, 0.5f);
            stats.Add(RunStat.ExplosionDamage, 0.2f);
            stats.Add(RunStat.ExplosionRadius, 0.1f);

            Assert.That(damage.Modify(CombatTarget.None, 10f, PlayerDamage.Weapon, out var critical), Is.EqualTo(15f).Within(1e-4f));
            Assert.That(critical, Is.False);
            Assert.That(damage.Modify(CombatTarget.None, 10f, PlayerDamage.Explosion, out _), Is.EqualTo(12f).Within(1e-4f));
            Assert.That(damage.ExplosionRadiusFactor, Is.EqualTo(1.1f).Within(1e-4f));

            stats.Add(RunStat.CritChance, 1f);
            Assert.That(damage.Modify(CombatTarget.None, 10f, PlayerDamage.Precise, out critical), Is.EqualTo(30f).Within(1e-4f));
            Assert.That(critical, "always critical at 100 %");
            Assert.That(damage.Modify(CombatTarget.None, 10f, PlayerDamage.Weapon, out critical), Is.EqualTo(15f).Within(1e-4f));
            Assert.That(critical, Is.False, "streams and chains are never critical");
        }

        [Test]
        public void RunStats_FireRateReloadMagazine()
        {
            var stats = new RunStats();
            stats.Add(RunStat.FireRate, 0.25f);
            stats.Add(RunStat.ReloadTime, 0.9f);
            Assert.That(stats.CooldownFactor, Is.EqualTo(0.8f).Within(1e-4f));
            Assert.That(stats.ReloadFactor, Is.EqualTo(RunStats.MinReloadFactor), "never below the shortest reload");
            Assert.That(new StatCard { Stat = RunStat.WeaponDamage, PerLevel = 0.1f }.ShownValue, Is.EqualTo(10f));
            Assert.That(new StatCard { Stat = RunStat.MaxHealth, PerLevel = 15f }.ShownValue, Is.EqualTo(15f));
        }
    }
}
