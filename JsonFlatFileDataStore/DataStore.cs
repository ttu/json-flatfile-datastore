using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace JsonFlatFileDataStore;

public class DataStore : IDataStore
{
    private readonly string _filePath;
    private readonly IJsonStorage _storage;
    private readonly bool _useBackgroundCommitThread;
    private readonly object _inlineCommitLock = new object();

    // Stack (one entry per in-progress inline commit on the current thread, guarded by
    // _inlineCommitLock) recording whether a nested commit completed during that commit.
    // Entries are only touched while holding _inlineCommitLock; the Monitor is reentrant,
    // so a nested commit on the same thread pushes another entry instead of blocking.
    private readonly List<bool> _inlineCommitNestedWriteStack = new List<bool>();
    private readonly string _keyProperty;
    private readonly bool _reloadBeforeGetCollection;
    private readonly Func<JObject, string> _toJsonFunc;
    private readonly Func<string, string> _convertPathToCorrectCamelCase;
    private readonly BlockingCollection<CommitAction> _updates = new BlockingCollection<CommitAction>();
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly ExpandoObjectConverter _converter = new ExpandoObjectConverter();

    private readonly JsonSerializerSettings _serializerSettings = new JsonSerializerSettings()
    { ContractResolver = new CamelCasePropertyNamesContractResolver() };

    private readonly Func<string, string> _encryptJson;
    private readonly Func<string, string> _decryptJson;

    private JObject _jsonData;
    private bool _executingJsonUpdate;

    public DataStore(string path, bool useLowerCamelCase = true, string keyProperty = null, bool reloadBeforeGetCollection = false,
        string encryptionKey = null, bool minifyJson = false)
        : this(path, null, useLowerCamelCase, keyProperty, reloadBeforeGetCollection, encryptionKey, minifyJson, useBackgroundCommitThread: true)
    {
    }

    /// <summary>
    /// Create a data store backed by a custom storage, for example the browser's
    /// local storage in Blazor WebAssembly.
    /// </summary>
    /// <remarks>
    /// Unlike the file-based constructor, no background thread is started: commits
    /// run inline on the caller's thread. This is required in single-threaded
    /// environments such as Blazor WebAssembly, where a dedicated thread is not
    /// available and blocking while waiting for one would deadlock. The storage
    /// must therefore complete its reads and writes synchronously.
    /// </remarks>
    /// <param name="storage">Storage for the JSON document</param>
    /// <param name="useLowerCamelCase">Use lower camel case for property and collection names</param>
    /// <param name="keyProperty">Name of the key property, defaults to "id" or "Id" depending on casing</param>
    /// <param name="reloadBeforeGetCollection">Re-read the storage before reading a collection or item</param>
    /// <param name="encryptionKey">Optional key for encrypting the stored JSON</param>
    /// <param name="minifyJson">Minify the stored JSON</param>
    public DataStore(IJsonStorage storage, bool useLowerCamelCase = true, string keyProperty = null, bool reloadBeforeGetCollection = false,
        string encryptionKey = null, bool minifyJson = false)
        : this(null, storage ?? throw new ArgumentNullException(nameof(storage)), useLowerCamelCase, keyProperty, reloadBeforeGetCollection, encryptionKey, minifyJson, useBackgroundCommitThread: false)
    {
    }

