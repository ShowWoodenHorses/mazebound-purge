using System;
using Purge.Core.Definitions;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Core.Cards;
using Purge.Core.Common;
using Purge.Gameplay.Horde;
using Purge.Gameplay.Level;
using Purge.Gameplay.Pickups;
using Purge.Gameplay.Player;
using Purge.Gameplay.Throwing;
using UnityEngine;

namespace Purge.Gameplay.Run
{
    /// <summary>
    /// Cards of the run (stage 6c; ТЗ «Прогрессия»): a level-up of <see cref="RunExperience"/> offers
    /// <see cref="CardDeck.Choices"/> cards of the deck by the weights of their rarity (no card twice; one at its last
    /// level never), the player picks one (<see cref="Choose"/>) and its modules act until the run's end: stats into
    /// <see cref="RunStats"/> (and from there into the player — speed, max HP, the magnet), throwables into the slot.
    /// One reroll per offer (<see cref="Reroll"/>: a rewarded ad, asked for by the presentation) brings other cards when the
    /// deck has them. When every card is at its last level, a level-up offers nothing. Deterministic by the run's seed.
    /// The cards' heal for a kill is dealt here too.
    /// </summary>
    public sealed class CardSystem : ILevelLoadStep, ILevelTickable, IDisposable
    {
        private readonly RunExperience _experience;
        private readonly RunStats _stats;
        private readonly CardDeck _deck;
        private readonly PlayerHealth _health;
        private readonly PlayerSystem _player;
        private readonly ThrowableSlot _throwables;
        private readonly PickupSystem _pickups;
        private readonly HordeSystem _horde;
        private readonly RunDamage _runDamage;
        private readonly DeterministicRandom _random;
        private readonly Dictionary<CardDefinition, int> _levels = new Dictionary<CardDefinition, int>();
        private readonly List<CardDefinition> _offer = new List<CardDefinition>();
        private readonly List<CardDefinition> _candidates = new List<CardDefinition>();
        private readonly List<CardDefinition> _previous = new List<CardDefinition>();
        private bool _subscribed;
        private readonly bool _wideChoice;
        private readonly bool _canBanish;
        public string BanishedCard { get; private set; }
        public bool CanBanish => _canBanish && string.IsNullOrEmpty(BanishedCard) &&
            _offer.Exists(card => card.Evolution == null);

        public CardSystem(RunExperience experience, RunStats stats, PlayerHealth health, PlayerSystem player,
            ThrowableSlot throwables, PickupSystem pickups, HordeSystem horde, LevelLaunchOptions options = null,
            CardDeck deck = null, RunDamage runDamage = null)
        {
            _experience = experience;
            _wideChoice = options?.HasSkill(CharacterSkills.WideChoice) == true;
            _canBanish = options?.HasSkill(CharacterSkills.CardControl) == true;
            BanishedCard = options?.Resume?.BanishedCard;
            _stats = stats;
            _deck = deck;
            _health = health;
            _player = player;
            _throwables = throwables;
            _pickups = pickups;
            _horde = horde;
            _runDamage = runDamage;
            _random = new DeterministicRandom((int)StableHash.Of($"cards/{options?.Seed ?? Environment.TickCount}"));
        }

        public LevelLoadStage Stage => LevelLoadStage.SpawnZombies;

        public bool IsActive => _deck != null && _experience.IsActive;

        public CardDeck Deck => _deck;
        public RunPerkState PerkState
        {
            get
            {
                var state = _stats.CapturePerks();
                state.FieldSurgeonBarrier = _health?.FieldSurgeonBarrier ?? 0;
                return state;
            }
        }

        public void RestorePerks(RunPerkState state)
        {
            _stats.RestorePerks(state);
            _health?.RestoreFieldSurgeonBarrier(state.FieldSurgeonBarrier);
            PushToPlayer();
        }

        /// <summary>The cards to choose from now; empty when nothing is offered.</summary>
        public IReadOnlyList<CardDefinition> Offer => _offer;

        public bool HasOffer => _offer.Count > 0;

