using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Application.Assets;
using Purge.Application.Levels;
using Purge.Application.Platform;
using Purge.Application.Save;
using Purge.Application.Services;
using Purge.Core.Common;
using Purge.Core.Level;
using Purge.Core.Validation;
using Purge.Gameplay.Level;

namespace Purge.Application.Flow
{
    public enum GameFlowState
    {
        None = 0,
        Initializing = 1,
        MainMenu = 2,
        Loading = 3,
        Playing = 4,
        Paused = 5,
        Completed = 6,
        Failed = 7,
        Error = 8,

        /// <summary>The fullscreen map is open: gameplay is paused (ТЗ §60).</summary>
        Map = 10,

        /// <summary>A tutorial window is shown over the level: gameplay is paused until it is closed.</summary>
        Tip = 11,

        /// <summary>The run's level-up: gameplay is paused until a card is chosen (stage 6c).</summary>
        Cards = 12,

        /// <summary>The player is dead: gameplay is paused in the death window until a revive or giving up (stage 6d).</summary>
        Death = 13,
    }

    /// <summary>
    /// Game lifecycle (ТЗ §8). Async transitions (initialize, start level, menu) run one at a time: a new one
    /// cancels the current one and waits until it has cleaned up. Any exception in a transition is a critical
    /// error (ТЗ §109): the level is fully unloaded and the flow goes to <see cref="GameFlowState.Error"/>.
    /// </summary>
    public sealed class GameFlow : IDisposable
    {
        private const int MaxReportedValidationErrors = 3;

        private readonly IReadOnlyList<IApplicationService> _services;
        private readonly ILevelCatalog _catalog;
        private readonly IAddressablesService _addressables;
        private readonly ILevelSessionFactory _sessionFactory;
        private readonly IProgressService _progress;
        private readonly AdsService _ads;
        private readonly SharedDefinitionsService _shared;
        private readonly SaveService _save;
        private readonly IMainMenuPreparation _menuPreparation;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

        private CancellationTokenSource _transition;
        private UniTask _transitionDone = UniTask.CompletedTask;
        private ILevelSession _session;
        private LevelLaunchOptions _launchOptions = LevelLaunchOptions.Default;
        private int _launchCost;
        private bool _disposed;
        private bool _usedCheats;

        public GameFlow(IReadOnlyList<IApplicationService> services, ILevelCatalog catalog,
            IAddressablesService addressables, ILevelSessionFactory sessionFactory, IProgressService progress,
            AdsService ads = null, SharedDefinitionsService shared = null, SaveService save = null,
            IMainMenuPreparation menuPreparation = null)
        {
            _menuPreparation = menuPreparation;
            _shared = shared;
            _save = save;
            _ads = ads;
            _progress = progress;
            _services = services;
            _catalog = catalog;
            _addressables = addressables;
            _sessionFactory = sessionFactory;
        }

        public GameFlowState State { get; private set; } = GameFlowState.None;

        /// <summary>Level being loaded or played; kept after the level ends so it can be retried.</summary>
        public string CurrentLevelId { get; private set; }

        /// <summary>Description of the last critical error, shown by the error screen.</summary>
        public string ErrorMessage { get; private set; }

        public bool HasLevel => _session != null;

        /// <summary>A saved run of a catalog level can be continued (stage 6e: «Продолжить» in the menu).</summary>
        public bool HasSavedRun => _progress.HasRun && _catalog.Find(_progress.RunLevelId) != null;

        /// <summary>A run with waves is being played (not ended): leaving it for a new one gives it up (stage 6e).</summary>
        public bool IsRunActive => _session != null && _session.IsRun && State != GameFlowState.Completed &&
                                   State != GameFlowState.Failed && State != GameFlowState.Loading;

        /// <summary>The current level is the tutorial (<see cref="ILevelCatalog.Tutorial"/>).</summary>
        public bool IsTutorialLevel => CurrentLevelId != null && _catalog.Tutorial?.LevelId == CurrentLevelId;

        /// <summary>Result of the last ended run (waves, kills, money, score); null until a level ends.</summary>
        public LevelResult? LastResult { get; private set; }

        /// <summary>The level of the last ended run had been completed before it.</summary>
        public bool LastWasCompletedBefore { get; private set; }

        /// <summary>The last result's money was doubled by a rewarded ad (<see cref="DoubleRewardAsync"/>).</summary>
        public bool LastRewardDoubled { get; private set; }