    private DataStore(string path, IJsonStorage storage, bool useLowerCamelCase, string keyProperty, bool reloadBeforeGetCollection,
        string encryptionKey, bool minifyJson, bool useBackgroundCommitThread)
    {
        _filePath = path;
        _storage = storage;
        _useBackgroundCommitThread = useBackgroundCommitThread;

        var useEncryption = !string.IsNullOrWhiteSpace(encryptionKey);
        var usedFormatting = minifyJson || useEncryption ? Formatting.None : Formatting.Indented;

        _toJsonFunc = useLowerCamelCase
            ? new Func<JObject, string>(data =>
            {
                // Serializing JObject ignores SerializerSettings, so we have to first deserialize to ExpandoObject and then serialize
                // http://json.codeplex.com/workitem/23853
                var jObject = JsonConvert.DeserializeObject<ExpandoObject>(data.ToString());
                return JsonConvert.SerializeObject(jObject, usedFormatting, _serializerSettings);
            })
            : (s => s.ToString(usedFormatting));

        _convertPathToCorrectCamelCase = useLowerCamelCase
            ? new Func<string, string>(s => string.Concat(s.Select((x, i) => i == 0 ? char.ToLower(x).ToString() : x.ToString())))
            : s => s;

        _keyProperty = keyProperty ?? (useLowerCamelCase ? "id" : "Id");

        _reloadBeforeGetCollection = reloadBeforeGetCollection;

        if (useEncryption)
        {
            var aes256 = new Aes256();
            _encryptJson = (json => aes256.Encrypt(json, encryptionKey));
            _decryptJson = (json => aes256.Decrypt(json, encryptionKey));
        }
        else
        {
            _encryptJson = (json => json);
            _decryptJson = (json => json);
        }

        _jsonData = GetJsonObjectFromStorage();

        if (_useBackgroundCommitThread)
        {
            // Run updates on a dedicated background thread and use BlockingCollection to prevent multiple updates to run simultaneously.
            // The handler blocks on Take() for the whole lifetime of the store, so it must not sit on a thread pool thread: a process
            // holding several stores would then permanently occupy that many pool threads and starve every other continuation.
            // Storage-backed stores skip this thread and commit inline instead, see CommitInline.
            var commitHandlerThread = new Thread(() =>
            {
                try
                {
                    CommitActionHandler.HandleStoreCommitActions(_cts.Token,
                        _updates,
                        executionState => _executingJsonUpdate = executionState,
                        jsonText =>
                        {
                            // Publish the updated cache only after the write succeeds, so a
                            // rejected write does not leave the unpersisted value readable
                            // via GetItem or included in a later successful write.
                            var written = WriteJsonText(jsonText);

                            if (written)
                            {
                                lock (_jsonData)
                                {
                                    _jsonData = JObject.Parse(jsonText);
                                }
                            }

                            return written;
                        },
                        ReadJsonText);
                }
                catch
                {
                    // Keeps the previous Task.Run semantics, where an exception escaping the handler
                    // ended the loop as an unobserved task exception instead of tearing down the process.
                }
            })
            {
                IsBackground = true,
                Name = "JsonFlatFileDataStore commit handler"
            };

            commitHandlerThread.Start();
        }
    }

    public void Dispose()
    {
        while (IsUpdating)
        {
            Task.Run(async () => await Task.Delay(100)).GetAwaiter().GetResult();
        }

        if (_cts.IsCancellationRequested == false)
        {
            _cts.Cancel();
        }
    }

    public bool IsUpdating => _updates.Count > 0 || _executingJsonUpdate;

    public void UpdateAll(string jsonData)
    {
        lock (_jsonData)
        {
            _jsonData = JObject.Parse(jsonData);
        }

        WriteJsonText(jsonData);
    }

    public void Reload()
    {
        lock (_jsonData)
        {
            _jsonData = GetJsonObjectFromStorage();
        }
    }

    public T GetItem<T>(string key)
    {
        if (_reloadBeforeGetCollection)
        {
            // This might be a bad idea especially if the file is in use, as this can take a long time
            _jsonData = GetJsonObjectFromStorage();
        }

        var convertedKey = _convertPathToCorrectCamelCase(key);

        var token = _jsonData[convertedKey];

        if (token == null)
        {
            if (Nullable.GetUnderlyingType(typeof(T)) != null)
            {
                return default(T);
            }

            throw new KeyNotFoundException();
        }

        return token.ToObject<T>();
    }

    public dynamic GetItem(string key)
    {
        if (_reloadBeforeGetCollection)
        {
            // This might be a bad idea especially if the file is in use, as this can take a long time
            _jsonData = GetJsonObjectFromStorage();
        }

        var convertedKey = _convertPathToCorrectCamelCase(key);

        var token = _jsonData[convertedKey];

        if (token == null)
            return null;

        return SingleDynamicItemReadConverter(token);
    }

    public bool InsertItem<T>(string key, T item) => Insert(key, item).Result;

    public async Task<bool> InsertItemAsync<T>(string key, T item) => await Insert(key, item, true).ConfigureAwait(false);

    private Task<bool> Insert<T>(string key, T item, bool isAsync = false)
    {
        var convertedKey = _convertPathToCorrectCamelCase(key);

        (bool, JObject) UpdateAction(JObject currentJson)
        {
            if (currentJson[convertedKey] != null)
                return (false, currentJson);

            currentJson[convertedKey] = JToken.FromObject(item);
            return (true, currentJson);
        }

        return CommitItem(UpdateAction, isAsync);
    }

