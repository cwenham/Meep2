using System.Collections;
using System.Globalization;
using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep2.Modules;

/// <summary>
/// A path or file a message names for <see cref="FedWatch"/> (changed.md, Q792): written as text, or as something with
/// a <c>Path</c>, such as a <see cref="FileEvent"/> or a JSON object, whose <c>Size</c> and <c>Modified</c> are taken too.
/// </summary>
/// <param name="Path">The path as given.</param>
/// <param name="State">The size and time of last change given with it, or null.</param>
/// <param name="IsGone">Whether what gave it says the file is gone, as a <c>Deleted</c> event does.</param>
internal sealed record WatchItem(string Path, FileState? State = null, bool IsGone = false)
{
    /// <summary>The items a parameter's value names: one, each in a list, or none for nothing.</summary>
    /// <exception cref="FormatException">Something in it isn't a path and hasn't one.</exception>
    public static IReadOnlyList<WatchItem> AllIn(object? value) => value switch
    {
        null => [],
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => [],
        JsonElement { ValueKind: JsonValueKind.Array } array => [.. array.EnumerateArray().SelectMany(item => AllIn(item))],
        string or JsonElement or Message or IHasDynamicMembers or IDictionary => [One(value)],
        IEnumerable list => [.. list.Cast<object?>().SelectMany(AllIn)],
        _ => [One(value)],
    };

    private static WatchItem One(object value)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.String } json)
            value = json.GetString()!;
        if (value is string text)
            return string.IsNullOrWhiteSpace(text) ? throw new FormatException("A path can't be empty.") : new WatchItem(text);
        if (value is FileEvent happened)
            return new WatchItem(happened.Path, new FileState(happened.Size, happened.Modified), happened.IsDeleted);
        if (Read(value, "Path") is not string { Length: > 0 } path)
            throw new FormatException("It takes a path, something with a Path, or a list of them.");
        var state = WholeNumber(Read(value, "Size")) is { } size && Time(Read(value, "Modified")) is { } modified ? new FileState(size, modified) : (FileState?)null;
        return new WatchItem(path, state, IsDeleted(Read(value, "Event")));
    }

    // A member by name: in JSON and other values whose members are known only when they arrive, whatever its case.
    private static object? Read(object value, string name)
    {
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } json:
                foreach (var property in json.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                        return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value;
                }
                return null;
            case IHasPath file when name == "Path":
                return file.Path;
            case IHasDynamicMembers members:
                var member = members.MemberNames.FirstOrDefault(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)) ?? name;
                return members.TryGetMember(member, out var found) ? found is JsonElement { ValueKind: JsonValueKind.String } quoted ? quoted.GetString() : found : null;
            case IDictionary entries:
                foreach (DictionaryEntry entry in entries)
                {
                    if (entry.Key is string key && string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                        return entry.Value;
                }
                return null;
            default:
                return null;
        }
    }

    // What happened to the file: a FileEvent's own, or its name in JSON, a row or what a script made of one.
    private static bool IsDeleted(object? happened) =>
        happened is FileEventKind.Deleted || (happened is string name && name.Equals(nameof(FileEventKind.Deleted), StringComparison.OrdinalIgnoreCase));

    private static long? WholeNumber(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Number } json => json.TryGetInt64(out var number) ? number : null,
        sbyte or byte or short or ushort or int or uint or long or decimal or double or float =>
            Convert.ToDecimal(value, CultureInfo.InvariantCulture) is var number && number == decimal.Truncate(number) && number is >= 0 and <= long.MaxValue ? (long)number : null,
        _ => null,
    };

    private static DateTimeOffset? Time(object? value) => value switch
    {
        DateTimeOffset time => time,
        DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time.ToUniversalTime(), DateTimeKind.Utc)),
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) => time,
        _ => null,
    };
}
