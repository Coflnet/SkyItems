using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Items.Models;
using Coflnet.Sky.Items.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Items.Controllers;

public class ItemsControllerTests
{
    [Test]
    public void SearchUsesIndexedModifierCandidateSubquery()
    {
        var options = new DbContextOptionsBuilder<ItemDbContext>()
            .UseMySql("server=localhost;user=test;password=secret;database=items", new MariaDbServerVersion(new Version(10, 5, 5)))
            .Options;
        using var context = new ItemDbContext(options);
        var storage = new ItemMetaStorage();
        var service = new ItemService(context, NullLogger<ItemService>.Instance, storage);
        var controller = new ItemsController(service, context, NullLogger<ItemsController>.Instance, storage);

        var sql = controller.GetSelectForQueryTerm("dragon").ToQueryString();

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("`i`.`Id` IN ("));
            Assert.That(sql, Does.Not.Contain("INNER JOIN `Items`"));
        });
    }

    // Regression coverage for the "Karma I" bug: searching for a roman-numeral enchant level used
    // to return the highest tier (e.g. ENCHANTMENT_KARMA_4) instead of the requested one, because
    // every tier's naming-modifier alias ("karma i".."karma iv") shares the "karma i" prefix, so
    // the LIKE-based candidate matching ties them all and the OrderBy's exact-match boost never
    // applied. Below, the pure roman->tag helper is unit tested directly, and full Search/GetId
    // ranking is exercised against a real (SQLite in-memory) provider, since the ranking bug only
    // shows up once the query is actually executed and ties are broken.
    [TestCase("Karma I", "ENCHANTMENT_KARMA_1")]
    [TestCase("Karma IV", "ENCHANTMENT_KARMA_4")]
    [TestCase("Ultimate Wise V", "ENCHANTMENT_ULTIMATE_WISE_5")]
    [TestCase("Turbo-Wheat I", "ENCHANTMENT_TURBO_WHEAT_1")]
    [TestCase("Hyperion", null)] // no trailing roman numeral at all
    [TestCase("Foo CIVIL", null)] // trailing token round-trips to a different roman numeral (153 -> "XXXXXXXXXXXXXXXIII"), so it's rejected
    public void GetEnchantTagCandidateBuildsExpectedTagOrNull(string term, string expectedTag)
    {
        Assert.That(Core.NBT.GetEnchantTagCandidate(term), Is.EqualTo(expectedTag));
    }

    [Test]
    public Task LootingSearchPrefersCurrentBookEvenBeforeAliasRefresh() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item { Tag = "ENCHANTMENT_LOOTING_4", Name = "looting 4 enchant",
                Modifiers = new() { new Modifiers { Slug = "alias", Value = "looting vii" } } });
            foreach (var level in new[] { 6, 7 })
                context.Items.Add(new Item { Tag = $"ENCHANTMENT_LOOTING_NEW_{level}", Name = $"looting new {level} enchant", Flags = ItemFlags.BAZAAR });
            BaseBackgroundService.AddMissingLootingBooks(context, []);
        }, async (context, controller) =>
        {
            BaseBackgroundService.AddMissingLootingBooks(context, context.Items.ToList());
            Assert.That(await context.SaveChangesAsync(), Is.Zero);
            for (var level = 1; level <= 7; level++)
            {
                var tag = $"ENCHANTMENT_LOOTING_NEW_{level}";
                var name = $"Looting {Core.Roman.To(level)}";
                Assert.That((await controller.GetItemInfo(tag)).Name, Is.EqualTo(name));
                var id = context.Items.Single(i => i.Tag == tag).Id;
                foreach (var term in new[] { name, $"looting {level}" })
                {
                    var first = (await controller.Search(term)).First();
                    Assert.That(first.Tag, Is.EqualTo(tag), term);
                    Assert.That(first.Text, Is.EqualTo(name));
                    Assert.That(first.Flags.HasFlag(ItemFlags.BAZAAR), Is.EqualTo(level >= 6));
                    Assert.That(await controller.GetId(term), Is.EqualTo(id));
                }
            }
        });

    [Test]
    public Task SearchRanksExactRomanNumeralAliasFirst_ForLowestTier() =>
        WithSeededContext(SeedKarmaEnchantTiers, async (_, controller) =>
        {
            var results = (await controller.Search("Karma I")).ToList();

            Assert.That(results.First().Tag, Is.EqualTo("ENCHANTMENT_KARMA_1"));
        });

    [Test]
    public Task GetIdRanksExactRomanNumeralAliasFirst_ForLowestTier() =>
        WithSeededContext(SeedKarmaEnchantTiers, async (context, controller) =>
        {
            var expectedId = context.Items.Single(i => i.Tag == "ENCHANTMENT_KARMA_1").Id;

            var id = await controller.GetId("Karma I");

            Assert.That(id, Is.EqualTo(expectedId));
        });

    [Test]
    public Task SearchStillRanksHighestTierFirst_WhenAskedExplicitly() =>
        WithSeededContext(SeedKarmaEnchantTiers, async (_, controller) =>
        {
            var results = (await controller.Search("Karma IV")).ToList();

            Assert.That(results.First().Tag, Is.EqualTo("ENCHANTMENT_KARMA_4"));
        });

    [Test]
    public Task SearchRanksExactRomanNumeralAliasFirst_ForMultiWordEnchantName() =>
        WithSeededContext(SeedUltimateWiseEnchantTiers, async (_, controller) =>
        {
            var results = (await controller.Search("Ultimate Wise I")).ToList();

            Assert.That(results.First().Tag, Is.EqualTo("ENCHANTMENT_ULTIMATE_WISE_1"));
        });

    [Test]
    public Task SearchRanksCanonicalNamePrefixAboveReforgedNameModifiers() =>
        WithSeededContext(context =>
        {
            // armor first so Id order alone cannot make the test pass
            context.Items.Add(new Item
            {
                Tag = "COW_HEAD",
                Name = "Cow Hat",
                Modifiers = new HashSet<Modifiers>
                {
                    new Modifiers { Slug = "name", Value = "Hyper Cow Head" },
                    new Modifiers { Slug = "abr", Value = "CH" }
                }
            });
            context.Items.Add(new Item
            {
                Tag = "PIG_MASK",
                Name = "Pig Mask",
                Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "name", Value = "Hyper Pig Mask" } }
            });
            context.Items.Add(new Item { Tag = "HYPER_CLEAVER", Name = "Hyper Cleaver" });
            context.Items.Add(new Item { Tag = "HYPER_CATALYST", Name = "Hyper Catalyst" });
            context.Items.Add(new Item { Tag = "HYPERION", Name = "Hyperion" });
        }, async (_, controller) =>
        {
            var tags = (await controller.Search("hyper")).Select(r => r.Tag).ToList();
            Assert.That(tags.Take(3), Is.EqualTo(new[] { "HYPERION", "HYPER_CLEAVER", "HYPER_CATALYST" }));
            Assert.That(tags.IndexOf("COW_HEAD"), Is.GreaterThan(2));
            Assert.That(tags.IndexOf("PIG_MASK"), Is.GreaterThan(2));

            var hype = (await controller.Search("hype")).Select(r => r.Tag).ToList();
            Assert.That(hype.First(), Is.EqualTo("HYPERION"));

            var cow = (await controller.Search("cow hat")).Select(r => r.Tag).ToList();
            Assert.That(cow.First(), Is.EqualTo("COW_HEAD"));
        });

    private static void SeedKarmaEnchantTiers(ItemDbContext context)
    {
        // Inserted highest-tier-first (matching the order the live bug returned results in), so
        // without the fix the deterministic Id tiebreaker alone would still surface KARMA_4 first
        // for a "Karma I" search.
        foreach (var (level, roman) in new[] { (4, "iv"), (3, "iii"), (2, "ii"), (1, "i") })
        {
            context.Items.Add(new Item
            {
                Tag = $"ENCHANTMENT_KARMA_{level}",
                Name = $"karma {level} enchant",
                Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "alias", Value = $"karma {roman}" } }
            });
        }
    }

    private static void SeedUltimateWiseEnchantTiers(ItemDbContext context)
    {
        foreach (var (level, roman) in new[] { (4, "iv"), (3, "iii"), (2, "ii"), (1, "i") })
        {
            context.Items.Add(new Item
            {
                Tag = $"ENCHANTMENT_ULTIMATE_WISE_{level}",
                Name = $"ultimate wise {level} enchant",
                Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "alias", Value = $"ultimate wise {roman}" } }
            });
        }
    }

    // Regression coverage: FACTION_RABBIT_MOCKTAIL had no real name in the DB - its Name column was
    // literally the tag - so SkyApi sending along the item's NBT display name should be able to
    // replace it, while a genuinely curated name must never be overwritten.
    [Test]
    public void SanitizeItemNameStripsColorCodes()
    {
        Assert.That(ItemsController.SanitizeItemName("§aFaction Rabbit Mocktail"), Is.EqualTo("Faction Rabbit Mocktail"));
    }

    [TestCase("§6§lSELL §9Agility Shard", "Agility Shard")]
    [TestCase("§6§lBUY §9Enchanted Redstone", "Enchanted Redstone")]
    [TestCase("64x Enchanted Redstone", "Enchanted Redstone")]
    [TestCase("§a64x §fEnchanted Redstone", "Enchanted Redstone")]
    [TestCase("BUY 1,280x Enchanted Redstone", "Enchanted Redstone")]
    [TestCase("   ", null)]
    [TestCase(null, null)]
    [TestCase("§a§lBUY ", null)]
    public void SanitizeItemNameStripsPrefixes(string raw, string expected)
    {
        Assert.That(ItemsController.SanitizeItemName(raw), Is.EqualTo(expected));
    }

    [Test]
    public void ShouldReplaceNameRegressionForFactionRabbitMocktail()
    {
        var sanitized = ItemsController.SanitizeItemName("§aFaction Rabbit Mocktail");

        Assert.That(ItemNames.ShouldReplaceName("FACTION_RABBIT_MOCKTAIL", "FACTION_RABBIT_MOCKTAIL", sanitized), Is.True);
    }

    [Test]
    public void ShouldReplaceNameNeverOverwritesARealName()
    {
        var sanitized = ItemsController.SanitizeItemName("§aFaction Rabbit Mocktail");

        Assert.That(ItemNames.ShouldReplaceName("Rabbit's Special Mocktail", "FACTION_RABBIT_MOCKTAIL", sanitized), Is.False);
    }

    /// <summary>
    /// Regression: "Hyperion" equals its tag when case is ignored and was treated as a placeholder, so display
    /// names sent by the mod ("Withered Hyperion ✪✪✪✪✪") replaced the real name of popular items
    /// </summary>
    [TestCase("Hyperion", "HYPERION", "Withered Hyperion ✪✪✪✪✪")]
    [TestCase("Terminator", "TERMINATOR", "Spiritual Terminator ✪✪✪✪✪")]
    [TestCase("Aspect of the End", "ASPECT_OF_THE_END", "Heroic Aspect of the End")]
    [TestCase("Leather", "LEATHER", "Leather & Beef")]
    [TestCase("hyperion", "HYPERION", "Withered Hyperion ✪✪✪✪✪")]
    public void ShouldReplaceNameKeepsEveryNameThatIsNotTheTagItself(string current, string tag, string displayName)
    {
        var raw = ItemsController.SanitizeItemName(displayName);

        Assert.That(ItemNames.ShouldReplaceName(current, tag, raw), Is.False);
        Assert.That(ItemNames.ShouldReplaceName(current, tag, ItemsController.ImproveName(raw, tag)), Is.False);
    }

    [TestCase("HYPERION", "HYPERION", "§6Withered Hyperion §6✪§6✪§6✪§6✪§6✪", "Hyperion")]
    [TestCase("ASPECT OF THE END", "ASPECT_OF_THE_END", "Heroic Aspect of the End ✪", "Aspect of the End")]
    [TestCase("NEW_BLADE", "NEW_BLADE", "§6Heroic New Blade ✪✪", "New Blade")]
    [TestCase("WISE_DRAGON_HELMET", "WISE_DRAGON_HELMET", "Wise Dragon Helmet ✪", "Wise Dragon Helmet")]
    public void TagAsNameIsReplacedByTheCleanedDisplayName(string current, string tag, string displayName, string expected)
    {
        var cleaned = ItemsController.ImproveName(ItemsController.SanitizeItemName(displayName), tag);

        Assert.That(cleaned, Is.EqualTo(expected));
        Assert.That(ItemNames.ShouldReplaceName(current, tag, cleaned), Is.True);
    }

    [TestCase("HYPERION")]
    [TestCase("Faction_Rabbit_Mocktail")]
    public void ShouldReplaceNameNeverStoresTheRawTag(string newName)
    {
        var tag = newName.ToUpper();

        Assert.That(ItemNames.ShouldReplaceName(tag, tag, newName), Is.False);
    }

    [TestCase("UPCOMING SALE")]
    [TestCase("EXCLUSIVE ITEM")]
    [TestCase("§6§lEXCLUSIVE §eITEM")]
    public void ShouldReplaceNameRejectsFireSaleLabels(string displayName)
    {
        var cleaned = ItemsController.SanitizeItemName(displayName);

        Assert.That(ItemNames.ShouldReplaceName(null, "PET_SKIN_HEDGEHOG_STRAWBERRY", cleaned), Is.False);
    }

    [TestCase("Withered Hyperion ✪✪✪✪✪", "HYPERION", "Hyperion")]
    [TestCase("Suspicious Scylla ✪✪✪✪✪➋", "SCYLLA", "Scylla")]
    [TestCase("Fair Cleaver", "CLEAVER", "Cleaver")]
    [TestCase("Wise Dragon Helmet ✪", "WISE_DRAGON_HELMET", "Wise Dragon Helmet")]
    [TestCase("Strong Dragon Chestplate", "STRONG_DRAGON_CHESTPLATE", "Strong Dragon Chestplate")]
    [TestCase("[Lvl 100] Bee", "PET_BEE", "Bee")]
    [TestCase("Pretty Rabbit Skin ✪", "PET_SKIN_RABBIT", "Pretty Rabbit Skin")]
    [TestCase("Fortified Silverfish Skin ✪", "PET_SKIN_SILVERFISH", "Fortified Silverfish Skin")]
    [TestCase("⚚ Heroic Shadow Fury ✪✪", "STARRED_SHADOW_FURY", "⚚ Shadow Fury")]
    [TestCase("⚚ Shadow Fury", "STARRED_SHADOW_FURY", "⚚ Shadow Fury")]
    [TestCase("Faction Rabbit Mocktail", "FACTION_RABBIT_MOCKTAIL", "Faction Rabbit Mocktail")]
    [TestCase("✪✪", "SOMETHING", "")]
    public void ImproveNameReducesADisplayNameToTheItemName(string displayName, string tag, string expected)
    {
        Assert.That(ItemsController.ImproveName(displayName, tag), Is.EqualTo(expected));
    }

    [Test]
    public void ShouldReplaceNameSetsNameWhenCurrentIsNull()
    {
        var sanitized = ItemsController.SanitizeItemName("§aFaction Rabbit Mocktail");

        Assert.That(ItemNames.ShouldReplaceName(null, "FACTION_RABBIT_MOCKTAIL", sanitized), Is.True);
    }

    [Test]
    public void ShouldReplaceNameIgnoresSanitizedNameThatIsJustTheTag()
    {
        Assert.That(ItemNames.ShouldReplaceName(null, "FACTION_RABBIT_MOCKTAIL", "Faction_Rabbit_Mocktail"), Is.False);
        Assert.That(ItemNames.ShouldReplaceName(null, "FACTION_RABBIT_MOCKTAIL", ""), Is.False);
    }

    [Test]
    public Task SetTextureForItemStoresSanitizedNameAndDoesNotOverwriteIcon() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item { Tag = "FACTION_RABBIT_MOCKTAIL", Name = "FACTION_RABBIT_MOCKTAIL", IconUrl = "https://existing.example/icon.png" });
        }, async (context, controller) =>
        {
            await controller.SetTextureForItem("FACTION_RABBIT_MOCKTAIL", "http://textures.minecraft.net/texture/abc", "§aFaction Rabbit Mocktail");

            var item = context.Items.Single(i => i.Tag == "FACTION_RABBIT_MOCKTAIL");
            Assert.Multiple(() =>
            {
                Assert.That(item.Name, Is.EqualTo("Faction Rabbit Mocktail"));
                Assert.That(item.IconUrl, Is.EqualTo("https://existing.example/icon.png"), "must not overwrite an existing icon");
            });
        });

    [Test]
    public Task SetTextureForItemDoesNotThrowForUnknownTag() =>
        // Previously NRE'd on item.IconUrl for a tag that isn't in the DB.
        WithSeededContext(_ => { }, (_, controller) =>
            controller.SetTextureForItem("DOES_NOT_EXIST", "sometexture", "§aSome Name"));

    [Test]
    public Task SetTextureForItemAllowsNameOnlyUpdateWithNullTexture() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item { Tag = "FACTION_RABBIT_CHASM", Name = "FACTION_RABBIT_CHASM", IconUrl = null });
        }, async (context, controller) =>
        {
            await controller.SetTextureForItem("FACTION_RABBIT_CHASM", null, "§aFaction Rabbit Chasm");

            var item = context.Items.Single(i => i.Tag == "FACTION_RABBIT_CHASM");
            Assert.Multiple(() =>
            {
                Assert.That(item.Name, Is.EqualTo("Faction Rabbit Chasm"));
                Assert.That(item.IconUrl, Is.Null);
            });
        });

    private const string XssPayload = "</script><script>window.w14||alert(window.w14='proof')</script>";

    [Test]
    public void XssPayloadIsRejectedByNameChecks()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ItemNames.IsSafeItemName(XssPayload), Is.False);
            Assert.That(ItemsController.SanitizeItemName(XssPayload), Is.Null);
            Assert.That(ItemsController.SanitizeItemName("§a" + XssPayload), Is.Null);
        });
    }

    [TestCase("Rabbit's Special Mocktail")]
    [TestCase("Withered Hyperion ✪✪✪✪✪")]
    [TestCase("Mithril & Titanium")]
    [TestCase("\"Fragranced\" Brown Mushroom \"Paste\"")]
    [TestCase("⚚ Necron's Chestplate (+5) - 100%")]
    [TestCase("Enchanted Cookie ✦")]
    public void LegitimateNamesAreSafe(string name)
    {
        Assert.Multiple(() =>
        {
            Assert.That(ItemNames.IsSafeItemName(name), Is.True);
            Assert.That(ItemsController.SanitizeItemName(name), Is.EqualTo(name));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    [TestCase("a<b")]
    [TestCase("a>b")]
    [TestCase("a`b")]
    [TestCase("a\\b")]
    [TestCase("a\nb")]
    [TestCase("a\tb")]
    public void UnsafeNamesAreRejected(string name)
    {
        Assert.That(ItemNames.IsSafeItemName(name), Is.False);
    }

    [Test]
    public void NamesAreCappedAtTheModifierValueLength()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ItemNames.MaxLength, Is.EqualTo(150));
            Assert.That(ItemNames.IsSafeItemName(new string('a', 81)), Is.True);
            Assert.That(ItemNames.IsSafeItemName(new string('a', 150)), Is.True);
            Assert.That(ItemNames.IsSafeItemName(new string('a', 151)), Is.False);
        });
    }

    [Test]
    public void ItemColumnNamesAreCappedAtTheNameColumnLength()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ItemNames.IsSafeItemColumnName(new string('a', 80)), Is.True);
            Assert.That(ItemNames.IsSafeItemColumnName(new string('a', 81)), Is.False);
            Assert.That(ItemNames.IsSafeItemColumnName("a<b"), Is.False);
        });
    }

    [Test]
    public Task SetTextureForItemDoesNotStoreNameLongerThanTheNameColumn() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item { Tag = "LONG_NAME_ITEM", Name = "LONG_NAME_ITEM" });
        }, async (context, controller) =>
        {
            await controller.SetTextureForItem("LONG_NAME_ITEM", null, new string('a', 81));

            Assert.That(context.Items.Single().Name, Is.EqualTo("LONG_NAME_ITEM"));
        });

    [Test]
    public void ApplyApiNameSkipsOnlyNameWritesForUnsafeNames()
    {
        var item = new Item { Tag = "POISONED", Name = "Old Name", Modifiers = new HashSet<Modifiers>() };

        var applied = BaseBackgroundService.ApplyApiName(item, XssPayload);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(item.Name, Is.EqualTo("Old Name"));
            Assert.That(item.Modifiers, Is.Empty);
        });
    }

    [Test]
    public void ApplyApiNameSkipsTheExclusiveItemLabel()
    {
        var item = new Item { Tag = "PET_SKIN_HEDGEHOG_STRAWBERRY", Modifiers = new HashSet<Modifiers>() };

        Assert.That(BaseBackgroundService.ApplyApiName(item, "EXCLUSIVE ITEM"), Is.False);
        Assert.That(item.Modifiers, Is.Empty);
    }

    [Test]
    public void ApplyApiNameStoresTruncatedNameFullModifierAndAlias()
    {
        var item = new Item { Tag = "LONG", Modifiers = new HashSet<Modifiers>() };
        var fullName = "Mithril & Titanium " + new string('x', 60);

        var applied = BaseBackgroundService.ApplyApiName(item, fullName);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(item.Name, Is.EqualTo(fullName.Substring(0, 44)));
            Assert.That(item.Modifiers.Any(m => m.Slug == "name" && m.Value == fullName), Is.True);
            Assert.That(item.Modifiers.Any(m => m.Slug == "alias"), Is.True);
        });
    }

    [Test]
    public Task SetTextureForItemDoesNotStoreXssName() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item { Tag = "GENERALS_ARMOR_OF_THE_RESISTANCE_CHESTPL", Name = "GENERALS_ARMOR_OF_THE_RESISTANCE_CHESTPL" });
        }, async (context, controller) =>
        {
            await controller.SetTextureForItem("GENERALS_ARMOR_OF_THE_RESISTANCE_CHESTPL", null, XssPayload);

            var item = context.Items.Single();
            Assert.That(item.Name, Is.EqualTo("GENERALS_ARMOR_OF_THE_RESISTANCE_CHESTPL"));
        });

    [Test]
    public Task GetItemInfoHidesUnsafeStoredNameAndFallsBackToTag() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item
            {
                Tag = "POISONED_ITEM",
                Name = XssPayload,
                Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "name", Value = XssPayload } }
            });
        }, async (_, controller) =>
        {
            var info = await controller.GetItemInfo("POISONED_ITEM");

            Assert.That(info.Name, Is.EqualTo("POISONED_ITEM"));
            Assert.That(info.Modifiers.Any(m => m.Value == XssPayload), Is.False);
        });

    [Test]
    public Task GetItemInfoUsesSafeModifierNameWhenStoredNameIsUnsafe() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item
            {
                Tag = "POISONED_ITEM",
                Name = XssPayload,
                Modifiers = new HashSet<Modifiers>
                {
                    new Modifiers { Slug = "name", Value = XssPayload, FoundCount = 9 },
                    new Modifiers { Slug = "name", Value = "Safe Name", FoundCount = 1 }
                }
            });
        }, async (_, controller) =>
        {
            var info = await controller.GetItemInfo("POISONED_ITEM");

            Assert.That(info.Name, Is.EqualTo("Safe Name"));
        });

    [Test]
    public Task ListEndpointsNeverReturnUnsafeNames() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item
            {
                Tag = "POISONED_ITEM",
                Name = XssPayload,
                Flags = ItemFlags.AUCTION,
                Modifiers = new HashSet<Modifiers>
                {
                    new Modifiers { Slug = "alias", Value = XssPayload, FoundCount = 9 },
                    new Modifiers { Slug = "name", Value = "Poisoned Item", FoundCount = 1 }
                }
            });
        }, async (_, controller) =>
        {
            var search = (await controller.Search("poisoned")).Single();
            var names = new List<ItemPreview>();
            await foreach (var n in controller.GetItemInfo())
                names.Add(n);
            var newest = (await controller.GetNewAhItems()).Single();
            var noIcon = (await controller.ItemsWithoutIcon()).Single();
            var modifiers = await controller.Modifiers("POISONED_ITEM", "alias");

            Assert.Multiple(() =>
            {
                Assert.That(search.Text, Is.EqualTo("Poisoned Item"));
                Assert.That(names.Single().Name, Is.EqualTo("POISONED_ITEM"));
                Assert.That(newest.Name, Is.EqualTo("POISONED_ITEM"));
                Assert.That(noIcon.Name, Is.Null);
                Assert.That(modifiers, Is.Empty);
            });
        });

    [Test]
    public Task GetAllItemsReplacesUnsafeNamesWithTag() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item { Tag = "POISONED_ITEM", Name = XssPayload });
            context.Items.Add(new Item { Tag = "FRAGRANCED_BROWN_MUSHROOM_PASTE", Name = "\"Fragranced\" Brown Mushroom \"Paste\"" });
        }, async (_, controller) =>
        {
            var items = (await controller.GetAllItems()).ToDictionary(i => i.Tag, i => i.Name);

            Assert.Multiple(() =>
            {
                Assert.That(items["POISONED_ITEM"], Is.EqualTo("POISONED_ITEM"));
                Assert.That(items["FRAGRANCED_BROWN_MUSHROOM_PASTE"], Is.EqualTo("\"Fragranced\" Brown Mushroom \"Paste\""));
            });
        });

    [Test]
    public Task AllModifiersEndpointFiltersUnsafeNameAndAliasValues() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item
            {
                Tag = "POISONED_ITEM",
                Modifiers = new HashSet<Modifiers>
                {
                    new Modifiers { Slug = "name", Value = XssPayload },
                    new Modifiers { Slug = "alias", Value = XssPayload },
                    new Modifiers { Slug = "name", Value = "Safe Name" },
                    new Modifiers { Slug = "color", Value = "red" }
                }
            });
        }, async (_, controller) =>
        {
            var all = await controller.Modifiers("POISONED_ITEM");

            Assert.Multiple(() =>
            {
                Assert.That(all["name"], Is.EquivalentTo(new[] { "Safe Name" }));
                Assert.That(all.ContainsKey("alias"), Is.False);
                Assert.That(all["color"], Is.EquivalentTo(new[] { "red" }));
            });
        });

    [Test]
    public Task CleanUnsafeNamesRemovesOnlyUnsafeRowsAndKeepsQuotedNames() =>
        WithSeededContext(context =>
        {
            context.Items.Add(new Item
            {
                Tag = "POISONED_ITEM",
                Name = XssPayload,
                Modifiers = new HashSet<Modifiers>
                {
                    new Modifiers { Slug = "name", Value = XssPayload },
                    new Modifiers { Slug = "name", Value = new string('a', 120) },
                    new Modifiers { Slug = "name", Value = "\"Paste\"" }
                }
            });
            context.Items.Add(new Item { Tag = "QUOTED", Name = "\"Fragranced\" Paste" });
        }, async (context, _) =>
        {
            await BaseBackgroundService.CleanUnsafeNames(context, NullLogger.Instance);

            Assert.Multiple(() =>
            {
                Assert.That(context.Items.Single(i => i.Tag == "POISONED_ITEM").Name, Is.Null);
                Assert.That(context.Items.Single(i => i.Tag == "QUOTED").Name, Is.EqualTo("\"Fragranced\" Paste"));
                Assert.That(context.Modifiers.Select(m => m.Value).ToList(),
                    Is.EquivalentTo(new[] { new string('a', 120), "\"Paste\"" }));
            });
        });

    [TestCase(null, "public,max-age=300")]
    [TestCase("https://static.coflnet.com/sky/icons/SOGGY_SKULL", "public,max-age=3600")]
    public Task PaperMetadataExpiresUntilPackIsPublished(string iconUrl, string expectedCache) =>
        WithSeededContext(db => db.Items.Add(new Item { Tag = "SOGGY_SKULL", MinecraftType = "PAPER", IconUrl = iconUrl }),
            async (_, controller) =>
            {
                controller.ControllerContext.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                controller.Response.Headers.CacheControl = "public,max-age=3600";
                await controller.GetItemInfo("SOGGY_SKULL", preventUrlMigration: true);
                Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo(expectedCache));
            });

    private static Core.SaveAuction Auction(string tag, string name) => new()
    {
        Tag = tag, ItemName = name, NbtData = new(new fNbt.Tags.NbtCompound("")),
        Enchantments = [], Context = new() { ["lore"] = "description" }
    };

    [Test]
    public Task StoredAndNewAuctionPetsHaveLevelFreeItemNames() =>
        WithSeededContext(db =>
        {
            db.Items.Add(new Item { Tag = "PET_COPPER_GOLEM", Name = "[Lvl 16] Copper Golem" });
            db.Items.Add(new Item { Tag = "PET_SKIN_PENGUIN_SLED", Name = ItemNames.UpcomingSale });
        }, async (db, controller) =>
        {
            Assert.That((await controller.GetItemInfo("PET_COPPER_GOLEM")).Name, Is.EqualTo("Copper Golem"));
            await BaseBackgroundService.RepairPetNames(db);
            Assert.That((await controller.GetAllItems()).Single(i => i.Tag == "PET_COPPER_GOLEM").Name, Is.EqualTo("Copper Golem"));
            var service = new ItemService(db, NullLogger<ItemService>.Instance, new ItemMetaStorage());
            await service.AddItemDetailsForAuctions([Auction("PET_BEE", "[Lvl 100] Bee"),
                Auction("PET_SKIN_PENGUIN_SLED", "Sled Penguin Skin")]);
            Assert.That((await controller.GetItemInfo("PET_BEE")).Name, Is.EqualTo("Bee"));
            Assert.That((await controller.GetItemInfo("PET_SKIN_PENGUIN_SLED")).Name, Is.EqualTo("Sled Penguin Skin"));
        });

    [Test]
    public Task AuctionAndPetRepairIgnoreExclusiveItemLabels() =>
        WithSeededContext(db => db.Items.Add(new Item
        {
            Tag = "PET_BEE",
            Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "name", Value = "EXCLUSIVE ITEM" } }
        }), async (db, _) =>
        {
            await BaseBackgroundService.RepairPetNames(db);
            Assert.That(db.Items.Single().Name, Is.Null);

            var service = new ItemService(db, NullLogger<ItemService>.Instance, new ItemMetaStorage());
            const string tag = "PET_SKIN_HEDGEHOG_STRAWBERRY";
            await service.AddItemDetailsForAuctions([Auction(tag, "EXCLUSIVE ITEM")]);
            Assert.That(db.Items.Single(i => i.Tag == tag).Name, Is.Null);
            Assert.That(db.Modifiers.Any(m => m.Item.Tag == tag && m.Slug == "name"), Is.False);
        });

    [TestCase("PET_SKIN_PENGUIN_SLED", "UPCOMING SALE", "Sled Penguin Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "EXCLUSIVE ITEM", "Strawberry Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "Fire Sale", "Strawberry Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "§6§lFi§6re Sale", "Strawberry Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "!unavailable", "Strawberry Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "§6!unavailable", "Strawberry Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "!invalid", "Strawberry Hedgehog Skin")]
    public Task FireSaleSkinWithIconIsListedUntilRealNameIsPosted(string tag, string label, string name) =>
        WithSeededContext(db => db.Items.Add(new Item
        {
            Tag = tag, Flags = ItemFlags.FIRESALE, Name = label,
            Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "name", Value = label } },
            IconUrl = "https://example.test/skin"
        }), async (_, controller) =>
        {
            Assert.That((await controller.ItemsWithoutIcon()).Select(i => i.Tag), Does.Contain(tag));
            Assert.That((await controller.GetItemInfo(tag)).Name, Is.EqualTo(tag));

            await controller.SetTextureForItem(tag, null, "§6" + name);

            Assert.That((await controller.GetItemInfo(tag)).Name, Is.EqualTo(name));
            Assert.That((await controller.ItemsWithoutIcon()).Select(i => i.Tag), Does.Not.Contain(tag));
        });

    [TestCase("Fire Sale")]
    [TestCase("§6§lFi§6re Sale")]
    [TestCase("FIRE SALE!")]
    [TestCase("§6§lFIRE SALE§r!")]
    [TestCase("!unavailable")]
    [TestCase("§6!unavailable")]
    [TestCase("!invalid")]
    [TestCase(null)]
    public Task MenuAndAuctionDoNotStoreNonNames(string name) =>
        WithSeededContext(db => db.Items.Add(new Item { Tag = "PET_SKIN_MENU" }), async (db, controller) =>
        {
            await controller.SetTextureForItem("PET_SKIN_MENU", "https://example.test/skin", name);
            var service = new ItemService(db, NullLogger<ItemService>.Instance, new ItemMetaStorage());
            await service.AddItemDetailsForAuctions([Auction("PET_SKIN_AUCTION", name)]);
            var items = await db.Items.AsNoTracking().ToDictionaryAsync(i => i.Tag);

            Assert.Multiple(() =>
            {
                Assert.That(items["PET_SKIN_MENU"].Name, Is.Null);
                Assert.That(items["PET_SKIN_MENU"].IconUrl, Is.EqualTo("https://example.test/skin"));
                Assert.That(items["PET_SKIN_AUCTION"].Name, Is.Null);
                Assert.That(db.Modifiers.Any(m => m.Item.Tag == "PET_SKIN_AUCTION" && m.Slug == "name"), Is.False);
                Assert.That(db.Modifiers.Any(m => m.Item.Tag == "PET_SKIN_AUCTION" && m.Slug == "count"), Is.True);
            });
        });

    [TestCase("EXCLUSIVE ITEM", "Strawberry Hedgehog Skin")]
    [TestCase("FIRE SALE!", "Strawberry Hedgehog Skin")]
    [TestCase("UPCOMING SALE", null)]
    [TestCase("§6§lFi§6re Sale", null)]
    [TestCase("!unavailable", null)]
    public Task CatalogEndpointsUseFallbackForPlaceholderNames(string label, string observedName)
    {
        const string tag = "PET_SKIN_HEDGEHOG_STRAWBERRY";
        return WithSeededContext(db =>
        {
            var item = new Item
            {
                Tag = tag, Name = label,
                Modifiers = new HashSet<Modifiers> { new Modifiers { Slug = "name", Value = label, FoundCount = 10 } }
            };
            if (observedName != null)
                item.Modifiers.Add(new Modifiers { Slug = "name", Value = observedName, FoundCount = 1 });
            db.Items.Add(item);
        }, async (_, controller) =>
        {
            var items = (await controller.GetAllItems()).Single();
            var search = (await controller.Search(label == "EXCLUSIVE ITEM" ? "Exclusive" : tag)).Single();
            var names = new List<ItemPreview>();
            await foreach (var name in controller.GetItemInfo())
                names.Add(name);

            Assert.Multiple(() =>
            {
                Assert.That(items.Name, Is.EqualTo(tag));
                Assert.That(names.Single().Name, Is.EqualTo(tag));
                Assert.That(search.Text, Is.EqualTo(observedName ?? tag));
            });
        });
    }

    /// <summary>
    /// Regression: "FIRE SALE!" (WOLFHOUND_TACTICAL, SHADOW_ASSASSIN_HOT_HEAD) did not match the placeholder
    /// pattern, so it was served as the name and no observed auction name could replace it.
    /// </summary>
    [Test]
    public Task StoredFireSaleHeadingIsReplacedByObservedName() =>
        WithSeededContext(db =>
        {
            db.Items.Add(new Item
            {
                Tag = "WOLFHOUND_TACTICAL", Name = "FIRE SALE!", Flags = ItemFlags.AUCTION | ItemFlags.FIRESALE,
                Modifiers = new HashSet<Modifiers>
                {
                    new Modifiers { Slug = "name", Value = "§4Tactical Wolfhound Helmet Skin", FoundCount = 100 },
                    new Modifiers { Slug = "name", Value = "Tactical Wolfhound Helmet Skin", FoundCount = 60 },
                    new Modifiers { Slug = "name", Value = "Tactical Wolfhound Skin", FoundCount = 120 }
                }
            });
            db.Items.Add(new Item { Tag = "PET_SKIN_UNSOLD", Name = "§cEXCLUSIVE ITEM" });
            db.Items.Add(new Item { Tag = "HYPERION", Name = "Hyperion" });
        }, async (db, controller) =>
        {
            Assert.That((await controller.GetItemInfo("WOLFHOUND_TACTICAL")).Name, Is.Not.EqualTo("FIRE SALE!"));

            await BaseBackgroundService.RepairPlaceholderNames(db, NullLogger.Instance);
            var items = await db.Items.AsNoTracking().ToDictionaryAsync(i => i.Tag);
            var repaired = items["WOLFHOUND_TACTICAL"];
            BaseBackgroundService.AssignCategory(repaired);

            Assert.Multiple(() =>
            {
                Assert.That(repaired.Name, Is.EqualTo("Tactical Wolfhound Helmet Skin"));
                Assert.That(repaired.Category, Is.EqualTo(ItemCategory.COSMETIC));
                Assert.That(items["PET_SKIN_UNSOLD"].Name, Is.Null);
                Assert.That(items["HYPERION"].Name, Is.EqualTo("Hyperion"));
            });
        });

    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", null, "Strawberry Hedgehog Skin", "Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "EXCLUSIVE ITEM", "Strawberry Hedgehog Skin", "Hedgehog Skin")]
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "Fire Sale", "Strawberry Hedgehog Skin", "Hedgehog Skin")]
    [TestCase("PET_BEE", "PET BEE", "Pet Bee", "Spotted Bee")]
    public Task MenuDoesNotOverwriteConcurrentAuctionName(string tag, string label, string auctionName, string menuName)
    {
        const string icon = "https://example.test/skin";
        var interceptor = new BeforeItemUpdate();
        return WithSeededContext(db => db.Items.Add(new Item { Tag = tag, Name = label }), async (db, controller) =>
        {
            interceptor.Run = async () =>
            {
                var options = new DbContextOptionsBuilder<ItemDbContext>().UseSqlite(db.Database.GetDbConnection()).Options;
                await using var auctionDb = new CaseInsensitiveItemDbContext(options);
                var service = new ItemService(auctionDb, NullLogger<ItemService>.Instance, new ItemMetaStorage());
                await service.AddItemDetailsForAuctions([Auction(tag, auctionName)]);
                Assert.That((await auctionDb.Items.SingleAsync()).Name, Is.EqualTo(auctionName));
            };

            await controller.SetTextureForItem(tag, icon, menuName);
            var item = await db.Items.AsNoTracking().SingleAsync();

            Assert.Multiple(() =>
            {
                Assert.That(interceptor.Run == null, Is.True, "The auction must finish before the menu update executes");
                Assert.That(item.Name, Is.EqualTo(auctionName));
                Assert.That(item.IconUrl, Is.EqualTo(icon));
            });
        }, interceptor);
    }

    private static async Task WithSeededContext(Action<ItemDbContext> seed, Func<ItemDbContext, ItemsController, Task> body,
        DbCommandInterceptor interceptor = null)
    {
        // A shared, kept-open connection is required for SQLite's ":memory:" database to survive
        // for the lifetime of the test instead of being torn down when the context closes it.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<ItemDbContext>().UseSqlite(connection);
        if (interceptor != null)
            options.AddInterceptors(interceptor);
        using var context = new CaseInsensitiveItemDbContext(options.Options);
        context.Database.EnsureCreated();
        seed(context);
        context.SaveChanges();
        context.ChangeTracker.Clear();

        var storage = new ItemMetaStorage();
        var service = new ItemService(context, NullLogger<ItemService>.Instance, storage);
        var controller = new ItemsController(service, context, NullLogger<ItemsController>.Instance, storage);
        await body(context, controller);
    }

    private sealed class BeforeItemUpdate : DbCommandInterceptor
    {
        public Func<Task> Run { get; set; }

        private async Task RunBeforeUpdate(DbCommand command)
        {
            if (Run == null || !command.CommandText.StartsWith("UPDATE \"Items\"", StringComparison.Ordinal))
                return;
            var run = Run;
            Run = null;
            await run();
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunBeforeUpdate(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunBeforeUpdate(command);
            return result;
        }
    }

    /// <summary>
    /// MySQL's default collation is case-insensitive, so production sees "karma i" == "Karma I" for
    /// both the naming-modifier equality check and LIKE prefix matching that the ranking fix relies
    /// on. SQLite's default `=`/IN comparisons use the BINARY collation (case-sensitive), so this
    /// mirrors MySQL's semantics for exactly the columns the new ranking logic compares against.
    /// SQLite's LIKE operator is already case-insensitive for ASCII by default, matching MySQL there
    /// without any extra configuration.
    /// </summary>
    private class CaseInsensitiveItemDbContext : ItemDbContext
    {
        public CaseInsensitiveItemDbContext(DbContextOptions<ItemDbContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Modifiers>().Property(m => m.Value).UseCollation("NOCASE");
            modelBuilder.Entity<Item>().Property(i => i.Name).UseCollation("NOCASE");
            modelBuilder.Entity<Item>().Property(i => i.Tag).UseCollation("NOCASE");
            // Item.Id is annotated [Column(TypeName = "MEDIUMINT(9)")] for MySQL; SQLite only allows
            // AUTOINCREMENT on a column declared exactly as INTEGER, so override the store type for
            // this test-only context.
            modelBuilder.Entity<Item>().Property(i => i.Id).HasColumnType("INTEGER");
        }
    }
}