    public bool ReplaceItem<T>(string key, T item, bool upsert = false) => Replace(key, item, upsert).Result;

    public async Task<bool> ReplaceItemAsync<T>(string key, T item, bool upsert = false) => await Replace(key, item, upsert, true).ConfigureAwait(false);

    private Task<bool> Replace<T>(string key, T item, bool upsert = false, bool isAsync = false)
    {
        var convertedKey = _convertPathToCorrectCamelCase(key);

        (bool, JObject) UpdateAction(JObject currentJson)
        {
            if (currentJson[convertedKey] == null && upsert == false)
                return (false, currentJson);

            currentJson[convertedKey] = JToken.FromObject(item);
            return (true, currentJson);
        }

        return CommitItem(UpdateAction, isAsync);
    }

    public bool UpdateItem(string key, dynamic item) => Update(key, item).Result;

    public async Task<bool> UpdateItemAsync(string key, dynamic item) => await Update(key, item, true).ConfigureAwait(false);

    private Task<bool> Update(string key, dynamic item, bool isAsync = false)
    {
        var convertedKey = _convertPathToCorrectCamelCase(key);

        (bool, JObject) UpdateAction(JObject currentJson)
        {
            if (currentJson[convertedKey] == null)
                return (false, currentJson);

            var toUpdate = SingleDynamicItemReadConverter(currentJson[convertedKey]);

            if (ObjectExtensions.IsReferenceType(item) && ObjectExtensions.IsReferenceType(toUpdate))
            {
                ObjectExtensions.CopyProperties(item, toUpdate);
                currentJson[convertedKey] = JToken.FromObject(toUpdate);
            }
            else
            {
                currentJson[convertedKey] = JToken.FromObject(item);
            }

            return (true, currentJson);
        }

        return CommitItem(UpdateAction, isAsync);
    }

    public bool DeleteItem(string key) => Delete(key).Result;

    public async Task<bool> DeleteItemAsync(string key) => await Delete(key).ConfigureAwait(false);

    private Task<bool> Delete(string key, bool isAsync = false)
    {
        var convertedKey = _convertPathToCorrectCamelCase(key);

        (bool, JObject) UpdateAction(JObject currentJson)
        {
            var result = currentJson.Remove(convertedKey);
            return (result, currentJson);
        }

        return CommitItem(UpdateAction, isAsync);
    }

    public IDocumentCollection<T> GetCollection<T>(string name = null) where T : class
    {
        // NOTE 27.6.2017: Should this be new Func<JToken, T>(e => e.ToObject<T>())?
        var readConvert = new Func<JToken, T>(e => JsonConvert.DeserializeObject<T>(e.ToString()));
        var insertConvert = new Func<T, T>(e => e);
        var createNewInstance = new Func<T>(() => Activator.CreateInstance<T>());

        return GetCollection(name ?? typeof(T).Name, readConvert, insertConvert, createNewInstance);
    }

    public IDocumentCollection<dynamic> GetCollection(string name)
    {
        // As we don't want to return JObject when using dynamic, JObject will be converted to ExpandoObject
        var readConvert = new Func<JToken, dynamic>(e => JsonConvert.DeserializeObject<ExpandoObject>(e.ToString(), _converter) as dynamic);
        var insertConvert = new Func<dynamic, dynamic>(e => JsonConvert.DeserializeObject<ExpandoObject>(JsonConvert.SerializeObject(e), _converter));
        var createNewInstance = new Func<dynamic>(() => new ExpandoObject());

        return GetCollection(name, readConvert, insertConvert, createNewInstance);
    }

    public IDictionary<string, ValueType> GetKeys(ValueType? typeToGet = null)
    {
        bool IsCollection(JToken c) => c.Children().FirstOrDefault() is JArray && c.Children().FirstOrDefault().Any() == false
                                    || c.Children().FirstOrDefault()?.FirstOrDefault()?.Type == JTokenType.Object;

        bool IsItem(JToken c) => c.Children().FirstOrDefault().GetType() != typeof(JArray)
                              || (c.Children().FirstOrDefault() is JArray
                               && c.Children().FirstOrDefault().Any() // Empty array is considered as a collection
                               && c.Children().FirstOrDefault()?.FirstOrDefault()?.Type != JTokenType.Object);

        lock (_jsonData)
        {
            switch (typeToGet)
            {
                case null:
                    return _jsonData.Children()
                                    .ToDictionary(c => c.Path, c => IsCollection(c) ? ValueType.Collection : ValueType.Item);

                case ValueType.Collection:
                    return _jsonData.Children()
                                    .Where(IsCollection)
                                    .ToDictionary(c => c.Path, c => ValueType.Collection);

                case ValueType.Item:
                    return _jsonData.Children()
                                    .Where(IsItem)
                                    .ToDictionary(c => c.Path, c => ValueType.Item);

                default:
                    throw new NotSupportedException();
            }
        }
    }

