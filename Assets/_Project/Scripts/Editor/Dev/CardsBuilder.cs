using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Purge.Core.Cards;
using Purge.Core.Content;
using Purge.Core.Definitions;
using Purge.Core.Effects;
using UnityEditor;
using UnityEngine;

namespace Purge.Editor.Dev
{
    /// <summary>
    /// Purge → Dev → Build Cards (stage 6c): makes the first set of cards in <c>Data/Cards</c> that are not there yet
    /// (a card already there keeps whatever was changed in it), gives cards without an icon the drawn one of the same
    /// name (Build UI Icons draws them), and collects every <see cref="CardDefinition"/> of the folder into the
    /// <see cref="CardDeck"/> (Addressable through Sync: <see cref="CardDeck.Address"/>). A new card is an asset in the
    /// folder and its texts in Strings.tsv (<c>card.&lt;id&gt;</c>, <c>card.&lt;id&gt;.text</c>), no code.
    /// </summary>
    internal static class CardsBuilder
    {
        public const string Folder = "Assets/_Project/Data/Cards";
        public const string DeckPath = Folder + "/CardDeck.asset";
        private const string GrenadePath = "Assets/_Project/Data/Throwables/Grenade.asset";
        private const string BurningPath = "Assets/_Project/Data/Effects/Status_Burning.asset";

        private sealed class Draft
        {
            public string File;
            public string Icon;
            public string Id;
            public Rarity Rarity;
            public int MaxLevel;
            public Func<CardModule[]> Modules;
        }

        [MenuItem("Purge/Dev/Build Cards")]
        public static void BuildMenu() => Debug.Log("[Purge] " + Build());

        public static string Build()
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets/_Project/Data", "Cards");
            var grenade = AssetDatabase.LoadAssetAtPath<ThrowableDefinition>(GrenadePath);
            var burning = AssetDatabase.LoadAssetAtPath<StatusDefinition>(BurningPath);
            var icons = UiIconsBuilder.BuildCardIcons();

