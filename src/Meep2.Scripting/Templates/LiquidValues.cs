using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fluid;
using Fluid.Values;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Scripting.Templates;

/// <summary>
/// Shows a template what a message holds, as Liquid's values, read through <see cref="MemberReader"/>, so a template
/// reads just what a Lua script may: properties, JSON members, dictionary entries and list items, and never calls a
/// method or reaches the rest of the process (render.md). Lists count from 0, as Liquid's do.
/// </summary>
/// <remarks>
/// A message more sensitive than the one being rendered is there, so a template can ask whether it is, but reading
/// anything of it fails, unless the line exposes it (sensitivity.md, Q843).
/// </remarks>
/// <param name="message">The message being rendered.</param>
/// <param name="exposures">What the line's <c>@expose</c> says of more sensitive ancestors.</param>
internal sealed class LiquidValues(Message message, Exposures exposures)
{
    private readonly MemberReader _reader = new() { For = message };

    /// <summary>A value as Liquid sees it: text, numbers, booleans and dates as themselves; lists as arrays; anything else as an object whose members it reads.</summary>
    public FluidValue From(object? value) => From(value, within: null);

    // A value, within what's exposed of a more sensitive message if it was reached through one.
    private FluidValue From(object? value, Restricted? within)
    {
        if (within is null && _reader.Shown(value) is UnreadableMessage unreadable)
            (value, within) = (unreadable.Ancestor, Restricted.Unexposed(unreadable));
        else if (within is not null && value is Message other)
            exposures.Demand(message, other, within.Written);
        if (value is not null && within is { IsWhole: false })
            return new Members(value, this, within);
        switch (value)
        {
            case null:
                return NilValue.Instance;
            case FluidValue fluid:
                return fluid;
            case string text:
                return StringValue.Create(text);
            case bool flag:
                return BooleanValue.Create(flag);
            case char character:
                return StringValue.Create(character.ToString());
            case decimal number:
                return NumberValue.Create(number);
            case int or long or short or byte or sbyte or uint or ulong or ushort:
                return NumberValue.Create(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
            case double or float:
                return FromDouble(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            case DateTimeOffset moment:
                return DateTimeValue.Create(moment);
            case DateTime moment:
                return DateTimeValue.Create(moment);
            case JsonElement json:
                return FromJson(json);
            case Enum or TimeSpan or Guid or Uri:
                return StringValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        }
        if (MemberReader.IsBlocked(value.GetType()))
            return NilValue.Instance;
        if (value is IDictionary or IReadOnlyDictionary<string, string> or IReadOnlyDictionary<string, object?> or Message)
            return new Members(value, this, within);
        if (value is IEnumerable items)
            return ArrayValue.Create([.. items.Cast<object?>().Select(item => From(item, within))]);
        return new Members(value, this, within);
    }

    // The ancestor fam finds by a name, or nil if there's none.
    private FluidValue Ancestor(string name)
    {
        if (message.Fam[name] is not { } ancestor)
            return NilValue.Instance;
        if (AncestorReads.Allows(message, ancestor))
            return From(ancestor);
        var within = new Restricted(message, ancestor, $"fam.{name}", exposures.Of(name));
        if (within.IsUnexposed)
            return new Members(ancestor, this, within);
        return From(ancestor, within);
    }

    // The value of a member of a target, or nil if it has none by that name.
    private FluidValue Member(object target, string name, Restricted? within)
    {
        within = within?.Member(name);
        return _reader.TryFind(target, name, out var value) ? From(value, within) : NilValue.Instance;
    }

    // The names of a value's members, for `for pair in hash`.
    private IEnumerable<string> MemberNames(object target)
    {
        object? key = null;
        while (_reader.TryNext(target, key, out var next))
        {
            if (next is string name)
                yield return name;
            key = next;
        }
    }

    private static FluidValue FromDouble(double number)
    {
        if (double.IsFinite(number) && Math.Abs(number) < 7.9e28)
            return NumberValue.Create((decimal)number);
        return StringValue.Create(number.ToString(CultureInfo.InvariantCulture));
    }

    private FluidValue FromJson(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.String => StringValue.Create(json.GetString() ?? ""),
        JsonValueKind.Number => json.TryGetDecimal(out var number) ? NumberValue.Create(number) : FromDouble(json.GetDouble()),
        JsonValueKind.True => BooleanValue.True,
        JsonValueKind.False => BooleanValue.False,
        JsonValueKind.Array => ArrayValue.Create([.. json.EnumerateArray().Select(item => FromJson(item))]),
        JsonValueKind.Object => new Members(json, this, within: null), // JSON holds no messages
        _ => NilValue.Instance,
    };

    /// <summary>
    /// A message, a JSON object, a dictionary or another object, whose members a template reads by name, as
    /// <c>msg.Body.OrderId</c> or <c>msg["Content-Type"]</c>. Written out, it's its text: a message's
    /// <see cref="Message.ToText"/>, or JSON as JSON. Within a more sensitive message, only what's exposed can be read.
    /// </summary>
    private sealed class Members(object target, LiquidValues values, Restricted? within) : FluidValue
    {
        public override FluidValues Type => FluidValues.Object;

        public override bool Equals(FluidValue other) => other is Members members && Equals(members.Target, target);

        public override bool ToBooleanValue(TemplateContext context) => true;

        public override decimal ToNumberValue(TemplateContext context) => 0;

        public override string ToStringValue(TemplateContext context) => Whole switch
        {
            Message message => message.ToText(),
            JsonElement json => json.GetRawText(),
            _ => Convert.ToString(target, CultureInfo.InvariantCulture) ?? "",
        };

        public override object ToObjectValue(TemplateContext context) => Whole;

        public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) => new(values.Member(target, name, within));

        public override ValueTask<FluidValue> GetIndexAsync(FluidValue index, TemplateContext context) =>
            new(values.Member(target, index.ToStringValue(context), within));

        public override ValueTask<bool> ContainsAsync(FluidValue value, TemplateContext context) =>
            new(values.MemberNames(Whole).Contains(value.ToStringValue(context), StringComparer.Ordinal));

        public override async IAsyncEnumerable<FluidValue> EnumerateAsync(TemplateContext context)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            foreach (var name in values.MemberNames(Whole))
                yield return ArrayValue.Create([StringValue.Create(name), values.Member(target, name, within)]);
        }

        public override ValueTask WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context)
        {
            output.Write(encoder.Encode(ToStringValue(context)));
            return ValueTask.CompletedTask;
        }