    private IDocumentCollection<T> GetCollection<T>(string path, Func<JToken, T> readConvert, Func<T, T> insertConvert, Func<T> createNewInstance)
    {
        var pathWithConfiguredCase = _convertPathToCorrectCamelCase(path);

        var data = new Lazy<List<T>>(() =>
        {
            lock (_jsonData)
            {
                if (_reloadBeforeGetCollection)
                {
                    // This might be a bad idea especially if the file is in use, as this can take a long time
                    _jsonData = GetJsonObjectFromStorage();
                }

                // Match case-insensitively: in camelCase mode the lookup path is camelCased
                // (e.g. "user") but a file authored elsewhere may store the key as "User".
                // A case-sensitive miss would incorrectly read the collection as empty.
                return _jsonData.Property(pathWithConfiguredCase, StringComparison.OrdinalIgnoreCase)?.Value
                       .Children()
                       .Select(e => readConvert(e))
                       .ToList()
                    ?? new List<T>();
            }
        });

        return new DocumentCollection<T>(
            (sender, dataToUpdate, isOperationAsync) => Commit(sender, dataToUpdate, isOperationAsync, readConvert),
            data,
            pathWithConfiguredCase,
            _keyProperty,
            insertConvert,
            createNewInstance);
    }

    private async Task<bool> CommitItem(Func<JObject, (bool, JObject)> commitOperation, bool isOperationAsync)
    {
        var commitAction = new CommitAction();

        commitAction.HandleAction = (currentJson =>
        {
            // Operate on the document supplied by the commit handler (read fresh from
            // storage), not the cached _jsonData, so fields changed outside the store
            // since it was loaded are preserved instead of being overwritten.
            var (success, newJson) = commitOperation(currentJson);
            return success ? (true, _toJsonFunc(newJson)) : (false, string.Empty);
        });

        return await InnerCommit(isOperationAsync, commitAction);
    }

    private async Task<bool> Commit<T>(string dataPath, Func<List<T>, bool> commitOperation, bool isOperationAsync, Func<JToken, T> readConvert)
    {
        var commitAction = new CommitAction();

        commitAction.HandleAction = (currentJson =>
        {
            var updatedJson = string.Empty;

            // Match case-insensitively so a Pascal-cased key in an externally authored file
            // ("User") is found by the camelCased lookup path ("user").
            var existingProperty = currentJson.Property(dataPath, StringComparison.OrdinalIgnoreCase);

            var selectedData = existingProperty?.Value
                               .Children()
                               .Select(e => readConvert(e))
                               .ToList()
                            ?? new List<T>();

            var success = commitOperation(selectedData);

            if (success)
            {
                var newArray = JArray.FromObject(selectedData);

                // Update the existing property in place (preserving its key) rather than adding a
                // second property that differs only by case; _toJsonFunc normalizes the key to
                // camelCase on write. Setting currentJson[dataPath] directly would leave the
                // original "User" key alongside a new "user" key, corrupting the document.
                if (existingProperty != null)
                    existingProperty.Value = newArray;
                else
                    currentJson[dataPath] = newArray;

                updatedJson = _toJsonFunc(currentJson);
            }

            return (success, updatedJson);
        });

        return await InnerCommit(isOperationAsync, commitAction);
    }

    private async Task<bool> InnerCommit(bool isOperationAsync, CommitAction commitAction)
    {
        if (!_useBackgroundCommitThread)
            return CommitInline(commitAction);

        bool waitFlag = true;
        bool actionSuccess = false;
        Exception actionException = null;

        commitAction.Ready = ((isSuccess, exception) =>
        {
            actionSuccess = isSuccess;
            actionException = exception;
            waitFlag = false;
        });

        _updates.Add(commitAction);

        while (waitFlag)
        {
            if (isOperationAsync)
                await Task.Delay(5).ConfigureAwait(false);
            else
                Task.Delay(5).Wait();
        }

        if (actionException != null)
            throw actionException;

        return actionSuccess;
    }