        /// <summary>The result window may offer ×2: a run ended with money, not doubled yet.</summary>
        public bool CanDoubleReward => !IsTestRun && !IsTutorialLevel &&
            (State == GameFlowState.Completed || State == GameFlowState.Failed) && !LastRewardDoubled &&
            LastResult is { } result && result.Money > 0;

        /// <summary>Placement of the result's rewarded ×2.</summary>
        public const string DoublePlacement = "result_double";

        public event Action<GameFlowState> StateChanged;

        /// <summary>
        /// The launch of the current run (stage 11б: difficulty, arena, start weapon and throwable, boosters); kept after
        /// the level ends for the retry.
        /// </summary>
        public LevelLaunchOptions CurrentLaunch { get; private set; } = LevelLaunchOptions.Default;

        public event Action<LevelLocation, long> SurvivalRecordSet;

        /// <summary>The current run's difficulty: 0 = easy … 3 = unreal (stage 11б).</summary>
        public int CurrentDifficulty => DifficultyIndex(CurrentLaunch);

        /// <summary>The current run plays with the arena closed (the choice «Закрытая арена», normal difficulty and up).</summary>
        public bool CurrentArenaClosed => CurrentLaunch.CloseArena && CurrentDifficulty >= 1;

        /// <summary>The money the current run's boosters cost (taken at its start).</summary>
        public int CurrentBoosterCost { get; private set; }

        public UniTask InitializeApplication() => RunTransition("InitializeApplication", async cancellation =>
        {
            if (State != GameFlowState.None)
                throw new InvalidOperationException("Application is already initialized.");

            SetState(GameFlowState.Initializing);
            foreach (var service in _services)
            {
                GameLog.Info(LogChannel.Bootstrap, $"Initializing {service.Name}.");
                await service.InitializeAsync(cancellation);
            }

            GameLog.Info(LogChannel.Bootstrap, $"Application initialized: {_catalog.Levels.Count} level(s) in catalog.");
        });

        public UniTask OpenMainMenu() => RunTransition("OpenMainMenu", async cancellation =>
        {
            if (HasLevel)
            {
                // Left from the pause: a run stays in its save (its last checkpoint) for «Продолжить».
                var levelEnded = State == GameFlowState.Completed || State == GameFlowState.Failed;
                SetState(GameFlowState.Loading);
                await UnloadLevelAsync();
                // From the result window: an interstitial where the site wants one at this break (over the loading screen).
                if (levelEnded && _ads != null) await _ads.ShowOnMenuReturnAsync(cancellation);
            }

            if (_menuPreparation != null) await _menuPreparation.PrepareAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            SetState(GameFlowState.MainMenu);
        });

        /// <param name="options">Start point and seed; default = random start (ТЗ §61).</param>
        /// <param name="boosterCost">
        /// The money for <see cref="LevelLaunchOptions.Boosters"/> (stage 11б): taken once the level has loaded; when the
        /// player has less, the run starts without boosters.
        /// </param>
        public bool CanReplayTutorial => State == GameFlowState.MainMenu && _catalog.Tutorial != null;

        public UniTask ReplayTutorial() => CanReplayTutorial ? StartLevel(_catalog.Tutorial.LevelId) : UniTask.CompletedTask;

        public UniTask StartLevel(string levelId, LevelLaunchOptions options = null, int boosterCost = 0) =>
            RunTransition($"StartLevel({levelId})",
                cancellation => StartLevelAsync(levelId, options ?? LevelLaunchOptions.Default, boosterCost, cancellation));

        /// <summary>The run's difficulty by number (stage 11б) from the catalog; null when the catalog has none.</summary>
        public Core.Monsters.DifficultyDefinition DifficultyAt(int index)
        {
            var difficulties = _catalog.Difficulties;
            return index >= 0 && index < difficulties.Count ? difficulties[index] : null;
        }

        /// <summary>
        /// Restarts the current level with the same launch options (a forced start stays forced) as a new run: a run left
        /// from the pause is given up, its money goes to the save.
        /// </summary>
        public UniTask RetryLevel() =>
            CurrentLevelId == null ? UniTask.CompletedTask : RunTransition($"RetryLevel({CurrentLevelId})",
                cancellation => StartLevelAsync(CurrentLevelId, _launchOptions, _launchCost, cancellation, _usedCheats));

