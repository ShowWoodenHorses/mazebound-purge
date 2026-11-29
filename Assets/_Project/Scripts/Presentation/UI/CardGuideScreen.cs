using System;
using System.Collections.Generic;
using System.Linq;
using Purge.Application.Services;
using Purge.Core.Cards;
using Purge.Presentation.UI.Style;
using UnityEngine;
using UnityEngine.UI;

namespace Purge.Presentation.UI
{
    public sealed class CardGuideScreen : UIScreen
    {
        [SerializeField] private Button _back;
        [SerializeField] private UiButton _all;
        [SerializeField] private UiButton _evolutions;
        [SerializeField] private ScrollRect _catalogScroll;
        [SerializeField] private ScrollRect _recipeScroll;
        [SerializeField] private CardGuideTile _catalogTemplate;
        [SerializeField] private RectTransform _recipeTemplate;
        [SerializeField] private UiStyle _style;

        private readonly List<(CardGuideTile Tile, CardDefinition Card, bool Catalog)> _tiles = new();
        private readonly Dictionary<CardDefinition, List<CardDefinition>> _results = new();
        private CardDeck _deck;
        private LocalizationService _texts;

        public event Action BackClicked;

        private void Awake()
        {
            Bind(_back, () => BackClicked?.Invoke());
            Bind(_all, () => SelectTab(false));
            Bind(_evolutions, () => SelectTab(true));
        }

        public void Configure(CardDeck deck, LocalizationService texts)
        {
            if (deck == null || _deck != null) return;
            _deck = deck;
            _texts = texts;

            foreach (var card in deck.Cards)
            {
                var recipe = card?.Evolution;
                if (recipe?.First == null || recipe.Second == null) continue;
                AddResult(recipe.First, card);
                AddResult(recipe.Second, card);
                var row = Instantiate(_recipeTemplate, _recipeScroll.content);
                var tiles = row.GetComponentsInChildren<CardGuideTile>(true);
                _tiles.Add((tiles[0], recipe.First, false));
                _tiles.Add((tiles[1], recipe.Second, false));
                _tiles.Add((tiles[2], card, false));
                row.gameObject.SetActive(true);
            }

            foreach (var card in deck.Cards.Where(card => card != null).OrderByDescending(card => card.Rarity))
            {
                var tile = Instantiate(_catalogTemplate, _catalogScroll.content);
                _tiles.Add((tile, card, true));
                tile.gameObject.SetActive(true);
            }
        }

        public void Open(Func<CardDefinition, int> levelOf)
        {
            foreach (var (tile, card, catalog) in _tiles)
            {
                _results.TryGetValue(card, out var results);
                tile.Show(_texts, _style, card, levelOf?.Invoke(card), catalog, results);
            }
            SelectTab(_recipeScroll.content.childCount > 0);
            _catalogScroll.StopMovement();
            _recipeScroll.StopMovement();
            _catalogScroll.verticalNormalizedPosition = 1f;
            _recipeScroll.verticalNormalizedPosition = 1f;
        }

        private void AddResult(CardDefinition ingredient, CardDefinition result)
        {
            if (!_results.TryGetValue(ingredient, out var results))
                _results.Add(ingredient, results = new List<CardDefinition>());
            results.Add(result);
        }

        private void SelectTab(bool recipes)
        {
            _all.Accent = !recipes;
            _evolutions.Accent = recipes;
            _catalogScroll.gameObject.SetActive(!recipes);
            _recipeScroll.gameObject.SetActive(recipes);
        }
    }
}
