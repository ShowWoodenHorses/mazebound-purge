using Purge.Application.Platform;
using Purge.Application.Services;
using Purge.Core.Grid;
using Purge.Core.Level;
using Purge.Gameplay.Combat;
using Purge.Gameplay.Doors;
using Purge.Gameplay.Drops;
using Purge.Gameplay.Effects;
using Purge.Gameplay.Grid;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Waves;
using Purge.Gameplay.Navigation;
using Purge.Gameplay.Level;
using Purge.Gameplay.Objects;
using Purge.Gameplay.Pickups;
using Purge.Gameplay.Player;
using Purge.Gameplay.Run;
using Purge.Gameplay.Sound;
using Purge.Gameplay.Spatial;
using Purge.Gameplay.Throwing;
using Purge.Gameplay.Tutorial;
using Purge.Gameplay.Vehicles;
using Purge.Gameplay.Visibility;
using Purge.Gameplay.Weapons;
using Purge.Presentation.Audio;
using Purge.Presentation.Map;
using Purge.Presentation.Stress;
using Purge.Presentation.UI;
using Purge.Presentation.Visual;
using Purge.Presentation.Visual.Horde;
using UnityEngine;
using VContainer;
using VContainer.Unity;

namespace Purge.Composition
{
    /// <summary>
    /// Scope of the active level (ТЗ §7), placed in the Game scene with Auto Run off. Built by
    /// <see cref="LevelSessionFactory"/> as a child of the ProjectLifetimeScope, which also registers
    /// <see cref="LevelData"/>, the level's <c>IAssetOwner</c> and <see cref="LevelLaunchOptions"/>.
    /// Disposing it disposes every level system.
    /// Registration order matters within a load stage and for ticking: gameplay before its views.
    /// </summary>
    public sealed class LevelLifetimeScope : LifetimeScope
    {
        [SerializeField] private LevelViewRoot _viewRoot;
        [SerializeField] private TopDownCamera _camera;

        protected override void Awake()
        {
            if (autoRun)
            {
                Debug.LogWarning("[Purge] LevelLifetimeScope must not auto-run: it is built by LevelSessionFactory.", this);
                autoRun = false;
            }

            base.Awake();
        }

