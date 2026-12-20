namespace Meep2.SDK.Tables;

/// <summary>
/// SQLite's column types, as Meep's own Query, Insert, Update and Delete use them (sql.md, Q767): the declared types
/// and values of <see cref="ColumnTypes"/>, and SQLite's type affinity for whether a value fits a column. A plugin's
/// map for another engine can derive from this, or from <see cref="ColumnTypes"/>.
/// </summary>
public class SqliteColumnTypes : ColumnTypes
{
    /// <summary>The map Meep's own SQL verbs use.</summary>
    public static SqliteColumnTypes Default { get; } = new();

    /// <summary>SQLite's type affinity for a column, worked out from its declared type as SQLite does.</summary>
    protected enum Affinity
    {
        /// <summary>A whole number, where it can be.</summary>
        Integer,

        /// <summary>Text.</summary>
        Text,

        /// <summary>As given: a column declared <c>BLOB</c>, or without a type.</summary>
        Blob,

        /// <summary>A floating-point number.</summary>
        Real,

        /// <summary>A number, of either kind, where it can be.</summary>
        Numeric,
    }

    /// <summary>
    /// Why a value can't go into a column declared with <paramref name="declared"/>, or null if it can (Q767). Values
    /// match by SQLite's affinity: numbers go into number columns, an <c>INTEGER</c> one only if whole; text into text
    /// columns, and into number columns declared as dates, times, UUIDs or JSON, which hold text; a number kept as its
    /// digits, as a <c>BigDecimal</c> property is, into text columns too, as its column is made; bytes into
    /// <c>BLOB</c> columns; and a column without a type takes anything. Null goes anywhere.
    /// </summary>
    protected override string? WhyNotOwn(StoredValue value, string? declared)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Kind == StoredKind.Null)
            return null;
        var affinity = AffinityOf(declared);
        if (affinity == Affinity.Blob && (string.IsNullOrEmpty(declared) || value.Kind == StoredKind.Blob))
            return null;
        var fits = value.Kind switch
        {
            StoredKind.Boolean or StoredKind.Integer => affinity is Affinity.Integer or Affinity.Real or Affinity.Numeric,
            StoredKind.Real or StoredKind.Decimal => affinity is Affinity.Real or Affinity.Numeric || (affinity == Affinity.Integer && value.IsWhole)
                || (affinity == Affinity.Text && value.Stored is string),
            StoredKind.Text => affinity == Affinity.Text || (affinity == Affinity.Numeric && HoldsText(declared)),
            StoredKind.Time or StoredKind.Uuid or StoredKind.Json => affinity == Affinity.Text || (affinity == Affinity.Numeric && HoldsText(declared)),
            _ => false,
        };
        return fits ? null : $"is {Describe(value)}, and the column is {(string.IsNullOrEmpty(declared) ? "untyped" : declared)}";
    }

    /// <summary>SQLite's affinity for a column declared with <paramref name="declared"/>, by SQLite's own rules (datatype3.html, 3.1).</summary>
    protected static Affinity AffinityOf(string? declared)
    {
        var type = (declared ?? "").ToUpperInvariant();
        if (type.Contains("INT", StringComparison.Ordinal))
            return Affinity.Integer;
        if (type.Contains("CHAR", StringComparison.Ordinal) || type.Contains("CLOB", StringComparison.Ordinal) || type.Contains("TEXT", StringComparison.Ordinal))
            return Affinity.Text;
        if (type.Length == 0 || type.Contains("BLOB", StringComparison.Ordinal))
            return Affinity.Blob;
        if (type.Contains("REAL", StringComparison.Ordinal) || type.Contains("FLOA", StringComparison.Ordinal) || type.Contains("DOUB", StringComparison.Ordinal))
            return Affinity.Real;
        return Affinity.Numeric;
    }

    /// <summary>Whether a column of numeric affinity is declared as holding text: a date, a time, a UUID or JSON.</summary>
    protected static bool HoldsText(string? declared)
    {
        var type = (declared ?? "").ToUpperInvariant();
        return type.Contains("DATE", StringComparison.Ordinal) || type.Contains("TIME", StringComparison.Ordinal)
            || type.Contains("UUID", StringComparison.Ordinal) || type.Contains("GUID", StringComparison.Ordinal) || type.Contains("JSON", StringComparison.Ordinal);
    }
}
