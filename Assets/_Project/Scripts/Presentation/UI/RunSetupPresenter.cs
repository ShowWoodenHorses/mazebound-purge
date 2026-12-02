using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Application.Levels;
using Purge.Application.Meta;
using Purge.Application.Platform;
using Purge.Application.Save;
using Purge.Application.Services;
using Purge.Core.Boosters;
using Purge.Core.Definitions;
using Purge.Core.Level;
using Purge.Gameplay.Level;
using Purge.Presentation.Localization;
using UnityEngine;

namespace Purge.Presentation.UI
{
    /// <summary>
    /// The run's choice and preparation (stage 11б) over <see cref="RunSetupScreen"/>: a tile per
    /// <see cref="LevelLocation"/> (its first catalog level), the difficulties of the chosen one, «Закрытая арена» from
    /// the normal difficulty, the weapon and throwable from what <see cref="RunPreparation"/> allows, the open boosters
    /// with their prices there. Opens on the next level to play at its highest open difficulty with the last
    /// preparation (<see cref="IProgressService.Loadout"/>: weapon, throwable and the boosters still open and affordable).
    /// «В БОЙ» stores the preparation and hands the launch to the router (<see cref="FightRequested"/>: the level, the
    /// options, the boosters' cost); the podium shows the chosen weapon meanwhile.
    /// </summary>
    public sealed class RunSetupPresenter : IDisposable
    {
        private static readonly LevelLocation[] Locations =
            { LevelLocation.Forest, LevelLocation.Castle, LevelLocation.Snow, LevelLocation.Desert, LevelLocation.Volcano };

        private static readonly string[] DifficultyNames = { "easy", "normal", "hard", "unreal" };

        private readonly UIRoot _ui;
        private readonly RunPreparation _preparation;
        private readonly IProgressService _progress;
        private readonly ILevelCatalog _catalog;
        private readonly SharedDefinitionsService _shared;
        private readonly LocalizationService _texts;
        private readonly Application.Flow.GameFlow _flow;
        private readonly PlatformService _platform;
        private CancellationTokenSource _recordsRequest;

        private readonly List<WeaponDefinition> _weapons = new List<WeaponDefinition>();
        private readonly List<ThrowableDefinition> _throwables = new List<ThrowableDefinition>();
        private readonly List<BoosterDefinition> _boosters = new List<BoosterDefinition>();
        private int _secondWeapon;
        private readonly HashSet<BoosterDefinition> _chosenBoosters = new HashSet<BoosterDefinition>();
        private readonly List<RunSetupScreen.Item> _items = new List<RunSetupScreen.Item>();
        private readonly List<RunSetupScreen.Booster> _rows = new List<RunSetupScreen.Booster>();
        private readonly List<BoosterDefinition> _launchBoosters = new List<BoosterDefinition>();
        private readonly List<string> _ids = new List<string>();

        private int _location;
        private int _difficulty;
        private bool _arena;
        private bool _survival;
        private bool _records;
        private int _weapon; // 0 = the base pistol, i = _weapons[i - 1]
        private int _throwable; // 0 = none, i = _throwables[i - 1]
        private bool _initialized;

        public RunSetupPresenter(UIRoot ui, RunPreparation preparation, IProgressService progress, ILevelCatalog catalog,
            SharedDefinitionsService shared, LocalizationService texts, Application.Flow.GameFlow flow,
            PlatformService platform = null)
        {
            _ui = ui;
            _preparation = preparation;
            _progress = progress;
            _catalog = catalog;
            _shared = shared;
            _texts = texts;
            _flow = flow;
            _platform = platform;
        }

        private RunSetupScreen Screen => _ui != null ? _ui.RunSetup : null;

        /// <summary>The screen exists in this scene.</summary>
        public bool IsAvailable => Screen != null;

        public bool IsOpen { get; private set; }

        /// <summary>«В БОЙ»: (level id, launch options, the boosters' cost).</summary>
        public event Action<string, LevelLaunchOptions, int> FightRequested;

        /// <summary>Back: the main menu again.</summary>
        public event Action BackRequested;

        public void Initialize()
        {
            if (_initialized || Screen == null) return;
            _initialized = true;
            var screen = Screen;
            screen.BackClicked += OnBack;
            screen.FightClicked += OnFight;
            screen.ModeChanged += OnModeChanged;
            screen.LocationClicked += OnLocation;
            screen.DifficultyClicked += OnDifficulty;
            screen.ArenaChanged += OnArena;
            screen.WeaponClicked += OnWeapon;
            screen.SecondWeaponClicked += OnSecondWeapon;
            screen.ThrowableClicked += OnThrowable;
            screen.BoosterClicked += OnBooster;
            _texts.LanguageChanged += OnLanguageChanged;
        }