        /// <summary>The reroll of this offer is spent.</summary>
        public bool RerollUsed { get; private set; }

        /// <summary>Rerolls of the run without the rewarded ad (stage 11б: the booster); each still once per offer.</summary>
        public int FreeRerolls { get; private set; }

        /// <summary>Sets the free rerolls (the booster at the start, a continued run's left).</summary>
        public void SetFreeRerolls(int count) => FreeRerolls = Math.Max(0, count);

        /// <summary>A reroll paid with a free one (no ad); false when none is left or the reroll is not possible.</summary>
        public bool RerollFree()
        {
            if (FreeRerolls <= 0 || !Reroll()) return false;
            FreeRerolls--;
            return true;
        }

        /// <summary>Cards picked in the run (each with its level).</summary>
        public IReadOnlyDictionary<CardDefinition, int> Levels => _levels;

        /// <summary>After the offer appeared, changed (reroll) or went (chosen).</summary>
        public event Action OfferChanged;

        /// <summary>(card, its level now) after the player picked it.</summary>
        public event Action<CardDefinition, int> Chosen;

        public UniTask ExecuteAsync(CancellationToken cancellation)
        {
            if (_subscribed || _deck == null || !_horde.IsActive) return UniTask.CompletedTask;
            _horde.Killed += OnKilled;
            if (_health != null)
            {
                _health.Hurt += OnHurt;
                _health.HealthLost += OnHealthLost;
                _health.Changed += OnHealthChanged;
            }
            _subscribed = true;
            return UniTask.CompletedTask;
        }

        public void Dispose()
        {
            if (!_subscribed) return;
            _horde.Killed -= OnKilled;
            if (_health != null)
            {
                _health.Hurt -= OnHurt;
                _health.HealthLost -= OnHealthLost;
                _health.Changed -= OnHealthChanged;
            }
            _subscribed = false;
        }

        public int LevelOf(CardDefinition card) => card != null && _levels.TryGetValue(card, out var level) ? level : 0;

        public bool IsEvolutionIngredient(CardDefinition card) => card?.Evolution == null && EvolutionNumber(card) > 0;

        public int EvolutionNumber(CardDefinition card)
        {
            foreach (var number in EvolutionNumbers(card)) return number;
            return 0;
        }

        public IEnumerable<int> EvolutionNumbers(CardDefinition card)
        {
            if (_deck == null || card == null) yield break;
            var number = 0;
            foreach (var candidate in _deck.Cards)
            {
                if (candidate?.Evolution is not { } evolution) continue;
                number++;
                if (candidate == card || (evolution.First == card || evolution.Second == card) &&
                    LevelOf(candidate) < candidate.MaxLevel)
                    yield return number;
            }
        }

        /// <summary>
        /// Makes the offer of the next level-up waiting (<see cref="RunExperience.Pending"/>); level-ups with nothing to
        /// offer are spent. True when there is an offer to show.
        /// </summary>
        public bool OpenNext()
        {
            if (!IsActive) return false;
            if (HasOffer) return true;
            while (_experience.Pending > 0)
            {
                RerollUsed = false;
                _previous.Clear();
                Roll();
                if (HasOffer)
                {
                    OfferChanged?.Invoke();
                    return true;
                }

                _experience.ConsumePending();
            }

            return false;
        }

        /// <summary>Picks a card of the offer; its modules act at once, the offer goes.</summary>
        public void Choose(int index)
        {
            if ((uint)index >= (uint)_offer.Count) return;
            var card = _offer[index];
            _offer.Clear();
            _experience.ConsumePending();
            Apply(card);
            OfferChanged?.Invoke();
        }

        /// <summary>Other cards instead of the offer (once per offer); false when spent or nothing is offered.</summary>
        public bool Banish(int index)
        {
            if (!CanBanish || (uint)index >= (uint)_offer.Count) return false;
            if (_offer[index].Evolution != null) return false;
            var choices = _offer.Count;
            BanishedCard = _offer[index].Id;
            _offer.RemoveAt(index);
            Pick(choices, fresh: true);
            Pick(choices, fresh: false);
            OfferChanged?.Invoke();
            return true;
        }

