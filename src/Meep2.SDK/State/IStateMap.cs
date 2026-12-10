namespace Meep2.SDK.State;

/// <summary>
/// A map of a module's state, by key: a <see cref="StateMap{TKey, TValue}"/>, which stays on this daemon, or a
/// <see cref="StateLatest{TKey, TValue}"/>, which merges with other daemons' (merging.md). A verb that can do either
/// holds one of these.
/// </summary>
/// <typeparam name="TKey">The key: text, a whole number or a GUID.</typeparam>
/// <typeparam name="TValue">The value.</typeparam>
public interface IStateMap<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
    where TKey : notnull
{
    /// <summary>Gets or sets a key's value. Setting it counts as a change.</summary>
    new TValue this[TKey key] { get; set; }

    /// <summary>Sets a key's value, counting it as a change.</summary>
    void Set(TKey key, TValue value);

    /// <summary>Marks a key whose value changed in place as changed. A key not held is ignored.</summary>
    void Changed(TKey key);

    /// <summary>Removes a key, counting it as a change. Returns whether it was there.</summary>
    bool Remove(TKey key);
}