        public void Dispose()
        {
            CancelRecordsRequest();
            if (!_initialized) return;
            _initialized = false;
            _texts.LanguageChanged -= OnLanguageChanged;
            var screen = Screen;
            if (screen == null) return; // the scene is gone on quit
            screen.BackClicked -= OnBack;
            screen.FightClicked -= OnFight;
            screen.ModeChanged -= OnModeChanged;
            screen.LocationClicked -= OnLocation;
            screen.DifficultyClicked -= OnDifficulty;
            screen.ArenaChanged -= OnArena;
            screen.WeaponClicked -= OnWeapon;
            screen.SecondWeaponClicked -= OnSecondWeapon;
            screen.ThrowableClicked -= OnThrowable;
            screen.BoosterClicked -= OnBooster;
        }

        /// <summary>Fills the screen for <paramref name="levelId"/> (the next level to play) with the last preparation.</summary>
        public void Open(string levelId, bool records = false, bool survival = false)
        {
            if (Screen == null) return;
            IsOpen = true;
            _records = records;
            _survival = survival || records;
            _location = LocationIndexOf(levelId);
            _difficulty = _survival ? 0 : HighestOpenDifficulty(LevelAt(_location));
            _arena = false;

            _preparation.GetStartWeapons(_weapons);
            _preparation.GetStartThrowables(_throwables);
            _preparation.GetBoosters(_boosters);
            var loadout = _progress.Loadout;
            _weapon = 1 + _weapons.IndexOf(_preparation.Find<WeaponDefinition>(loadout?.WeaponId));
            _secondWeapon = _weapon == 0 ? 1 : 0;
            _throwable = 1 + _throwables.IndexOf(_preparation.Find<ThrowableDefinition>(loadout?.ThrowableId));
            // Never chosen (or «none», not kept): the first open one — the grenade.
            if (_throwable == 0 && string.IsNullOrEmpty(loadout?.ThrowableId) && _throwables.Count > 0) _throwable = 1;
            _chosenBoosters.Clear();
            if (loadout != null)
                foreach (var id in loadout.Boosters)
                    if (_preparation.Find<BoosterDefinition>(id) is { } booster) _chosenBoosters.Add(booster);
            DropUnavailableBoosters();
            Refresh();
        }

        public void Close()
        {
            CancelRecordsRequest();
            if (!IsOpen) return;
            IsOpen = false;
        }

        private void OnLanguageChanged()
        {
            if (IsOpen) Refresh();
        }

        // ---------------------------------------------------------------- the screen

        private void Refresh()
        {
            var screen = Screen;
            if (screen == null) return;
            screen.SetMoney(_progress.Money);
            screen.SetMode(_survival, _records);

            for (var i = 0; i < screen.LocationCount && i < Locations.Length; i++)
            {
                var level = LevelAt(i);
                var open = level != null && (_survival || _progress.IsUnlocked(level.LevelId));
                screen.SetLocation(i, _texts.Get(TextKeys.LocationPrefix + Locations[i].ToString().ToLowerInvariant()),
                    _texts.Get(TextKeys.SetupSoon), level != null, open, i == _location);
            }

            var chosen = LevelAt(_location);
            if (_records)
            {
                screen.SetArena(false, false);
                var location = Locations[_location];
                var record = _progress.FindSurvival(location.ToString().ToLowerInvariant());
                var personal = record == null
                    ? _texts.Get(TextKeys.SurvivalRecordsEmpty)
                    : _texts.Format(TextKeys.SurvivalRecordsPersonal, record.BestScore, record.BestWave);
                screen.SetRecords(personal);
                CancelRecordsRequest();
                if (_platform?.SurvivalLeaderboards is { } boards && chosen != null)
                {
                    _recordsRequest = new CancellationTokenSource();
                    ShowLeaderboardAsync(boards, location, personal, _recordsRequest.Token).Forget();
                }
                return;
            }
            for (var d = 0; d < screen.DifficultyCount && d < DifficultyNames.Length; d++)
            {
                var open = chosen != null && _progress.IsDifficultyOpen(chosen.LevelId, d);
                var completed = chosen != null && _progress.IsCompletedOn(chosen.LevelId, d);
                screen.SetDifficulty(d, _texts.Get(TextKeys.DifficultyPrefix + DifficultyNames[d]), open, completed, d == _difficulty);
            }

            screen.SetArena(!_survival && _difficulty >= 1, _arena && _difficulty >= 1);

            var throwableId = _throwable == 0 ? null : _throwables[_throwable - 1].Id;
            screen.SetLoadoutNames(
                WeaponName(_weapon),
                throwableId == null ? _texts.Get(TextKeys.No) : TextOr(TextKeys.ThrowablePrefix + throwableId, throwableId));

            _items.Clear();
            _items.Add(new RunSetupScreen.Item { Icon = WeaponIcon(_preparation.BaseWeapon), Plain = true });
            foreach (var weapon in _weapons)
                _items.Add(new RunSetupScreen.Item { Icon = WeaponIcon(weapon), Rarity = weapon.Rarity });
            screen.SetWeapons(_items, _weapon);
            var secondBarrel = _chosenBoosters.Any(booster => IsSpecial(booster, SpecialBoosterKind.SecondBarrel));
            var first = _items[_weapon];
            first.Disabled = true;
            _items[_weapon] = first;
            screen.SetSecondWeapons(_items, _secondWeapon, secondBarrel,
                secondBarrel ? WeaponName(_secondWeapon) : string.Empty);

            _items.Clear();
            _items.Add(new RunSetupScreen.Item { Icon = null, Plain = true });
            foreach (var throwable in _throwables)
                _items.Add(new RunSetupScreen.Item { Icon = ItemIcon(throwable), Rarity = throwable.Rarity });
            screen.SetThrowables(_items, _throwable);

            _rows.Clear();
            foreach (var booster in _boosters)
            {
                var price = PriceOf(booster);
                var offered = IsOffered(booster);
                _rows.Add(new RunSetupScreen.Booster
                {
                    Icon = booster.Icon,
                    Name = TextOr(TextKeys.BoosterPrefix + booster.Id, booster.Id),
                    Text = _preparation.IsOpen(booster)
                        ? TextOr(TextKeys.BoosterPrefix + booster.Id + TextKeys.BoosterTextSuffix, string.Empty)
                        : _texts.Get(TextKeys.SetupBoostersLocked),
                    Price = price,
                    Open = offered,
                    BesideWeapons = offered && IsSpecial(booster, SpecialBoosterKind.SecondBarrel),
                    Chosen = _chosenBoosters.Contains(booster),
                });
            }

            screen.SetBoosters(_rows);
            var total = Total();
            screen.SetTotal(total, chosen != null && (_survival || _progress.IsDifficultyOpen(chosen.LevelId, _difficulty)) &&
                                   total <= _progress.Money);
        }


