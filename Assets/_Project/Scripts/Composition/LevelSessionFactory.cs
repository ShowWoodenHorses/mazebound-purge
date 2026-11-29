using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Application.Assets;
using Purge.Application.Flow;
using Purge.Core.Common;
using Purge.Core.Level;
using Purge.Core.Grid;
using Purge.Core.Definitions;
using Purge.Gameplay.Pickups;
using Purge.Gameplay.Weapons;
using Purge.Application.Services;
using Purge.Gameplay.Balance;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Waves;
using Purge.Gameplay.Level;
using Purge.Gameplay.Player;
using Purge.Gameplay.Run;
using UnityEngine;
using UnityEngine.SceneManagement;
using VContainer;
using VContainer.Unity;

namespace Purge.Composition
{
    /// <summary>
    /// Creates a level session: loads the Game scene additively and builds its <see cref="LevelLifetimeScope"/>
    /// as a child of the project scope. On any failure everything created so far is undone.
    /// </summary>
    public sealed class LevelSessionFactory : ILevelSessionFactory
    {
        private readonly LifetimeScope _parent;
        private readonly string _sceneName;

        public LevelSessionFactory(LifetimeScope parent, string sceneName)
        {
            _parent = parent;
            _sceneName = sceneName;
        }

        public async UniTask<ILevelSession> CreateAsync(LevelData level, IAssetOwner levelAssets, LevelLaunchOptions options,
            CancellationToken cancellation)
        {
            var scene = default(Scene);
            LevelLifetimeScope scope = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();

                var loading = SceneManager.LoadSceneAsync(_sceneName, LoadSceneMode.Additive)
                              ?? throw new LevelLoadException($"Scene '{_sceneName}' is not in Build Settings.");
                // Not cancelled midway: a scene can only be unloaded after it has finished loading.
                await loading.ToUniTask();
                scene = SceneManager.GetSceneByName(_sceneName);
                cancellation.ThrowIfCancellationRequested();

                SceneManager.SetActiveScene(scene);
                scope = FindScope(scene)
                        ?? throw new LevelLoadException($"Scene '{_sceneName}' has no {nameof(LevelLifetimeScope)} at its root.");

                scope.parentReference.Object = _parent;
                using (LifetimeScope.Enqueue(builder =>
                       {
                           builder.RegisterInstance(level);
                           builder.RegisterInstance(levelAssets);
                           builder.RegisterInstance(options ?? LevelLaunchOptions.Default);
                           // Stress test levels and the sandbox (its benchmark, stage 5): the autopilot wraps the player's input.
                           if (level.StressTest != null)
                               builder.Register(resolver => new StressAutopilotInput(
                                       (IPlayerInput)resolver.Resolve<IInputService>(), level), Lifetime.Singleton)
                                   .As<IPlayerInput>();
                           // The balance bot's run (stage 10a): its input instead of the player's, the bot and its
                           // recorder tick after every gameplay system (this configuration comes after the scope's own).
                           else if (options?.Bot != null)
                           {
                               builder.Register<BotInput>(Lifetime.Singleton).AsSelf().As<IPlayerInput>();
                               builder.Register<BalanceBot>(Lifetime.Singleton).AsSelf().As<ILevelTickable>();
                               builder.Register<BotRecorder>(Lifetime.Singleton).As<ILevelTickable>();
                           }
                       }))
                {
                    scope.Build();
                }

                var runtime = scope.Container.Resolve<LevelRuntime>();
                var progress = scope.Container.Resolve<LevelProgress>();
                var checkpoints = scope.Container.Resolve<RunCheckpoints>();
                // Rules subscribe on creation and are disposed with the scope (the death rule — on the revival's death).
                scope.Container.Resolve<PlayerDeathRule>();
                scope.Container.Resolve<WavesClearedRule>();
                GameLog.Info(LogChannel.LevelLoading, $"LevelScope for '{level.name}' created.");
                return new LevelSession(scope, scene, levelAssets, runtime, progress, checkpoints);
            }
            catch
            {
                if (scope != null) scope.Dispose();
                if (scene.IsValid() && scene.isLoaded) await SceneManager.UnloadSceneAsync(scene).ToUniTask();
                levelAssets.Dispose();
                throw;
            }
        }

