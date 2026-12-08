namespace Meep2.SDK.State;

/// <summary>
/// A value a module keeps in its state that writes and reads itself (state-store.md). It writes its fields in order with
/// <see cref="Write"/>, and <see cref="Read"/> reads them back in the same order. A later version can add fields at the
/// end: reading state written before it, the new fields read as their defaults (<see cref="StateReader.HasMore"/>).
/// </summary>
/// <typeparam name="TSelf">The type itself.</typeparam>
public interface IStateEntry<TSelf>
    where TSelf : IStateEntry<TSelf>
{
    /// <summary>Reads a value written by <see cref="Write"/>.</summary>
    static abstract TSelf Read(StateReader reader);

    /// <summary>Writes the value's fields, in order.</summary>
    void Write(StateWriter writer);
}
