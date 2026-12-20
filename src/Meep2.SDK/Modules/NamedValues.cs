using System.Collections;

namespace Meep2.SDK.Modules;

/// <summary>
/// Values a pipeline names on a module's line, each worked out for every message, such as the columns in
/// <c>Insert into Readings sensor=msg.Name value=msg.Value</c>. A parameters record takes them with one property of this
/// type, which gets every <c>name=value</c> on the line that the record has no property for, in the order written.
/// </summary>
/// <remarks>
/// A name the record has a property for goes to that property, so a verb that takes these can't be given a value named
/// after one of its own parameters this way. Names are kept as written; matching them to anything is the verb's job.
/// </remarks>
public sealed class NamedValues : IReadOnlyList<NamedValue>
{
    private readonly NamedValue[] _values;

    /// <summary>Makes them from values in order.</summary>
    /// <exception cref="ArgumentException">Two have the same name, ignoring case.</exception>
    public NamedValues(IEnumerable<NamedValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = [.. values];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in _values)
        {
            if (!names.Add(value.Name))
                throw new ArgumentException($"{value.Name} is given more than once.", nameof(values));
        }
    }

    /// <summary>None: the line named no values.</summary>
    public static NamedValues None { get; } = new([]);

    /// <inheritdoc/>
    public int Count => _values.Length;

    /// <inheritdoc/>
    public NamedValue this[int index] => _values[index];

    /// <inheritdoc/>
    public IEnumerator<NamedValue> GetEnumerator() => ((IEnumerable<NamedValue>)_values).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _values.GetEnumerator();
}

/// <summary>One of a module's <see cref="NamedValues"/>.</summary>
/// <param name="Name">The name, as written on the line.</param>
/// <param name="Value">The value, worked out for each message.</param>
public sealed record NamedValue(string Name, Computed<object?> Value);
