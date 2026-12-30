using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Core;
using System;
using Newtonsoft.Json;
using RestSharp;
using System.Collections.Generic;
using System.Linq;
using dev;
using System.Text.RegularExpressions;

namespace Coflnet.Sky.Items.Services;

    public class BaseBackgroundService : BackgroundService
    {
        private IServiceScopeFactory scopeFactory;
        private IConfiguration config;
        private ILogger<BaseBackgroundService> logger;
        private readonly SkyItemIconSync iconSync;
        private readonly IHttpClientFactory httpClientFactory;
        private IReadOnlyCollection<Models.Hypixel.Item> apiItems;
        private DateTimeOffset? catalogLastModified;
        private Prometheus.Counter consumeCount = Prometheus.Metrics.CreateCounter("sky_items_consume", "How many messages were consumed");
        private Prometheus.Counter apiUpdateCount = Prometheus.Metrics.CreateCounter("sky_items_api_update", "Increased when updated items from hypixel api");

        public BaseBackgroundService(
            IServiceScopeFactory scopeFactory, IConfiguration config, ILogger<BaseBackgroundService> logger,
            SkyItemIconSync iconSync, IHttpClientFactory httpClientFactory)
        {
            this.scopeFactory = scopeFactory;
            this.config = config;
            this.logger = logger;
            this.iconSync = iconSync;
            this.httpClientFactory = httpClientFactory;
        }
        /// <summary>
        /// Called by asp.net on startup
        /// </summary>
        /// <param name="stoppingToken">is canceled when the applications stops</param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // make sure all migrations are applied
            await Migrate(stoppingToken);
            using var scope = scopeFactory.CreateScope();
            using (var context = scope.ServiceProvider.GetRequiredService<ItemDbContext>())
            {
                if (!context.Items.Any())
                {
                    await Task.Delay(1000);
                    logger.LogInformation("migrating old db");
                    await CopyOverItems(context, scope.ServiceProvider.GetRequiredService<HypixelContext>());
                }
                logger.LogInformation("fixing");
                await FixItems(context, logger);
                await RewriteLegacySkycryptIconUrls(context, config["SKYCRYPT_BASE_URL"], logger);
            }

            var updates = RefreshResources(stoppingToken);

            var backoff = new ConsumeBackoff();
            var flipCons = ConsumeRetryLoop.RunAsync(
                () => ConsumeNewAuctions(backoff, stoppingToken),
                backoff,
                (e, wait) => logger.LogError(e, "auction consumption failed, retrying in {delay}", wait),
                Task.Delay,
                stoppingToken);

            await UpdateAliases();

            await Task.WhenAll(flipCons, updates);
            logger.LogInformation("consuming ended");
        }

        private Task ConsumeNewAuctions(ConsumeBackoff backoff, CancellationToken stoppingToken)
        {
            return Kafka.KafkaConsumer.ConsumeBatch<SaveAuction>(config, config["TOPICS:NEW_AUCTION"], async batch =>
            {
                if (batch.All(a => a.Start < DateTime.UtcNow - TimeSpan.FromHours(1)))
                {
                    Console.WriteLine("skipping old auctions");
                    backoff.Reset();
                    return;
                }
                try
                {
                    // try to avoid deadlocks by waiting random amount
                    await Task.Delay(new Random().Next(0, 1000));
                    using var scope = scopeFactory.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<ItemService>();
                    var sum = 0;
                    sum = await service.AddItemDetailsForAuctions(batch);

                    Console.WriteLine($"Info: updated {sum} entries");
                    consumeCount.Inc(batch.Count());
                    await service.TrimModifiers();
                    backoff.Reset();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "consuming new auctions ");
                    await Task.Delay(10_000);
                }
                GC.Collect();

            }, stoppingToken, "sky-items", 32);
        }

        private async Task UpdateAliases()
        {
            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ItemService>();
            await service.UpdateAliases();
        }

        private async Task BuildItemModifierCache()
        {
            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ItemService>();
            try
            {
                await service.GetAllModifiersAsync("*", true);
            }
            catch (Exception e)
            {
                logger.LogError(e, "building item modifier cache");
            }
        }

        private async Task RefreshResources(CancellationToken cancellationToken)
        {
            var nextMaintenance = DateTimeOffset.MinValue;
            while (!cancellationToken.IsCancellationRequested)
            {
                bool hourly = DateTimeOffset.UtcNow >= nextMaintenance;
                try
                {
                    await RefreshApiItems(hourly, cancellationToken);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(e, "updating Hypixel item metadata");
                }
                if (apiItems != null)
                {
                    try
                    {
                        await iconSync.SyncAsync(apiItems, cancellationToken);
                    }
                    catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogError(e, "syncing Hypixel resource-pack icons");
                    }
                }
                if (hourly)
                {
                    try
                    {
                        await LoadFireSales(cancellationToken);
                        await LoadBazaar();
                    }
                    catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogError(e, "updating fire sale and bazaar items");
                    }
                    await BuildItemModifierCache();
                    nextMaintenance = DateTimeOffset.UtcNow.AddHours(1);
                }
                await Task.Delay(TimeSpan.FromMinutes(10), cancellationToken);
            }
        }

        private async Task Migrate(CancellationToken stoppingToken)
        {
            using var scope = scopeFactory.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<ItemDbContext>();
            // make sure all migrations are applied
            await Infrastructure.DatabaseReadiness.CheckAsync(context, stoppingToken);
            await context.Database.MigrateAsync();
        }

        private async Task LoadBazaar()
        {
            var apiItems = await GetBazaarData();
            var tags = apiItems.Products
                .Where(p => !(p.Value.QuickStatus.SellPrice == 0 && p.Value.QuickStatus.BuyPrice == 0 && p.Value.QuickStatus.SellVolume == 0 && p.Value.QuickStatus.SellMovingWeek == 0))
                .Select(p => p.Value.ProductId).ToHashSet();

            using var scope = scopeFactory.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<ItemDbContext>();
            var items = await context.Items
                .Where(i => tags.Contains(i.Tag))
                .Include(i => i.Modifiers.Where(m => m.Slug == "alias"))
                .ToListAsync();
            foreach (var item in items)
            {
                item.Flags |= ItemFlags.BAZAAR;
                AddEnchantmentRomanAlias(item);
                context.Update(item);
            }
            await AddNewItemsFromBazaar(tags, context, items);
            await RemoveFlagForNonBazaarItems(tags, context);
            await context.SaveChangesAsync();
        }

        private void AddEnchantmentRomanAlias(Models.Item item)
        {
            if (!item.Tag.StartsWith("ENCHANTMENT_"))
                return;

            var aliasName = GetEnchantmentName(item.Tag, true)?.ToLower();
            if (aliasName == null || item.Modifiers?.Any(m => m.Slug == "alias" && m.Value == aliasName) == true)
                return;

            item.Modifiers ??= new HashSet<Modifiers>();
            item.Modifiers.Add(new Modifiers()
            {
                Slug = "alias",
                Type = Modifiers.DataType.STRING,
                Value = aliasName
            });
            logger.LogInformation("Added Roman alias '{AliasName}' for {Tag}", aliasName, item.Tag);
        }

        private async Task RemoveFlagForNonBazaarItems(HashSet<string> tags, ItemDbContext context)
        {
            if (tags.Count == 0)
                return;
            var allBazaarItems = await context.Items.Where(i => i.Flags.HasFlag(ItemFlags.BAZAAR)).ToListAsync();
            foreach (var item in allBazaarItems.Where(i => !tags.Contains(i.Tag)))
            {
                item.Flags &= ~ItemFlags.BAZAAR;
                context.Update(item);
                logger.LogInformation($"Removed {item.Tag} from bazaar");
            }
            await context.SaveChangesAsync();
        }

        private async Task AddNewItemsFromBazaar(HashSet<string> tags, ItemDbContext context, List<Models.Item> items)
        {
            var existingTags = items.Select(i => i.Tag).ToHashSet();
            foreach (var tag in tags.Where(t => !existingTags.Contains(t)))
            {
                var newItem = new Models.Item()
                {
                    Flags = ItemFlags.BAZAAR,
                    Tag = tag,
                    Name = tag,
                    Modifiers = new HashSet<Modifiers>()
                };
                if (tag.StartsWith("ENCHANTMENT_"))
                {
                    var enchantmentName = GetEnchantmentName(tag);
                    if (enchantmentName != null)
                        newItem.Name = enchantmentName.ToLower() + " enchant";
                    newItem.MinecraftType = "ENCHANTED_BOOK";
                }
                AddEnchantmentRomanAlias(newItem);
                context.Add(newItem);
                logger.LogInformation("adding bazaar " + newItem.Tag);
            }
            apiUpdateCount.Inc();
            await context.SaveChangesAsync();
        }

        private static async Task<Models.Hypixel.BazaarResponse> GetBazaarData()
        {
            var client = new RestClient("https://api.hypixel.net");
            var request = new RestRequest("v2/skyblock/bazaar");
            var responseJson = await client.ExecuteAsync(request);
            var apiItems = JsonConvert.DeserializeObject<Models.Hypixel.BazaarResponse>(responseJson.Content);
            return apiItems;
        }

        private async Task RefreshApiItems(bool hourly, CancellationToken cancellationToken)
        {
            if (!hourly && apiItems != null && !catalogLastModified.HasValue)
                return;

            using var client = httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.hypixel.net/v2/resources/skyblock/items");
            if (!hourly)
                request.Headers.IfModifiedSince = catalogLastModified;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotModified)
                return;
            response.EnsureSuccessStatusCode();
            var lastModified = response.Content.Headers.LastModified;
            if (!hourly && lastModified.HasValue && lastModified == catalogLastModified)
                return;

            var items = JsonConvert.DeserializeObject<Models.Hypixel.HypixelItems>(await response.Content.ReadAsStringAsync(cancellationToken));
            if (items?.Success != true || items.Items is not { Count: > 0 })
                throw new InvalidOperationException("Hypixel returned an empty item catalog.");
            foreach (var batch in MoreLinq.Extensions.BatchExtension.Batch(items.Items, 30))
            {
                using var scope = scopeFactory.CreateScope();
                using var context = scope.ServiceProvider.GetRequiredService<ItemDbContext>();
                await UpdateApiBatch(context, batch);
                apiUpdateCount.Inc();
            }
            apiItems = items.Items;
            catalogLastModified = lastModified;
            logger.LogInformation("updated api items");
        }

        private async Task LoadFireSales(CancellationToken cancellationToken)
        {
            using var client = new RestClient("https://api.hypixel.net");
            var fireSaleRequest = new RestRequest("/v2/skyblock/firesales");
            var fireSaleResponse = await client.ExecuteAsync(fireSaleRequest, cancellationToken);
            var fireSaleItems = JsonConvert.DeserializeObject<Models.Hypixel.FireSaleResponse>(fireSaleResponse.Content);
            foreach (var sale in fireSaleItems.Sales)
            {
                using var scope = scopeFactory.CreateScope();
                using var context = scope.ServiceProvider.GetRequiredService<ItemDbContext>();
                var item = await context.Items.Where(i => i.Tag == sale.ItemId).FirstOrDefaultAsync();
                if (item == null)
                {
                    item = new Models.Item()
                    {
                        Tag = sale.ItemId,
                        Flags = ItemFlags.AUCTION,
                        FirstSeen = DateTimeOffset.FromUnixTimeMilliseconds(sale.Start).UtcDateTime
                    };
                    context.Add(item);
                }
                item.Flags |= ItemFlags.FIRESALE;
                await context.SaveChangesAsync(cancellationToken);
            }
            logger.LogInformation("Loaded {count} fire sale items", fireSaleItems.Sales.Count);
        }

        private async Task UpdateApiBatch(ItemDbContext context, IEnumerable<Models.Hypixel.Item> batch)
        {
            var batchLookup = batch.Select(b => b.Id).ToList();
            var batchInternal = await context.Items.Where(i => batchLookup.Contains(i.Tag)).Include(i => i.Modifiers).ToListAsync();
            foreach (var item in batch)
            {
                // some items have color codes left in their name, remove that eg (%%red%%Volcanic Rock)
                if(item.Name.StartsWith("%%"))
                {
                    var nameParts = item.Name.Split("%%");
                    if(nameParts.Length >= 3)
                    {
                        item.Name = nameParts[2];
                    }
                }
                var match = batchInternal.Where(i => i.Tag == item.Id).FirstOrDefault();
                if (match == null)
                {
                    match = new Models.Item();
                    match.Modifiers = new();
                    match.Tag = item.Id;
                    context.Add(match);
                }
                if (!ApplyApiName(match, item.Name))
                    logger.LogWarning("Not applying the unsafe name of {tag} from the hypixel api", item.Id);
                var parts = match.Name?.Split(' ') ?? [];
                if (parts.Length > 1 && !match.Modifiers.Where(m => m.Slug == "abr").Any())
                {
                    var abr = string.Join("", parts.Select(p => p[0]));
                    match.Modifiers.Add(new Modifiers()
                    {
                        Slug = "abr",
                        Value = abr
                    });
                }
                match.NpcSellPrice = item.NpcSellPrice ?? -1;
                match.MinecraftType = item.Material;
                match.Durability = (short)item.Durability;
                if ((match.IconUrl == null || IsLegacySkycryptUrl(match.IconUrl)) && item.Material.StartsWith("LEATHER"))
                {
                    AssignIconBasedOnColor(item, match);
                }
                if (match.IconUrl != null && match.IconUrl.EndsWith("/-.png"))
                {
                    // display underlying material instead
                    match.IconUrl = config["SKYCRYPT_BASE_URL"] + "/api/item/" + item.Material;
                    logger.LogInformation($"Item {item.Id} had invalid icon, using {match.IconUrl}");
                }
                if (!string.IsNullOrEmpty(item.Tier) && Enum.TryParse<Tier>(item.Tier, out var tier))
                    match.Tier = tier;
                if (item.Glowing ?? false)
                    match.Flags |= ItemFlags.GLOWING;
                if (item.Museum)
                    match.Flags |= ItemFlags.MUSEUM;
                if (item.Skin?.Value != null)
                {
                    try
                    {
                        var skinString = item.Skin.Value;
                        string id;
                        try
                        {
                            id = GetId(skinString);
                        }
                        catch
                        {
                            try
                            {
                                id = GetId(skinString + "=");
                            }
                            catch
                            {
                                id = GetId(skinString + "==");
                            }
                        }
                        if (!match.Modifiers.Where(m => m.Slug == "skin").Any())
                            match.Modifiers.Add(new Modifiers()
                            {
                                Slug = "skin",
                                Type = Modifiers.DataType.STRING,
                                Value = id
                            });
                    }
                    catch (Exception)
                    {
                        Console.WriteLine(item.Id);
                        throw;
                    }
                }
                if(item.Durability != 0 && item.Material == "INK_SACK")
                {
                    // color item make sure an icon is set; static.coflnet.com/skyblock/item/ urls are
                    // all dead now (see IsDeadStaticSkyblockItemUrl), use our own icon url instead -
                    // PreviewService.GetIconUrl resolves the durability-specific dye color from the tag
                    if(match.IconUrl == null || IsDeadStaticSkyblockItemUrl(match.IconUrl))
                    {
                        match.IconUrl = BuildOwnIconUrl(match.Tag);
                        logger.LogInformation($"Item {item.Id} had no icon, using {match.IconUrl}");
                    }
                }
                var tag = item.Id;
                if (tag.EndsWith("_PERSONALITY"))
                    match.Category = ItemCategory.MINION_SKIN;
                else if (Enum.TryParse<ItemCategory>(item.Category, true, out ItemCategory cat))
                    match.Category = cat;
                else if (item.Furniture != null)
                    match.Category = ItemCategory.FURNITURE;
                else if (item.Generator != null)
                    match.Category = ItemCategory.GENERATOR;
                else if (tag.EndsWith("_ISLAND"))
                    match.Category = ItemCategory.PRIVATE_ISLAND;
                else if (tag.EndsWith("_ISLAND_CRYSTAL"))
                    match.Category = ItemCategory.ISLAND_CRYSTAL;
                else if (tag.EndsWith("_FRAGMENT"))
                    match.Category = ItemCategory.FRAGMENT;
                else if (item.Requirements?.Any(r => r.Type == "SLAYER") ?? false)
                    match.Category = ItemCategory.SLAYER;
                else if (item.Requirements?.Any(r => r.Type == "DUNGEON_TIER") ?? false)
                    match.Category = ItemCategory.DUNGEON;
                else if (item.Requirements?.Any(r => r.Type == "HEART_OF_THE_MOUNTAIN") ?? false)
                    match.Category = ItemCategory.DEEP_CAVERNS;
                else if (item.DungeonItem ?? false)
                    match.Category = ItemCategory.DUNGEON_ITEM;

                if (!string.IsNullOrEmpty(item.Category) && !Enum.TryParse<ItemCategory>(item.Category, true, out _) && item.Category != "NONE")
                    logger.LogInformation($"Item {item.Id} has category {item.Category}, which is unknown");
                // override if matching
                AssignCategory(match);
            }
            await context.SaveChangesAsync();
        }

        private void AssignIconBasedOnColor(Models.Hypixel.Item item, Models.Item match)
        {
            if (item.Color == null)
                match.IconUrl = config["SKYCRYPT_BASE_URL"] + "/api/item/" + item.Material;
            else
            {
                var path = GetLeatherPath(item);
                match.IconUrl = config["SKYCRYPT_BASE_URL"] + path;
                Console.WriteLine($"item {item.Id} has leather icon path {path} from {item.Color}");
            }
        }

        /// <summary>
        /// Builds the skycrypt `/api/leather/{type}/{hexcolor}` path for a colored leather item.
        /// </summary>
        /// <param name="item">a hypixel api item with a non-null <see cref="Models.Hypixel.Item.Color"/></param>
        internal static string GetLeatherPath(Models.Hypixel.Item item)
        {
            var color = (NBT.GetColor(item.Color.Replace(",", ":")) >> 8) & 0xFFFFFF;
            return "/api/leather/" + item.Material.Split('_').Last().ToLower() + "/" + color.ToString("X").PadLeft(6, '0');
        }

        /// <summary>
        /// Old (now dead) skycrypt hosts whose IconUrls need to be rewritten to the configured
        /// static mirror (see <see cref="RewriteLegacySkycryptUrl"/>).
        /// </summary>
        internal static readonly string[] LegacySkycryptPrefixes = new[]
        {
            "https://sky.shiiyu.moe/",
            "https://sky.shiiyu.moe",
            "https://skycrypt.coflnet.com",
        };

        /// <summary>
        /// Whether the given icon url points at one of the old (now dead) skycrypt hosts and should
        /// be rewritten to the configured static mirror via <see cref="RewriteLegacySkycryptUrl"/>.
        /// </summary>
        public static bool IsLegacySkycryptUrl(string iconUrl)
        {
            if (string.IsNullOrEmpty(iconUrl))
                return false;
            return LegacySkycryptPrefixes.Any(prefix => iconUrl.StartsWith(prefix));
        }

        /// <summary>
        /// Rewrites an old sky.shiiyu.moe / skycrypt.coflnet.com icon url onto the configured
        /// skycrypt mirror base, keeping the path unchanged. Returns the url unchanged if it isn't
        /// one of the legacy hosts (see <see cref="IsLegacySkycryptUrl"/>). Idempotent: rewriting an
        /// already-rewritten (mirror) url is a no-op since it no longer matches a legacy prefix.
        /// </summary>
        public static string RewriteLegacySkycryptUrl(string iconUrl, string skycryptBase)
        {
            if (!IsLegacySkycryptUrl(iconUrl))
                return iconUrl;
            var prefix = LegacySkycryptPrefixes.First(p => iconUrl.StartsWith(p));
            var path = iconUrl.Substring(prefix.Length);
            if (!path.StartsWith("/"))
                path = "/" + path;
            return skycryptBase.TrimEnd('/') + path;
        }

        /// <summary>
        /// Prefix of the old (now entirely dead - every url under it 404s) per-item icon host that used
        /// to be written for e.g. dyes (see the INK_SACK branch in <see cref="UpdateApiBatch"/>). Unlike
        /// <see cref="LegacySkycryptPrefixes"/> the path (a numeric material-durability id) carries no
        /// useful information, so these are rewritten to the tag-based own-icon url instead of onto the
        /// skycrypt mirror.
        /// </summary>
        internal const string DeadStaticSkyblockItemPrefix = "https://static.coflnet.com/skyblock/item/";

        /// <summary>
        /// Whether the given icon url points at the dead static.coflnet.com/skyblock/item/ host (see
        /// <see cref="DeadStaticSkyblockItemPrefix"/>) and should be rewritten via <see cref="BuildOwnIconUrl"/>.
        /// </summary>
        public static bool IsDeadStaticSkyblockItemUrl(string iconUrl)
        {
            if (string.IsNullOrEmpty(iconUrl))
                return false;
            return iconUrl.StartsWith(DeadStaticSkyblockItemPrefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// Builds our own icon url for a tag (resolved by SkyCommands' PreviewService/IconResolver,
        /// which looks the tag up against the Hypixel material/skull/dye-durability data). Matches
        /// ItemsController.MigrateUrl's fallback for items without a real icon.
        /// </summary>
        public static string BuildOwnIconUrl(string tag) => "https://sky.coflnet.com/static/icon/" + tag;

        /// <summary>
        /// Rewrites a single dead icon url: legacy skycrypt hosts move onto the configured mirror
        /// keeping their path (<see cref="RewriteLegacySkycryptUrl"/>), the dead static per-item host
        /// moves onto the tag-based own-icon url (<see cref="BuildOwnIconUrl"/>) since its path (a
        /// numeric material-durability id) can't be mapped onto the mirror. Returns the url unchanged
        /// if it needs no rewrite, so this is idempotent too.
        /// </summary>
        internal static string RewriteDeadIconUrl(string iconUrl, string tag, string skycryptBase)
        {
            if (IsDeadStaticSkyblockItemUrl(iconUrl))
                return BuildOwnIconUrl(tag);
            return RewriteLegacySkycryptUrl(iconUrl, skycryptBase);
        }

        /// <summary>
        /// One-off, idempotent startup fixup: rewrites any IconUrl still pointing at a dead skycrypt
        /// host (sky.shiiyu.moe removed its image endpoints; skycrypt.coflnet.com was never actually
        /// deployed) onto the configured static mirror, and any IconUrl still pointing at the dead
        /// static.coflnet.com/skyblock/item/ host (formerly written for dyes) onto the tag-based
        /// own-icon url. The frontend (hypixel-react) reads item.iconUrl directly, so DB values need
        /// fixing up, not just the resolution code.
        /// Static and taking the context/base-url/logger explicitly so it can be exercised directly
        /// against an in-memory db in tests, without wiring up the full hosted service.
        /// </summary>
        internal static async Task RewriteLegacySkycryptIconUrls(ItemDbContext context, string skycryptBase, ILogger logger = null)
        {
            if (string.IsNullOrEmpty(skycryptBase))
                return;
            var candidates = await context.Items
                .Where(i => i.IconUrl != null && (i.IconUrl.StartsWith("https://sky.shiiyu.moe") || i.IconUrl.StartsWith("https://skycrypt.coflnet.com") || i.IconUrl.StartsWith(DeadStaticSkyblockItemPrefix)))
                .ToListAsync();
            if (candidates.Count == 0)
                return;
            logger?.LogInformation("Rewriting {Count} dead icon urls to {SkycryptBase}", candidates.Count, skycryptBase);
            foreach (var batch in MoreLinq.Extensions.BatchExtension.Batch(candidates, 200))
            {
                foreach (var item in batch)
                {
                    item.IconUrl = RewriteDeadIconUrl(item.IconUrl, item.Tag, skycryptBase);
                    context.Update(item);
                }
                await context.SaveChangesAsync();
            }
        }

        public static void AssignCategory(Models.Item item)
        {
            var tag = item.Tag;
            if (tag.EndsWith("_SACK"))
                item.Category = ItemCategory.SACK;
            else if (tag.EndsWith("_PORTAL"))
                item.Category = ItemCategory.PORTAL;
            else if (tag.EndsWith("_BACKPACK"))
                item.Category = ItemCategory.BACKPACK;
            else if (tag.StartsWith("TALISMAN_ENRICHMENT"))
                item.Category = ItemCategory.TALISMAN_ENRICHMENT;
            else if (tag.Contains("_THE_FISH"))
                item.Category = ItemCategory.THE_FISH;
            else if (tag.StartsWith("PET_SKIN"))
                item.Category = ItemCategory.PET_SKIN;
            else if (tag.StartsWith("PET_ITEM"))
                item.Category = ItemCategory.PET_ITEM;
            else if (tag.StartsWith("PET_"))
                item.Category = ItemCategory.PET;
            else if ((item.Tag.StartsWith("RUNE_") || item.Tag.StartsWith("UNIQUE_RUNE")) && item.Category != ItemCategory.RUNE)
                item.Category = ItemCategory.RUNE;
            else if ((item.Tag.StartsWith("DYE_") || item.Tag.EndsWith("_DYE")) && item.Category == ItemCategory.UNKNOWN)
                item.Category = ItemCategory.ArmorDye;
            else if (item.Tag.EndsWith("_TRAVEL_SCROLL"))
                item.Category = ItemCategory.TRAVEL_SCROLL;
            else if (item.Tag == "TRUE_WARDEN")
                item.Category = ItemCategory.COSMETIC;
            else if (item.Category == ItemCategory.UNKNOWN && (item.Name?.EndsWith(" Skin") ?? false))
                item.Category = ItemCategory.COSMETIC;
            else if (item.Tag.Contains(':') || Constants.Vanilla.Contains(item.Tag.Replace("_ITEM", "").ToLower()))
                item.Category = ItemCategory.Vanilla;
            else if (item.Tag.EndsWith("_GAUNTLET"))
                item.Category = ItemCategory.GAUNTLET;
            else if (item.Name == "Inferno Minion Fuel")
                item.Category = ItemCategory.InfernoMinionFuel;
            else if (item.Tag.StartsWith("ABIPHONE_"))
                item.Category = ItemCategory.ABIPHONE;
            else if (item.Tag.EndsWith("_FOSSIL"))
                item.Category = ItemCategory.Fossil;

            // special item cases that are not in the api
            item.Category = tag switch
            {
                "MOLDY_MUFFIN" => ItemCategory.MEMENTO,
                _ => item.Category
            };
        }

        /// <summary>
        /// Removes unsafe "name"/"alias" modifiers and clears unsafe item names, saved on its own so
        /// unrelated failures later in <see cref="FixItems"/> cannot drop the cleanup.
        /// </summary>
        internal static async Task CleanUnsafeNames(ItemDbContext context, ILogger logger)
        {
            try
            {
                await RemoveUnsafeModifiers(context, logger);
                await ClearUnsafeItemNames(context, logger);
                await context.SaveChangesAsync();
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to clean up unsafe item names");
            }
        }

        private static async Task RemoveUnsafeModifiers(ItemDbContext context, ILogger logger)
        {
            var candidates = await context.Modifiers
                .Where(m => (m.Slug == "name" || m.Slug == "alias") && m.Value != null
                    && (m.Value.Length > ItemNames.MaxLength
                        || m.Value.Contains("<") || m.Value.Contains(">")
                        || m.Value.Contains("`") || m.Value.Contains("\\")
                        || m.Value.Contains("\n") || m.Value.Contains("\r") || m.Value.Contains("\t")))
                .ToListAsync();
            var unsafeModifiers = candidates.Where(m => !ItemNames.IsSafeItemName(m.Value)).ToList();
            if (unsafeModifiers.Count == 0)
                return;
            logger.LogWarning("Removing {count} unsafe name/alias modifiers", unsafeModifiers.Count);
            context.RemoveRange(unsafeModifiers);
        }

        private static async Task ClearUnsafeItemNames(ItemDbContext context, ILogger logger)
        {
            var candidates = await context.Items
                .Where(i => i.Name != null
                    && (i.Name.Contains("<") || i.Name.Contains(">")
                        || i.Name.Contains("`") || i.Name.Contains("\\")
                        || i.Name.Contains("\n") || i.Name.Contains("\r") || i.Name.Contains("\t")))
                .ToListAsync();
            foreach (var item in candidates.Where(i => !ItemNames.IsSafeItemName(i.Name)))
            {
                logger.LogWarning("Clearing unsafe name of {tag}", item.Tag);
                item.Name = null;
            }
        }

        /// <summary>
        /// Applies the name from the hypixel items api: the (truncated) Name, the full name as "name" modifier
        /// and the alias. Does nothing and returns false when the name is unsafe, other item data is unaffected.
        /// </summary>
        internal static bool ApplyApiName(Models.Item match, string apiName)
        {
            if (NBT.IsPet(match.Tag))
                apiName = ItemNames.RemovePetLevel(apiName);
            if (!ItemNames.IsSafeItemName(apiName))
                return false;
            if (!match.Tag.StartsWith("PET_SKIN"))
            // they name pet skins without spaces different from what they are called in game so this is assigned through ah sales
                match.Name = apiName.Truncate(44);
            if (match.Name != apiName && !match.Modifiers.Where(m => m.Slug == "abr").Any())
            {
                match.Modifiers.Add(new Modifiers()
                {
                    Slug = "name",
                    Value = apiName // save full name
                });
            }
            AddAliasIfNeeded(match);
            return true;
        }

        private static void AddAliasIfNeeded(Models.Item match)
        {
            if (match.Name == null || Regex.Match(match.Name, "^[a-zA-Z0-9 ]*$").Success
                || match.Modifiers.Where(m => m.Slug == "alias").Any())
                return;
            // remove non-normal characters
            var newName = Regex.Replace(match.Name, "[^a-zA-Z0-9 ]", "").Replace("  ", " ").ToLower();
            match.Modifiers.Add(new Modifiers()
            {
                Slug = "alias",
                Value = newName
            });
        }

        private static string GetId(string skinString)
        {
            dynamic skinData = JsonConvert.DeserializeObject(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(skinString)));
            var id = ((string)skinData.textures.SKIN.url).Replace("http://textures.minecraft.net/texture/", "");
            return id;
        }

        private static async Task CopyOverItems(ItemDbContext context, HypixelContext db)
        {
            using (db)
            {
                var items = await db.Items.Include(i => i.Names).ToListAsync();
                foreach (var dbItem in items)
                {
                    //dbItem.Names = dbItem.Names.Where(n => n.Name != null).ToList();
                    try
                    {
                        var names = dbItem.Names.Select(i => new Modifiers()
                        {
                            FoundCount = i.OccuredTimes,
                            Slug = "name",
                            Type = Modifiers.DataType.STRING,
                            Value = ItemReferences.RemoveReforgesAndLevel(i.Name)
                        }).Where(m => ItemNames.IsSafeItemName(m.Value)).ToHashSet();
                        var name = dbItem.Name;
                        if (names.Count() > 0)
                            name = dbItem.Names.MaxBy(i => i.OccuredTimes).Name;
                        name = ItemNames.SafeNameOrNull(name);
                        var item = new Models.Item()
                        {
                            Id = dbItem.Id,
                            Tag = dbItem.Tag,
                            Tier = dbItem.Tier,
                            IconUrl = dbItem.IconUrl,
                            Flags = dbItem.IsBazaar ? ItemFlags.BAZAAR : ItemFlags.AUCTION,
                            Descriptions = new System.Collections.Generic.HashSet<Description>(){new Description(){
                                Text = dbItem.Description
                            }},
                            Modifiers = names,
                            Name = name
                        };
                        context.Add(item);
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(JsonConvert.SerializeObject(dbItem, Formatting.Indented));
                        throw new Exception("failed to copy over item", e);
                    }

                }
                await context.SaveChangesAsync();
            }
        }

        internal static async Task RepairPetNames(ItemDbContext context)
        {
            var candidates = await context.Items.Where(i => i.Tag.StartsWith("PET_")
                    && (i.Name == null || i.Name.StartsWith("[Lvl ")))
                .Select(i => new
                {
                    Item = i,
                    Observed = i.Modifiers.Where(m => m.Slug == "name")
                        .AsQueryable().Where(ItemNames.ModifierValueLooksSafe)
                        .OrderByDescending(m => m.FoundCount).ThenBy(m => m.Id).Select(m => m.Value).FirstOrDefault()
                }).ToListAsync();
            foreach (var row in candidates)
            {
                if (!NBT.IsPet(row.Item.Tag))
                    continue;
                var name = ItemNames.RemovePetLevel(row.Item.Name ?? row.Observed);
                if (ItemNames.IsSafeItemColumnName(name))
                    row.Item.Name = name;
            }
            await context.SaveChangesAsync();
        }

        /// <summary>
        /// Replaces stored menu labels and decoder sentinels ("FIRE SALE!", "EXCLUSIVE ITEM") with the most
        /// often observed auction name, or clears them when there is none, so they count as a missing name.
        /// Runs before categories are assigned, which depend on the name (" Skin" suffix).
        /// </summary>
        internal static async Task RepairPlaceholderNames(ItemDbContext context, ILogger logger)
        {
            try
            {
                await ReplacePlaceholderNames(context, logger);
            }
            catch (Exception e)
            {
                logger.LogError(e, "repairing placeholder names");
            }
        }

        private static async Task ReplacePlaceholderNames(ItemDbContext context, ILogger logger)
        {
            var candidates = await context.Items
                .Where(i => i.Name != null && Regex.IsMatch(i.Name, ItemNames.PlaceholderNamePattern))
                .Select(i => new
                {
                    Item = i,
                    Observed = i.Modifiers.Where(m => m.Slug == "name")
                        .AsQueryable().Where(ItemNames.ModifierValueLooksSafe)
                        .Select(m => new ObservedName(m.Value, m.FoundCount)).ToList()
                }).ToListAsync();
            foreach (var row in candidates)
            {
                var placeholder = row.Item.Name;
                row.Item.Name = MostCommonCleanName(row.Item.Tag, placeholder, row.Observed);
                logger.LogInformation("Replaced placeholder name {placeholder} of {tag} with {name}", placeholder, row.Item.Tag, row.Item.Name);
            }
            await context.SaveChangesAsync();
        }

        private record ObservedName(string Value, int Count);

        /// <summary>
        /// The most often observed name once color codes (and pet levels) are removed, so "§4X" and "X" count
        /// as one name, or null when no observed name may replace the placeholder.
        /// </summary>
        private static string MostCommonCleanName(string tag, string placeholder, IEnumerable<ObservedName> observed)
        {
            var name = observed
                .Select(o => (Name: CleanObservedName(tag, o.Value), o.Count))
                .Where(o => ItemNames.ShouldReplaceName(placeholder, tag, o.Name))
                .GroupBy(o => o.Name)
                .OrderByDescending(g => g.Sum(o => (long)o.Count)).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key).FirstOrDefault();
            return name;
        }

        private static string CleanObservedName(string tag, string value)
        {
            var name = ItemNames.RemoveColorCodes(value);
            return NBT.IsPet(tag) ? ItemNames.RemovePetLevel(name) : name;
        }

        /// <summary>
        /// Clears differences between old and new db
        /// some tags were set to 0 for an unkown reason
        /// </summary>
        /// <param name="context"></param>
        /// <returns></returns>
        private static async Task FixItems(ItemDbContext context, ILogger logger)
        {
            Console.WriteLine("fixing items");
            await CleanUnsafeNames(context, logger);
            await RepairPetNames(context);
            await RepairPlaceholderNames(context, logger);
            using (var db = new HypixelContext())
            {
                //var items = await db.Items.ToListAsync();
                var newItems = await context.Items.ToListAsync();
                AddMissingLootingBooks(context, newItems);

                // remove any nulls
                foreach (var item in await context.Items
                            .Include(i => i.Modifiers).Include(i => i.Descriptions).AsSplitQuery()
                            .Where(i => i.Tag == null && i.Id > 3213).ToListAsync())
                {
                    try
                    {

                        context.Remove(item);
                        var deleteCount = await context.SaveChangesAsync();
                        Console.WriteLine($"Deleted {item.Tag} {deleteCount}");
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine("Could not delete " + item.Tag);
                        throw e;
                    }
                }

                var englishRegex = new System.Text.RegularExpressions.Regex("^[a-zA-Z0-9 ]*$");
                foreach (var item in newItems)
                {
                    var previousCategory = item.Category;
                    AssignCategory(item);
                    if (previousCategory != item.Category)
                        context.Update(item);
                    if (item.Tag.StartsWith("SHARD_"))
                    {
                        var newName = GetShardName(item.Tag);

                        // only update when the name actually differs to avoid unnecessary writes
                        if (item.Name != newName)
                        {
                            item.Name = newName;
                            context.Update(item);
                            Console.WriteLine($"fixed shard name for {item.Tag} {item.Name}");
                        }
                    }
                    if (item.Tag.StartsWith("ENCHANTMENT_"))
                    {
                        var enchantmentName = GetEnchantmentName(item.Tag);
                        if (enchantmentName != null)
                        {
                            var newName = enchantmentName.ToLower() + " enchant";
                            if (item.Name != newName)
                            {
                                item.Name = newName;
                                context.Update(item);
                            }
                        }
                    }
                    if (item.Tag.StartsWith("PET_SKIN") && !(item.Name?.Contains("Skin") ?? false))
                    {
                        var name = await context.Modifiers.Where(i => i.Slug == "name" && i.Value != null && i.Value.Contains("Skin") && i.ItemId == item.Id)
                            .Where(ItemNames.ModifierValueLooksSafe)
                            .OrderByDescending(i => i.FoundCount)
                            .Select(i => i.Value).FirstOrDefaultAsync();
                        if (ItemNames.IsSafeItemColumnName(name))
                        {
                            item.Name = name;
                            item.NpcBuyPrice = 0;
                            context.Update(item);
                            await context.SaveChangesAsync();
                            Console.WriteLine($"fixed pet skin name for {item.Tag} {item.Name}");
                        }
                    }
                }
                try
                {

                    var newItemsUpdated = await context.SaveChangesAsync();
                    Console.WriteLine($"Info: Updated {newItemsUpdated} items from item db");
                }
                catch (System.Exception e)
                {
                    Console.WriteLine("Could not update items " + e);
                }

/*
                foreach (var dbItem in items)
                {
                    //dbItem.Names = dbItem.Names.Where(n => n.Name != null).ToList();
                    try
                    {
                        var newItem = newItems.Where(n => n.Id == dbItem.Id).First();
                        if (newItem.Tag != null)
                            continue; // nothing to fix
                        // remove all dupplicates
                        foreach (var item in newItems.Where(i => i.Tag == dbItem.Tag && i.Id > 3213))
                        {
                            var toRemove = await context.Items
                            .Include(i => i.Modifiers).Include(i => i.Descriptions).AsSplitQuery()
                            .Where(i => i.Id == item.Id).FirstAsync();
                            context.Remove(toRemove);
                        }
                        // assign tag back
                        newItem.Tag = dbItem.Tag;
                        context.Update(newItem);

                        var count = await context.SaveChangesAsync();
                        Console.WriteLine("updated entries " + count);
                    }
                    catch (Exception)
                    {
                        Console.WriteLine("Could not migrate" + JsonConvert.SerializeObject(dbItem, Formatting.Indented));
                        throw;
                    }
                }*/

                try
                {
                    var toRename = await context.Items
                        .Where(i => i.Tag == "SHARD_SEA_ARCHER" || EF.Functions.Like(i.Tag, "ESSENCE_%")).ToListAsync();
                    foreach (var item in toRename)
                    {
                        if (item.Tag == "SHARD_SEA_ARCHER")
                            item.Name = "Bogged Shard";

                        if (item.Tag.StartsWith("ESSENCE_") && item.Name.StartsWith("ESSENCE_"))
                        {
                            // essence names are not set correctly
                            item.Name = ItemDetails.TagToName(item.Tag.Substring(8).Replace('_', ' ').ToLower()) + " Essence";
                            context.Update(item);
                            Console.WriteLine($"fixed essence name for {item.Tag} {item.Name}");
                        }
                        context.Update(item);
                    }
                    var count = await context.SaveChangesAsync();
                    Console.WriteLine("renamed " + count + " items from hypixel");
                }
                catch (Exception e)
                {
                    Console.WriteLine("Could not rename shard " + e);
                }
            }
        }

        // The Bazaar feed only supplies VI and VII. Keep the old tags for historical lookups.
        internal static void AddMissingLootingBooks(ItemDbContext context, IEnumerable<Models.Item> items)
        {
            for (var level = 1; level <= Constants.MaxEnchantmentTableLevel[Enchantment.EnchantmentType.looting_new]; level++)
            {
                var tag = $"ENCHANTMENT_LOOTING_NEW_{level}";
                if (!items.Any(i => i.Tag == tag))
                    context.Items.Add(new Models.Item { Tag = tag, Name = $"looting {level} enchant", MinecraftType = "ENCHANTED_BOOK" });
            }
        }

        internal static string GetShardName(string itemTag)
        {
            var tag = itemTag.Substring(6);
            var mappedName = Constants.ShardNames.FirstOrDefault(s => s.Value == tag).Key;
            var baseName = mappedName ?? ItemDetails.TagToName(tag.Replace('_', ' ').ToLower());
            return baseName + " Shard";
        }

        internal static string GetEnchantmentName(string itemTag, bool romanLevel = false)
        {
            var match = Regex.Match(itemTag, @"^ENCHANTMENT_(.+)_(\d+)$");
            if (!match.Success)
                return null;
            var level = int.Parse(match.Groups[2].Value);
            return NBT.GetEnchantmentDisplayName(match.Groups[1].Value) + " "
                + (romanLevel ? Roman.To(level) : level);
        }
    }