        /// <summary>«Продолжить» (stage 6e): the saved run, in the pause before its wave.</summary>
        public UniTask ContinueRun()
        {
            var levelId = _progress.RunLevelId;
            var run = _progress.LoadRun();
            if (run == null) return UniTask.CompletedTask;
            if (_catalog.Find(levelId) == null)
            {
                GameLog.Warning(LogChannel.GameFlow, $"The saved run's level '{levelId}' is not in the catalog: the run is dropped.");
                _progress.ClearRun();
                return UniTask.CompletedTask;
            }

            // Its difficulty and arena from the save; its boosters keep what lasts (the medkit, free rerolls).
            var boosters = new List<Core.Boosters.BoosterDefinition>();
            foreach (var id in run.Boosters)
                if (_shared?.Content?.Find<Core.Boosters.BoosterDefinition>(id) is { } booster) boosters.Add(booster);
            return StartLevel(levelId, new LevelLaunchOptions(difficulty: DifficultyAt(run.Difficulty), resume: run,
                boosters: boosters, closeArena: run.ArenaClosed));
        }

        public UniTask ExitToMenu() => OpenMainMenu();

        public bool IsTestRun => _usedCheats || _save?.IsDevProgress == true;

        public int RunCardLevel(Core.Cards.CardDefinition card) =>
            State == GameFlowState.Paused && _session is IRunCardProgress progress ? progress.LevelOf(card) : 0;

        public bool CanUseCheats => UnityEngine.Debug.isDebugBuild && State == GameFlowState.Paused &&
                                   _session is ILevelCheats && _shared?.Content != null;

        public void UseCheat(string weaponId)
        {
            if (!CanUseCheats || _session is not ILevelCheats cheats) return;
            var content = _shared.Content;
            if (weaponId == null)
            {
                foreach (var item in content.Items)
                {
                    if (item is not Core.Definitions.AmmoDefinition ammo) continue;
                    _usedCheats = true;
                    cheats.AddAmmo(ammo, 100);
                }
            }
            else if (content.Find<Core.Definitions.WeaponDefinition>(weaponId) is { } weapon)
            {
                _usedCheats = true;
                cheats.SpawnWeapon(weapon);
            }
        }

        /// <summary>Starts a loaded level. Called by <see cref="StartLevel"/> once all load steps are done.</summary>
        public void StartGameplay()
        {
            if (State != GameFlowState.Loading || _session == null)
                throw new InvalidOperationException($"Gameplay can start only for a loaded level (state: {State}).");

            _session.StartGameplay();
            SetState(GameFlowState.Playing);
        }

        public void PauseGameplay()
        {
            if (State != GameFlowState.Playing) return;
            _session.SetPaused(true);
            SetState(GameFlowState.Paused);
        }

        public void ResumeGameplay()
        {
            if (State != GameFlowState.Paused) return;
            _session.SetPaused(false);
            SetState(GameFlowState.Playing);
        }

        /// <summary>Opens the fullscreen map; gameplay is paused while it is open (ТЗ §60).</summary>
        public void OpenMap()
        {
            if (State != GameFlowState.Playing) return;
            _session.SetPaused(true);
            SetState(GameFlowState.Map);
        }

        public void CloseMap()
        {
            if (State != GameFlowState.Map) return;
            if (_ads != null && _ads.IsShowing) return; // a rewarded ad is asked for: the level waits for it (site rules)
            _session.SetPaused(false);
            SetState(GameFlowState.Playing);
        }

        /// <summary>Shows a tutorial window: gameplay pauses until <see cref="CloseTip"/>.</summary>
        public void OpenTip()
        {
            if (State != GameFlowState.Playing) return;
            _session.SetPaused(true);
            SetState(GameFlowState.Tip);
        }

        public void CloseTip()
        {
            if (State != GameFlowState.Tip) return;
            _session.SetPaused(false);
            SetState(GameFlowState.Playing);
        }

        /// <summary>Shows the cards of a level-up: gameplay pauses until <see cref="CloseCards"/>.</summary>
        public void OpenCards()
        {
            if (State != GameFlowState.Playing) return;
            _session.SetPaused(true);
            SetState(GameFlowState.Cards);
        }

        public void CloseCards()
        {
            if (State != GameFlowState.Cards) return;
            if (_ads != null && _ads.IsShowing) return; // the reroll's rewarded ad is still showing
            _session.SetPaused(false);
            SetState(GameFlowState.Playing);
        }