            var drafts = new[]
            {
                Stat("Card_Damage", "card_damage", Rarity.Common, 5, RunStat.WeaponDamage, 0.1f),
                Stat("Card_FireRate", "card_fire_rate", Rarity.Common, 5, RunStat.FireRate, 0.08f),
                Stat("Card_Reload", "card_reload", Rarity.Common, 5, RunStat.ReloadTime, 0.12f),
                Stat("Card_Magazine", "card_magazine", Rarity.Common, 5, RunStat.Magazine, 0.2f),
                Stat("Card_Speed", "card_speed", Rarity.Common, 5, RunStat.MoveSpeed, 0.06f),
                Stat("Card_Health", "card_health", Rarity.Common, 5, RunStat.MaxHealth, 15f),
                Stat("Card_Magnet", "card_magnet", Rarity.Common, 3, RunStat.PickupRadius, 1f),
                new Draft
                {
                    File = "Card_Throwables", Icon = "card_throwables", Rarity = Rarity.Uncommon, MaxLevel = 5,
                    Modules = () => new CardModule[] { new ThrowablesCard { Count = 2, Fallback = grenade } },
                },
                Stat("Card_HealOnKill", "card_heal_on_kill", Rarity.Uncommon, 3, RunStat.HealOnKill, 1f),
                new Draft
                {
                    File = "Card_Explosives", Icon = "card_explosives", Rarity = Rarity.Uncommon, MaxLevel = 3,
                    Modules = () => new CardModule[]
                    {
                        new StatCard { Stat = RunStat.ExplosionDamage, PerLevel = 0.15f },
                        new StatCard { Stat = RunStat.ExplosionRadius, PerLevel = 0.1f },
                    },
                },
                new Draft
                {
                    File = "Card_Burning", Icon = "card_burning", Rarity = Rarity.Rare, MaxLevel = 3,
                    Modules = () => new CardModule[] { new StatusDamageCard { Status = burning, PerLevel = 0.25f } },
                },
                Stat("Card_Crit", "card_crit", Rarity.Rare, 5, RunStat.CritChance, 0.05f),
                Perk("Card_Ignite", "card_ignite", Rarity.Uncommon, 3, RunPerk.Ignite, 8f, 8f),
                Perk("Card_ColdSteel", "card_cold_steel", Rarity.Rare, 3, RunPerk.ColdSteel, 1f, 0.5f),
                Perk("Card_Payback", "card_payback", Rarity.Rare, 1, RunPerk.Payback),
                Perk("Card_CircularDefense", "card_circular_defense", Rarity.Uncommon, 1, RunPerk.CircularDefense),
                Perk("Card_DefensivePulse", "card_defensive_pulse", Rarity.Uncommon, 1, RunPerk.DefensivePulse),
                Perk("Card_ReserveMedkit", "card_reserve_medkit", Rarity.Uncommon, 1, RunPerk.ReserveMedkit),
                new Draft
                {
                    File = "Card_FieldSurgeon", Icon = "card_field_surgeon", Id = "card_field_surgeon",
                    Rarity = Rarity.Legendary, MaxLevel = 1,
                    Modules = () => new CardModule[]
                    {
                        new CardPerk
                        {
                            Perk = RunPerk.FieldSurgeon,
                            First = AssetDatabase.LoadAssetAtPath<CardDefinition>($"{Folder}/Card_HealOnKill.asset"),
                            Second = AssetDatabase.LoadAssetAtPath<CardDefinition>($"{Folder}/Card_Payback.asset"),
                        }
                    },
                },
                Perk("Card_RicochetRounds", "card_ricochet_rounds", Rarity.Rare, 4, RunPerk.RicochetRounds, 10f, 10f),
                Perk("Card_ElectricChain", "card_electric_chain", Rarity.Legendary, 1, RunPerk.ElectricChain),
                Perk("Card_ThroughShot", "card_through_shot", Rarity.Uncommon, 3, RunPerk.ThroughShot, 5f, -1f),
                Perk("Card_SniperCalculation", "card_sniper_calculation", Rarity.Rare, 3, RunPerk.SniperCalculation, 15f, 15f),
                Evolution("FireRicochet", "card_fire_ricochet", RunPerk.FireRicochet, "RicochetRounds", "Ignite"),
                Evolution("ThunderRoll", "card_thunder_roll", RunPerk.ThunderRoll, "ElectricChain", "ColdSteel"),
                Evolution("ArmorPiercingLine", "card_armor_piercing_line", RunPerk.ArmorPiercingLine, "SniperCalculation", "ThroughShot"),
                Perk("Card_DecoyGrenade", "card_decoy_grenade", Rarity.Uncommon, 1, RunPerk.DecoyGrenade),
                Perk("Card_ShrapnelBelt", "card_shrapnel_belt", Rarity.Rare, 1, RunPerk.ShrapnelBelt),
                Perk("Card_AmmoInTheFire", "card_ammo_in_the_fire", Rarity.Rare, 1, RunPerk.AmmoInTheFire),
                Perk("Card_Tripwire", "card_tripwire", Rarity.Rare, 3, RunPerk.Tripwire, 5f, 2f),
                Perk("Card_SupplyRoute", "card_supply_route", Rarity.Uncommon, 1, RunPerk.SupplyRoute),
                Evolution("Breakthrough", "card_breakthrough", RunPerk.Breakthrough, "ShrapnelBelt", "CircularDefense"),
                Perk("Card_FalseTarget", "card_false_target", Rarity.Uncommon, 3, RunPerk.FalseTarget, 2f, 1f),
                Perk("Card_FreezeFrame", "card_freeze_frame", Rarity.Rare, 1, RunPerk.FreezeFrame),
                Perk("Card_BlindSpot", "card_blind_spot", Rarity.Uncommon, 1, RunPerk.BlindSpot),
                Perk("Card_BrokenOrder", "card_broken_order", Rarity.Rare, 1, RunPerk.BrokenOrder),
                Perk("Card_Epidemic", "card_epidemic", Rarity.Rare, 3, RunPerk.Epidemic, 1f, 1f),
                Evolution("TargetSwap", "card_target_swap", RunPerk.TargetSwap, "FalseTarget", "FreezeFrame"),
                Perk("Card_Intercept", "card_intercept", Rarity.Rare, 3, RunPerk.Intercept, 6f, -2f),
                Perk("Card_WallPiercingShot", "card_wall_piercing_shot", Rarity.Uncommon, 3, RunPerk.WallPiercingShot, 8f, -2f),
                Perk("Card_ReturnBullet", "card_return_bullet", Rarity.Rare, 1, RunPerk.ReturnBullet),
                Evolution("ReverseWallShot", "card_reverse_wall_shot", RunPerk.ReverseWallShot, "ReturnBullet", "WallPiercingShot"),
            };