        protected override void Configure(IContainerBuilder builder)
        {
            // Shared definitions live in the project scope.
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().Player, Lifetime.Singleton);
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().PlayerVisual, Lifetime.Singleton);
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().CombatVisual, Lifetime.Singleton);
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().WeaponVisuals, Lifetime.Singleton);
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().Content, Lifetime.Singleton);
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().ItemVisuals, Lifetime.Singleton);
            builder.Register(resolver => resolver.Resolve<SharedDefinitionsService>().Cards, Lifetime.Singleton);

            // Gameplay
            builder.Register(resolver => new LevelGrid(resolver.Resolve<LevelData>().Geometry), Lifetime.Singleton);
            builder.Register<DoorSystem>(Lifetime.Singleton);
            // Barrels and chests standing in cells (stage 7в): walkability reads them.
            builder.Register<CellBlockers>(Lifetime.Singleton);
            builder.Register<LevelPassability>(Lifetime.Singleton);
            builder.Register<OccupancyMap>(Lifetime.Singleton);
            builder.Register<SoundEventBus>(Lifetime.Singleton);
            builder.Register<SpatialQueryService>(Lifetime.Singleton).AsSelf().As<ISpatialQueryService>();
            builder.Register<PlayerHealth>(Lifetime.Singleton);
            builder.Register<PlayerInventory>(Lifetime.Singleton);
            builder.Register<AmmoStock>(Lifetime.Singleton);
            builder.Register<CombatTargets>(Lifetime.Singleton);
            // The run's stats from its cards (stage 6c): read by combat, pushed into the player by CardSystem.
            builder.Register<RunStats>(Lifetime.Singleton);
            builder.Register<ThrowableSlot>(Lifetime.Singleton);
            builder.Register<EffectSystem>(Lifetime.Singleton);
            // What monsters may drop: known at load (InitializeSystems), before the views load the items' looks.
            builder.Register<DropPool>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            // Tick order: weapon switching → throwing (a click that throws is not a shot) → attack (sets this tick's aim
            // and speed) → movement → steps → pickups (lifetimes) → interaction → bullets.
            // States on the player first: slow and stun act on this tick's attack and movement.
            builder.Register<PlayerStatusSystem>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            // Death and revive (stage 6d): the fallen player's delay before the window, the revived one's invulnerability.
            builder.Register<PlayerRevival>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<WeaponSystem>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<ThrowableRunEffects>(Lifetime.Singleton);
            builder.Register<Deployables>(Lifetime.Singleton);
            builder.Register<PlayerThrowing>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<PlayerCombat>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<WeaponFeelSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<PlayerSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // Right after the player: it carries them (stage 9a).
            builder.Register<VehicleSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<PlayerFootsteps>(Lifetime.Singleton).As<ILevelTickable>();
            builder.Register<PickupSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<PlayerInteraction>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<BulletSystem>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<NavigationSystem>(Lifetime.Singleton);
            // Mass monsters and the stress test weapons (inactive unless the level has StressTest settings).
            builder.Register<HordeSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<GrenadeTripwire>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            // Abilities of its monsters (stage 5c): casts on the fresh positions, monster projectiles.
            builder.Register<MonsterAbilities>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // After the horde: sized by it, tick on its fresh buckets (states act on the monsters from the next tick).
            builder.Register<StatusSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<Purge.Gameplay.Combat.UpgradeCombat>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<ZoneSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<DropSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            // Level objects (stage 7в): barrels blow up as the player's own effects (after the zones they burn in),
            // chests open by Use and give from the drop pool (before the views gather the items' looks).
            builder.Register<BarrelSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<ChestSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<MonsterDeathEffects>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // Champions' affixes (stage 5e2): trails, death blasts, a hit's state, the vampire.
            builder.Register<ChampionSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // Money of the run (stage 6b): kills and the pause's skip bonus.
            builder.Register<RunWallet>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            // Kills and score of the run (stage 6d): the result's numbers.
            builder.Register<RunScore>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            // Experience, cards and their damage (stage 6c): kills give experience, a level-up offers cards.
            builder.Register<RunExperience>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<CardSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<RunDamage>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // The run's start weapon and throwable (stage 11б) or a continued run's player (stage 6e): before the views
            // gather what to load.
            builder.Register<RunLoadout>(Lifetime.Singleton).As<ILevelLoadStep>();
            // The run's waves (stage 6): spawn the horde at the level's spawn points after its tick.
            builder.Register<WaveSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // The boss of a boss wave (stage 8a): its arena's gates, the slow-down of its death.
            builder.Register<BossSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // The safe dome at the start (stage 7в): its limit follows the waves' phase.
            builder.Register<RefugeSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            // Checkpoints of the run for its save (stage 6e): after the waves and the run's counters.
            builder.Register<SpecialRunBoosters>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<CharacterRunEffects>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<RunCheckpoints>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            // The run's boosters after the player is placed (stage 11б): start card, free rerolls, the medkit at the start.
            builder.Register<RunBoosters>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<StressWeapons>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable>();
            builder.Register<CombatSandbox>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<SmokeScreen>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            builder.Register<VisibilitySystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<MapExploration>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<LevelProgress>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
            // Registered after the wave and pickup systems, before the tutorial UI.
            builder.Register<TutorialSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<LevelAnalytics>(Lifetime.Singleton).As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>();
            builder.Register<Purge.Application.Meta.LevelDailyTasks>(Lifetime.Singleton).As<ILevelLoadStep>();
            // The simulation's pace (stage 8a: a boss's death slows it for a moment).
            builder.Register<LevelClock>(Lifetime.Singleton);
            builder.Register<LevelRuntime>(Lifetime.Singleton);
            builder.Register<PlayerDeathRule>(Lifetime.Singleton);
            builder.Register<WavesClearedRule>(Lifetime.Singleton);
            builder.RegisterEntryPoint<LevelTickDriver>();

            // Presentation
            builder.RegisterComponent(_viewRoot);
            builder.RegisterComponent(_camera);
            builder.Register<CameraAimPointer>(Lifetime.Singleton).As<IAimPointer>();
            // The player's camera distance and shake (stage 6e2).
            builder.Register<CameraSettingsPresenter>(Lifetime.Singleton).As<ILevelLoadStep>();
            builder.Register<EntityViewRegistry>(Lifetime.Singleton);
            builder.Register<LevelVisualSystem>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<LightFixturesView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<VisibilityController>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<FogOfWarView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<LevelLightMap>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<DoorViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<FrozenDoorsView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<PickupViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<DropViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Barrels, chests and the safe dome (stage 7в).
            builder.Register<LevelObjectsPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<VehicleViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<RefugeView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // The arena's gates (stage 8a): rise while a boss wave holds the player in.
            builder.Register<ArenaGatesView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<LevelObjectsHudPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<VehicleHudPresenter>(Lifetime.Singleton).As<ILevelLateTickable>();
            builder.Register<ThrowAimView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<ZoneView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>();
            builder.Register<HudPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            // The waves on the HUD (stage 6b): wave, enemies, money, the pause's countdown and skip.
            builder.Register<WaveHudPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            // The boss's bar and the flash of its death (stage 8a).
            builder.Register<BossHudPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelLateTickable>();
            // The run's coins to the HUD and the level-up flash (stage 6e).
            builder.Register<RunFeedbackPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelLateTickable>();
            // The run's level under the HP and the cards of a level-up (stage 6c).
            builder.Register<CardsPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            // The panel over a weapon on the ground compared with the one in hands (stage 6e2).
            builder.Register<PickupComparePresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelLateTickable>();
            // The death window: revive by an ad or the skill, or give up (stage 6d).
            builder.Register<DeathPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<MapPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
            builder.Register<MiniMapPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<MonsterArrowsPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<TutorialPresenter>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>();
            builder.Register<GameplayHintPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<PlayerViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<PlayerWeaponPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Pack effects (stage Э) named by content: loaded before the combat views and effects that play them.
            builder.Register<PackEffectsPlayer>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Mass effects in pack looks (stage Э2): fire on cells, burning monsters, hit sparks.
            builder.Register<PackEmitters>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, IViewWarmup>();
            // After the weapon presenter: the late tick reads the muzzle of the posed gun.
            builder.Register<CombatViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<HordeRenderer>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Officers, elite, bosses (Animator) and what their abilities show.
            builder.Register<MonsterViewPresenter>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<MinefieldView>(Lifetime.Singleton).As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<DeployablesView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<AbilityWarningView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<MonsterProjectileView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Chains of the hooks (stage 8b): after the views — from the hand where the pose put it.
            builder.Register<MonsterHookView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Dust of climbing out, puffs of sinking corpses, the rage's flash, what falls onto area strikes (stage Э3).
            builder.Register<MonsterEffectsView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<PlayerStatusView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<WeaponFeelView>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable, IViewWarmup>();
            builder.Register<WeaponEffectsView>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>().As<IViewWarmup>();
            builder.Register<StressEffectsView>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>().As<IViewWarmup>();
            // After the horde views: measures them and drives the stress test overlay.
            builder.Register<StressController>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>();
