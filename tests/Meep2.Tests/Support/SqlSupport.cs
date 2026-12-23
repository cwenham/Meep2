using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Tables;

namespace Meep2.Tests.Support;

/// <summary>What an order is in, for the SQL tests.</summary>
public enum OrderStatus
{
    Open,
    Shipped,
}

/// <summary>An order, keyed by its number, for the SQL tests (sql.md): a table name, a key, an index and a property not stored.</summary>
[Table("Orders")]
public sealed record Order([property: Key] int Number, [property: Indexed] string Customer, decimal Total) : Message
{
    /// <summary>A note that isn't stored.</summary>
    [NotStored]
    public string? Note { get; init; } = "not stored";

    /// <summary>What it's in.</summary>
    public OrderStatus Status { get; init; } = OrderStatus.Open;
}

/// <summary>Emits orders written as <c>number:customer:total</c>, separated by commas.</summary>
[Verb("Orders")]
[Emits(typeof(Order))]
public sealed class OrderSource(OrderSourceParameters parameters) : ASource
{
    /// <inheritdoc/>
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        foreach (var order in parameters.Orders.Split(','))
        {
            var parts = order.Trim().Split(':');
            context.Emit(new Order(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts[1], decimal.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture))
            {
                Status = parts.Length > 3 ? Enum.Parse<OrderStatus>(parts[3], ignoreCase: true) : OrderStatus.Open,
            });
        }
        return Task.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="OrderSource"/>.</summary>
public sealed record OrderSourceParameters
{
    /// <summary>The orders.</summary>
    [Positional]
    public required string Orders { get; init; }
}

/// <summary>A plugin's own kind of value, a spot on a map, which says how it's stored (sql.md, Q782): one way for SQLite, another for <see cref="PostgresLike"/>.</summary>
[StoredBy(typeof(SpotColumn))]
[StoredBy(typeof(PostgresSpotColumn))]
public sealed record Spot(double Latitude, double Longitude)
{
    /// <summary>Reads a spot written as <c>latitude longitude</c>.</summary>
    public static Spot Parse(string text)
    {
        var parts = text.Split(' ');
        return new Spot(double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <inheritdoc/>
    public override string ToString() => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Latitude} {Longitude}");
}

/// <summary>Stores a <see cref="Spot"/> in SQLite as <c>latitude longitude</c>, in a column declared <c>LOCATION</c>.</summary>
public sealed class SpotColumn : ColumnType
{
    /// <inheritdoc/>
    public override string Declared => "LOCATION";

    /// <inheritdoc/>
    public override bool Stores(Type type) => type == typeof(Spot);

    /// <inheritdoc/>
    public override StoredValue Store(object value) => new(StoredKind.Text, value.ToString()!, IsWhole: false);

    /// <inheritdoc/>
    public override object? Read(object stored) => stored is string text ? Spot.Parse(text) : stored;

    /// <inheritdoc/>
    public override bool Suits(ColumnTypes map) => map is SqliteColumnTypes;
}

/// <summary>Stores a <see cref="Spot"/> for <see cref="PostgresLike"/>, in a column declared <c>geography</c>.</summary>
public sealed class PostgresSpotColumn : ColumnType
{
    /// <inheritdoc/>
    public override string Declared => "geography";

    /// <inheritdoc/>
    public override bool Stores(Type type) => type == typeof(Spot);

    /// <inheritdoc/>
    public override StoredValue Store(object value) => new(StoredKind.Text, $"POINT({value})", IsWhole: false);

    /// <inheritdoc/>
    public override bool Suits(ColumnTypes map) => map is PostgresLike;
}

/// <summary>Another engine's map, for the tests: lower-case types for some, and its own rule for what fits.</summary>
public sealed class PostgresLike : ColumnTypes
{
    /// <inheritdoc/>
    protected override string DeclareOwn(Type type) => type == typeof(Guid) ? "uuid" : base.DeclareOwn(type);

    /// <inheritdoc/>
    protected override string? WhyNotOwn(StoredValue value, string? declared) =>
        value.Kind is StoredKind.Integer && declared == "text" ? $"is {Describe(value)}, and the column is {declared}" : null;
}

/// <summary>A visit to a spot, for the SQL tests.</summary>
public sealed record Visit(string Who, Spot Where) : Message;

/// <summary>Emits visits written as <c>who@latitude longitude</c>, separated by commas.</summary>
[Verb("Visits")]
[Emits(typeof(Visit))]
public sealed class VisitSource(VisitSourceParameters parameters) : ASource
{
    /// <inheritdoc/>
    protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        foreach (var visit in parameters.Visits.Split(','))
        {
            var parts = visit.Trim().Split('@');
            context.Emit(new Visit(parts[0], Spot.Parse(parts[1])));
        }
        return Task.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="VisitSource"/>.</summary>
public sealed record VisitSourceParameters
{
    /// <summary>The visits.</summary>
    [Positional]
    public required string Visits { get; init; }
}
