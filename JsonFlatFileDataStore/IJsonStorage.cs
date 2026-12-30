namespace JsonFlatFileDataStore;

/// <summary>
/// Storage for the whole JSON document backing a <see cref="DataStore"/>.
/// </summary>
/// <remarks>
/// Implementations store a single opaque JSON string: the same content that the
/// file-based store writes to its JSON file. For Blazor WebAssembly this can be
/// backed by the browser's local storage, see the "Blazor WebAssembly" section
/// in the README for an example adapter.
/// <para>
/// Both methods are synchronous and are called from the data store's synchronous
/// and asynchronous APIs. Implementations must therefore complete synchronously:
/// blocking on asynchronous JavaScript interop deadlocks in single-threaded
/// Blazor WebAssembly. If encryption is configured on the data store, the text
/// passed to <see cref="Write"/> and returned by <see cref="Read"/> is the
/// encrypted form, so implementations do not need to handle encryption themselves.
/// </para>
/// </remarks>
public interface IJsonStorage
{
    /// <summary>
    /// Read the stored JSON document.
    /// </summary>
    /// <returns>
    /// The stored JSON, or <see langword="null"/> (or an empty string) when nothing
    /// has been stored yet. The data store treats a missing value like a new file
    /// and initializes the storage with an empty JSON object.
    /// </returns>
    string Read();

    /// <summary>
    /// Replace the stored JSON document.
    /// </summary>
    /// <param name="json">The complete JSON document to store</param>
    /// <returns><see langword="true"/> if the document was stored, <see langword="false"/> otherwise</returns>
    bool Write(string json);
}
