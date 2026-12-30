using Newtonsoft.Json.Linq;

namespace JsonFlatFileDataStore.Test;

// Regression tests for the CodeRabbit review findings on the storage-backed
// (inline commit) path.
public class JsonStorageReviewFixTests
{
    private class ControllableStorage : IJsonStorage
    {
        public ControllableStorage(string initialValue)
        {
            Value = initialValue;
        }

        public string Value { get; set; }
        public bool FailWrites { get; set; }
        public bool ThrowOnWrite { get; set; }

        public string Read() => Value;

        public bool Write(string json)
        {
            if (ThrowOnWrite)
                throw new InvalidOperationException("storage full");

            if (FailWrites)
                return false;

            Value = json;
            return true;
        }
    }

    [Fact]
    public void InsertItem_PreservesFieldChangedExternallyInStorage()
    {
        var storage = new InMemoryJsonStorage("{}");

        using var store = new DataStore(storage);

        // The storage changes outside the store after it was created.
        storage.Write("{\"external\":1}");

        Assert.True(store.InsertItem("local", 2));

        var stored = JObject.Parse(storage.Read());
        Assert.Equal(1, stored.Value<int>("external"));
        Assert.Equal(2, stored.Value<int>("local"));
        Assert.Equal(1, store.GetItem<int>("external"));
    }

    [Fact]
    public void FailedItemWrite_DoesNotPublishRejectedValueToCache()
    {
        var storage = new ControllableStorage("{}") { FailWrites = true };

        using var store = new DataStore(storage);

        Assert.False(store.InsertItem("a", 1));
        Assert.Throws<KeyNotFoundException>(() => store.GetItem<int>("a"));

        storage.FailWrites = false;

        Assert.True(store.InsertItem("b", 2));

        // The rejected "a" must not be persisted by the later successful write.
        var stored = JObject.Parse(storage.Value);
        Assert.Null(stored["a"]);
        Assert.Equal(2, stored.Value<int>("b"));
        Assert.Throws<KeyNotFoundException>(() => store.GetItem<int>("a"));
    }

    [Fact]
    public async Task NestedInlineCommit_FromPredicate_FaultsWithInvalidOperationException()
    {
        var storage = new InMemoryJsonStorage();

        using var store = new DataStore(storage);
        var collection = store.GetCollection<User>();
        Assert.True(collection.InsertOne(new User { Id = 1, Name = "Phil" }));

        var predicateCalls = 0;
        Task<bool> nestedTask = null;

        bool Predicate(User e)
        {
            predicateCalls++;
            if (predicateCalls == 3)
                nestedTask = store.InsertItemAsync("audit", 1);
            return e.Id == 1;
        }

        Assert.True(collection.UpdateOne(Predicate, new { Name = "Phillip" }));

        Assert.NotNull(nestedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => nestedTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Throws<KeyNotFoundException>(() => store.GetItem<int>("audit"));
        Assert.Equal("Phillip", collection.AsQueryable().First().Name);

        var stored = JObject.Parse(storage.Read());
        Assert.Null(stored["audit"]);

        Assert.True(store.InsertItem("after", 2));
        Assert.Equal(2, store.GetItem<int>("after"));
    }

    [Fact]
    public void UpdateAll_FailedWrite_DoesNotPublishRejectedValueToCache()
    {
        var storage = new ControllableStorage("{\"existing\":1}") { FailWrites = true };

        using var store = new DataStore(storage);

        store.UpdateAll("{\"rejected\":2}");

        Assert.Equal(1, store.GetItem<int>("existing"));
        Assert.Throws<KeyNotFoundException>(() => store.GetItem<int>("rejected"));
        Assert.Null(JObject.Parse(storage.Value)["rejected"]);
    }

    [Fact]
    public void FailedCollectionWrite_RestoresExistingCollectionHandle()
    {
        var storage = new ControllableStorage("{}");

        using var store = new DataStore(storage);
        var users = store.GetCollection<User>();
        Assert.True(users.InsertOne(new User { Id = 1, Name = "Phil" }));

        storage.FailWrites = true;

        Assert.False(users.InsertOne(new User { Id = 2, Name = "Unsaved" }));
        Assert.Single(users.AsQueryable());
        Assert.Equal("Phil", users.AsQueryable().Single().Name);
    }

    [Fact]
    public async Task InitializationWriteFailure_DuringCommit_ReturnsFalseInsteadOfThrowing()
    {
        var storage = new ControllableStorage("{}");

        using var store = new DataStore(storage);

        // The stored value is removed and the initialization write now fails.
        storage.Value = null;
        storage.ThrowOnWrite = true;

        Assert.False(await store.GetCollection<User>().InsertOneAsync(new User { Id = 1, Name = "Phil" }));

        storage.ThrowOnWrite = false;
        storage.FailWrites = true;

        Assert.False(await store.InsertItemAsync("local", 2));
    }

    [Fact]
    public void InitializationWriteFailure_AtConstruction_Throws()
    {
        var failingStorage = new ControllableStorage(null) { FailWrites = true };
        Assert.Throws<InvalidOperationException>(() => new DataStore(failingStorage));

        var throwingStorage = new ControllableStorage(null) { ThrowOnWrite = true };
        Assert.Throws<InvalidOperationException>(() => new DataStore(throwingStorage));
    }
}