        /// <summary>The player died (stage 6d): gameplay pauses in the death window until <see cref="CloseDeath"/> or the end.</summary>
        public void OpenDeath()
        {
            if (State != GameFlowState.Playing) return;
            _session.SetPaused(true);
            SetState(GameFlowState.Death);
        }

        /// <summary>The player revived: the game goes on.</summary>
        public void CloseDeath()
        {
            if (State != GameFlowState.Death) return;
            if (_ads != null && _ads.IsShowing) return;
            _session.SetPaused(false);
            SetState(GameFlowState.Playing);
        }

        /// <summary>
        /// The result's ×2 (ТЗ: rewarded ×2 к заработку, при победе и при смерти): after the ad was watched the run's money
        /// is added once more. True when doubled.
        /// </summary>
        public async UniTask<bool> DoubleRewardAsync(CancellationToken cancellation)
        {
            if (!CanDoubleReward) return false;
            var money = LastResult.Value.Money;
            LastRewardDoubled = true; // no second offer while the ad is shown
            var watched = _ads == null || await _ads.ShowRewardedAsync(DoublePlacement, cancellation);
            if (!watched)
            {
                LastRewardDoubled = false;
                return false;
            }

            try
            {
                _progress.AddMoney(money);
            }
            catch (Exception e)
            {
                GameLog.Exception(LogChannel.Save, e, "Saving the doubled money failed");
            }

            return true;
        }

        public void CompleteLevel() => EndLevel(GameFlowState.Completed);

        public void FailLevel() => EndLevel(GameFlowState.Failed);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _lifetime.Cancel();
            _transition?.Cancel();
            if (_session != null)
            {
                _session.Finished -= OnLevelFinished;
                _session.RunCheckpoint -= OnRunCheckpoint;
                _session.Dispose();
                _session = null;
            }

            _lifetime.Dispose();
            StateChanged = null;
        }

        private async UniTask StartLevelAsync(string levelId, LevelLaunchOptions options, int boosterCost,
            CancellationToken cancellation, bool testRun = false)
        {
            var fromMenu = State == GameFlowState.MainMenu;
            // Retry from the pause: the run is given up for a new one, its money goes to the save (stage 6e).
            if (IsRunActive && !_usedCheats && !IsTutorialLevel) AbandonRun(_session.GetResult(LevelOutcome.Failed).Money);
            SetState(GameFlowState.Loading);
            CurrentLevelId = levelId;
            if (IsTutorialLevel)
                options = new LevelLaunchOptions(seed: options.Seed,
                    startThrowable: _shared?.Content?.Find<Purge.Core.Definitions.ThrowableDefinition>("grenade"));
            // A retry is a new run: not the continued one again (its difficulty and arena stay); a new seed unless the
            // caller forced one. Boosters the player cannot pay for any more are left out (a retry buys them again).
            if (boosterCost > 0 && _progress.Money < boosterCost)
            {
                GameLog.Info(LogChannel.GameFlow, $"Boosters cost {boosterCost}, money {_progress.Money}: the run starts without them.");
                options = new LevelLaunchOptions(options.StartIndex, options.Seed, options.Difficulty, options.Resume, options.Bot,
                    options.StartWeapon, options.StartThrowable, null, options.CloseArena,
                    options.Skills, fallbackGrenade: options.FallbackGrenade, survival: options.Survival);
                boosterCost = 0;
            }

            _launchOptions = options.Resume != null
                ? new LevelLaunchOptions(difficulty: options.Difficulty, closeArena: options.CloseArena, survival: options.Survival)
                : options;
            _launchCost = options.Resume != null ? 0 : boosterCost;
            if (!options.Seed.HasValue) options = options.WithSeed(NewSeed());
            CurrentLaunch = options;
            CurrentBoosterCost = _launchCost;
            LastResult = null;
            LastWasCompletedBefore = false;
            LastRewardDoubled = false;
            GameLog.Info(LogChannel.LevelLoading, $"Loading level '{levelId}'.");

            // Stop current gameplay, dispose the old LevelScope, release its Addressables.
            await UnloadLevelAsync();
            _usedCheats = testRun;

            // An interstitial before the level (retry, next, from the menu) when the ad policy allows; over the loading screen.
            if (_ads != null && !IsTutorialLevel) await _ads.ShowBeforeLevelAsync(levelId, fromMenu, cancellation);

            var entry = _catalog.Find(levelId)
                        ?? throw new LevelLoadException($"Level '{levelId}' is not in the level catalog.");

            try
            {
                var levelAssets = _addressables.CreateOwner("Level " + levelId);
                LevelData level;
                try
                {
                    level = await levelAssets.LoadAsync<LevelData>(entry.Address, cancellation);
                    EnsurePlayable(level);
                }
                catch
                {
                    levelAssets.Dispose();
                    throw;
                }

                _session = await _sessionFactory.CreateAsync(level, levelAssets, options, cancellation);
                _session.Finished += OnLevelFinished;
                _session.RunCheckpoint += OnRunCheckpoint;
                await _session.LoadAsync(cancellation);
                cancellation.ThrowIfCancellationRequested();
                // A new run instead of the saved one: the saved one is given up, its money goes to the save (stage 6e).
                if (!testRun && !IsTutorialLevel && options.Resume == null && _session.IsRun && _progress.HasRun)
                    AbandonRun(_progress.LoadRun()?.Money ?? 0);
                // ТЗ: списание на старте — the boosters are paid once the run is there.
                if (!testRun && boosterCost > 0 && !_progress.SpendMoney(boosterCost))
                    GameLog.Warning(LogChannel.GameFlow, $"Boosters ({boosterCost}) could not be paid: money {_progress.Money}.");
            }
            catch
            {
                // Never leave a partially initialized level (ТЗ §109).
                await UnloadLevelAsync();
                throw;
            }

            GameLog.Info(LogChannel.LevelLoading, $"Level '{levelId}' loaded.");
            StartGameplay();
        }