        public bool Reroll()
        {
            if (!HasOffer || RerollUsed) return false;
            RerollUsed = true;
            _previous.Clear();
            _previous.AddRange(_offer);
            Roll();
            OfferChanged?.Invoke();
            return true;
        }

        /// <summary>A card's level and modules once more (a pick; also bonus cards later).</summary>
        public void Apply(CardDefinition card) => Apply(card, notify: true);

        /// <summary>
        /// A continued run's cards (stage 6e): each level applied again, without <see cref="Chosen"/>. A card's extra
        /// throwables are given again too — the slot is restored after.
        /// </summary>
        public void Restore(IEnumerable<CardDefinition> cards)
        {
            foreach (var card in cards) Apply(card, notify: false);
        }

        private void Apply(CardDefinition card, bool notify)
        {
            if (card == null || LevelOf(card) >= card.MaxLevel) return;
            var level = LevelOf(card) + 1;
            _levels[card] = level;
            foreach (var module in card.Modules)
            {
                switch (module)
                {
                    case CardPerk perk:
                        _stats.Unlock(perk.Perk, perk.ValueAtLevel(level));
                        break;
                    case StatCard stat:
                        _stats.Add(stat.Stat, stat.PerLevel);
                        if (stat.Stat == RunStat.MaxHealth) AddMaxHealth(Mathf.RoundToInt(stat.PerLevel));
                        break;
                    case StatusDamageCard status:
                        _stats.AddStatusDamage(status.Status, status.PerLevel);
                        break;
                    case ThrowablesCard throwables when _throwables != null && notify:
                        var kind = _throwables.IsEmpty ? throwables.Fallback : _throwables.Definition;
                        if (kind != null) _throwables.Add(kind, throwables.Count);
                        break;
                }
            }

            PushToPlayer();
            if (!notify) return;
            GameLog.Info(LogChannel.Gameplay, $"Card '{card.Id}' level {level}.");
            Chosen?.Invoke(card, level);
        }

        /// <summary>The stats the player's systems hold themselves.</summary>
        private void PushToPlayer()
        {
            if (_player != null) _player.BonusSpeed = _stats.MoveSpeedFactor;
            if (_pickups != null) _pickups.MagnetRadius = _stats.PickupRadius;
        }

        private void AddMaxHealth(int amount)
        {
            if (_health == null || amount <= 0) return;
            _health.SetMax(_health.Max + amount);
            if (!_health.IsDead) _health.Heal(amount);
        }

        /// <summary><see cref="CardDeck.Choices"/> cards by weight, those of the last offer only when no others are left.</summary>
        private void Roll()
        {
            _offer.Clear();
            _candidates.Clear();
            foreach (var card in _deck.Cards)
            {
                if (card != null && LevelOf(card) < card.MaxLevel && _deck.WeightOf(card) > 0f && !_candidates.Contains(card))
                {
                    var evolution = card.Evolution;
                    if (evolution == null) _candidates.Add(card);
                    else if (_offer.Count == 0 && evolution.Second != null &&
                             LevelOf(evolution.First) >= evolution.First.MaxLevel &&
                             LevelOf(evolution.Second) >= evolution.Second.MaxLevel)
                        _offer.Add(card);
                }
            }

            var choices = _wideChoice ? 4 : _deck.Choices;
            Pick(choices, fresh: true);
            if (_offer.Count < choices) Pick(choices, fresh: false);
        }

        private void Pick(int choices, bool fresh)
        {
            while (_offer.Count < choices)
            {
                var total = 0f;
                foreach (var card in _candidates)
                    if (Allowed(card, fresh)) total += _deck.WeightOf(card);
                if (total <= 0f) return;

                var roll = (float)_random.NextDouble() * total;
                CardDefinition picked = null;
                foreach (var card in _candidates)
                {
                    if (!Allowed(card, fresh)) continue;
                    picked = card;
                    roll -= _deck.WeightOf(card);
                    if (roll < 0f) break;
                }

                _offer.Add(picked);
            }
        }