    // Storage-backed stores have no background commit thread, so a commit is applied
    // immediately on the caller's thread. This is what makes the synchronous APIs
    // usable in single-threaded Blazor WebAssembly, where blocking while waiting for
    // a background thread (which cannot exist there) would deadlock. The lock keeps
    // commits serialized when the store is used from multiple threads.
    private bool CommitInline(CommitAction commitAction)
    {
        lock (_inlineCommitLock)
        {
            _inlineCommitNestedWriteStack.Add(false);
            var frameIndex = _inlineCommitNestedWriteStack.Count - 1;

            try
            {
                string jsonText;

                try
                {
                    jsonText = ReadJsonText();
                }
                catch
                {
                    // A storage that cannot be read or initialized (for example its
                    // value was removed and the "{}" initialization write fails)
                    // fails the commit as false instead of faulting the caller,
                    // matching a failed regular write. Construction-time reads are
                    // not caught here, so initialization failure there still throws.
                    return false;
                }

                try
                {
                    var (actionSuccess, updatedJson) = commitAction.HandleAction(JObject.Parse(jsonText));

                    if (!actionSuccess)
                    {
                        // Resync the in-memory copy from storage, discarding any partial
                        // in-place mutation the failed action may have made to it. If a
                        // nested commit completed during the action, storage holds that
                        // successful nested write, so resync from there rather than from
                        // the pre-action snapshot.
                        var resyncJson = NestedWriteCompleted(frameIndex) ? TryReadJsonText() ?? jsonText : jsonText;

                        RestoreJsonData(resyncJson, jsonText);

                        return false;
                    }

                    var finalJson = updatedJson;
                    string nestedJsonText = null;

                    if (NestedWriteCompleted(frameIndex))
                    {
                        // A nested commit (e.g. started from a collection predicate during
                        // HandleAction) already wrote to storage based on the pre-action
                        // snapshot. Merge the fields it changed into this commit's document
                        // instead of overwriting them, so a nested write that returned
                        // true is not lost when the outer write lands.
                        nestedJsonText = TryReadJsonText();

                        if (nestedJsonText != null)
                            finalJson = MergeNestedInlineChanges(jsonText, nestedJsonText, updatedJson);
                    }

                    if (!WriteJsonText(finalJson))
                    {
                        // The write was rejected: do not publish the updated cache.
                        // Restore it to what is actually stored (the nested result if a
                        // nested commit landed, otherwise the pre-action document), so
                        // GetItem cannot return the rejected value and a later successful
                        // write cannot persist it without a retry.
                        RestoreJsonData(nestedJsonText ?? jsonText, jsonText);

                        return false;
                    }

                    lock (_jsonData)
                    {
                        _jsonData = JObject.Parse(finalJson);
                    }

                    if (frameIndex > 0)
                        _inlineCommitNestedWriteStack[frameIndex - 1] = true;

                    return true;
                }
                catch
                {
                    var resyncJson = NestedWriteCompleted(frameIndex) ? TryReadJsonText() ?? jsonText : jsonText;

                    RestoreJsonData(resyncJson, jsonText);

                    throw;
                }
            }
            finally
            {
                _inlineCommitNestedWriteStack.RemoveAt(frameIndex);
            }
        }
    }

    private void RestoreJsonData(string jsonText, string fallbackJsonText)
    {
        lock (_jsonData)
        {
            try
            {
                _jsonData = JObject.Parse(jsonText);
            }
            catch
            {
                _jsonData = JObject.Parse(fallbackJsonText);
            }
        }
    }

    private bool NestedWriteCompleted(int frameIndex)
        => frameIndex >= 0 && frameIndex < _inlineCommitNestedWriteStack.Count
           && _inlineCommitNestedWriteStack[frameIndex];

    private string TryReadJsonText()
    {
        try
        {
            return ReadJsonText();
        }
        catch
        {
            return null;
        }
    }

