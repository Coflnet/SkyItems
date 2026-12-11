using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Items.Models;
using Coflnet.Sky.Items.Models.Hypixel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Items.Services;

public sealed class SkyItemIconSync
{
    private const string PacksUrl = "https://api.hypixel.net/v2/resources/packs";
    private readonly IHttpClientFactory httpClientFactory;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IConfiguration configuration;
    private readonly ILogger<SkyItemIconSync> logger;
    private Dictionary<string, string> syncedMappings = new(StringComparer.Ordinal);
    private string syncedPackHash;
    private IReadOnlyCollection<Models.Hypixel.Item> syncedItems;

    public SkyItemIconSync(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<SkyItemIconSync> logger)
    {
        this.httpClientFactory = httpClientFactory;
        this.scopeFactory = scopeFactory;
        this.configuration = configuration;
        this.logger = logger;
    }

    public async Task SyncAsync(IReadOnlyCollection<Models.Hypixel.Item> apiItems, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient();
        var packs = await client.GetFromJsonAsync<ResourcePacksResponse>(PacksUrl, cancellationToken);
        var pack = packs?.Packs
            .FirstOrDefault(candidate => string.Equals(candidate.Id, "SkyBlock", StringComparison.OrdinalIgnoreCase))
            ?.Versions.MaxBy(version => version.PackFormat)
            ?? throw new InvalidDataException("Hypixel returned no SkyBlock resource pack.");
        if (apiItems == syncedItems && pack.Hash == syncedPackHash)
            return;

        var mappings = apiItems
            .Where(item => item.ItemModel?.StartsWith("hypixel_skyblock:", StringComparison.Ordinal) == true)
            .ToDictionary(item => item.Id, item => item.ItemModel, StringComparer.Ordinal);
        if (mappings.Count == 0)
        {
            logger.LogWarning("Hypixel returned no custom item model mappings");
            return;
        }

        var changed = pack.Hash == syncedPackHash
            ? mappings.Where(pair => syncedMappings.GetValueOrDefault(pair.Key) != pair.Value).ToDictionary()
            : mappings;
        if (changed.Count > 0)
            await PublishIcons(client, pack, changed, cancellationToken);

        syncedPackHash = pack.Hash;
        syncedMappings = mappings;
        syncedItems = apiItems;
    }

    private async Task PublishIcons(HttpClient client, ResourcePackVersion pack,
        Dictionary<string, string> mappings, CancellationToken cancellationToken)
    {
        var packBytes = await client.GetByteArrayAsync(pack.Url, cancellationToken);
        var actualHash = Convert.ToHexString(SHA1.HashData(packBytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, pack.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Resource-pack SHA-1 mismatch: expected {pack.Hash}, got {actualHash}.");

        var renderedModels = new Dictionary<string, (byte[] Image, bool Animated)>(StringComparer.Ordinal);
        using (var archive = new ZipArchive(new MemoryStream(packBytes, writable: false), ZipArchiveMode.Read))
        {
            var extractor = new ResourcePackIconExtractor(archive);
            foreach (var model in mappings.Values.Distinct(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    renderedModels[model] = extractor.ExtractIcon(model);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException
                    or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    logger.LogWarning(e, "Skipping unusable item model {Model} from pack {Hash}", model, pack.Hash);
                }
            }
        }

        var failures = new ConcurrentBag<string>();
        var completed = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var uploadBase = configuration["STATIC_S3_URL"]?.TrimEnd('/')
            ?? "http://static-s3.s3:8000";
        var concurrency = Math.Max(1, configuration.GetValue("ICON_SYNC_CONCURRENCY", 8));

        await Parallel.ForEachAsync(mappings, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = concurrency
        }, async (mapping, token) =>
        {
            if (!renderedModels.TryGetValue(mapping.Value, out var rendered) || rendered.Image == null)
                return;
            try
            {
                var (icon, animated) = rendered;
                using var content = new ByteArrayContent(icon);
                content.Headers.ContentType = new(animated ? "image/gif" : "image/png");
                var key = $"sky/icons/{Uri.EscapeDataString(mapping.Key)}";
                if (animated)
                    key += $"-{Convert.ToHexStringLower(SHA256.HashData(icon))}.gif";
                using var response = await client.PutAsync($"{uploadBase}/objects/{key}", content, token);
                response.EnsureSuccessStatusCode();
                completed[mapping.Key] = key;
            }
            catch (Exception exception)
            {
                failures.Add(mapping.Key);
                logger.LogError(exception, "Uploading resource-pack icon for {Tag}", mapping.Key);
            }
        });

        await UpdateIconUrls(completed, cancellationToken);
        if (!failures.IsEmpty)
            throw new InvalidOperationException($"Failed to upload {failures.Count} resource-pack icons.");

        logger.LogInformation("Synchronized {Count} Hypixel resource-pack icons from pack {Hash}", completed.Count, pack.Hash);
    }

    private async Task UpdateIconUrls(IReadOnlyDictionary<string, string> completed, CancellationToken cancellationToken)
    {
        var iconBase = configuration["STATIC_ICON_BASE_URL"]?.TrimEnd('/')
            ?? "https://static.coflnet.com";
        foreach (var batch in MoreLinq.Extensions.BatchExtension.Batch(completed.Keys, 100))
        {
            var tags = batch.ToList();
            using var scope = scopeFactory.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<ItemDbContext>();
            var items = await context.Items.Where(item => tags.Contains(item.Tag)).ToListAsync(cancellationToken);
            foreach (var item in items)
                item.IconUrl = $"{iconBase}/{completed[item.Tag]}";
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