        private bool Allowed(CardDefinition card, bool fresh) =>
            card.Id != BanishedCard && !_offer.Contains(card) && (!fresh || !_previous.Contains(card));

        private void OnKilled(int agent, Vector2 position)
        {
            if (_stats.Has(RunPerk.Rage))
            {
                _stats.RageStacks = Mathf.Min(5, _stats.RageStacks + 1);
                _stats.RageTime = 3f;
            }
            if (_health == null || _health.IsDead) return;
            var heal = _stats.HealOnKill;
            if (_stats.Has(RunPerk.Payback) && IsLowHealth(_health.Current, _health.Max) && ++_stats.PaybackKills >= 5)
            {
                _stats.PaybackKills = 0;
                heal += 35;
            }
            if (heal <= 0) return;
            var overflow = heal - (_health.Max - _health.Current);
            if (!_health.IsFull) _health.Heal(heal);
            if (overflow > 0 && _stats.Has(RunPerk.FieldSurgeon))
                _health.RestoreFieldSurgeonBarrier(_health.FieldSurgeonBarrier + overflow);
        }

        private static bool IsLowHealth(int current, int maximum) =>
            current > 0 && current * 10L < maximum * 3L;

        private void OnHealthChanged(int current, int maximum)
        {
            if (!IsLowHealth(current, maximum)) _stats.PaybackKills = 0;
        }

        private void OnHealthLost(int amount)
        {
            if (_health.IsDead) return;
            var medkit = _stats.ReservedMedkit;
            if (medkit != 0 && _health.Max - _health.Current >= 60)
            {
                _stats.SetReservedMedkit(0);
                _health.Heal(medkit);
            }
            if (_player == null || _runDamage == null || !_stats.Has(RunPerk.DefensivePulse) ||
                _stats.DefensivePulseCooldown > 0f) return;
            _stats.DefensivePulseCooldown = 12f;
            _runDamage.PushAround(_player.Position, _player.Floor, 2.5f);
        }

        private void OnHurt(int amount, Vector2 source)
        {
            _stats.CalmTime = 0f;
            if (!_stats.Has(RunPerk.Fugitive) || _stats.EscapeCooldown > 0f) return;
            _stats.EscapeCooldown = 8f;
            _stats.EscapeTime = 2f;
            PushToPlayer();
        }

        public void Tick(float deltaTime)
        {
            _stats.CalmTime = Mathf.Min(3f, _stats.CalmTime + deltaTime);
            _stats.GrindTime = Mathf.Max(0f, _stats.GrindTime - deltaTime);
            _stats.CircularDefenseCooldown = Mathf.Max(0f, _stats.CircularDefenseCooldown - deltaTime);
            _stats.ElectricChainCooldown = Mathf.Max(0f, _stats.ElectricChainCooldown - deltaTime);
            _stats.BreakthroughTime = Mathf.Max(0f, _stats.BreakthroughTime - deltaTime);
            _stats.TickSupplyRoute(deltaTime);
            _stats.FalseTargetCooldown = Mathf.Max(0f, _stats.FalseTargetCooldown - deltaTime);
            _stats.InterceptCooldown = Mathf.Max(0f, _stats.InterceptCooldown - deltaTime);
            _stats.DefensivePulseCooldown = Mathf.Max(0f, _stats.DefensivePulseCooldown - deltaTime);
            _stats.EscapeCooldown = Mathf.Max(0f, _stats.EscapeCooldown - deltaTime);
            if (_stats.EscapeTime > 0f)
            {
                _stats.EscapeTime = Mathf.Max(0f, _stats.EscapeTime - deltaTime);
                if (_stats.EscapeTime == 0f) PushToPlayer();
            }
            _stats.RageTime = Mathf.Max(0f, _stats.RageTime - deltaTime);
            if (_stats.RageTime == 0f) _stats.RageStacks = 0;
        }
    }
}