        private static LevelLifetimeScope FindScope(Scene scene)
        {
            foreach (var root in scene.GetRootGameObjects())
                if (root.TryGetComponent<LevelLifetimeScope>(out var scope))
                    return scope;

            return null;
        }

        private sealed class LevelSession : ILevelSession, ILevelCheats, IRunCardProgress
        {
            private readonly Scene _scene;
            private readonly IAssetOwner _assets;
            private readonly LevelRuntime _runtime;
            private readonly LevelProgress _progress;
            private readonly RunCheckpoints _checkpoints;
            private LevelLifetimeScope _scope;
            private bool _released;

            public LevelSession(LevelLifetimeScope scope, Scene scene, IAssetOwner assets, LevelRuntime runtime,
                LevelProgress progress, RunCheckpoints checkpoints)
            {
                _progress = progress;
                _checkpoints = checkpoints;
                _checkpoints.Reached += OnCheckpoint;
                _scope = scope;
                _scene = scene;
                _assets = assets;
                _runtime = runtime;
                _runtime.Finished += OnFinished;
            }

            public event Action<LevelOutcome> Finished;

            public event Action<RunSnapshot> RunCheckpoint;

            public bool IsRun => !_released && _checkpoints.IsActive;

            public int LevelOf(Purge.Core.Cards.CardDefinition card) =>
                _scope.Container.Resolve<CardSystem>().LevelOf(card);

            public UniTask LoadAsync(CancellationToken cancellation) => _runtime.LoadAsync(cancellation);

            public void StartGameplay() => _runtime.StartGameplay();

            public void SetPaused(bool paused) => _runtime.SetPaused(paused);

            public void StopGameplay() => _runtime.Stop();

            public void AddAmmo(AmmoDefinition ammo, int amount) =>
                _scope.Container.Resolve<AmmoStock>().Add(ammo, amount);

            public void SpawnWeapon(WeaponDefinition weapon)
            {
                var player = _scope.Container.Resolve<PlayerSystem>();
                var pickups = _scope.Container.Resolve<PickupSystem>();
                var blockers = (IPlayerBlockers)player;
                var origin = player.Cell;
                var drop = origin;
                for (var i = 0; i < 4; i++)
                {
                    var dx = i == 0 ? 1 : i == 1 ? -1 : 0;
                    var dy = i == 2 ? 1 : i == 3 ? -1 : 0;
                    var cell = new GridPosition(origin.X + dx, origin.Y + dy, origin.Floor);
                    var center = new Vector2(cell.X, cell.Y);
                    if (!blockers.IsWalkable(cell) || !blockers.CanEnter(cell) ||
                        blockers.OverlapsBody(center, 0.25f) || pickups.At(cell).Count != 0) continue;
                    drop = cell;
                    break;
                }

                pickups.DropWeaponItem(new Vector2(drop.X, drop.Y), drop.Floor, weapon, float.PositiveInfinity);
            }

            public LevelResult GetResult(LevelOutcome outcome) => _progress.GetResult(outcome);

            public async UniTask UnloadAsync()
            {
                if (_released) return;
                DisposeScope();
                if (_scene.IsValid() && _scene.isLoaded)
                    await SceneManager.UnloadSceneAsync(_scene).ToUniTask();
                ReleaseAssets();
                // Frees what has no owner handle: static batching meshes, released prefabs' dependencies.
                await Resources.UnloadUnusedAssets().ToUniTask();
            }

            public void Dispose()
            {
                if (_released) return;
                DisposeScope();
                ReleaseAssets();
            }

            // ТЗ §9 order: dispose the LevelScope, then release level Addressables.
            private void DisposeScope()
            {
                _released = true;
                _runtime.Finished -= OnFinished;
                _checkpoints.Reached -= OnCheckpoint;
                Finished = null;
                RunCheckpoint = null;
                if (_scope != null) _scope.Dispose();
                _scope = null;
            }

            private void ReleaseAssets() => _assets.Dispose();

            private void OnFinished(LevelOutcome outcome) => Finished?.Invoke(outcome);

            private void OnCheckpoint(RunSnapshot run) => RunCheckpoint?.Invoke(run);
        }
    }
}