            var created = 0;
            foreach (var draft in drafts)
            {
                var path = $"{Folder}/{draft.File}.asset";
                var card = AssetDatabase.LoadAssetAtPath<CardDefinition>(path);
                if (card == null)
                {
                    card = ScriptableObject.CreateInstance<CardDefinition>();
                    card.Configure(draft.Id, draft.Rarity, draft.MaxLevel, draft.Modules());
                    AssetDatabase.CreateAsset(card, path); // the id is given on import (ContentIdAssigner)
                    created++;
                }

                if (card.Icon == null && icons.TryGetValue(draft.Icon, out var icon))
                {
                    card.Icon = icon;
                    EditorUtility.SetDirty(card);
                }
            }

            var cards = AssetDatabase.FindAssets("t:" + nameof(CardDefinition), new[] { Folder })
                .Select(AssetDatabase.GUIDToAssetPath)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(AssetDatabase.LoadAssetAtPath<CardDefinition>)
                .Where(card => card != null)
                .ToList();

            var problems = new List<string>();
            foreach (var card in cards) card.Validate(problems);

            var deck = AssetDatabase.LoadAssetAtPath<CardDeck>(DeckPath);
            if (deck == null)
            {
                deck = ScriptableObject.CreateInstance<CardDeck>();
                AssetDatabase.CreateAsset(deck, DeckPath);
            }

            var existing = new HashSet<CardDefinition>(cards);
            deck.SetCards(deck.Cards.Where(existing.Remove).Concat(cards.Where(existing.Contains)).ToList());
            EditorUtility.SetDirty(deck);
            AssetDatabase.SaveAssets();
            foreach (var problem in problems) Debug.LogWarning("[Purge] " + problem);
            return $"Cards built: {cards.Count} in the deck, {created} new, {problems.Count} problem(s).";
        }

        private static Draft Stat(string file, string icon, Rarity rarity, int maxLevel, RunStat stat, float perLevel) =>
            new Draft
            {
                File = file, Icon = icon, Rarity = rarity, MaxLevel = maxLevel,
                Modules = () => new CardModule[] { new StatCard { Stat = stat, PerLevel = perLevel } },
            };

        private static Draft Perk(string file, string id, Rarity rarity, int maxLevel, RunPerk perk,
            float firstLevelValue = 0, float valuePerUpgrade = 0) =>
            new Draft
            {
                File = file, Icon = id, Id = id, Rarity = rarity, MaxLevel = maxLevel,
                Modules = () => new CardModule[]
                {
                    new CardPerk
                    {
                        Perk = perk, FirstLevelValue = firstLevelValue, ValuePerUpgrade = valuePerUpgrade
                    }
                },
            };

        private static Draft Evolution(string file, string id, RunPerk perk, string first, string second) =>
            new Draft
            {
                File = "Card_" + file, Icon = id, Id = id, Rarity = Rarity.Legendary, MaxLevel = 1,
                Modules = () => new CardModule[]
                {
                    new CardPerk
                    {
                        Perk = perk,
                        First = AssetDatabase.LoadAssetAtPath<CardDefinition>($"{Folder}/Card_{first}.asset"),
                        Second = AssetDatabase.LoadAssetAtPath<CardDefinition>($"{Folder}/Card_{second}.asset"),
                    }
                },
            };
    }
}
