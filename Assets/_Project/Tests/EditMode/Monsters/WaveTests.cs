using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using Purge.Core.Authoring;
using Purge.Core.Definitions;
using Purge.Core.Grid;
using Purge.Core.Horde;
using Purge.Core.Level;
using Purge.Core.Monsters;
using Purge.Core.Waves;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Doors;
using Purge.Gameplay.Grid;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Level;
using Purge.Gameplay.Pickups;
using Purge.Gameplay.Player;
using Purge.Gameplay.Run;
using Purge.Gameplay.Sound;
using Purge.Gameplay.Spatial;
using Purge.Gameplay.Waves;
using Purge.Gameplay.Weapons;
using Purge.Tests.EditMode.Player;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Purge.Tests.EditMode.Monsters
{
    /// <summary>Stage 6a: waves on a budget — the generator, the difficulty factors, spawn points, the end of a wave and the level.</summary>
    public class WaveTests
    {
        private const float Dt = 1f / 30f;

        private readonly List<Object> _created = new List<Object>();
        private LevelData _level;
        private PlayerDefinition _playerDefinition;
        private MonsterDefinition _mass;
        private MonsterDefinition _officer;
        private WavesClearedRule _rule;
        private PickupSystem _pickups;
        private RunWallet _wallet;

        private sealed class Aim : IAimSettings
        {
            public AimMode AimMode => AimMode.Free;
            public bool AimAssist => false;
        }

        /// <summary>50×50 open floor, the player at (25, 25).</summary>
        [SetUp]
        public void SetUp()
        {
            _level = ScriptableObject.CreateInstance<LevelData>();
            var geometry = new LevelGeometry(50, 50);
            for (var y = 1; y < 49; y++)
            for (var x = 1; x < 49; x++)
                geometry.SetCell(new GridPosition(x, y), CellType.Floor);
            _level.ReplaceGeometry(geometry);
            _level.MutablePlayerStarts.Add(new PlayerStartData("start_1", new GridPosition(25, 25)));
            _playerDefinition = Create<PlayerDefinition>();
            _playerDefinition.Configure(moveSpeed: 3f, bodyHalfSize: 0.3f, cornerAssist: 0.35f);
            _mass = Monster("mass", MonsterRank.Mass);
            _officer = Monster("officer", MonsterRank.Officer);
        }

        [TearDown]
        public void TearDown()
        {
            _rule?.Dispose();
            _rule = null;
            _wallet?.Dispose();
            _pickups?.Dispose();
            _wallet = null;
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

        private MonsterDefinition Monster(string id, MonsterRank rank)
        {
            var monster = Create<MonsterDefinition>();
            monster.Configure(id, rank, MonsterBiome.Common, new MonsterStats { MaxHp = 30f, Speed = 2f, EmergeTime = 0.5f });
            return monster;
        }

        private DifficultyDefinition Difficulty(float health, float count, float senior)
        {
            var difficulty = Create<DifficultyDefinition>();
            difficulty.ConfigureWaves(health, count, senior, 1f, 1f);
            return difficulty;
        }

        // ---------------------------------------------------------------- generator

        [Test]
        public void Generator_SpendsTheBudget_OnWhatFits()
        {
            _officer.SetCost(10f);
            var wave = new WaveDefinition(25f, new[] { new WaveMonster(_mass, 1f), new WaveMonster(_officer, 1f) }, spawnTime: 30f);
            var spawns = WaveGenerator.Generate(wave, null, 7);

            var cost = 0f;
            foreach (var spawn in spawns) cost += spawn.Monster.Cost;
            Assert.That(cost, Is.EqualTo(25f), "spent to the last point: a rank-and-file (1) always fits");
            for (var i = 1; i < spawns.Count; i++)
                Assert.That(spawns[i].Time, Is.GreaterThanOrEqualTo(spawns[i - 1].Time), "ordered by time");
            Assert.That(spawns[spawns.Count - 1].Time, Is.LessThanOrEqualTo(30f * 1.25f));
            Assert.That(spawns[0].Time, Is.EqualTo(0f), "the first pack at once");
        }

        [Test]
        public void Generator_ExtraSpawnsUseTotalIncludingFixedGroupsAndBoss()
        {
            var wave = new WaveDefinition(10f, new[] { new WaveMonster(_mass, 1f) },
                new[] { new WaveGroup(_officer, 2, 10f, 3) });

            var spawns = WaveGenerator.Generate(wave, null, 7, extraSpawnPercent: 30, bossAndEscortCount: 3);
            Assert.That(spawns.Count, Is.EqualTo(17), "12 regular spawns plus 30% of the full wave (15)");
            Assert.That(spawns.FindAll(spawn => spawn.Monster == _officer && spawn.Point == 3).Count, Is.EqualTo(2));

            var capped = WaveGenerator.Generate(wave, null, 7, maxSpawns: 14, extraSpawnPercent: 30,
                bossAndEscortCount: 3);
            Assert.That(capped.Count, Is.EqualTo(14));
            Assert.That(capped.FindAll(spawn => spawn.Monster == _officer && spawn.Point == 3).Count, Is.EqualTo(2));
        }

        [Test]
        public void Generator_SameSeed_SameWave()
        {
            var wave = new WaveDefinition(60f, new[] { new WaveMonster(_mass, 3f), new WaveMonster(_officer, 1f) });
            var a = WaveGenerator.Generate(wave, null, 42);
            var b = WaveGenerator.Generate(wave, null, 42);
            Assert.That(a.Count, Is.EqualTo(b.Count));
            for (var i = 0; i < a.Count; i++)
            {
                Assert.That(a[i].Monster, Is.SameAs(b[i].Monster));
                Assert.That(a[i].Time, Is.EqualTo(b[i].Time));
            }
        }

        [Test]
        public void Generator_Difficulty_CountsAndSeniorShare()
        {
            _officer.SetCost(1f); // same price: the share is the weights' alone
            var wave = new WaveDefinition(400f, new[] { new WaveMonster(_mass, 1f), new WaveMonster(_officer, 1f) },
                new[] { new WaveGroup(_officer, 2, 10f, 3) });

            var normal = WaveGenerator.Generate(wave, null, 1);
            var hard = WaveGenerator.Generate(wave, Difficulty(1f, 1.5f, 3f), 1);
            Assert.That(normal.Count, Is.EqualTo(400 + 2));
            Assert.That(hard.Count, Is.EqualTo(600 + 3), "budget and groups × 1.5");

            int Officers(List<WaveSpawn> list)
            {
                var n = 0;
                foreach (var spawn in list) if (spawn.Monster == _officer && spawn.Point < 0) n++;
                return n;
            }

            Assert.That(Officers(normal) / 400f, Is.InRange(0.4f, 0.6f));
            Assert.That(Officers(hard) / 600f, Is.InRange(0.65f, 0.85f), "senior weights × 3 → 3 : 1");
            var group = hard.FindAll(spawn => spawn.Point == 3);
            Assert.That(group.Count, Is.EqualTo(3));
            Assert.That(group.TrueForAll(spawn => spawn.Time == 10f && spawn.Pack == group[0].Pack), "a group is one pack at its time");
        }

        [Test]
        public void Generator_PacksShareTheirTime()
        {
            var wave = new WaveDefinition(18f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 30f, packSize: 6);
            var spawns = WaveGenerator.Generate(wave, null, 3);
            Assert.That(spawns.Count, Is.EqualTo(18));
            for (var pack = 0; pack < 3; pack++)
            {
                var members = spawns.FindAll(spawn => spawn.Pack == pack);
                Assert.That(members.Count, Is.EqualTo(6));
                Assert.That(members.TrueForAll(spawn => spawn.Time == members[0].Time));
            }
        }

        // ---------------------------------------------------------------- the wave system

        [Test]
        public void SurvivalRestoresScalingAndContinuesPastTheCampaign()
        {
            var scenario = Scenario(new WaveDefinition(20f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f));
            var fresh = new SurvivalWaves(scenario, null, 5);
            foreach (var sample in new[] { (Index: 0, Count: 10), (Index: 4, Count: 46),
                         (Index: 9, Count: 98), (Index: 14, Count: 141), (Index: 16, Count: 150) })
                Assert.That(fresh.Generate(fresh.Definition(sample.Index), sample.Index, SurvivalWaves.MaxAlive),
                    Has.Count.EqualTo(sample.Count));
            Assert.That(fresh.HealthFactor(16), Is.EqualTo(1f));
            Assert.That(fresh.HealthFactor(17), Is.EqualTo(1.12f).Within(0.001f));
            Assert.That(fresh.DamageFactor(17), Is.EqualTo(1.05f).Within(0.001f));
            var late = fresh.Definition(39);
            Assert.That(fresh.Generate(late, 39, SurvivalWaves.MaxAlive), Has.Count.EqualTo(150));
            Assert.That(fresh.HealthFactor(39), Is.GreaterThan(1f));
            Assert.That(fresh.DamageFactor(39), Is.GreaterThan(1f));
            Assert.That(fresh.MoneyBonus(39) - fresh.MoneyBonus(38),
                Is.EqualTo(fresh.MoneyBonus(38) - fresh.MoneyBonus(37)).Within(0.001f));
            Assert.That(SurvivalWaves.ChampionChance(29), Is.EqualTo(0.3f).Within(0.0001f));

            var (runtime, horde, waves) = Run(scenario, survival: true);
            waves.ResumeAt(39);
            Assert.That(waves.StartNextWave(), Is.True);
            Assert.That(waves.WaveIndex, Is.EqualTo(39));
            Assert.That(waves.WaveSize, Is.EqualTo(150));
            for (int i = 0; i < 30 && waves.Phase == WavePhase.Running; i++)
            {
                runtime.Tick(Dt);
                KillAll(horde);
            }
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Pause));
            Assert.That(waves.StartNextWave(), Is.True);
            Assert.That(waves.WaveIndex, Is.EqualTo(40));
        }

        private (LevelRuntime Runtime, HordeSystem Horde, WaveSystem Waves) Run(WaveScenario scenario,
            DifficultyDefinition difficulty = null, bool survival = false)
        {
            var horde = Create<HordeDefinition>();
            horde.ConfigureCapacity(200, 8);
            horde.ConfigurePerception(difficulty, 3, 25f);
            horde.SetWaves(scenario);
            _level.Horde = horde;

            var grid = new LevelGrid(_level.Geometry);
            var doors = new DoorSystem(_level);
            var passability = new LevelPassability(grid, doors);
            var player = new PlayerSystem(_level, _playerDefinition, new FakePlayerInput(), passability, new OccupancyMap(grid),
                new LevelLaunchOptions(startIndex: 0), new Aim());
            var health = new PlayerHealth(_playerDefinition);
            var options = new LevelLaunchOptions(seed: 5, survival: survival);
            var system = new HordeSystem(_level, grid, passability, doors, player, health, options: options);
            system.GodMode = true;
            _pickups = new PickupSystem(_level, player, health, new PlayerInventory(), new WeaponSystem(new FakePlayerInput(), _playerDefinition),
                new SoundEventBus());
            _wallet = new RunWallet(system);
            var waves = new WaveSystem(_level, system, player, options, _pickups, _wallet);
            var runtime = new LevelRuntime(_level, new ILevelLoadStep[] { player, _pickups, system, _wallet, waves },
                new ILevelTickable[] { _pickups, system, waves });
            _rule = new WavesClearedRule(waves, runtime);
            runtime.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            runtime.StartGameplay();
            return (runtime, system, waves);
        }

        private WaveScenario Scenario(params WaveDefinition[] waves)
        {
            var scenario = Create<WaveScenario>();
            scenario.Configure(waves, pauseTime: 5f, firstDelay: 1f);
            return scenario;
        }

        private static void Tick(LevelRuntime runtime, float seconds)
        {
            for (var t = 0f; t < seconds; t += Dt) runtime.Tick(Dt);
        }

        private static void KillAll(HordeSystem horde)
        {
            for (var i = 0; i < horde.HighWater; i++)
                if (HordeSystem.IsAlive(horde.States[i])) horde.Damage(i, 1e6f);
        }

        [Test]
        public void Waves_SpawnAtFarPoints_ClimbingOut()
        {
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(28, 25)); // 3 cells from the player: waits
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            var (runtime, horde, waves) = Run(Scenario(new WaveDefinition(12f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f, packSize: 12)));

            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Delay));
            Assert.That(horde.AliveCount, Is.EqualTo(0), "a wave level starts empty");
            Tick(runtime, 1.2f);
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Running));
            Assert.That(waves.WaveIndex, Is.EqualTo(0));
            Tick(runtime, 0.2f);
            Assert.That(horde.AliveCount, Is.EqualTo(12));
            var emerging = 0;
            for (var i = 0; i < horde.HighWater; i++)
            {
                if (!HordeSystem.IsAlive(horde.States[i])) continue;
                Assert.That((horde.Positions[i] - new Vector2(5f, 5f)).magnitude, Is.LessThan(WaveSystem.SpawnRadius * 1.5f + 0.5f),
                    "the pack comes out at the far point");
                if (horde.States[i] == HordeAgentState.Emerging) emerging++;
            }

            Assert.That(emerging, Is.GreaterThan(0), "they climb out of the ground");
        }

        [Test]
        public void Waves_ClearedByKilling_PauseThenNext_LastCompletes()
        {
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            var cleared = new List<int>();
            var outcome = (LevelOutcome?)null;
            var (runtime, horde, waves) = Run(Scenario(
                new WaveDefinition(6f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f),
                new WaveDefinition(8f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f)));
            waves.WaveCleared += cleared.Add;
            runtime.Finished += result => outcome = result;

            Tick(runtime, 1.5f);
            Assert.That(horde.AliveCount, Is.EqualTo(6));
            KillAll(horde);
            Tick(runtime, 0.1f);
            Assert.That(cleared, Is.EqualTo(new[] { 0 }));
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Pause));
            Assert.That(waves.TimeLeft, Is.InRange(4.5f, 5f));

            Assert.That(waves.StartNextWave(), Is.True, "skipping the pause starts the next wave");
            Assert.That(waves.WaveIndex, Is.EqualTo(1));
            Tick(runtime, 0.2f);
            Assert.That(horde.AliveCount, Is.EqualTo(8));
            Assert.That(outcome, Is.Null);
            KillAll(horde);
            Tick(runtime, 0.1f);
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Completed));
            Assert.That(outcome, Is.EqualTo(LevelOutcome.Completed));
        }

        [Test]
        public void Waves_MaxAlive_TheRestWait()
        {
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(44, 44));
            var (runtime, horde, waves) = Run(Scenario(new WaveDefinition(30f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f,
                packSize: 30, maxAlive: 10)));

            Tick(runtime, 2f);
            Assert.That(horde.AliveCount, Is.EqualTo(10));
            Assert.That(waves.PendingCount, Is.EqualTo(20));
            KillAll(horde);
            Tick(runtime, 0.2f);
            Assert.That(horde.AliveCount, Is.EqualTo(10), "the next ten come as the first die");
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Running));
        }

        // ---------------------------------------------------------------- the pause (stage 6b)

        [Test]
        public void Money_ByRank_OrSet_AndSkipRate_ByWaveNumber()
        {
            Assert.That(_mass.Money, Is.EqualTo(1f));
            Assert.That(_officer.Money, Is.EqualTo(5f));
            Assert.That(MonsterDefinition.MoneyOf(MonsterRank.Elite), Is.EqualTo(20f));
            Assert.That(MonsterDefinition.MoneyOf(MonsterRank.Boss), Is.EqualTo(100f));
            _officer.SetMoney(7f);
            Assert.That(_officer.Money, Is.EqualTo(7f));

            var second = new WaveDefinition(5f, new[] { new WaveMonster(_mass, 1f) });
            var scenario = Scenario(new WaveDefinition(5f, new[] { new WaveMonster(_mass, 1f) }), second);
            Assert.That(scenario.SkipRateOf(0), Is.EqualTo(1f));
            Assert.That(scenario.SkipRateOf(1), Is.EqualTo(2f), "0 = the wave's number");
            second.SkipRate = 3.5f;
            Assert.That(scenario.SkipRateOf(1), Is.EqualTo(3.5f));
        }

        [Test]
        public void WaveBonuses_AndScore_ByRank_TimesTheDifficulty()
        {
            Assert.That(_mass.Score, Is.EqualTo(10f));
            Assert.That(_officer.Score, Is.EqualTo(50f));
            Assert.That(MonsterDefinition.ScoreOf(MonsterRank.Boss), Is.EqualTo(2000f));

            var second = new WaveDefinition(5f, new[] { new WaveMonster(_mass, 1f) });
            var probe = Scenario(new WaveDefinition(5f, new[] { new WaveMonster(_mass, 1f) }), second);
            Assert.That(probe.MoneyBonusOf(1), Is.EqualTo(10f), "5 × the wave's number");
            Assert.That(probe.ScoreBonusOf(1), Is.EqualTo(200f), "100 × the wave's number");
            second.ScoreBonus = 70f;
            Assert.That(probe.ScoreBonusOf(1), Is.EqualTo(70f));

            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            var difficulty = Create<DifficultyDefinition>();
            difficulty.SetScore(2f);
            var (runtime, horde, waves) = Run(Scenario(new WaveDefinition(3f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f)), difficulty);
            var score = new RunScore(horde, waves);
            score.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
            Tick(runtime, 1.5f);
            KillAll(horde);
            Tick(runtime, 0.1f);

            Assert.That(score.Kills, Is.EqualTo(3));
            Assert.That(score.WavesCleared, Is.EqualTo(1));
            Assert.That(score.Score, Is.EqualTo((3 * 10 + 100) * 2), "kills and the wave, × the difficulty");
            score.Dispose();
        }

        [Test]
        public void Wallet_PaysKills_TimesTheDifficulty_KeepingFractions()
        {
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            var difficulty = Create<DifficultyDefinition>();
            difficulty.ConfigureWaves(1f, 1f, 1f, 1f, 0.5f);
            var (runtime, horde, _) = Run(Scenario(new WaveDefinition(5f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f)), difficulty);
            Tick(runtime, 1.5f);
            Assert.That(horde.AliveCount, Is.EqualTo(5));
            KillAll(horde);
            Tick(runtime, 0.1f);
            // Kills 5 × 1 × 0.5 = 2.5 (two, the half kept) + the cleared wave's bonus 5 × 1 × 0.5 = 2.5 (stage 6d).
            Assert.That(_wallet.Money, Is.EqualTo(5), "fractions add up across kills and the wave's bonus");
        }

        [Test]
        public void Skip_PaysTheSecondsLeft_AndWaveWeaponsLastOneExtraWave()
        {
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            var ammo = Create<AmmoDefinition>();
            ammo.Configure("ammo_test", 5f);
            var (runtime, horde, waves) = Run(Scenario(
                new WaveDefinition(3f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f),
                new WaveDefinition(3f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f),
                new WaveDefinition(3f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f)));
            var skipped = -1;
            waves.Skipped += bonus => skipped = bonus;

            Assert.That(waves.Skip(), Is.False, "the delay before the first wave is not skipped");
            Tick(runtime, 1.5f);
            Assert.That(waves.RemainingCount, Is.EqualTo(3));
            KillAll(horde);
            var weapon = Create<WeaponDefinition>();
            weapon.Configure("weapon_test", new MeleeAttack());
            var oldWeapon = _pickups.DropWeaponItem(new Vector2(11f, 10f), 0, weapon, float.PositiveInfinity);
            var chestReward = _pickups.DropWeaponItem(new Vector2(12f, 10f), 0, weapon, 0f, keep: true);
            var drop = _pickups.DropAmmo(new Vector2(10f, 10f), 0, ammo, 10, float.PositiveInfinity);
            Tick(runtime, 1.1f);
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Pause));
            Assert.That(waves.RemainingCount, Is.EqualTo(0));
            Assert.That(_pickups.IsLying(drop.Id), Is.True, "the drop lies through the pause");

            Assert.That(oldWeapon.RarityRingSuppressed, Is.False);

            var money = _wallet.Money;
            var expected = Mathf.CeilToInt(waves.TimeLeft) * 2; // wave 2's rate: 2 a second
            Assert.That(waves.SkipBonus, Is.EqualTo(expected));
            Assert.That(waves.Skip(), Is.True);
            Assert.That(skipped, Is.EqualTo(expected));
            Assert.That(_wallet.Money, Is.EqualTo(money + expected));
            Assert.That(waves.WaveIndex, Is.EqualTo(1));
            Assert.That(_pickups.IsLying(drop.Id), Is.False, "the next wave starts: the drop is gone");
            Assert.That(drop.WasTaken, Is.False);
            Assert.That(_pickups.IsLying(oldWeapon.Id), Is.True);
            Assert.That(oldWeapon.RarityRingSuppressed, Is.True);
            Assert.That(chestReward.RarityRingSuppressed, Is.True);

            var newWeapon = _pickups.DropWeaponItem(new Vector2(13f, 10f), 0, weapon, float.PositiveInfinity);
            Assert.That(newWeapon.RarityRingSuppressed, Is.False);
            Tick(runtime, 0.2f);
            Assert.That(horde.AliveCount, Is.EqualTo(3));
            KillAll(horde);
            Tick(runtime, 0.2f);
            Assert.That(waves.Phase, Is.EqualTo(WavePhase.Pause));
            Assert.That(waves.Skip(), Is.True);
            Assert.That(waves.WaveIndex, Is.EqualTo(2));
            Assert.That(_pickups.IsLying(oldWeapon.Id), Is.False);
            Assert.That(_pickups.IsLying(newWeapon.Id), Is.True);
            Assert.That(newWeapon.RarityRingSuppressed, Is.True);
            Assert.That(_pickups.IsLying(chestReward.Id), Is.True);
        }

        [Test]
        public void Waves_Difficulty_Health()
        {
            LevelEditing.AddMonsterSpawn(_level, new GridPosition(5, 5));
            var (runtime, horde, _) = Run(Scenario(new WaveDefinition(3f, new[] { new WaveMonster(_mass, 1f) }, spawnTime: 0f)),
                Difficulty(1.5f, 1f, 1f));
            Tick(runtime, 1.5f);
            for (var i = 0; i < horde.HighWater; i++)
                if (HordeSystem.IsAlive(horde.States[i]))
                    Assert.That(horde.Health[i], Is.EqualTo(45f).Within(0.01f), "HP × 1.5");
        }
    }
}