    // Three-way merge by top-level property: take every property the nested commit
    // changed relative to the pre-action snapshot (baseline) into the outer commit's
    // document, unless the outer commit changed the same property, in which case the
    // outer change wins. Properties the nested commit deleted are removed likewise.
    private string MergeNestedInlineChanges(string baselineJson, string nestedJson, string updatedJson)
    {
        try
        {
            var baseline = JObject.Parse(baselineJson);
            var nested = JObject.Parse(nestedJson);
            var merged = JObject.Parse(updatedJson);

            foreach (var nestedProperty in nested.Properties())
            {
                var baselineProperty = baseline.Property(nestedProperty.Name, StringComparison.OrdinalIgnoreCase);

                if (baselineProperty != null && JToken.DeepEquals(baselineProperty.Value, nestedProperty.Value))
                    continue;

                var mergedProperty = merged.Property(nestedProperty.Name, StringComparison.OrdinalIgnoreCase);
                var outerChanged = baselineProperty == null
                    ? mergedProperty != null
                    : mergedProperty == null || !JToken.DeepEquals(baselineProperty.Value, mergedProperty.Value);

                if (outerChanged)
                    continue;

                if (mergedProperty != null)
                    mergedProperty.Value = nestedProperty.Value.DeepClone();
                else
                    merged[nestedProperty.Name] = nestedProperty.Value.DeepClone();
            }

            foreach (var baselineProperty in baseline.Properties())
            {
                if (nested.Property(baselineProperty.Name, StringComparison.OrdinalIgnoreCase) != null)
                    continue;

                // The nested commit deleted this property; honour the deletion unless
                // the outer commit changed the same property.
                var mergedProperty = merged.Property(baselineProperty.Name, StringComparison.OrdinalIgnoreCase);

                if (mergedProperty != null && JToken.DeepEquals(baselineProperty.Value, mergedProperty.Value))
                    mergedProperty.Remove();
            }

            return _toJsonFunc(merged);
        }
        catch
        {
            return updatedJson;
        }
    }

    private dynamic SingleDynamicItemReadConverter(JToken e)
    {
        switch (e)
        {
            case var objToken when e.Type == JTokenType.Object:
                //As we don't want to return JObject when using dynamic, JObject will be converted to ExpandoObject
                // JToken.ToString() is not culture invariant, so need to use string.Format
                var content = string.Format(CultureInfo.InvariantCulture, "{0}", objToken);
                return JsonConvert.DeserializeObject<ExpandoObject>(content, _converter) as dynamic;

            case var arrayToken when e.Type == JTokenType.Array:
                return e.ToObject<List<object>>();

            case JValue jv when e is JValue:
                return jv.Value;

            default:
                return e.ToObject<object>();
        }
    }

    private string ReadJsonText()
    {
        if (_storage == null)
            return FileAccess.ReadJsonFromFile(_filePath, _encryptJson, _decryptJson);

        var storedJson = _storage.Read();

        if (string.IsNullOrWhiteSpace(storedJson))
        {
            // Like a missing file, a missing value initializes an empty document.
            // A failed initialization write is a clear failure: at construction time
            // it throws out of the constructor, and during an inline commit
            // CommitInline turns it into a false result instead of faulting.
            if (!_storage.Write(_encryptJson("{}")))
                throw new InvalidOperationException("Failed to initialize the JSON storage with an empty document.");

            return "{}";
        }

        return _decryptJson(storedJson);
    }

    private bool WriteJsonText(string jsonText)
    {
        if (_storage == null)
            return FileAccess.WriteJsonToFile(_filePath, _encryptJson, jsonText);

        try
        {
            return _storage.Write(_encryptJson(jsonText));
        }
        catch (Exception)
        {
            // Mirror FileAccess.WriteJsonToFile, which reports a failed write as
            // false instead of throwing. A storage can throw for example when the
            // browser local storage quota is exceeded.
            return false;
        }
    }

    private JObject GetJsonObjectFromStorage()
    {
        // The file writer is non-atomic (File.WriteAllText truncates then writes), so a concurrent
        // reader can observe a partially-written file and JObject.Parse will throw. Retry briefly -
        // the writer finishes in milliseconds. Cannot use a temp-file-then-rename strategy because
        // users may have permission for the data file only. Custom storages are written atomically
        // as a single value, so no retry (and no Thread.Sleep) is needed for them.
        var maxAttempts = _storage == null ? 50 : 1;
        const int delayMs = 20;
        for (var attempt = 0; ; attempt++)
        {
            var jsonText = ReadJsonText();
            try
            {
                return JObject.Parse(jsonText);
            }
            catch (JsonReaderException) when (attempt < maxAttempts - 1)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    internal class CommitAction
    {
        public Action<bool, Exception> Ready { get; set; }

        public Func<JObject, (bool success, string json)> HandleAction { get; set; }
    }
}