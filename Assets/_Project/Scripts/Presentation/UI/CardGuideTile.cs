using System.Collections.Generic;
using System.Text;
using Purge.Application.Services;
using Purge.Core.Cards;
using Purge.Presentation.Localization;
using Purge.Presentation.UI.Shapes;
using Purge.Presentation.UI.Style;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Purge.Presentation.UI
{
    public sealed class CardGuideTile : MonoBehaviour
    {
        [SerializeField] private UiShape _frame;
        [SerializeField] private Image _icon;
        [SerializeField] private TMP_Text _title;
        [SerializeField] private TMP_Text _progress;
        [SerializeField] private TMP_Text _details;
        [SerializeField] private TMP_Text _path;
        [SerializeField] private UiShape[] _levels;

        public void Show(LocalizationService texts, UiStyle style, CardDefinition card, int? progress, bool catalog,
            IReadOnlyList<CardDefinition> results)
        {
            var color = style.RarityColor(card.Rarity);
            _frame.Stroke = color;
            _title.text = CardsPresenter.NameOf(texts, card);
            _icon.sprite = card.Icon;
            _icon.enabled = card.Icon != null;
            var rarity = texts.Get(TextKeys.CardRarityPrefix + card.Rarity.ToString().ToLowerInvariant());
            _progress.text = progress.HasValue ? $"{rarity}  ·  {progress}/{card.MaxLevel}" : rarity;
            _progress.color = color;
            for (var i = 0; i < _levels.Length; i++)
            {
                var badge = _levels[i];
                badge.gameObject.SetActive(card.MaxLevel > 1 && i < card.MaxLevel);
                badge.Stroke = color;
                badge.Fill = progress > i ? new Color(color.r, color.g, color.b, 0.38f) : style.Fill;
            }

            var details = new StringBuilder();
            var repeats = card.Modules.Count == 1 && card.Modules[0] is ThrowablesCard;
            if (repeats)
                details.Append(texts.Format(TextKeys.CardGuidePerPick, CardsPresenter.TextOf(texts, card)));
            else if (!catalog || card.MaxLevel == 1)
                details.Append(CardsPresenter.TextOf(texts, card, card.MaxLevel));
            else
                for (var level = 1; level <= card.MaxLevel; level++)
                {
                    if (level > 1) details.AppendLine();
                    details.Append(level).Append("  ·  ").Append(CardsPresenter.TextOf(texts, card, level));
                }
            _details.text = details.ToString();

            if (!catalog) return;
            if (card.Evolution is { } recipe && recipe.First != null && recipe.Second != null)
                _path.text = $"{Requirement(texts, recipe.First)} + {Requirement(texts, recipe.Second)}";
            else if (results != null)
            {
                var names = new List<string>(results.Count);
                foreach (var result in results)
                    names.Add(CardsPresenter.NameOf(texts, result));
                _path.text = texts.Format(TextKeys.CardGuideLeadsTo, string.Join(", ", names));
            }
            else _path.text = string.Empty;
        }

        private static string Requirement(LocalizationService texts, CardDefinition card) =>
            $"{CardsPresenter.NameOf(texts, card)} {card.MaxLevel}/{card.MaxLevel}";
    }
}