        private void CancelRecordsRequest()
        {
            _recordsRequest?.Cancel();
            _recordsRequest?.Dispose();
            _recordsRequest = null;
        }

        private async UniTask ShowLeaderboardAsync(ISurvivalLeaderboards boards, LevelLocation location, string personal,
            CancellationToken cancellation)
        {
            SurvivalLeaderboardRow[] rows;
            try
            {
                // Rapidly switching location tiles only requests the last selected table.
                await UniTask.Delay(350, ignoreTimeScale: true, cancellationToken: cancellation);
                rows = await boards.GetTopAsync(location, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception) { rows = null; }
            if (cancellation.IsCancellationRequested) return;
            var online = rows == null ? _texts.Get(TextKeys.SurvivalRecordsUnavailable) :
                rows.Length == 0 ? _texts.Get(TextKeys.SurvivalRecordsOnlineEmpty) :
                _texts.Get(TextKeys.SurvivalRecordsPlatform) + "\n" +
                string.Join("\n", rows.Where(row => row != null)
                    .Select(row => $"{row.Rank}. {row.Name}  ·  {row.Score}"));
            Screen?.SetRecords(personal + "\n\n" + online);
        }

        // ---------------------------------------------------------------- events

        private void OnModeChanged(bool survival)
        {
            if (_survival == survival || _records) return;
            _survival = survival;
            _arena = false;
            var level = LevelAt(_location);
            if (!_survival && (level == null || !_progress.IsUnlocked(level.LevelId))) _location = 0;
            _difficulty = _survival ? 0 : HighestOpenDifficulty(LevelAt(_location));
            DropUnavailableBoosters();
            Refresh();
        }

        private void OnLocation(int index)
        {
            var level = LevelAt(index);
            if (level == null || !_survival && !_progress.IsUnlocked(level.LevelId)) return;
            _location = index;
            _difficulty = _survival ? 0 : HighestOpenDifficulty(level);
            DropUnavailableBoosters();
            Refresh();
        }

        private void OnDifficulty(int index)
        {
            var level = LevelAt(_location);
            if (level == null || !_progress.IsDifficultyOpen(level.LevelId, index)) return;
            _difficulty = index;
            DropUnavailableBoosters();
            Refresh();
        }

        private void OnArena(bool on)
        {
            _arena = on;
            Refresh();
        }

        private void OnWeapon(int index)
        {
            if (index < 0 || index > _weapons.Count) return;
            _weapon = index;
            if (_secondWeapon == _weapon) _secondWeapon = _weapon == 0 ? 1 : 0;
            DropUnavailableBoosters();
            Refresh();
        }

        private void OnSecondWeapon(int index)
        {
            if (index < 0 || index > _weapons.Count || index == _weapon) return;
            _secondWeapon = index;
            Refresh();
        }

        private void OnThrowable(int index)
        {
            if (index < 0 || index > _throwables.Count) return;
            _throwable = index;
            Refresh();
        }

        private void OnBooster(int index)
        {
            if (index < 0 || index >= _boosters.Count) return;
            var booster = _boosters[index];
            if (!IsOffered(booster)) return;
            if (!_chosenBoosters.Remove(booster)) _chosenBoosters.Add(booster);
            Refresh();
        }

        private void OnBack() => BackRequested?.Invoke();

        private void OnFight()
        {
            var level = LevelAt(_location);
            if (_records || level == null || !_survival && !_progress.IsDifficultyOpen(level.LevelId, _difficulty)) return;
            var cost = Total();
            if (cost > _progress.Money) return;

            var weapon = _weapon > 0 ? _weapons[_weapon - 1] : null;
            var throwable = _throwable > 0 ? _throwables[_throwable - 1] : null;
            _launchBoosters.Clear();
            _ids.Clear();
            foreach (var booster in _boosters)
                if (_chosenBoosters.Contains(booster))
                {
                    _launchBoosters.Add(booster);
                    _ids.Add(booster.Id);
                }

            _progress.SaveLoadout(weapon != null ? weapon.Id : string.Empty, throwable != null ? throwable.Id : string.Empty, _ids);
            var options = new LevelLaunchOptions(difficulty: _flow.DifficultyAt(_difficulty), startWeapon: weapon,
                startThrowable: throwable, boosters: new List<BoosterDefinition>(_launchBoosters),
                closeArena: _arena && _difficulty >= 1, skills: _preparation.Skills,
                secondWeapon: _launchBoosters.Any(booster => IsSpecial(booster, SpecialBoosterKind.SecondBarrel))
                    ? WeaponAt(_secondWeapon) : null,
                fallbackGrenade: _preparation.FallbackGrenade, survival: _survival);
            FightRequested?.Invoke(level.LevelId, options, cost);
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>The first catalog level of the location tile; null — none yet («СКОРО»).</summary>
        private LevelCatalogEntry LevelAt(int index)
        {
            if (index < 0 || index >= Locations.Length) return null;
            foreach (var level in _catalog.Levels)
                if (level.Location == Locations[index])
                    return level;
            return null;
        }

        private int LocationIndexOf(string levelId)
        {
            var entry = levelId != null ? _catalog.Find(levelId) : null;
            var index = entry != null ? Array.IndexOf(Locations, entry.Location) : -1;
            return index >= 0 ? index : 0;
        }

        internal int HighestOpenDifficulty(LevelCatalogEntry level)
        {
            if (level == null) return 0;
            for (var d = DifficultyNames.Length - 1; d > 0; d--)
                if (_progress.IsDifficultyOpen(level.LevelId, d))
                    return d;
            return 0;
        }

        private int PriceOf(BoosterDefinition booster) =>
            _preparation.PriceOf(booster, Locations[Mathf.Clamp(_location, 0, Locations.Length - 1)], _difficulty);

        /// <summary>Open and offered here (has a price on this location and difficulty).</summary>
        private bool IsOffered(BoosterDefinition booster) => _preparation.IsOpen(booster) && PriceOf(booster) > 0 &&
            (!IsSpecial(booster, SpecialBoosterKind.SecondBarrel) || _weapons.Count > 0) &&
            (!IsSpecial(booster, SpecialBoosterKind.SecondDome) || LevelAt(_location)?.HasRefuge == true);

        private static bool IsSpecial(BoosterDefinition booster, SpecialBoosterKind kind) =>
            booster.TryGet<SpecialBoost>(out var special) && special.Kind == kind;

        private void DropUnavailableBoosters() => _chosenBoosters.RemoveWhere(booster => !IsOffered(booster));

        private int Total()
        {
            var total = 0;
            foreach (var booster in _chosenBoosters) total += PriceOf(booster);
            return total;
        }

        private string TextOr(string key, string fallback) => _texts.Has(key) ? _texts.Get(key) : fallback;

        private WeaponDefinition WeaponAt(int index) => index == 0 ? _preparation.BaseWeapon : _weapons[index - 1];

        private string WeaponName(int index)
        {
            var id = WeaponAt(index)?.Id;
            return id == null ? _texts.Get(TextKeys.No) : TextOr(TextKeys.WeaponPrefix + id, id);
        }

        private Sprite WeaponIcon(WeaponDefinition weapon) =>
            weapon != null && _shared.WeaponVisuals != null ? _shared.WeaponVisuals.Find(weapon)?.Icon : null;

        private Sprite ItemIcon(ThrowableDefinition throwable) =>
            throwable != null && _shared.ItemVisuals != null ? _shared.ItemVisuals.Find(throwable)?.Icon : null;
    }
}