        private static void EnsurePlayable(LevelData level)
        {
            var report = LevelValidator.Validate(level);
            if (report.IsValid)
            {
                if (report.WarningCount > 0)
                    GameLog.Info(LogChannel.Validation, $"Level '{level.name}' has {report.WarningCount} validation warning(s).");
                return;
            }

            var message = new StringBuilder($"Level '{level.name}' has {report.ErrorCount} validation error(s):");
            var listed = 0;
            foreach (var issue in report.Issues)
            {
                if (issue.Severity != ValidationSeverity.Error) continue;
                message.Append("\n- ").Append(issue.Message);
                if (++listed == MaxReportedValidationErrors) break;
            }

            throw new LevelLoadException(message.ToString());
        }

        private async UniTask UnloadLevelAsync()
        {
            var session = _session;
            if (session == null) return;
            _session = null;

            session.Finished -= OnLevelFinished;
            session.RunCheckpoint -= OnRunCheckpoint;
            try
            {
                session.StopGameplay();
                await session.UnloadAsync();
                GameLog.Info(LogChannel.LevelUnloading, $"Level '{CurrentLevelId}' unloaded.");
            }
            catch (Exception e)
            {
                GameLog.Exception(LogChannel.LevelUnloading, e, $"Unloading level '{CurrentLevelId}' failed");
            }
        }

        private void OnLevelFinished(LevelOutcome outcome)
        {
            if (outcome == LevelOutcome.Completed) CompleteLevel();
            else FailLevel();
        }

