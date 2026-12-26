using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Items.Models;
using fNbt.Tags;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Items.Services;

public class ItemServiceTests
{
    [Test]
    public async Task StoresHeldNecromancerSouls()
    {
        using var context = CreateSqliteContext();
        var soul = new NbtCompound { new NbtString("mob_id", "MASTER_CRYPT_TANK_ZOMBIE_60") };
        var nbt = new NbtData { data = NBT.Bytes(new NbtCompound("") { new NbtList("necromancer_souls", new[] { soul }) }) };
        var auction = new SaveAuction { Tag = "NECROMANCER_SWORD", ItemName = "Necromancer Sword", NbtData = nbt, Enchantments = [], Context = new() { ["lore"] = "" } };

        await new ItemService(context, NullLogger<ItemService>.Instance, new()).AddItemDetailsForAuctions([auction]);

        Assert.That(context.Modifiers.Count(m => m.Slug == "necromancer_souls" && m.Value == "MASTER_CRYPT_TANK_ZOMBIE_60"), Is.EqualTo(1));
    }

    [Test]
    public async Task TrimsNumericModifiersNextToExistsMarker()
    {
        using var context = CreateSqliteContext();
        var values = Enumerable.Range(1, 160).Select(i => new Modifiers { Slug = "candyUsed", Value = i.ToString(), FoundCount = i });
        context.Items.Add(new Models.Item { Tag = "PET_BLACK_CAT", Modifiers = [.. values, new() { Slug = "candyUsed", Value = "exists", FoundCount = 1 }] });
        context.SaveChanges();
        var storage = new ItemMetaStorage();
        storage.ToTrimTags.Enqueue("PET_BLACK_CAT");

        await new ItemService(context, NullLogger<ItemService>.Instance, storage).TrimModifiers();

        Assert.That(context.Modifiers.Count(), Is.EqualTo(156));
        Assert.That(context.Modifiers.Count(m => m.Value == "exists"), Is.EqualTo(1));
    }

    private static ItemDbContext CreateSqliteContext()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var context = new BaseBackgroundServiceTests.SqliteCompatibleItemDbContext(new DbContextOptionsBuilder<ItemDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();
        return context;
    }
}
