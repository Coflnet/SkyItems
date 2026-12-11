using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Items.Models;
using Item = Coflnet.Sky.Items.Models.Hypixel.Item;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Items.Services;

public class SkyItemIconSyncTests
{
    [Test]
    public async Task DownloadsPackOnlyWhenHashOrModelMappingsChangeAndRetriesFailures()
    {
        using var upstream = new PackServer();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<ItemDbContext>().UseSqlite(connection).Options;
        using var services = new ServiceCollection()
            .AddScoped<ItemDbContext>(_ => new BaseBackgroundServiceTests.SqliteCompatibleItemDbContext(options))
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ItemDbContext>();
        db.Database.EnsureCreated();
        db.Items.AddRange(new Models.Item { Tag = "FIRST" }, new Models.Item { Tag = "SOGGY_SKULL" });
        await db.SaveChangesAsync();

        var sync = new SkyItemIconSync(upstream, services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<SkyItemIconSync>.Instance);
        const string model = "hypixel_skyblock:test";
        Item[] items = [new() { Id = "FIRST", ItemModel = model }, new() { Id = "BROKEN", ItemModel = "hypixel_skyblock:missing" }];
        await sync.SyncAsync(items, default);
        await sync.SyncAsync(items, default);
        await sync.SyncAsync([.. items], default);
        Assert.That(upstream.Downloads, Is.EqualTo(1));

        Item[] updated = [.. items, new() { Id = "SOGGY_SKULL", ItemModel = model }];
        await sync.SyncAsync(updated, default);
        Assert.That(upstream.Downloads, Is.EqualTo(2));
        Assert.That(upstream.Uploads, Is.EquivalentTo(new[] { "FIRST", "SOGGY_SKULL" }));
        Assert.That((await db.Items.AsNoTracking().SingleAsync(i => i.Tag == "SOGGY_SKULL")).IconUrl,
            Is.EqualTo("https://static.coflnet.com/sky/icons/SOGGY_SKULL"));

        upstream.Publish("revision two");
        upstream.FailNextDownload = true;
        Assert.ThrowsAsync<HttpRequestException>(() => sync.SyncAsync(updated, default));
        await sync.SyncAsync(updated, default);
        await sync.SyncAsync(updated, default);
        Assert.That(upstream.Downloads, Is.EqualTo(4));
        Assert.That(upstream.Uploads, Is.EquivalentTo(new[] { "FIRST", "FIRST", "SOGGY_SKULL", "SOGGY_SKULL" }));
    }

    private sealed class PackServer : HttpMessageHandler, IHttpClientFactory
    {
        private byte[] pack;
        public ConcurrentBag<string> Uploads { get; } = new();
        public int Downloads { get; private set; }
        public bool FailNextDownload { get; set; }
        public PackServer() => Publish("revision one");

        public void Publish(string revision)
        {
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.Comment = revision;
                using (var item = new StreamWriter(archive.CreateEntry("assets/hypixel_skyblock/items/test.json").Open()))
                    item.Write("""{"model":{"model":"hypixel_skyblock:item/test"}}""");
                using (var model = new StreamWriter(archive.CreateEntry("assets/hypixel_skyblock/models/item/test.json").Open()))
                    model.Write("""{"textures":{"layer0":"hypixel_skyblock:item/test"}}""");
                using var texture = archive.CreateEntry("assets/hypixel_skyblock/textures/item/test.png").Open();
                texture.Write(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAQAAAAAYLlVAAAAOUlEQVR42u3OIQEAAAACIP1/2hkWWEBzVgEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAYF3YDicAEE8VTiYAAAAAElFTkSuQmCC"));
            }
            pack = stream.ToArray();
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri.AbsolutePath == "/v2/resources/packs")
            {
                var version = new { packFormat = 1, hash = Convert.ToHexStringLower(SHA1.HashData(pack)), url = "https://pack.test/latest" };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { packs = new[] { new { id = "SkyBlock", versions = new[] { version } } } })
                });
            }

            if (request.Method == HttpMethod.Put)
            {
                Uploads.Add(request.RequestUri.Segments.Last());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            Downloads++;
            var status = FailNextDownload ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            FailNextDownload = false;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(pack) });
        }
    }
}
