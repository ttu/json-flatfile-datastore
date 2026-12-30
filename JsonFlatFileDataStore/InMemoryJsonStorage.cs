namespace JsonFlatFileDataStore;

/// <summary>
/// <see cref="IJsonStorage"/> that keeps the JSON document in memory.
/// </summary>
/// <remarks>
/// Data is lost when the instance is discarded, so this is mainly useful for
/// tests, ephemeral data, and as a starting point for custom storages such as
/// a browser local storage adapter. Sharing one instance between two data
/// stores makes the second store see the first store's writes after a reload.
/// </remarks>
public class InMemoryJsonStorage : IJsonStorage
{
    private readonly object _lock = new object();
    private string _json;

    public InMemoryJsonStorage(string initialJson = null)
    {
        _json = initialJson;
    }

    public string Read()
    {
        lock (_lock)
        {
            return _json;
        }
    }

    public bool Write(string json)
    {
        lock (_lock)
        {
            _json = json;
        }

        return true;
    }
}
