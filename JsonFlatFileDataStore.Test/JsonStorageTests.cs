using Newtonsoft.Json.Linq;

namespace JsonFlatFileDataStore.Test;

public class JsonStorageTests
{
    // Simulates a browser local storage style adapter: one named slot holding the
    // whole JSON document as a string.
    private class DictionaryStorage : IJsonStorage
    {
        private readonly Dictionary<string, string> _slots = new Dictionary<string, string>();
        private readonly string _key;

        public DictionaryStorage(string key)
        {
            _key = key;
        }

        public string Read() => _slots.TryGetValue(_key, out var value) ? value : null;

        public bool Write(string json)
        {
            _slots[_key] = json;
            return true;
        }

        public string StoredValue => _slots.TryGetValue(_key, out var value) ? value : null;
    }

    private class UnwritableStorage : IJsonStorage
    {
        public string Read() => "{}";

        public bool Write(string json) => false;
    }

    private class ThrowingStorage : IJsonStorage
    {
        public string Read() => "{}";

        public bool Write(string json) => throw new InvalidOperationException("storage full");
    }

    [Fact]
    public void Constructor_NullStorage_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new DataStore((IJsonStorage)null));
    }

    [Fact]
    public void InMemoryStorage_Empty_InitializesEmptyDocument()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage);

        Assert.Equal("{}", storage.Read());
        Assert.Empty(store.GetKeys());
    }

    [Fact]
    public async Task TypedCollection_InsertQueryUpdateDelete_PersistsToStorage()
    {
        var storage = new InMemoryJsonStorage();

        using (var store = new DataStore(storage))
        {
            var collection = store.GetCollection<User>();

            Assert.True(collection.InsertOne(new User { Id = 1, Name = "Phil", Age = 40 }));
            Assert.True(await collection.InsertOneAsync(new User { Id = 2, Name = "Larry", Age = 37 }));

            Assert.Equal(2, collection.Count);
            Assert.Equal("Phil", collection.AsQueryable().Single(e => e.Name == "Phil").Name);

            Assert.True(collection.UpdateOne(e => e.Id == 1, new { Name = "Phillip" }));
            Assert.Equal("Phillip", collection.AsQueryable().Single(e => e.Id == 1).Name);

            Assert.True(await collection.DeleteOneAsync(e => e.Id == 2));
            Assert.Equal(1, collection.Count);
        }

        // A new store over the same storage (e.g. after a page reload in Blazor)
        // sees the data written by the previous store.
        using var reopened = new DataStore(storage);
        var reopenedCollection = reopened.GetCollection<User>();

        Assert.Equal(1, reopenedCollection.Count);
        Assert.Equal("Phillip", reopenedCollection.AsQueryable().First().Name);
    }

    [Fact]
    public async Task DynamicCollection_AndSingleItems_WorkWithStorage()
    {
        var storage = new DictionaryStorage("datastore");

        using var store = new DataStore(storage);

        var collection = store.GetCollection("user");
        Assert.True(await collection.InsertOneAsync(new { id = 1, name = "Phil", age = 40 }));
        Assert.True(collection.InsertOne(new { id = 2, name = "Larry", age = 37 }));

        Assert.Equal("Phil", collection.AsQueryable().Single(e => e.name == "Phil").name);

        Assert.True(await store.InsertItemAsync("counter", 1));
        Assert.Equal(1, store.GetItem<int>("counter"));
        Assert.True(store.ReplaceItem("counter", 2));
        Assert.Equal(2, store.GetItem<int>("counter"));
        Assert.True(store.DeleteItem("counter"));

        var stored = JObject.Parse(storage.StoredValue);
        Assert.NotNull(stored["user"]);
        Assert.Equal(2, stored["user"].Count());
    }

    [Fact]
    public void Reload_PicksUpExternalStorageChange()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage);
        store.GetCollection("user").InsertOne(new { id = 1, name = "Phil" });

        // Simulate another tab (or another store instance) writing to the storage.
        storage.Write("{ \"user\": [ { \"id\": 2, \"name\": \"Raymond\" } ] }");
        store.Reload();

        var collection = store.GetCollection("user");
        Assert.Equal(1, collection.Count);
        Assert.Equal("Raymond", collection.AsQueryable().First().name);
    }

    [Fact]
    public void ReloadBeforeGetCollection_PicksUpExternalStorageChange()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage, reloadBeforeGetCollection: true);
        store.GetCollection("user").InsertOne(new { id = 1, name = "Phil" });

        storage.Write("{ \"user\": [ { \"id\": 2, \"name\": \"Raymond\" } ] }");

        var collection = store.GetCollection("user");
        Assert.Equal("Raymond", collection.AsQueryable().First().name);
    }

    [Fact]
    public void UpdateAll_WritesToStorage()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage);
        store.UpdateAll("{ 'tasks': [ { 'id': 0, 'task': 'Commit'} ] }");

        Assert.Contains("Commit", storage.Read());

        using var reopened = new DataStore(storage);
        Assert.Equal(1, reopened.GetCollection("tasks").Count);
    }

    [Fact]
    public void FailingWrite_CommitReturnsFalse()
    {
        using var store = new DataStore(new UnwritableStorage());

        var collection = store.GetCollection<User>();
        Assert.False(collection.InsertOne(new User { Id = 1, Name = "Phil" }));
    }

    [Fact]
    public void ThrowingWrite_CommitReturnsFalse()
    {
        using var store = new DataStore(new ThrowingStorage());

        var collection = store.GetCollection<User>();
        Assert.False(collection.InsertOne(new User { Id = 1, Name = "Phil" }));
    }

    [Fact]
    public void Encryption_StoredTextIsEncryptedAndReadableWithSameKey()
    {
        var storage = new InMemoryJsonStorage();

        using (var store = new DataStore(storage, encryptionKey: "secret"))
        {
            store.GetCollection<User>().InsertOne(new User { Id = 1, Name = "Phil", Age = 40 });
        }

        Assert.DoesNotContain("Phil", storage.Read());

        using var reopened = new DataStore(storage, encryptionKey: "secret");
        Assert.Equal("Phil", reopened.GetCollection<User>().AsQueryable().First().Name);
    }

    [Fact]
    public void InMemoryStorage_InitialJson_IsUsedAsDocument()
    {
        var storage = new InMemoryJsonStorage("{ \"user\": [ { \"id\": 1, \"name\": \"Phil\" } ] }");

        using var store = new DataStore(storage);

        Assert.Equal("Phil", store.GetCollection("user").AsQueryable().First().name);
    }

    [Fact]
    public async Task NestedInlineCommit_ThrowsInvalidOperationException()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage);
        var users = store.GetCollection<User>();
        Assert.True(users.InsertOne(new User { Id = 1, Name = "Phil", Age = 40 }));

        // UpdateOneAsync runs the predicate twice on the local collection before calling _commit;
        // trigger the nested write on the third call, which runs inside CommitInline.
        var predicateCalls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.UpdateOneAsync(
                e =>
                {
                    predicateCalls++;
                    if (predicateCalls == 3)
                        store.InsertItemAsync("nested", 1).GetAwaiter().GetResult();
                    return e.Id == 1;
                },
                new User { Id = 1, Name = "Phillip", Age = 41 }));

        Assert.Equal("Phil", users.AsQueryable().Single(e => e.Id == 1).Name);
        Assert.Equal("Phil", store.GetCollection<User>().AsQueryable().Single(e => e.Id == 1).Name);
        Assert.Throws<KeyNotFoundException>(() => store.GetItem<int>("nested"));

        var stored = JObject.Parse(storage.Read());
        Assert.Equal("Phil", stored["user"][0].Value<string>("name"));
        Assert.Null(stored["nested"]);

        // A later ordinary commit must still succeed after the rejected nested commit.
        Assert.True(store.InsertItem("after", 2));
        Assert.Equal(2, store.GetItem<int>("after"));
    }

    [Fact]
    public void NestedInlineCommit_SyncApi_WrapsInvalidOperationException()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage);
        var users = store.GetCollection<User>();
        Assert.True(users.InsertOne(new User { Id = 1, Name = "Phil", Age = 40 }));

        var predicateCalls = 0;

        var ex = Assert.Throws<AggregateException>(() =>
            users.UpdateOne(
                e =>
                {
                    predicateCalls++;
                    if (predicateCalls == 3)
                        store.InsertItem("nested", 1);
                    return e.Id == 1;
                },
                new User { Id = 1, Name = "Phillip", Age = 41 }));

        Assert.IsType<InvalidOperationException>(ex.Flatten().InnerException);
        Assert.Equal("Phil", users.AsQueryable().Single(e => e.Id == 1).Name);
        Assert.Throws<KeyNotFoundException>(() => store.GetItem<int>("nested"));

        Assert.True(store.InsertItem("after", 2));
        Assert.Equal(2, store.GetItem<int>("after"));
    }
}