#if PURGE_DEV_LEVELS || UNITY_EDITOR || DEVELOPMENT_BUILD
            // Stage 6e1: the frames of each wave of a real run, to the Performance log (dev builds only).
            builder.Register<WavePerformanceLog>(Lifetime.Singleton).As<ILevelLoadStep, ILevelTickable>();
#endif
            // After the gameplay systems and the zombie views: it listens to them and ticks after the simulation.
            builder.Register<LevelAudioPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelTickable>();
            builder.Register<WeaponAudioPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelTickable>();
            // Abilities, calls, armor, champions, doors (stage 6e2).
            builder.Register<HordeAudioPresenter>(Lifetime.Singleton).As<ILevelLoadStep>();
            // Chests and the safe dome's loop (stage 7в).
            builder.Register<LevelObjectsAudioPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelTickable>();
            builder.Register<VehicleAudioPresenter>(Lifetime.Singleton).As<ILevelLoadStep, ILevelTickable>();
            builder.Register<FootprintsView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // Weather: emitted in the tick (nothing on pause), paused in the late tick.
            builder.Register<SnowfallView>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>().As<IViewWarmup>();
            builder.Register<BreathView>(Lifetime.Singleton).AsSelf()
                .As<ILevelLoadStep, ILevelTickable, ILevelLateTickable>().As<IViewWarmup>();
            builder.Register<NoiseWavesView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            // After the zombie views: shows their hits when they show.
            builder.Register<CombatFeedbackView>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable, IViewWarmup>();
            builder.Register<BlobShadows>(Lifetime.Singleton);
            // After the player view: the lantern follows it in the same late tick.
            builder.Register<LevelLighting>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep, ILevelLateTickable>();
            builder.Register<LevelWarmup>(Lifetime.Singleton).AsSelf().As<ILevelLoadStep>();
        }
    }

    /// <summary>
    /// Drives <see cref="LevelRuntime"/> from the player loop: simulation in Update, view sync in LateUpdate.
    /// The runtime decides whether to tick (not while loading, paused or stopped).
    /// </summary>
    public sealed class LevelTickDriver : ITickable, ILateTickable
    {
        private readonly LevelRuntime _runtime;

        public LevelTickDriver(LevelRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Tick() => _runtime.Tick(Time.deltaTime);

        public void LateTick() => _runtime.LateTick(Time.deltaTime);
    }
}