        public override bool Equals(object? other) => other is Members members && Equals(members.Target, target);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(target);

        private object Target => target;

        // The target, for what reads all of it, which has to be exposed whole if it's too sensitive.
        private object Whole => within is null or { IsWhole: true } ? target : throw within.Refused();
    }

    /// <summary>What a template may read of a message more sensitive than the one being rendered, and of what's in it.</summary>
    /// <param name="Reading">The message being rendered.</param>
    /// <param name="Ancestor">The more sensitive one.</param>
    /// <param name="Written">How the template reached it, as <c>fam.Transcript.project</c>.</param>
    /// <param name="Part">What the line exposes of it.</param>
    private sealed record Restricted(Message Reading, Message Ancestor, string Written, ExposedPart Part)
    {
        /// <summary>One that nothing can be read of.</summary>
        public static Restricted Unexposed(UnreadableMessage message) =>
            new(message.From, message.Ancestor, $"The {message.Ancestor.GetType().Name} read here", ExposedPart.Nothing);

        public bool IsWhole => Part.IsWhole;

        public bool IsUnexposed => Part.IsNothing;

        /// <summary>One of its members, if any of that is exposed.</summary>
        /// <exception cref="EvaluationException">None is.</exception>
        public Restricted Member(string name)
        {
            var part = Part.Member(name);
            return part.IsNothing ? throw Refused() : this with { Written = $"{Written}.{name}", Part = part };
        }

        public EvaluationException Refused() => AncestorReads.Refused(Reading, Ancestor, Written);
    }

    /// <summary>
    /// <c>fam</c>: a message's ancestors by the name of the module that emitted them, as <c>fam.Weather</c>, which finds
    /// the weather in a batch wherever it came in (Q395). Nil for a name no ancestor came from.
    /// </summary>
    public sealed class Family(LiquidValues values) : FluidValue
    {
        public override FluidValues Type => FluidValues.Object;

        public override bool Equals(FluidValue other) => ReferenceEquals(this, other);

        public override bool ToBooleanValue(TemplateContext context) => true;

        public override decimal ToNumberValue(TemplateContext context) => 0;

        public override string ToStringValue(TemplateContext context) => "";

        public override object ToObjectValue(TemplateContext context) => "";

        public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) => new(values.Ancestor(name));

        public override ValueTask WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context) => ValueTask.CompletedTask;

        public override bool Equals(object? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
}
