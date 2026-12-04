using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fluid;
using Fluid.Values;
using Meep2.SDK.Messages;

namespace Meep2.Scripting.Templates;

/// <summary>
/// Shows a template what a message holds, as Liquid's values, read through <see cref="MemberReader"/>, so a template
/// reads just what a Lua script may: properties, JSON members, dictionary entries and list items, and never calls a
/// method or reaches the rest of the process (render.md). Lists count from 0, as Liquid's do.
/// </summary>
internal sealed class LiquidValues(MemberReader reader)
{
    /// <summary>A value as Liquid sees it: text, numbers, booleans and dates as themselves; lists as arrays; anything else as an object whose members it reads.</summary>
    public FluidValue From(object? value)
    {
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
            return new Members(value, this);
        if (value is IEnumerable items)
            return ArrayValue.Create([.. items.Cast<object?>().Select(From)]);
        return new Members(value, this);
    }

    /// <summary>The value of a member of <paramref name="target"/>, or nil if it has none by that name.</summary>
    public FluidValue Member(object target, string name) =>
        reader.TryRead(target, name, out var value) ? From(value) : NilValue.Instance;

    /// <summary>The names of a value's members, for <c>for pair in hash</c>.</summary>
    public IEnumerable<string> MemberNames(object target)
    {
        object? key = null;
        while (reader.TryNext(target, key, out var next))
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
        JsonValueKind.Object => new Members(json, this),
        _ => NilValue.Instance,
    };

    /// <summary>
    /// A message, a JSON object, a dictionary or another object, whose members a template reads by name, as
    /// <c>msg.Body.OrderId</c> or <c>msg["Content-Type"]</c>. Written out, it's its text: a message's
    /// <see cref="Message.ToText"/>, or JSON as JSON.
    /// </summary>
    private sealed class Members(object target, LiquidValues values) : FluidValue
    {
        public override FluidValues Type => FluidValues.Object;

        public override bool Equals(FluidValue other) => other is Members members && Equals(members.Target, target);

        public override bool ToBooleanValue(TemplateContext context) => true;

        public override decimal ToNumberValue(TemplateContext context) => 0;

        public override string ToStringValue(TemplateContext context) => target switch
        {
            Message message => message.ToText(),
            JsonElement json => json.GetRawText(),
            _ => Convert.ToString(target, CultureInfo.InvariantCulture) ?? "",
        };

        public override object ToObjectValue(TemplateContext context) => target;

        public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) => new(values.Member(target, name));

        public override ValueTask<FluidValue> GetIndexAsync(FluidValue index, TemplateContext context) =>
            new(values.Member(target, index.ToStringValue(context)));

        public override ValueTask<bool> ContainsAsync(FluidValue value, TemplateContext context) =>
            new(values.MemberNames(target).Contains(value.ToStringValue(context), StringComparer.Ordinal));

        public override async IAsyncEnumerable<FluidValue> EnumerateAsync(TemplateContext context)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            foreach (var name in values.MemberNames(target))
                yield return ArrayValue.Create([StringValue.Create(name), values.Member(target, name)]);
        }

        public override ValueTask WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context)
        {
            output.Write(encoder.Encode(ToStringValue(context)));
            return ValueTask.CompletedTask;
        }

        public override bool Equals(object? other) => other is Members members && Equals(members.Target, target);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(target);

        private object Target => target;
    }

    /// <summary>
    /// <c>fam</c>: a message's ancestors by the name of the module that emitted them, as <c>fam.Weather</c>, which finds
    /// the weather in a batch wherever it came in (Q395). Nil for a name no ancestor came from.
    /// </summary>
    public sealed class Family(Message message, LiquidValues values) : FluidValue
    {
        public override FluidValues Type => FluidValues.Object;

        public override bool Equals(FluidValue other) => ReferenceEquals(this, other);

        public override bool ToBooleanValue(TemplateContext context) => true;

        public override decimal ToNumberValue(TemplateContext context) => 0;

        public override string ToStringValue(TemplateContext context) => "";

        public override object ToObjectValue(TemplateContext context) => message.Fam;

        public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) =>
            new(message.Fam[name] is { } ancestor ? values.From(ancestor) : NilValue.Instance);

        public override ValueTask WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context) => ValueTask.CompletedTask;

        public override bool Equals(object? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
}
