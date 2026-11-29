using Purge.Presentation.Localization;
using Purge.Presentation.UI;
using Purge.Presentation.UI.Shapes;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Purge.Editor.Dev
{
    internal static partial class RuntimeScenesBuilder
    {
        private static CardGuideScreen BuildCardGuide(Transform parent)
        {
            var screen = Screen<CardGuideScreen>(parent, "CardGuideScreen", Background);
            var area = SafeArea(screen.transform);
            SetReference(screen, "_style", _style);
            SetReference(screen, "_back", RoundButton(area, "Back", UiIcons().ChevronLeft, TopLeft,
                new Vector2(100, -78), 84, 36));
            var title = Text(area, "Title", Loc(TextKeys.CardGuide), 52, true, new Vector2(0.5f, 1f),
                Center, new Vector2(0, -78), new Vector2(1150, 75), TextAlignmentOptions.Center);
            AutoSize(title);
            var all = TextButton(area, "AllCards", Loc(TextKeys.CardGuideAll), false, null, 72, 30);
            var evolutions = TextButton(area, "Evolutions", Loc(TextKeys.CardGuideEvolutions), true, null, 72, 30);
            Place(all, new Vector2(0.5f, 1f), new Vector2(-192, -170), new Vector2(360, 72));
            Place(evolutions, new Vector2(0.5f, 1f), new Vector2(192, -170), new Vector2(360, 72));
            SetReference(screen, "_all", all);
            SetReference(screen, "_evolutions", evolutions);

            SetReference(screen, "_catalogScroll", CardGuideScroll(area, "Catalog"));
            SetReference(screen, "_recipeScroll", CardGuideScroll(area, "Recipes"));

            var templates = Rect(area, "Templates", Center, Vector2.zero, Vector2.zero);
            templates.gameObject.SetActive(false);
            var catalogTile = BuildCardGuideTile(templates, "Card", true);
            catalogTile.gameObject.SetActive(false);
            SetReference(screen, "_catalogTemplate", catalogTile);

            var recipe = Rect(templates, "Recipe", Center, Vector2.zero, Vector2.zero);
            recipe.gameObject.AddComponent<LayoutElement>().preferredHeight = 286;
            var layout = recipe.gameObject.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 10;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = layout.childControlHeight = true;
            layout.childForceExpandWidth = layout.childForceExpandHeight = false;
            BuildCardGuideTile(recipe, "First", false);
            var plus = Text(recipe, "Plus", "+", 49, true, Center, Center, Vector2.zero,
                Vector2.zero, TextAlignmentOptions.Center);
            SizeCardGuideConnector(plus.gameObject);
            BuildCardGuideTile(recipe, "Second", false);
            var arrow = Icon(recipe, "Arrow", UiIcons().ChevronRight, Center, Vector2.zero, 48);
            SizeCardGuideConnector(arrow.gameObject);
            BuildCardGuideTile(recipe, "Result", false);
            recipe.gameObject.SetActive(false);
            SetReference(screen, "_recipeTemplate", recipe);
            return screen;
        }

        private static ScrollRect CardGuideScroll(Transform parent, string name)
        {
            var panel = Rect(parent, name, Center, Vector2.zero, Vector2.zero);
            Stretch(panel);
            panel.offsetMin = new Vector2(52, 36);
            panel.offsetMax = new Vector2(-52, -222);
            ScrollColumn(panel);
            var scroll = panel.GetComponent<ScrollRect>();
            scroll.viewport.offsetMax = new Vector2(-32, -12);

            var track = Shape(panel, "Scrollbar", Center, Vector2.zero, new Vector2(16, 0), true);
            var trackRect = track.rectTransform;
            trackRect.anchorMin = new Vector2(1, 0);
            trackRect.anchorMax = new Vector2(1, 1);
            trackRect.offsetMin = new Vector2(-21, 12);
            trackRect.offsetMax = new Vector2(-5, -12);
            track.Fill = Background;
            var handle = Shape(trackRect, "Handle", Center, Vector2.zero, Vector2.zero, true);
            Stretch(handle.rectTransform);
            handle.Fill = _style.MutedText;
            handle.StrokeWidth = 0;
            var bar = track.gameObject.AddComponent<Scrollbar>();
            bar.targetGraphic = handle;
            bar.handleRect = handle.rectTransform;
            bar.direction = Scrollbar.Direction.BottomToTop;
            scroll.verticalScrollbar = bar;
            scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            return scroll;
        }

        private static void SizeCardGuideConnector(GameObject connector)
        {
            var size = connector.AddComponent<LayoutElement>();
            size.preferredWidth = 48;
            size.preferredHeight = 48;
        }

        private static CardGuideTile BuildCardGuideTile(Transform parent, string name, bool catalog)
        {
            var frame = Shape(parent, name, Center, Vector2.zero, Vector2.zero);
            frame.Fill = new Color(0.10f, 0.10f, 0.11f);
            frame.StrokeWidth = 3;
            var size = frame.gameObject.AddComponent<LayoutElement>();
            size.preferredHeight = catalog ? 345 : 278;
            if (!catalog) size.flexibleWidth = 1;
            var tile = frame.gameObject.AddComponent<CardGuideTile>();
            SetReference(tile, "_frame", frame);
            var icon = Icon(frame.transform, "Icon", null, TopLeft, new Vector2(54, -52), 62);
            SetReference(tile, "_icon", icon);

            var title = CardGuideLabel(frame.transform, "Name", 36, true, 14, 70, 102, 20);
            var progress = CardGuideLabel(frame.transform, "Progress", 25, true, 70, 108, 102, 20);
            SetReference(tile, "_title", title);
            SetReference(tile, "_progress", progress);
            var levels = new UiShape[5];
            if (!catalog)
            {
                for (var i = 0; i < levels.Length; i++)
                {
                    var badge = Shape(frame.transform, "Level" + (i + 1), TopLeft,
                        new Vector2(48 + i * 65, -143), new Vector2(48, 45));
                    badge.StrokeWidth = 2;
                    Text(badge.transform, "Number", (i + 1).ToString(), 28, true, Center, Center,
                        Vector2.zero, new Vector2(48, 42), TextAlignmentOptions.Center);
                    levels[i] = badge;
                }
            }
            else levels = System.Array.Empty<UiShape>();
            SetReferences(tile, "_levels", levels);

            var details = CardGuideLabel(frame.transform, "Effect", 28, false,
                catalog ? 115 : 174, catalog ? 283 : 266, 24, 24);
            SetReference(tile, "_details", details);
            if (catalog)
            {
                var path = CardGuideLabel(frame.transform, "Evolution", 27, true, 284, 333, 24, 24);
                path.color = _style.Accent;
                SetReference(tile, "_path", path);
            }
            return tile;
        }

        private static TMP_Text CardGuideLabel(Transform parent, string name, int fontSize, bool bold,
            int top, int bottom, int left, int right)
        {
            var label = Text(parent, name, "", fontSize, bold, TopLeft, Center, Vector2.zero, Vector2.zero,
                TextAlignmentOptions.TopLeft);
            var rect = label.rectTransform;
            rect.anchorMin = new Vector2(0, 1);
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(left, -bottom);
            rect.offsetMax = new Vector2(-right, -top);
            return AutoSize(label, 0.78f);
        }
    }
}