        /// <summary>
        /// ТЗ §88–89, stage 6d: stop gameplay → the run's result → save (money and kills always — при смерти собранное
        /// остаётся; the completion when won) → result window.
        /// </summary>
        private void EndLevel(GameFlowState result)
        {
            if (State != GameFlowState.Playing && State != GameFlowState.Paused && State != GameFlowState.Map &&
                State != GameFlowState.Tip && State != GameFlowState.Cards && State != GameFlowState.Death)
                return;

            _session.StopGameplay();
            var outcome = result == GameFlowState.Completed ? LevelOutcome.Completed : LevelOutcome.Failed;
            var levelResult = _session.GetResult(outcome);
            LastResult = _usedCheats
                ? new LevelResult(levelResult.Completed, levelResult.Kills, levelResult.Time, levelResult.Waves,
                    levelResult.WaveCount, revives: levelResult.Revives)
                : levelResult;
            LastRewardDoubled = false;
            LastWasCompletedBefore = _progress.IsCompleted(CurrentLevelId);
            GameLog.Info(LogChannel.GameFlow, $"Level '{CurrentLevelId}' ended: {levelResult}.");

            if (_usedCheats)
            {
                SetState(result);
                return;
            }

            try
            {
                if (IsTutorialLevel)
                {
                    var reward = outcome == LevelOutcome.Completed && !LastWasCompletedBefore
                        ? _shared?.Content?.Find<Purge.Core.Definitions.WeaponDefinition>(Purge.Application.Meta.ArsenalService.TutorialPurchaseId)?.PurchasePrice ?? 0
                        : 0;
                    LastResult = new LevelResult(levelResult.Completed, levelResult.Kills, levelResult.Time,
                        levelResult.Waves, levelResult.WaveCount, money: reward, score: levelResult.Score);
                    if (levelResult.Completed && !LastWasCompletedBefore)
                        _progress.RecordRun(CurrentLevelId, LastResult.Value, CurrentDifficulty);
                }
                else if (CurrentLaunch.Survival && _catalog.Find(CurrentLevelId) is { } entry)
                {
                    if (_progress.RecordSurvival(entry.Location.ToString().ToLowerInvariant(), levelResult) && !IsTestRun)
                        SurvivalRecordSet?.Invoke(entry.Location, levelResult.Score);
                }
                else
                {
                    LastResult = _progress.RecordRun(CurrentLevelId, levelResult, CurrentDifficulty, CurrentArenaClosed);
                    if (_session.IsRun) _progress.ClearRun();
                } // ТЗ: смерть удаляет сейв забега; a won run has none either
            }
            catch (Exception e)
            {
                // Losing a save must not take the result screen away.
                GameLog.Exception(LogChannel.Save, e, $"Recording the run of '{CurrentLevelId}' failed");
            }

            SetState(result);
        }

        /// <summary>A run is given up for a new one (stage 6e): its money goes to the save, its save goes.</summary>
        private void AbandonRun(int money)
        {
            try
            {
                GameLog.Info(LogChannel.GameFlow, $"Run given up with {money} money.");
                _progress.AbandonRun(money);
            }
            catch (Exception e)
            {
                GameLog.Exception(LogChannel.Save, e, "Saving the given up run's money failed");
            }
        }

        /// <summary>A checkpoint of the run (a wave started or cleared) goes to the save at once (ТЗ «Продолжение забега»).</summary>
        private void OnRunCheckpoint(Gameplay.Run.RunSnapshot run)
        {
            if (_usedCheats || CurrentLevelId == null || IsTutorialLevel) return;
            try
            {
                _progress.SaveRun(CurrentLevelId, run.Difficulty, run);
            }
            catch (Exception e)
            {
                GameLog.Exception(LogChannel.Save, e, $"Saving the run of '{CurrentLevelId}' failed");
            }
        }

        private static int DifficultyIndex(LevelLaunchOptions options) =>
            options.Difficulty != null ? (int)options.Difficulty.Level : options.Resume?.Difficulty ?? 0;

        private static int _seeds;

        /// <summary>A fresh seed of a new run: one for all its systems (waves, cards, start), kept in its save.</summary>
        private static int NewSeed() => (int)StableHash.Of($"run/{Environment.TickCount}/{++_seeds}");

        private async UniTask RunTransition(string name, Func<CancellationToken, UniTask> body)
        {
            if (_disposed) return;

            _transition?.Cancel();
            var transition = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _transition = transition;

            var previous = _transitionDone;
            var done = new UniTaskCompletionSource();
            _transitionDone = done.Task;

            try
            {
                await previous;
                transition.Token.ThrowIfCancellationRequested();
                await body(transition.Token);
            }
            catch (OperationCanceledException) when (transition.IsCancellationRequested)
            {
                GameLog.Info(LogChannel.GameFlow, $"{name} cancelled.");
            }
            catch (Exception e)
            {
                await EnterErrorAsync(name, e);
            }
            finally
            {
                if (_transition == transition) _transition = null;
                transition.Dispose();
                done.TrySetResult();
            }
        }

        private async UniTask EnterErrorAsync(string operation, Exception exception)
        {
            GameLog.Exception(LogChannel.GameFlow, exception, $"{operation} failed");
            await UnloadLevelAsync();
            if (_disposed) return;

            ErrorMessage = exception.Message;
            SetState(GameFlowState.Error);
        }

        private void SetState(GameFlowState state)
        {
            if (State == state) return;
            GameLog.Info(LogChannel.GameFlow, $"{State} → {state}");
            State = state;
            StateChanged?.Invoke(state);
        }
    }
}
